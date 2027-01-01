//! The button holds the selection locally until the user clicks it.
use super::*;
use ocr::hover::popup::{Popup, StripAction};
use selection::mouse::{Gesture, Observer};
use std::{
    sync::mpsc,
    time::{Duration, Instant},
};

#[derive(Default)]
pub struct Mouse {
    observer: Option<Observer>,
    pending: Option<Gesture>,
    reading: Option<(Gesture, mpsc::Receiver<Option<String>>)>,
    visible: Option<(Gesture, Popup, Instant, Vec<ActionDraft>)>,
    failed: bool,
    worker: Arc<AtomicBool>,
}
impl Mouse {
    pub fn active(&self) -> bool {
        self.pending.is_some() || self.reading.is_some() || self.visible.is_some()
    }
    pub fn poll(
        &mut self,
        ui: &AppWindow,
        file: &Mutex<SettingsFile>,
        busy: &Arc<AtomicBool>,
        sequence: &Arc<AtomicU32>,
    ) -> Option<(String, Option<ActionDraft>)> {
        let Ok(file) = file.try_lock() else {
            return None;
        };
        let s = file.settings();
        if !s.mouse_selection_translate
            || self.failed
            || ui.get_ocr_active()
            || busy.load(Ordering::SeqCst)
        {
            if let Some(observer) = &self.observer {
                if ui.get_ocr_active() || !busy.load(Ordering::SeqCst) || self.reading.is_none() {
                    observer.cancel();
                }
            }
            if !s.mouse_selection_translate {
                self.observer = None;
                self.reading = None;
            }
            self.pending = None;
            self.visible = None;
            return None;
        }
        if self.observer.is_none() {
            if std::env::var("EASYDICT_DEBUG_DISABLE_MOUSE_SELECTION_TRANSLATE")
                .is_ok_and(|v| v == "1" || v.eq_ignore_ascii_case("true"))
            {
                self.failed = true;
                return None;
            }
            self.observer = Observer::start();
            if self.observer.is_none() {
                self.failed = true;
                eprintln!("[rust-selection] mouse observer unavailable");
                return None;
            }
        }
        let observer = self.observer.as_ref()?;
        if let Some((gesture, popup, when, actions)) = &self.visible {
            if let Some(text) = popup.take_open() {
                let valid = gesture.current() && when.elapsed() < Duration::from_secs(5);
                let action = popup
                    .clicked()
                    .checked_sub(1)
                    .and_then(|index| actions.get(index).cloned());
                self.visible = None;
                observer.cancel();
                return valid.then_some((text, action));
            }
            if !gesture.current() || when.elapsed() >= Duration::from_secs(5) {
                self.visible = None;
            }
        }
        if let Some(new) = observer.latest() {
            self.pending = Some(new);
            self.visible = None;
        }
        if let Some((gesture, rx)) = self.reading.take() {
            if gesture.current() && !gesture.expired() {
                match rx.try_recv() {
                    Ok(Some(text)) => {
                        let actions = actions::enabled(&file, true);
                        let dark = ui.get_popup_dark();
                        let buttons = actions
                            .iter()
                            .map(|a| StripAction {
                                title: a.label.to_string(),
                                icon: u8::try_from(a.choice)
                                    .ok()
                                    .filter(|_| a.service)
                                    .and_then(|slot| icons::strip(slot, dark)),
                                glyph: if a.service {
                                    '\u{e8c1}'
                                } else {
                                    a.glyph
                                        .chars()
                                        .next()
                                        .filter(|c| !c.is_control())
                                        .unwrap_or('\u{e721}')
                                },
                            })
                            .collect();
                        if let Some(popup) =
                            Popup::selection(gesture.point, &text, buttons, dark, &s.tray_icon_id)
                        {
                            self.visible = Some((gesture, popup, Instant::now(), actions));
                        }
                    }
                    Err(mpsc::TryRecvError::Empty) => self.reading = Some((gesture, rx)),
                    _ => {}
                }
            }
        }
        let gesture = self.pending.take()?;
        if !gesture.current() || gesture.expired() {
            return None;
        }
        if !gesture.ready(s.mouse_selection_pop_delay_ms)
            || self.worker.swap(true, Ordering::AcqRel)
        {
            self.pending = Some(gesture);
            return None;
        }
        let mut excluded = s.mouse_selection_excluded_apps.clone();
        excluded.extend_from_slice(&s.mouse_selection_game_excluded_apps);
        let allowed = s.mouse_selection_copy_allowed_apps.clone();
        let (tx, rx) = mpsc::sync_channel(1);
        let worker = self.worker.clone();
        let capture = gesture.clone();
        let busy = busy.clone();
        let sequence = sequence.clone();
        if std::thread::Builder::new()
            .name("easydict-mouse-selection".into())
            .spawn(move || {
                let result = capture.capture(&excluded, &allowed, &busy, &sequence);
                worker.store(false, Ordering::Release);
                let _ = tx.send(result);
            })
            .is_ok()
        {
            self.reading = Some((gesture, rx));
        } else {
            self.worker.store(false, Ordering::Release);
        }
        None
    }
}
