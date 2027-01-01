//! A mouse-only observer. Never block the hook on UIA, clipboard or application work.
use super::*;
use crate::ocr::hover::Position;
use std::{
    cell::RefCell,
    sync::{
        Arc,
        atomic::{AtomicUsize, Ordering},
    },
};
use windows_sys::Win32::UI::Input::KeyboardAndMouse::GetDoubleClickTime;
use windows_sys::Win32::{
    Foundation::{LPARAM, LRESULT, WPARAM},
    System::{LibraryLoader::GetModuleHandleW, Threading::GetCurrentThreadId},
    UI::WindowsAndMessaging::*,
};

#[derive(Default)]
struct Gestures {
    down: Option<(Position, usize)>,
    last: Option<(Position, usize, u32)>,
}
impl Gestures {
    fn release(
        &mut self,
        end: Position,
        source: usize,
        now: u32,
        double_ms: u32,
    ) -> Option<(Position, bool)> {
        let (start, window) = self.down.take()?;
        let last = self.last.take();
        if window == 0 || source != window {
            return None;
        }
        if !start.near(end, 9) {
            return Some((
                if (end.1, end.0) < (start.1, start.0) {
                    start
                } else {
                    end
                },
                false,
            ));
        }
        self.last = Some((end, source, now));
        let (prev, old, when) = last?;
        (old == source && prev.near(end, 5) && now.wrapping_sub(when) <= double_ms)
            .then_some((end, true))
    }
}
struct State {
    gestures: Gestures,
    generation: Arc<AtomicUsize>,
    tx: mpsc::SyncSender<Gesture>,
}
thread_local! {static STATE:RefCell<Option<State>>=const{RefCell::new(None)};}
unsafe extern "system" fn observe(code: i32, w: WPARAM, l: LPARAM) -> LRESULT {
    let msg = w as u32;
    if code == HC_ACTION as i32
        && matches!(
            msg,
            WM_LBUTTONDOWN
                | WM_LBUTTONUP
                | WM_RBUTTONDOWN
                | WM_MBUTTONDOWN
                | WM_MOUSEWHEEL
                | WM_MOUSEHWHEEL
        )
    {
        let event = unsafe { &*(l as *const MSLLHOOKSTRUCT) };
        let p = Position(event.pt.x, event.pt.y);
        STATE.with(|cell| {
            let Ok(mut slot) = cell.try_borrow_mut() else {
                return;
            };
            let Some(s) = slot.as_mut() else { return };
            let root = if msg == WM_LBUTTONDOWN {
                let root = unsafe { GetAncestor(WindowFromPoint(event.pt), GA_ROOT) };
                // The button's click is dispatched on the UI thread. Do not
                // dismiss it between the hook notification and WM_LBUTTONDOWN.
                let mut owner = 0;
                unsafe {
                    GetWindowThreadProcessId(root, &mut owner);
                }
                if owner == std::process::id() {
                    let mut name = [0u16; 64];
                    let n = unsafe { GetClassNameW(root, name.as_mut_ptr(), 64) };
                    if n > 0
                        && name[..n as usize]
                            .iter()
                            .copied()
                            .eq("EasydictRustSelection".encode_utf16())
                    {
                        s.gestures = Gestures::default();
                        return;
                    }
                }
                root as usize
            } else {
                0
            };
            if msg != WM_LBUTTONUP {
                s.generation.fetch_add(1, Ordering::Release);
            }
            match msg {
                WM_LBUTTONDOWN => {
                    s.gestures.down = Some((p, root));
                }
                WM_LBUTTONUP => {
                    let source = foreground_window() as usize;
                    if let Some((point, multi)) =
                        s.gestures
                            .release(p, source, event.time, unsafe { GetDoubleClickTime() })
                    {
                        let _ = s.tx.try_send(Gesture {
                            source,
                            point,
                            multi,
                            when: Instant::now(),
                            id: s.generation.load(Ordering::Acquire),
                            generation: s.generation.clone(),
                        });
                    }
                }
                _ => s.gestures = Gestures::default(),
            }
        });
    }
    unsafe { CallNextHookEx(std::ptr::null_mut(), code, w, l) }
}

