//! Sample the sequence cheaply on the UI thread. Clipboard owners can delay
//! rendering CF_UNICODETEXT, so only the worker opens the clipboard.
use super::*;
use std::sync::mpsc::{self, Receiver, SyncSender, TryRecvError};

struct Job {
    sequence: u32,
    source: selection::Source,
    reply: SyncSender<String>,
}

fn read(job: &Job, settings: &Mutex<SettingsFile>) -> Option<String> {
    if clipboard::sequence_number() != job.sequence {
        return None;
    }
    let (apps, games) = {
        let file = settings.lock().ok()?;
        let s = file.settings();
        (
            s.mouse_selection_excluded_apps.clone(),
            s.mouse_selection_game_excluded_apps.clone(),
        )
    };
    if job.source.excluded(&apps, &games) {
        return None;
    }
    clipboard::read_text_at(job.sequence)
        .ok()
        .flatten()
        .filter(|text| !text.trim().is_empty())
}

// One replaceable slot, even if a clipboard owner stops responding.
struct Worker {
    slot: Arc<Mutex<Option<Job>>>,
    wake: SyncSender<()>,
}
impl Worker {
    fn start(read: impl Fn(&Job) -> Option<String> + Send + 'static) -> Option<Self> {
        let slot = Arc::new(Mutex::new(None::<Job>));
        let inbox = slot.clone();
        let (wake, rx) = mpsc::sync_channel(1);
        std::thread::Builder::new()
            .name("clipboard-monitor".into())
            .spawn(move || {
                while rx.recv().is_ok() {
                    let job = inbox.lock().unwrap().take();
                    if let Some(job) = job {
                        if let Some(text) = read(&job) {
                            let _ = job.reply.try_send(text);
                        }
                    }
                }
            })
            .ok()?;
        Some(Self { slot, wake })
    }
}

#[derive(Default)]
pub struct Monitor {
    worker: Option<Worker>,
    pending: Option<(u32, Receiver<String>)>,
}
impl Monitor {
    pub fn cancel(&mut self) {
        // Dropping the receiver also invalidates an in-flight read.
        if self.pending.take().is_some() {
            if let Some(worker) = &self.worker {
                worker.slot.lock().unwrap().take();
            }
        }
    }

    pub fn poll(
        &mut self,
        ui: &AppWindow,
        seen: &AtomicU32,
        settings: &Arc<Mutex<SettingsFile>>,
    ) -> Option<String> {
        let allowed = !ui.global::<Saved>().get_opened()
            && !ui.get_ocr_active()
            && accepts_profile(
                ui.get_profile_index(),
                ui.window().is_visible(),
                ui.window().is_minimized(),
            );
        let sequence = clipboard::sequence_number();
        let text = self.tick(sequence, seen, allowed, || {
            let settings = settings.clone();
            Worker::start(move |job| read(job, &settings))
        })?;
        (clipboard::sequence_number() == sequence && text.as_str() != ui.get_source_text().as_str())
            .then_some(text)
    }

    fn tick(
        &mut self,
        sequence: u32,
        seen: &AtomicU32,
        allowed: bool,
        start: impl FnOnce() -> Option<Worker>,
    ) -> Option<String> {
        if sequence == 0 {
            self.cancel();
            return None;
        }
        // Consume suppressed changes, so closing Mini/Fixed never replays them.
        let previous = seen.swap(sequence, Ordering::Relaxed);
        if !allowed {
            self.cancel();
            return None;
        }
        if sequence != previous {
            self.cancel();
            if self.worker.is_none() {
                self.worker = start();
            }
            let worker = self.worker.as_ref()?;
            let (reply, rx) = mpsc::sync_channel(1);
            *worker.slot.lock().unwrap() = Some(Job {
                sequence,
                source: selection::Source::foreground(),
                reply,
            });
            self.pending = Some((sequence, rx));
            let _ = worker.wake.try_send(());
            return None;
        }
        let (expected, rx) = self.pending.as_ref()?;
        if *expected != sequence {
            self.cancel();
            return None;
        }
        let result = rx.try_recv();
        if matches!(result, Err(TryRecvError::Empty)) {
            return None;
        }
        self.pending = None;
        result.ok()
    }
}

fn accepts_profile(profile: i32, visible: bool, minimized: bool) -> bool {
    profile == 0 || !visible || minimized
}

pub fn apply(ui: &AppWindow, text: String, auto: bool) {
    ui.set_can_insert(false);
    ui.invoke_invalidate_translation();
    ui.set_profile_index(0);
    ui.set_next_profile(0);
    ui.set_source_text(text.as_str().into());
    ui.set_status_text(format!("剪贴板已监听 · {} 个字符", text.chars().count()).into());
    if auto {
        ui.invoke_translate(false);
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn visible_specialized_panels_consume_without_replaying() {
        let mut monitor = Monitor::default();
        let seen = AtomicU32::new(10);
        for profile in [1, 2] {
            let seq = 10 + profile as u32;
            assert!(!accepts_profile(profile, true, false));
            assert!(accepts_profile(profile, false, false));
            assert!(accepts_profile(profile, true, true));
            assert!(monitor.tick(seq, &seen, false, || panic!()).is_none());
            assert!(monitor.tick(seq, &seen, true, || panic!()).is_none());
        }
        assert!(accepts_profile(0, true, false));
    }

    #[test]
    fn delayed_read_does_not_block_or_publish_over_a_newer_copy() {
        let (started, ready) = mpsc::channel();
        let (release, wait) = mpsc::channel();
        let seen = AtomicU32::new(1);
        let mut monitor = Monitor::default();
        let timeout = std::time::Duration::from_secs(3);
        monitor.tick(2, &seen, true, || {
            Worker::start(move |job| {
                started.send(job.sequence).unwrap();
                if job.sequence == 2 {
                    wait.recv_timeout(timeout).unwrap();
                }
                Some(job.sequence.to_string())
            })
        });
        assert_eq!(ready.recv_timeout(timeout).unwrap(), 2);
        for seq in 3..=9 {
            assert!(monitor.tick(seq, &seen, true, || panic!()).is_none());
        }
        release.send(()).unwrap();
        assert_eq!(ready.recv_timeout(timeout).unwrap(), 9);
        let start = std::time::Instant::now();
        loop {
            if let Some(text) = monitor.tick(9, &seen, true, || panic!()) {
                assert_eq!(text, "9");
                break;
            }
            assert!(start.elapsed() < timeout);
            std::thread::yield_now();
        }
        assert!(monitor.tick(9, &seen, true, || panic!()).is_none());
    }

    #[test]
    fn edits_and_self_copies_discard_even_completed_reads() {
        let mut monitor = Monitor::default();
        let seen = AtomicU32::new(4);
        let (tx, rx) = mpsc::sync_channel(1);
        tx.send("old".into()).unwrap();
        monitor.pending = Some((4, rx));
        monitor.cancel();
        assert!(monitor.tick(4, &seen, true, || panic!()).is_none());
        let (tx, rx) = mpsc::sync_channel(1);
        tx.send("old".into()).unwrap();
        monitor.pending = Some((4, rx));
        seen.store(5, Ordering::Relaxed);
        assert!(monitor.tick(5, &seen, true, || panic!()).is_none());
        assert!(monitor.pending.is_none());
    }
}
