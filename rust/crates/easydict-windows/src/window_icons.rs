//! The shared translation window owns a separate pair of small and large icons.
//! WM_SETICON borrows HICONs, so keep them alive until replaced or detached.
use crate::tray_art::{Icon, high_contrast_dark};
use std::cell::Cell;
use windows_sys::Win32::{
    Foundation::HWND,
    UI::{
        HiDpi::{GetDpiForWindow, GetSystemMetricsForDpi},
        WindowsAndMessaging::*,
    },
};

thread_local! {static GENERATION: Cell<u32> = const { Cell::new(0) };}
pub(crate) fn invalidate() {
    GENERATION.set(GENERATION.get().wrapping_add(1));
}

#[derive(PartialEq, Eq)]
struct Key {
    hwnd: HWND,
    style: usize,
    dark: bool,
    dpi: u32,
    generation: u32,
}
struct Installed {
    key: Key,
    icons: [Icon; 2],
    original: [isize; 2],
}
const KINDS: [usize; 2] = [ICON_SMALL as usize, ICON_BIG as usize];

impl Drop for Installed {
    fn drop(&mut self) {
        unsafe {
            let hwnd = self.key.hwnd;
            if IsWindow(hwnd) == 0 {
                return;
            }
            for (i, kind) in KINDS.into_iter().enumerate() {
                if SendMessageW(hwnd, WM_GETICON, kind, 0) == self.icons[i].0 as isize {
                    SendMessageW(hwnd, WM_SETICON, kind, self.original[i]);
                }
            }
        }
    }
}

#[derive(Default)]
pub struct WindowIcons(Option<Installed>);
impl WindowIcons {
    /// Called on the rendering thread for its own top-level window.
    pub fn update(&mut self, handle: isize, style: usize, dark: bool) {
        let hwnd = handle as HWND;
        let dpi = unsafe { GetDpiForWindow(hwnd) };
        if dpi == 0 {
            return;
        }
        let key = Key {
            hwnd,
            style,
            dark,
            dpi,
            generation: GENERATION.get(),
        };
        if self.0.as_ref().is_some_and(|old| old.key == key) {
            return;
        }
        let dark = high_contrast_dark().unwrap_or(dark);
        let load = |metric| {
            let size = unsafe { GetSystemMetricsForDpi(metric, dpi) }.max(16);
            Icon::sized(style, dark, size)
                .or_else(|| Icon::sized(style, !dark, size))
                .or_else(|| Icon::sized(0, dark, size))
        };
        let (Some(small), Some(large)) = (load(SM_CXSMICON), load(SM_CXICON)) else {
            return;
        };
        let icons = [small, large];
        let mut original = [0; 2];
        for (i, kind) in KINDS.into_iter().enumerate() {
            let previous = unsafe { SendMessageW(hwnd, WM_SETICON, kind, icons[i].0 as isize) };
            original[i] = match &self.0 {
                Some(old) if old.key.hwnd == hwnd && previous == old.icons[i].0 as isize => {
                    old.original[i]
                }
                _ => previous,
            };
        }
        self.0 = Some(Installed {
            key,
            icons,
            original,
        });
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn replaces_both_sizes_only_when_needed_and_restores_originals() {
        let hwnd = unsafe {
            CreateWindowExW(
                0,
                windows_sys::w!("STATIC"),
                std::ptr::null(),
                WS_OVERLAPPEDWINDOW,
                0,
                0,
                200,
                100,
                std::ptr::null_mut(),
                std::ptr::null_mut(),
                std::ptr::null_mut(),
                std::ptr::null(),
            )
        };
        assert!(!hwnd.is_null());
        let read = || KINDS.map(|kind| unsafe { SendMessageW(hwnd, WM_GETICON, kind, 0) });
        let initial = read();
        let mut icons = WindowIcons::default();
        let mut last = initial;
        for (style, dark) in [(0, false), (1, false), (2, true), (3, true), (3, false)] {
            icons.update(hwnd as isize, style, dark);
            let current = read();
            for i in 0..2 {
                assert_ne!(current[i], 0);
                assert_ne!(current[i], last[i]);
            }
            icons.update(hwnd as isize, style, dark);
            assert_eq!(read(), current);
            last = current;
        }
        invalidate();
        icons.update(hwnd as isize, 3, false);
        assert_ne!(read(), last);
        drop(icons);
        assert_eq!(read(), initial);
        unsafe {
            DestroyWindow(hwnd);
        }
    }
}