pub struct Observer {
    thread: u32,
    generation: Arc<AtomicUsize>,
    rx: mpsc::Receiver<Gesture>,
}
impl Observer {
    pub fn start() -> Option<Self> {
        let (send, ready) = mpsc::sync_channel(1);
        let (tx, rx) = mpsc::sync_channel(8);
        let generation = Arc::new(AtomicUsize::new(0));
        let counter = generation.clone();
        thread::Builder::new()
            .name("easydict-mouse".into())
            .spawn(move || unsafe {
                STATE.with(|slot| {
                    *slot.borrow_mut() = Some(State {
                        gestures: Gestures::default(),
                        generation: counter,
                        tx,
                    })
                });
                let mut msg = std::mem::zeroed();
                PeekMessageW(&mut msg, std::ptr::null_mut(), 0, 0, PM_NOREMOVE);
                let hook = SetWindowsHookExW(
                    WH_MOUSE_LL,
                    Some(observe),
                    GetModuleHandleW(std::ptr::null()),
                    0,
                );
                if hook.is_null() {
                    return;
                }
                if send.send(GetCurrentThreadId()).is_ok() {
                    while GetMessageW(&mut msg, std::ptr::null_mut(), 0, 0) > 0 {}
                }
                UnhookWindowsHookEx(hook);
            })
            .ok()?;
        Some(Self {
            thread: ready.recv().ok()?,
            generation,
            rx,
        })
    }
    pub fn latest(&self) -> Option<Gesture> {
        self.rx.try_iter().last().filter(Gesture::current)
    }
    pub fn cancel(&self) {
        self.generation.fetch_add(1, Ordering::Release);
    }
}
impl Drop for Observer {
    fn drop(&mut self) {
        self.cancel();
        unsafe {
            PostThreadMessageW(self.thread, WM_QUIT, 0, 0);
        }
    }
}

#[derive(Clone)]
pub struct Gesture {
    pub point: Position,
    source: usize,
    multi: bool,
    when: Instant,
    generation: Arc<AtomicUsize>,
    id: usize,
}
impl Gesture {
    pub fn current(&self) -> bool {
        self.generation.load(Ordering::Acquire) == self.id
            && foreground_window() as usize == self.source
            && unsafe { GetAsyncKeyState(0x1b) } >= 0
    }
    pub fn ready(&self, delay: i32) -> bool {
        self.when.elapsed()
            >= Duration::from_millis(delay.clamp(0, if self.multi { 250 } else { 150 }) as u64)
    }
    pub fn expired(&self) -> bool {
        self.when.elapsed() > Duration::from_secs(2)
    }
    pub fn capture(
        &self,
        excluded: &[String],
        allowed: &[String],
        busy: &std::sync::atomic::AtomicBool,
        sequence: &std::sync::atomic::AtomicU32,
    ) -> Option<String> {
        if !self.current() || !self.point.external() {
            return None;
        }
        let hwnd = self.source as HWND;
        let app = foreground_app(hwnd)?;
        if app.process_id == std::process::id() || listed(&app.raw_name, excluded) || app.paused() {
            return None;
        }
        let pid = app.process_id;
        let valid = || self.current() && !self.expired() && window_process_id(hwnd) == Some(pid);
        if !valid() {
            return None;
        }
        let text = match automation::read(hwnd, Some(pid), Duration::from_millis(800)).ok()? {
            UiaSelection::Text(s) if valid() => {
                app.record(Outcome::Text);
                s
            }
            UiaSelection::Unavailable if valid() && copy_allowed(&app.raw_name, allowed) => {
                if busy.swap(true, Ordering::SeqCst) {
                    return None;
                }
                let result = guarded_copy(hwnd, CLIPBOARD_FALLBACK_TIMEOUT, valid);
                sequence.store(clipboard::sequence_number(), Ordering::Relaxed);
                busy.store(false, Ordering::SeqCst);
                result.ok()??
            }
            _ => return None,
        };
        (valid() && !text.trim().is_empty()).then_some(text)
    }
}
pub(super) fn listed(name: &str, apps: &[String]) -> bool {
    apps.iter().any(|app| {
        let app = app.trim().to_ascii_lowercase();
        name.eq_ignore_ascii_case(app.strip_suffix(".exe").unwrap_or(&app))
    })
}
fn copy_allowed(name: &str, apps: &[String]) -> bool {
    !is_terminal_process_name(name)
        && !name.eq_ignore_ascii_case("code")
        && !name.eq_ignore_ascii_case("code - insiders")
        && listed(name, apps)
}

