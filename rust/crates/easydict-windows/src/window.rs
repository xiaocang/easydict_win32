//! Shared translation window. WinUI persists the outer frame size in DIPs.
use windows_sys::Win32::{
    Foundation::{HWND, RECT},
    Graphics::Gdi::{GetMonitorInfoW, MONITOR_DEFAULTTONEAREST, MONITORINFO, MonitorFromWindow},
    UI::{HiDpi::GetDpiForWindow, WindowsAndMessaging::*},
};

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
struct Bounds {
    x: i32,
    y: i32,
    w: i32,
    h: i32,
}
impl From<RECT> for Bounds {
    fn from(r: RECT) -> Self {
        Self {
            x: r.left,
            y: r.top,
            w: r.right - r.left,
            h: r.bottom - r.top,
        }
    }
}

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
struct Display {
    work: Bounds,
    dpi: u32,
}
impl Display {
    fn fit(self, frame: Bounds, size: (f64, f64)) -> Bounds {
        let w = self.work;
        let px = |dips: f64, min: f64, limit: i32| {
            ((dips.max(min) * self.dpi as f64 / 96.).round() as i32).clamp(1, limit)
        };
        let width = px(size.0, 400., w.w);
        let height = px(size.1, 500., w.h);
        Bounds {
            x: frame.x.clamp(w.x, w.x + w.w - width),
            y: frame.y.clamp(w.y, w.y + w.h - height),
            w: width,
            h: height,
        }
    }
}

fn frame(hwnd: HWND) -> Option<Bounds> {
    unsafe {
        let mut r: RECT = std::mem::zeroed();
        if IsIconic(hwnd) != 0
            || IsZoomed(hwnd) != 0
            || IsWindowVisible(hwnd) == 0
            || GetWindowRect(hwnd, &mut r) == 0
        {
            return None;
        }
        Some(r.into())
    }
}

fn display(hwnd: HWND, aware: bool) -> Option<Display> {
    unsafe {
        let mut info = MONITORINFO {
            cbSize: std::mem::size_of::<MONITORINFO>() as u32,
            ..std::mem::zeroed()
        };
        if GetMonitorInfoW(MonitorFromWindow(hwnd, MONITOR_DEFAULTTONEAREST), &mut info) == 0 {
            return None;
        }
        let work = Bounds::from(info.rcWork);
        let dpi = if aware { GetDpiForWindow(hwnd) } else { 96 };
        (work.w > 0 && work.h > 0 && dpi > 0).then_some(Display { work, dpi })
    }
}

#[derive(Default)]
pub struct Placement {
    pub caption: crate::panel_caption::Caption,
    last: Option<(isize, Display)>,
    logical: Option<(f64, f64)>,
    pub minimum_client: Option<(f32, f32)>,
}
impl Placement {
    /// Called on first show and periodically while visible. Only reposition
    /// on a display transition, never during a normal same-monitor drag.
    pub fn refresh(&mut self, handle: isize, initial: (f64, f64), aware: bool) {
        let hwnd = handle as HWND;
        let Some(frame) = frame(hwnd) else { return };
        let Some(monitor) = display(hwnd, aware) else {
            return;
        };
        if self.last == Some((handle, monitor)) {
            let scale = 96. / monitor.dpi as f64;
            self.logical = Some((frame.w as f64 * scale, frame.h as f64 * scale));
            return;
        }
        // Winit reapplies the inner size when min/max constraints change,
        // adding the standard frame via AdjustWindowRectEx. Keep that frame
        // until the next event-loop tick to avoid growing by two captions.
        self.caption.update(handle, false);
        // Slint constrains the client in logical units, whereas WinUI's
        // minimum includes the caption and resize borders.
        let minimum = monitor.fit(frame, (400., 500.));
        unsafe {
            let mut client: RECT = std::mem::zeroed();
            if GetClientRect(hwnd, &mut client) != 0 {
                let scale = 96. / GetDpiForWindow(hwnd).max(1) as f32;
                self.minimum_client = Some((
                    (minimum.w - frame.w + client.right).max(1) as f32 * scale,
                    (minimum.h - frame.h + client.bottom).max(1) as f32 * scale,
                ));
            }
        }
        let target = monitor.fit(frame, self.logical.unwrap_or(initial));
        if target != frame
            && unsafe {
                SetWindowPos(
                    hwnd,
                    std::ptr::null_mut(),
                    target.x,
                    target.y,
                    target.w,
                    target.h,
                    SWP_NOACTIVATE | SWP_NOZORDER | SWP_NOOWNERZORDER,
                )
            } == 0
        {
            return;
        }
        self.last = Some((handle, monitor));
    }
}

pub fn dimensions(handle: isize) -> Option<(f64, f64)> {
    let hwnd = handle as HWND;
    let r = frame(hwnd)?;
    let scale = 96. / display(hwnd, true)?.dpi as f64;
    let size = (r.w as f64 * scale, r.h as f64 * scale);
    (size.0 >= 400. && size.1 >= 500.).then_some(size)
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum Focus {
    Main,
    OtherApp,
    Internal,
    Unknown,
}
pub fn focus(handle: isize) -> Focus {
    unsafe {
        let fg = GetForegroundWindow();
        if fg.is_null() {
            return Focus::Unknown;
        }
        if fg == handle as HWND {
            return Focus::Main;
        }
        let mut pid = 0;
        GetWindowThreadProcessId(fg, &mut pid);
        if pid == 0 {
            Focus::Unknown
        } else if pid == std::process::id() {
            Focus::Internal
        } else {
            Focus::OtherApp
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn scale_and_constrain_negative_monitor_and_small_work_area() {
        let work = Bounds {
            x: -1920,
            y: -120,
            w: 1920,
            h: 1040,
        };
        let d = Display { work, dpi: 144 };
        let old = Bounds {
            x: -400,
            y: 900,
            w: 700,
            h: 700,
        };
        assert_eq!(
            d.fit(old, (600., 550.)),
            Bounds {
                x: -900,
                y: 95,
                w: 900,
                h: 825
            }
        );
        assert_eq!(
            d.fit(old, (1., -1.)),
            Bounds {
                x: -600,
                y: 170,
                w: 600,
                h: 750
            }
        );
        assert_eq!(d.fit(old, (1e30, 1e30)), work);
        let small = Bounds {
            x: 0,
            y: 0,
            w: 350,
            h: 400,
        };
        assert_eq!(
            Display {
                work: small,
                dpi: 96
            }
            .fit(old, (600., 700.)),
            small
        );
    }
}
