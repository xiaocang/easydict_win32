//! One lazy MTA worker for both mouse and shortcut selection. A timed-out
//! COM call still owns the worker until the provider actually returns.
use super::*;
use std::sync::{
    Mutex,
    mpsc::{Receiver, SyncSender},
};
use windows::Win32::UI::Accessibility::{
    IUIAutomationTextPattern2, UIA_E_NOTSUPPORTED, UIA_TextPattern2Id,
};

const BUSY_WAIT: Duration = Duration::from_millis(200);
type Answer = Result<UiaSelection, SelectionError>;
struct Job {
    source: usize,
    pid: Option<u32>,
    started: SyncSender<()>,
    reply: SyncSender<Answer>,
}

pub(super) fn read(source: HWND, pid: Option<u32>, timeout: Duration) -> Answer {
    static WORKER: Mutex<Option<SyncSender<Job>>> = Mutex::new(None);
    let sender = {
        let mut slot = WORKER.lock().unwrap_or_else(|e| e.into_inner());
        if slot.is_none() {
            let (tx, rx) = mpsc::sync_channel(1);
            thread::Builder::new()
                .name("easydict-selection-uia".into())
                .spawn(move || worker(rx))
                .map_err(|e| SelectionError::Worker(e.to_string()))?;
            *slot = Some(tx);
        }
        slot.as_ref().unwrap().clone()
    };
    request(&sender, source as usize, pid, BUSY_WAIT, timeout)
}

fn request(
    sender: &SyncSender<Job>,
    source: usize,
    pid: Option<u32>,
    wait: Duration,
    timeout: Duration,
) -> Answer {
    // Zero capacity makes a cancelled wait unambiguous. A queued request
    // cannot start reading a different selection after the caller left.
    let (started, ack) = mpsc::sync_channel(0);
    let (reply, result) = mpsc::sync_channel(1);
    sender
        .try_send(Job {
            source,
            pid,
            started,
            reply,
        })
        .map_err(|e| match e {
            mpsc::TrySendError::Full(_) => SelectionError::Timeout,
            mpsc::TrySendError::Disconnected(_) => {
                SelectionError::Worker("selection worker stopped".into())
            }
        })?;
    let error = |e| match e {
        mpsc::RecvTimeoutError::Timeout => SelectionError::Timeout,
        mpsc::RecvTimeoutError::Disconnected => {
            SelectionError::Worker("selection worker stopped".into())
        }
    };
    ack.recv_timeout(wait).map_err(error)?;
    result.recv_timeout(timeout).map_err(error)?
}

fn serve(rx: Receiver<Job>, mut read: impl FnMut(usize, Option<u32>) -> Answer) {
    for job in rx {
        if job.started.send(()).is_ok() {
            let _ = job.reply.send(read(job.source, job.pid));
        }
    }
}

fn worker(rx: Receiver<Job>) {
    let initialized = unsafe { CoInitializeEx(None, COINIT_MULTITHREADED) }.is_ok();
    let mut client = None;
    serve(rx, |source, pid| {
        if !initialized {
            return Err(SelectionError::Initialization(
                "COM apartment initialization failed".into(),
            ));
        }
        if source == 0 || foreground_window() as usize != source {
            return Ok(UiaSelection::Empty);
        }
        if client.is_none() {
            client = Some(
                unsafe { CoCreateInstance::<_, IUIAutomation>(&CUIAutomation, None, CLSCTX_ALL) }
                    .map_err(|e| SelectionError::Automation(e.to_string()))?,
            );
        }
        if foreground_window() as usize != source {
            return Ok(UiaSelection::Empty);
        }
        capture_with_automation(client.as_ref().unwrap(), source as HWND, pid)
    });
    drop(client);
    if initialized {
        unsafe { CoUninitialize() }
    }
}