// Win32 EDIT does not always expose TextPattern. Only accept a stable
// UTF-16 range in a bounded non-password control owned by the source.
pub(super) fn standard_edit(hwnd: HWND, pid: u32) -> Option<UiaSelection> {
    unsafe {
        let mut class = [0u16; 32];
        let len = GetClassNameW(hwnd, class.as_mut_ptr(), class.len() as i32);
        if len != 4 || !String::from_utf16_lossy(&class[..4]).eq_ignore_ascii_case("Edit") {
            return None;
        }
        let mut owner = 0;
        GetWindowThreadProcessId(hwnd, &mut owner);
        if owner != pid || GetWindowLongW(hwnd, GWL_STYLE) & ES_PASSWORD as i32 != 0 {
            return Some(UiaSelection::Empty);
        }
        let send = |msg, w, l| {
            let mut out = 0;
            (SendMessageTimeoutW(
                hwnd,
                msg,
                w,
                l,
                SMTO_ABORTIFHUNG | SMTO_BLOCK,
                100,
                &mut out,
            ) != 0)
                .then_some(out)
        };
        if send(0xd2, 0, 0)? != 0 {
            return Some(UiaSelection::Empty);
        } // EM_GETPASSWORDCHAR
        let range = send(0xb0, 0, 0)?; // EM_GETSEL
        if range as u32 == u32::MAX {
            return None;
        }
        let (start, end) = (range & 0xffff, (range >> 16) & 0xffff);
        if end <= start {
            return Some(UiaSelection::Empty);
        }
        let mut buf = vec![0u16; end + 1];
        let read = send(WM_GETTEXT, buf.len(), buf.as_mut_ptr() as isize)?;
        if read < end || send(0xb0, 0, 0)? != range {
            return Some(UiaSelection::Empty);
        }
        Some(UiaSelection::Text(String::from_utf16_lossy(
            &buf[start..end],
        )))
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn reverse_drag_multiclick_and_window_switch() {
        let a = Position(50, 20);
        let b = Position(-10, 19);
        let mut g = Gestures::default();
        g.down = Some((a, 1));
        assert_eq!(g.release(b, 1, 10, 500), Some((a, false)));
        g.down = Some((b, 1));
        assert_eq!(g.release(a, 2, 20, 500), None);
        for (t, expected) in [(30, false), (180, true), (260, true), (2000, false)] {
            g.down = Some((a, 1));
            assert_eq!(g.release(a, 1, t, 500), expected.then_some((a, true)));
        }
        g.down = Some((a, 2));
        assert_eq!(g.release(a, 2, 2010, 500), None);
    }

    #[test]
    fn automatic_copy_requires_an_exact_opt_in_and_excludes_terminals() {
        let allowed =
            ["Demo.EXE", "cmd", "Code", "code - insiders", "powershell"].map(String::from);
        assert!(copy_allowed("demo", &allowed));
        for name in ["OtherDemo", "cmd", "powershell", "Code", "code - insiders"] {
            assert!(!copy_allowed(name, &allowed));
        }
        assert!(!copy_allowed("demo", &[]));
    }

    #[test]
    #[ignore = "requires a foreground desktop with Windows UI Automation"]
    fn edit_selection_is_read_only_and_password_is_skipped() {
        use windows_sys::Win32::UI::Input::KeyboardAndMouse::SetFocus;
        let observer = Observer::start().unwrap();
        let sequence = clipboard::sequence_number();
        for password in [false, true] {
            unsafe {
                let hwnd = CreateWindowExW(
                    WS_EX_TOOLWINDOW | WS_EX_TOPMOST,
                    windows_sys::w!("STATIC"),
                    windows_sys::w!("sample selection"),
                    WS_POPUP | WS_VISIBLE,
                    100,
                    100,
                    350,
                    80,
                    std::ptr::null_mut(),
                    std::ptr::null_mut(),
                    GetModuleHandleW(std::ptr::null()),
                    std::ptr::null(),
                );
                assert!(!hwnd.is_null());
                SetForegroundWindow(hwnd);
                let edit = CreateWindowExW(
                    0,
                    windows_sys::w!("EDIT"),
                    windows_sys::w!("sample selection"),
                    WS_CHILD | WS_VISIBLE | if password { ES_PASSWORD as u32 } else { 0 },
                    0,
                    0,
                    350,
                    60,
                    hwnd,
                    std::ptr::null_mut(),
                    GetModuleHandleW(std::ptr::null()),
                    std::ptr::null(),
                );
                assert!(!edit.is_null());
                SetFocus(edit);
                assert_eq!(GetForegroundWindow(), hwnd, "fixture not foreground");
                SendMessageW(edit, 0xb1, 0, 6); // EM_SETSEL
                let source = Source::foreground();
                // Exercise both the native EDIT path and the hotkey's UIA
                // provider chain. Never attempt clipboard fallback in this fixture.
                let check = |pid| {
                    let (tx, rx) = mpsc::channel();
                    thread::spawn(move || {
                        let _ = tx.send(automation::read(
                            source.hwnd as HWND,
                            pid,
                            Duration::from_secs(2),
                        ));
                    });
                    let start = Instant::now();
                    loop {
                        let mut msg = std::mem::zeroed();
                        while PeekMessageW(&mut msg, std::ptr::null_mut(), 0, 0, PM_REMOVE) != 0 {
                            TranslateMessage(&msg);
                            DispatchMessageW(&msg);
                        }
                        if let Ok(result) = rx.try_recv() {
                            break result.unwrap();
                        }
                        assert!(start.elapsed() < Duration::from_secs(4));
                        thread::sleep(Duration::from_millis(5));
                    }
                };
                let result = check(Some(std::process::id()));
                assert_eq!(
                    check(None),
                    if password {
                        UiaSelection::Empty
                    } else {
                        UiaSelection::Text("sample".into())
                    }
                );
                DestroyWindow(hwnd);
                assert!(!source.current());
                assert_eq!(source.capture(Duration::from_millis(50)).unwrap(), None);
                if password {
                    assert!(matches!(result, UiaSelection::Empty));
                } else {
                    assert!(
                        matches!(&result,UiaSelection::Text(s) if s=="sample"),
                        "{}",
                        match result {
                            UiaSelection::Empty => "empty",
                            UiaSelection::Unavailable => "unsupported",
                            _ => "unexpected selection",
                        }
                    );
                }
            }
        }
        drop(observer);
        assert_eq!(sequence, clipboard::sequence_number());
    }
}
