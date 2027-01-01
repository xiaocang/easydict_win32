//! Replace only the caption of the narrow translation panel. Keep WS_CAPTION,
//! the sizing frame, shell commands and the window's accessibility title.
use windows_sys::Win32::{
    Foundation::{HWND, POINT, RECT},
    Graphics::Gdi::ScreenToClient,
    UI::{
        HiDpi::GetDpiForWindow,
        Shell::{DefSubclassProc, RemoveWindowSubclass, SetWindowSubclass},
        WindowsAndMessaging::*,
    },
};

const PANEL: usize = 0x454450;
pub fn command(handle: isize, close: bool) {
    unsafe {
        PostMessageW(
            handle as HWND,
            WM_SYSCOMMAND,
            if close { SC_CLOSE } else { SC_MINIMIZE } as usize,
            0,
        );
    }
}

// The legacy comctl32 exports SetWindowSubclass and RemoveWindowSubclass
// by name, but GetWindowSubclass may be available only by ordinal.
#[derive(Default)]
pub struct Caption(Option<isize>);
impl Caption {
    pub fn update(&mut self, handle: isize, enabled: bool) {
        if (self.0 == Some(handle)) == enabled {
            return;
        }
        let hwnd = handle as HWND;
        unsafe {
            let changed = if enabled {
                SetWindowSubclass(hwnd, Some(caption), PANEL, 0)
            } else {
                RemoveWindowSubclass(hwnd, Some(caption), PANEL)
            };
            if changed != 0 {
                self.0 = enabled.then_some(handle);
                SetWindowPos(
                    hwnd,
                    std::ptr::null_mut(),
                    0,
                    0,
                    0,
                    0,
                    SWP_FRAMECHANGED | SWP_NOMOVE | SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE,
                );
            }
        }
    }
}
fn hit(x: i32, y: i32, width: i32, dpi: u32) -> u32 {
    let px = |dip: i32| (dip * dpi as i32 + 48) / 96;
    if y < px(5) {
        if x < px(10) {
            HTTOPLEFT
        } else if x >= width - px(10) {
            HTTOPRIGHT
        } else {
            HTTOP
        }
    } else if y < px(42) && x >= px(50) && x < width - px(170) {
        HTCAPTION
    } else {
        HTCLIENT
    }
}

unsafe extern "system" fn caption(
    hwnd: HWND,
    msg: u32,
    w: usize,
    l: isize,
    id: usize,
    _data: usize,
) -> isize {
    unsafe {
        match msg {
            WM_NCCALCSIZE if l != 0 && IsZoomed(hwnd) == 0 => {
                // RECT is also the first member of NCCALCSIZE_PARAMS.
                let rect = l as *mut RECT;
                let top = (*rect).top;
                DefSubclassProc(hwnd, msg, w, l);
                (*rect).top = top;
                return 0;
            }
            WM_NCHITTEST if IsZoomed(hwnd) == 0 => {
                let mut point = POINT {
                    x: l as i16 as i32,
                    y: (l >> 16) as i16 as i32,
                };
                let mut rect = std::mem::zeroed::<RECT>();
                if ScreenToClient(hwnd, &mut point) != 0
                    && GetClientRect(hwnd, &mut rect) != 0
                    && point.x >= 0
                    && point.x < rect.right
                    && point.y >= 0
                    && point.y < rect.bottom
                {
                    return hit(point.x, point.y, rect.right, GetDpiForWindow(hwnd)) as isize;
                }
            }
            WM_NCDESTROY => {
                RemoveWindowSubclass(hwnd, Some(caption), id);
            }
            _ => (),
        }
        DefSubclassProc(hwnd, msg, w, l)
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn drag_only_between_toolbar_buttons() {
        for dpi in [96, 120, 144, 192] {
            let px = |n: i32| n * dpi as i32 / 96;
            for (x, y, expected) in [
                (20, 22, HTCLIENT),
                (90, 20, HTCAPTION),
                (240, 20, HTCLIENT),
                (365, 25, HTCLIENT),
                (120, 60, HTCLIENT),
                (3, 3, HTTOPLEFT),
                (380, 3, HTTOPRIGHT),
                (120, 2, HTTOP),
            ] {
                assert_eq!(hit(px(x), px(y), px(385), dpi), expected);
            }
        }
    }
}