fn classify<T>(
    pattern: windows::core::Result<T>,
    read: impl FnOnce(&T) -> Answer,
) -> Option<UiaSelection> {
    match pattern {
        Ok(provider) => Some(read(&provider).unwrap_or(UiaSelection::Unavailable)),
        // GetCurrentPatternAs returns S_OK with a null pointer for an
        // unsupported pattern. windows-rs maps that to Error::empty().
        Err(e)
            if e.code() == windows::core::Error::empty().code()
                || e.code() == windows::Win32::Foundation::E_NOINTERFACE
                || e.code().0 as u32 == UIA_E_NOTSUPPORTED =>
        {
            None
        }
        Err(_) => Some(UiaSelection::Unavailable),
    }
}
fn resolve(
    first: Option<UiaSelection>,
    second: impl FnOnce() -> Option<UiaSelection>,
) -> UiaSelection {
    use UiaSelection::*;
    if let Some(text @ Text(_)) = first {
        return text;
    }
    match (first, second()) {
        (_, Some(text @ Text(_))) => text,
        (Some(Empty), None | Some(Empty)) | (None, Some(Empty)) => Empty,
        _ => Unavailable,
    }
}
pub(super) fn patterns(
    focused: &windows::Win32::UI::Accessibility::IUIAutomationElement,
) -> UiaSelection {
    let first = classify(
        unsafe { focused.GetCurrentPatternAs::<IUIAutomationTextPattern>(UIA_TextPatternId) },
        read_ranges,
    );
    resolve(first, || {
        classify(
            unsafe { focused.GetCurrentPatternAs::<IUIAutomationTextPattern2>(UIA_TextPattern2Id) },
            |pattern| read_ranges(pattern),
        )
    })
}

#[cfg(test)]
mod tests {
    use super::*;
    use UiaSelection::*;
    #[test]
    fn fallback_requires_agreement_for_empty_and_short_circuits_on_text() {
        assert_eq!(
            resolve(Some(Text("a".into())), || panic!()),
            Text("a".into())
        );
        for first in [None, Some(Empty), Some(Unavailable)] {
            assert_eq!(
                resolve(first.clone(), || Some(Text("second".into()))),
                Text("second".into())
            );
            assert_eq!(resolve(first.clone(), || Some(Unavailable)), Unavailable);
        }
        assert_eq!(resolve(None, || None), Unavailable);
        assert_eq!(resolve(Some(Empty), || None), Empty);
        assert_eq!(resolve(None, || Some(Empty)), Empty);
        assert_eq!(resolve(Some(Empty), || Some(Empty)), Empty);
        assert_eq!(resolve(Some(Unavailable), || Some(Empty)), Unavailable);
    }
    #[test]
    fn timed_out_provider_keeps_its_slot_and_abandoned_jobs_never_run() {
        let (tx, rx) = mpsc::sync_channel(1);
        let (release, stall) = mpsc::channel();
        let (visited, visits) = mpsc::channel();
        let worker = thread::spawn(move || {
            serve(rx, |id, _| {
                visited.send(id).unwrap();
                if id == 1 {
                    stall.recv().unwrap();
                }
                Ok(Text(id.to_string()))
            })
        });
        let short = Duration::from_millis(12);
        let long = Duration::from_secs(2);
        assert!(matches!(
            request(&tx, 1, None, long, short),
            Err(SelectionError::Timeout)
        ));
        assert_eq!(visits.recv_timeout(long).unwrap(), 1);
        assert!(matches!(
            request(&tx, 2, None, short, long),
            Err(SelectionError::Timeout)
        ));
        assert!(matches!(
            request(&tx, 3, None, short, long),
            Err(SelectionError::Timeout)
        ));
        release.send(()).unwrap();
        let start = Instant::now();
        loop {
            match request(&tx, 4, None, long, long) {
                Ok(v) => {
                    assert_eq!(v, Text("4".into()));
                    break;
                }
                Err(SelectionError::Timeout) if start.elapsed() < long => thread::yield_now(),
                _ => panic!("worker did not recover"),
            }
        }
        drop(tx);
        worker.join().unwrap();
        assert_eq!(visits.into_iter().collect::<Vec<_>>(), [4]);
    }
}
