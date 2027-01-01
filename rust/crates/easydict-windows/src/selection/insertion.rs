//! Explicit result insertion. Keep only window identity, never the selected text.
use super::*;
use windows_sys::Win32::UI::{
    Input::KeyboardAndMouse::VK_V,
    WindowsAndMessaging::{GUITHREADINFO, GetGUIThreadInfo, IsWindowVisible, SetForegroundWindow},
};

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub struct InsertionTarget {
    source: Source,
    thread: u32,
    focus: usize,
}

impl InsertionTarget {
    fn snapshot(source: Source) -> Option<Self> {
        let hwnd = source.hwnd as HWND;
        let mut pid = 0;
        let thread = unsafe { GetWindowThreadProcessId(hwnd, &mut pid) };
        if thread == 0 || Some(pid) != source.pid || unsafe { IsWindowVisible(hwnd) } == 0 {
            return None;
        }
        let mut info = GUITHREADINFO {
            cbSize: size_of::<GUITHREADINFO>() as u32,
            ..unsafe { std::mem::zeroed() }
        };
        if unsafe { GetGUIThreadInfo(thread, &mut info) } == 0
            || info.hwndActive != hwnd
            || info.hwndFocus.is_null()
            || window_process_id(info.hwndFocus) != source.pid
        {
            return None;
        }
        Some(Self {
            source,
            thread,
            focus: info.hwndFocus as usize,
        })
    }

    pub fn foreground() -> Option<Self> {
        let source = Source::foreground();
        if source.pid == Some(std::process::id()) {
            return None;
        }
        Self::snapshot(source).filter(|_| source.current())
    }

    pub fn alive(self) -> bool {
        let hwnd = self.source.hwnd as HWND;
        window_process_id(hwnd) == self.source.pid
            && unsafe { GetWindowThreadProcessId(hwnd, std::ptr::null_mut()) } == self.thread
            && window_process_id(self.focus as HWND) == self.source.pid
            && unsafe { IsWindowVisible(hwnd) } != 0
    }

    pub fn activate(self) -> bool {
        self.alive()
            && (self.source.current()
                || unsafe { SetForegroundWindow(self.source.hwnd as HWND) } != 0)
    }

    fn focused(self) -> bool {
        Self::snapshot(self.source) == Some(self) && self.source.current()
    }

    /// Check again after the activation delay. Do not release or synthesize
    /// any modifiers the user has pressed while the window was switching.
    pub fn paste(self, sequence: u32) -> Result<(), &'static str> {
        if sequence == 0 || clipboard::sequence_number() != sequence {
            return Err("剪贴板已变化，已取消回填");
        }
        if held_modifiers().0 != 0 || unsafe { GetAsyncKeyState(VK_V as i32) } < 0 {
            return Err("按键尚未释放，已取消回填");
        }
        if !self.focused() {
            return Err("来源窗口或输入焦点已变化，已取消回填");
        }
        let mut strokes = Vec::with_capacity(4);
        push_key(&mut strokes, VK_CONTROL, false);
        push_key(&mut strokes, VK_V, false);
        push_key(&mut strokes, VK_V, true);
        push_key(&mut strokes, VK_CONTROL, true);
        send_strokes(strokes).map_err(|_| "系统未能发送粘贴快捷键")
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::ptr::{null, null_mut};
    use windows_sys::Win32::{
        System::LibraryLoader::GetModuleHandleW,
        UI::{Input::KeyboardAndMouse::SetFocus, WindowsAndMessaging::*},
    };

    #[test]
    #[ignore = "interactive desktop, checks focus identity without injecting keystrokes"]
    fn insertion_rejects_sibling_focus_and_closed_window() {
        unsafe {
            let module = GetModuleHandleW(null());
            let host = CreateWindowExW(
                WS_EX_TOOLWINDOW,
                windows_sys::w!("STATIC"),
                null(),
                WS_POPUP | WS_VISIBLE,
                100,
                100,
                240,
                72,
                null_mut(),
                null_mut(),
                module,
                null(),
            );
            assert!(!host.is_null());
            let edit = |y| {
                CreateWindowExW(
                    0,
                    windows_sys::w!("EDIT"),
                    null(),
                    WS_CHILD | WS_VISIBLE,
                    0,
                    y,
                    220,
                    30,
                    host,
                    null_mut(),
                    module,
                    null(),
                )
            };
            let first = edit(0);
            let second = edit(32);
            assert!(!first.is_null() && !second.is_null());
            SetForegroundWindow(host);
            SetFocus(first);
            let source = Source::foreground();
            assert_eq!(source.hwnd, host as usize);
            assert!(
                InsertionTarget::foreground().is_none(),
                "never target our own process"
            );
            let target = InsertionTarget::snapshot(source).unwrap();
            assert!(target.focused());
            assert!(target.paste(0).is_err());
            SetFocus(second);
            assert!(target.alive());
            assert!(!target.focused());
            DestroyWindow(host);
            assert!(!target.alive());
            assert!(!target.focused());
        }
    }
}
