//! Windows reserves Win+Space for switching input languages. Subscribe only
//! while that exact shortcut is configured, on the normal hotkey pump thread.
use super::{HotkeyError, PRESSES, Source};
use std::{
    cell::Cell,
    ptr::{null, null_mut},
};
use windows_sys::Win32::{
    Foundation::{LPARAM, LRESULT, WPARAM},
    System::LibraryLoader::GetModuleHandleW,
    UI::{
        Input::KeyboardAndMouse::{
            GetAsyncKeyState, VK_CONTROL, VK_LWIN, VK_MENU, VK_RWIN, VK_SHIFT, VK_SPACE,
        },
        WindowsAndMessaging::*,
    },
};

thread_local! {
    static OWNER:Cell<Option<i32>>=const{Cell::new(None)};
    static CONSUMED:Cell<bool>=const{Cell::new(false)};
}

pub(super) struct Binding(HHOOK);

impl Binding {
    pub(super) fn install(id: i32) -> Result<Self, HotkeyError> {
        if OWNER.get().is_some() {
            return Err(HotkeyError::RegistrationFailed(1409));
        }
        let handle = unsafe {
            SetWindowsHookExW(WH_KEYBOARD_LL, Some(on_space), GetModuleHandleW(null()), 0)
        };
        if handle.is_null() {
            return Err(HotkeyError::RegistrationFailed(
                std::io::Error::last_os_error()
                    .raw_os_error()
                    .unwrap_or_default() as u32,
            ));
        }
        CONSUMED.set(false);
        OWNER.set(Some(id));
        Ok(Self(handle))
    }
}
impl Drop for Binding {
    fn drop(&mut self) {
        OWNER.set(None);
        CONSUMED.set(false);
        unsafe {
            UnhookWindowsHookEx(self.0);
        }
    }
}

#[derive(PartialEq, Debug)]
enum Action {
    Pass,
    Fire,
    Suppress,
}

fn space(consumed: &Cell<bool>, message: u32, exact: bool) -> Action {
    match message {
        WM_KEYUP | WM_SYSKEYUP if consumed.replace(false) => Action::Suppress,
        WM_KEYDOWN | WM_SYSKEYDOWN if consumed.get() => Action::Suppress,
        WM_KEYDOWN | WM_SYSKEYDOWN if exact => {
            consumed.set(true);
            Action::Fire
        }
        _ => Action::Pass,
    }
}

fn dispatch(id: i32, action: Action, mask: impl FnOnce()) -> bool {
    match action {
        Action::Pass => false,
        Action::Suppress => true,
        Action::Fire => {
            let source = Source::foreground();
            let queued = PRESSES.with(|queue| {
                let Ok(mut queue) = queue.try_borrow_mut() else {
                    return false;
                };
                queue.push_back((id, source));
                true
            });
            if queued {
                mask()
            } else {
                CONSUMED.set(false)
            }
            queued
        }
    }
}

fn exact_chord(held: impl Fn(u16) -> bool) -> bool {
    (held(VK_LWIN) || held(VK_RWIN)) && !held(VK_CONTROL) && !held(VK_MENU) && !held(VK_SHIFT)
}

unsafe extern "system" fn on_space(code: i32, w: WPARAM, l: LPARAM) -> LRESULT {
    if code == HC_ACTION as i32
        && l != 0
        && let Some(id) = OWNER.get()
    {
        let event = unsafe { &*(l as *const KBDLLHOOKSTRUCT) };
        if event.vkCode == VK_SPACE as u32 && event.flags & LLKHF_INJECTED == 0 {
            let held = |vk: u16| unsafe { GetAsyncKeyState(vk as i32) < 0 };
            let exact = exact_chord(held);
            let action = CONSUMED.with(|state| space(state, w as u32, exact));
            if dispatch(id, action, crate::selection::mask_win_release) {
                return 1;
            }
        }
    }
    unsafe { CallNextHookEx(null_mut(), code, w, l) }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::hotkey::{HotkeyRegistration, HotkeySpec, poll_pressed};

    #[test]
    fn exact_binding_only() {
        for win in [VK_LWIN, VK_RWIN] {
            assert!(exact_chord(|vk| vk == win));
            for extra in [VK_MENU, VK_SHIFT, VK_CONTROL] {
                assert!(!exact_chord(|vk| vk == win || vk == extra));
            }
        }
        assert!(!exact_chord(|_| false));
        for raw in ["Win+Space", "windows ＋ space", "Space Super"] {
            assert!(HotkeySpec::parse(raw).unwrap().is_win_space());
        }
        for raw in [
            "Ctrl+Space",
            "Win+Shift+Space",
            "Win+Alt+Space",
            "Win+Control+Space",
            "Win+S",
        ] {
            assert!(!HotkeySpec::parse(raw).unwrap().is_win_space());
        }
    }

    #[test]
    fn only_one_activation_per_press_even_if_win_released_first() {
        let state = Cell::new(false);
        assert_eq!(space(&state, WM_KEYDOWN, false), Action::Pass);
        assert_eq!(space(&state, WM_KEYUP, true), Action::Pass);
        for (down, up) in [(WM_KEYDOWN, WM_KEYUP), (WM_SYSKEYDOWN, WM_SYSKEYUP)] {
            assert_eq!(space(&state, down, true), Action::Fire);
            assert_eq!(space(&state, down, true), Action::Suppress);
            assert_eq!(space(&state, down, false), Action::Suppress);
            assert_eq!(space(&state, up, false), Action::Suppress);
            assert_eq!(space(&state, up, false), Action::Pass);
        }
    }

    #[test]
    #[ignore = "temporarily binds Win+Space on a desktop thread without sending keystrokes"]
    fn registration_dispatch_and_cleanup() {
        let masks = Cell::new(0);
        for id in [3, 1] {
            let key = HotkeyRegistration::register(id, "Win+Space").unwrap();
            assert!(key.is_win_space());
            assert_eq!(OWNER.get(), Some(id));
            assert!(matches!(
                HotkeyRegistration::register(4, "Windows Space"),
                Err(HotkeyError::RegistrationFailed(1409))
            ));
            for message in [WM_KEYDOWN, WM_KEYDOWN, WM_KEYUP] {
                let action = CONSUMED.with(|s| space(s, message, true));
                assert!(dispatch(id, action, || masks.set(masks.get() + 1)));
            }
            assert_eq!(poll_pressed(), Some(id));
            assert_eq!(poll_pressed(), None);
            assert!(dispatch(id, Action::Fire, || {}));
            drop(key);
            assert_eq!(OWNER.get(), None);
            assert_eq!(poll_pressed(), None);
        }
        assert_eq!(masks.get(), 2);
    }
}
