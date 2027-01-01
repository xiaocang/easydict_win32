//! Frozen desktop selector. Coordinates stay in physical, overlay-local pixels
//! until the final crop. Only that crop is handed to an OCR backend.
use super::*;
use std::{cell::RefCell, collections::HashMap};
use windows_sys::Win32::{Foundation::POINT, UI::Input::KeyboardAndMouse::ReleaseCapture};
mod paint;
use paint::Frame;
use std::sync::{
    Mutex,
    atomic::{AtomicBool, Ordering},
};

const CANCEL_CAPTURE: u32 = WM_APP + 0x521;

/// One-shot cancellation, including while the selector is in its modal exit prompt.
#[derive(Default)]
pub struct CaptureStop {
    cancelled: AtomicBool,
    window: Mutex<Option<isize>>,
}
impl CaptureStop {
    pub fn cancel(&self) {
        self.cancelled.store(true, Ordering::Release);
        // Synchronize posting with unregistering the HWND before destruction.
        let window = self.window.lock().unwrap_or_else(|e| e.into_inner());
        if let Some(hwnd) = *window {
            unsafe {
                PostMessageW(hwnd as HWND, CANCEL_CAPTURE, 0, 0);
            }
        }
    }
    pub fn cancelled(&self) -> bool {
        self.cancelled.load(Ordering::Acquire)
    }
}

impl Region {
    fn rect(self) -> RECT {
        RECT {
            left: self.x,
            top: self.y,
            right: self.x + self.w,
            bottom: self.y + self.h,
        }
    }
    fn contains(self, (x, y): Point) -> bool {
        x >= self.x && x < self.x + self.w && y >= self.y && y < self.y + self.h
    }
    fn intersect(self, b: Self) -> Option<Self> {
        let x = self.x.max(b.x);
        let y = self.y.max(b.y);
        let w = (self.x + self.w).min(b.x + b.w) - x;
        let h = (self.y + self.h).min(b.y + b.h) - y;
        (w > 0 && h > 0).then_some(Self { x, y, w, h })
    }
}

#[derive(Default)]
struct Windows {
    // EnumWindows and EnumChildWindows return siblings in front-to-back order.
    children: HashMap<HWND, Vec<(HWND, Region)>>,
}
impl Windows {
    fn snapshot() -> Self {
        // The child enumerator already walks all descendants.
        unsafe extern "system" fn child(hwnd: HWND, arg: LPARAM) -> i32 {
            unsafe { add(hwnd, arg, false) }
        }
        unsafe extern "system" fn top_level(hwnd: HWND, arg: LPARAM) -> i32 {
            unsafe { add(hwnd, arg, true) }
        }
        unsafe fn add(hwnd: HWND, arg: LPARAM, top: bool) -> i32 {
            unsafe {
                let mut rect = zeroed();
                if IsWindowVisible(hwnd) == 0
                    || IsIconic(hwnd) != 0
                    || GetWindowRect(hwnd, &mut rect) == 0
                    || rect.left >= rect.right
                    || rect.top >= rect.bottom
                {
                    return 1;
                }

                if top {
                    let mut name = [0u16; 32];
                    let len = GetClassNameW(hwnd, name.as_mut_ptr(), name.len() as i32);
                    if matches!(
                        String::from_utf16_lossy(&name[..len as usize]).as_str(),
                        "Progman" | "WorkerW"
                    ) {
                        return 1;
                    }
                    let mut cloaked = 0u32;
                    windows_sys::Win32::Graphics::Dwm::DwmGetWindowAttribute(
                        hwnd,
                        windows_sys::Win32::Graphics::Dwm::DWMWA_CLOAKED as u32,
                        (&mut cloaked as *mut u32).cast(),
                        4,
                    );
                    if cloaked != 0 {
                        return 1;
                    }
                }
                let parent = if top { null_mut() } else { GetParent(hwnd) };
                let r = Region {
                    x: rect.left,
                    y: rect.top,
                    w: rect.right.saturating_sub(rect.left),
                    h: rect.bottom.saturating_sub(rect.top),
                };
                (*(arg as *mut Windows))
                    .children
                    .entry(parent)
                    .or_default()
                    .push((hwnd, r));
                if top {
                    EnumChildWindows(hwnd, Some(child), arg);
                }
                1
            }
        }
        let mut windows = Self::default();
        unsafe {
            EnumWindows(Some(top_level), &mut windows as *mut Self as isize);
        }
        windows
    }

    fn hit(&self, desktop: Region, point: Point, depth: usize) -> (Option<Region>, usize) {
        let xy = (point.0 + desktop.x, point.1 + desktop.y);
        let mut parent = null_mut();
        let mut bounds = desktop;
        let mut chain = [desktop; 32];
        let mut n = 0;
        for _ in 0..chain.len() {
            let Some(&(child, r)) = self
                .children
                .get(&parent)
                .and_then(|siblings| siblings.iter().find(|(_, r)| r.contains(xy)))
            else {
                break;
            };
            let Some(clipped) = bounds.intersect(r) else {
                break;
            };
            if n == 0 || clipped != bounds {
                chain[n] = clipped;
                n += 1;
            }
            if child == parent {
                break;
            }
            parent = child;
            bounds = clipped;
        }
        if n == 0 {
            return (None, 0);
        }
        let r = chain[n - 1 - depth.min(n - 1)];
        (
            Some(Region {
                x: r.x - desktop.x,
                y: r.y - desktop.y,
                ..r
            }),
            n - 1,
        )
    }
}

struct Scene {
    desktop: Region,
    windows: Windows,
    frame: Frame,
}
#[derive(Default, Clone, Copy)]
struct Drag {
    anchor: Option<Point>,
    tracking: bool,
    dragging: bool,
    cursor: Point,
    depth: usize,
    highlight: Option<Region>,
    done: bool,
    confirming: bool,
    selected: Option<Region>,
}
impl Drag {
    fn moving(&self) -> bool {
        self.tracking
            || self.dragging
            || self
                .anchor
                .is_some_and(|a| (a.0 - self.cursor.0).abs() > 5 || (a.1 - self.cursor.1).abs() > 5)
    }
    fn update(&mut self, scene: &Scene, p: Point) {
        self.cursor = (
            p.0.clamp(0, scene.desktop.w - 1),
            p.1.clamp(0, scene.desktop.h - 1),
        );
        self.dragging = !self.tracking && self.moving();
        self.highlight = match self.anchor {
            Some(a) if self.moving() => region(a, self.cursor),
            _ => scene.windows.hit(scene.desktop, self.cursor, self.depth).0,
        };
    }
    fn finish(&mut self) {
        self.selected = self.anchor.and_then(|a| region(a, self.cursor));
        self.done = self.selected.is_some();
        self.anchor = None;
        self.tracking = false;
        self.dragging = false;
    }
}
thread_local! {
    static SCENE: RefCell<Option<Scene>>=const{RefCell::new(None)};
    static DRAG: Cell<Drag>=Cell::default();
}

unsafe extern "system" fn overlay(hwnd: HWND, msg: u32, w: WPARAM, l: LPARAM) -> LRESULT {
    let mut d = DRAG.get();
    if msg == CANCEL_CAPTURE {
        d.done = true;
        d.selected = None;
        DRAG.set(d);
        if d.confirming {
            unsafe {
                let dialog = GetLastActivePopup(hwnd);
                if dialog != hwnd && GetWindow(dialog, GW_OWNER) == hwnd {
                    EndDialog(dialog, IDYES as isize);
                }
            }
        }
        return 0;
    }
    if d.confirming && msg != WM_PAINT {
        return unsafe { DefWindowProcW(hwnd, msg, w, l) };
    }
    let before = d;
    let p = (l as i16 as i32, (l >> 16) as i16 as i32);
    let mut release = false;
    unsafe {
        match msg {
            WM_ERASEBKGND => return 1,
            WM_PAINT => {
                let mut ps = zeroed();
                let dc = BeginPaint(hwnd, &mut ps);
                SCENE.with_borrow(|scene| {
                    if let Some(s) = scene {
                        s.frame.paint(dc, ps.rcPaint, s.desktop, d)
                    }
                });
                EndPaint(hwnd, &ps);
                return 0;
            }
            WM_LBUTTONDOWN => {
                if d.tracking {
                    d.cursor = p;
                    d.finish();
                } else {
                    d.anchor = Some(p);
                    SetCapture(hwnd);
                }
            }
            WM_MOUSEMOVE => {}
            WM_LBUTTONUP if d.anchor.is_some() && !d.tracking => {
                d.cursor = p;
                if d.moving() {
                    d.finish();
                } else {
                    d.anchor = None;
                }
                release = true;
            }
            WM_LBUTTONDBLCLK if d.anchor.is_none() => {
                SCENE.with_borrow(|scene| {
                    if let Some(s) = scene {
                        d.update(s, p)
                    }
                });
                if d.highlight.is_some() {
                    d.selected = d.highlight;
                    d.done = true;
                } else {
                    d.anchor = Some(p);
                    d.tracking = true;
                }
            }
            WM_MOUSEWHEEL if d.anchor.is_none() => {
                let mut pt = POINT { x: p.0, y: p.1 };
                ScreenToClient(hwnd, &mut pt);
                d.cursor = (pt.x, pt.y);
                SCENE.with_borrow(|scene| {
                    if let Some(s) = scene {
                        let max = s.windows.hit(s.desktop, d.cursor, 0).1;
                        let delta = (w >> 16) as i16;
                        d.depth = if delta > 0 {
                            d.depth.saturating_sub(1)
                        } else {
                            (d.depth + 1).min(max)
                        };
                    }
                });
            }
            WM_KEYDOWN if w == VK_ESCAPE as usize => {
                d.back(hwnd, &mut release);
            }
            WM_RBUTTONDOWN => {
                d.back(hwnd, &mut release);
            }
            WM_CAPTURECHANGED if d.anchor.is_none() => return 0,
            WM_CLOSE | WM_KILLFOCUS | WM_CANCELMODE | WM_CAPTURECHANGED => {
                d.done = true;
                d.selected = None;
            }
            _ => return DefWindowProcW(hwnd, msg, w, l),
        }
        if !d.done {
            let pos = if matches!(
                msg,
                WM_MOUSEMOVE | WM_LBUTTONDOWN | WM_LBUTTONUP | WM_LBUTTONDBLCLK
            ) {
                p
            } else {
                d.cursor
            };
            SCENE.with_borrow(|scene| {
                if let Some(s) = scene {
                    d.update(s, pos);
                    paint::invalidate(hwnd, s, before, d);
                }
            });
        }
        DRAG.set(d);
        if release {
            ReleaseCapture();
        }
        if d.done {
            PostMessageW(hwnd, WM_NULL, 0, 0);
        }
    }
    0
}
impl Drag {
    fn back(&mut self, hwnd: HWND, release: &mut bool) {
        if self.anchor.is_some() {
            *release = !self.tracking;
            self.anchor = None;
            self.tracking = false;
            self.dragging = false;
            self.depth = 0;
        } else {
            // MessageBox runs a nested message loop. Its focus and cancel
            // notifications must not close the overlay behind the dialog.
            self.confirming = true;
            DRAG.set(*self);
            let choice = unsafe {
                MessageBoxW(
                    hwnd,
                    windows_sys::w!("确定要退出截图吗？"),
                    windows_sys::w!("Easydict"),
                    MB_YESNO | MB_ICONQUESTION | MB_TOPMOST,
                )
            };
            self.confirming = false;
            self.done = DRAG.get().done || choice == IDYES || choice == 0;
            self.selected = None;
        }
    }
}

pub(super) fn select(
    max: i32,
    stop: &CaptureStop,
    on_show: impl FnOnce(HWND),
) -> Result<Option<(Region, Vec<u8>)>, String> {
    unsafe {
        if stop.cancelled() {
            return Ok(None);
        }
        let desktop = Region {
            x: GetSystemMetrics(SM_XVIRTUALSCREEN),
            y: GetSystemMetrics(SM_YVIRTUALSCREEN),
            w: GetSystemMetrics(SM_CXVIRTUALSCREEN),
            h: GetSystemMetrics(SM_CYVIRTUALSCREEN),
        };
        let windows = Windows::snapshot();
        DwmFlush();
        let frame = Frame::capture(desktop)?;
        let scene = Scene {
            desktop,
            windows,
            frame,
        };
        let mut cursor = zeroed();
        GetCursorPos(&mut cursor);
        let mut d = Drag::default();
        d.update(&scene, (cursor.x - desktop.x, cursor.y - desktop.y));
        let class = windows_sys::w!("EasydictRustOcrSelector");
        let instance = GetModuleHandleW(null());
        let wc = WNDCLASSW {
            style: CS_DBLCLKS,
            lpfnWndProc: Some(overlay),
            hInstance: instance,
            lpszClassName: class,
            hCursor: LoadCursorW(null_mut(), IDC_CROSS),
            ..zeroed()
        };
        if RegisterClassW(&wc) == 0 {
            return Err(std::io::Error::last_os_error().to_string());
        }
        DRAG.set(d);
        SCENE.replace(Some(scene));
        let hwnd = CreateWindowExW(
            WS_EX_TOPMOST | WS_EX_TOOLWINDOW,
            class,
            class,
            WS_POPUP,
            desktop.x,
            desktop.y,
            desktop.w,
            desktop.h,
            null_mut(),
            null_mut(),
            instance,
            null(),
        );
        let result = (|| {
            if hwnd.is_null() {
                return Err(std::io::Error::last_os_error().to_string());
            }
            *stop.window.lock().unwrap_or_else(|e| e.into_inner()) = Some(hwnd as isize);
            if stop.cancelled() {
                return Ok(None);
            }
            ShowWindow(hwnd, SW_SHOW);
            SetForegroundWindow(hwnd);
            UpdateWindow(hwnd);
            on_show(hwnd);
            let mut msg = zeroed();
            while !DRAG.get().done {
                let status = GetMessageW(&mut msg, null_mut(), 0, 0);
                if status < 0 {
                    return Err(std::io::Error::last_os_error().to_string());
                }
                if status == 0 {
                    return Ok(None);
                }
                DispatchMessageW(&msg);
            }
            Ok(DRAG.get().selected)
        })();
        *stop.window.lock().unwrap_or_else(|e| e.into_inner()) = None;
        if !hwnd.is_null() {
            DestroyWindow(hwnd);
        }
        UnregisterClassW(class, instance);
        let scene = SCENE.take().ok_or("截图状态丢失")?;
        if stop.cancelled() {
            return Ok(None);
        }
        let Some(r) = result? else { return Ok(None) };
        let Some(r) = r.intersect(Region {
            x: 0,
            y: 0,
            ..desktop
        }) else {
            return Ok(None);
        };
        if r.w > max || r.h > max {
            return Err(format!("选区过大，请将宽高限制在 {max} 像素内"));
        }
        if i64::from(r.w) * i64::from(r.h) > 16_777_216 {
            return Err("选区超过 1600 万像素，请缩小选区".into());
        }
        let data = scene.frame.crop(r)?;
        Ok(Some((
            Region {
                x: r.x + desktop.x,
                y: r.y + desktop.y,
                ..r
            },
            data,
        )))
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn front_window_clips_descendants_on_negative_monitor() {
        let front = 1usize as HWND;
        let back = 2usize as HWND;
        let child = 3usize as HWND;
        let mut windows = Windows::default();
        let desktop = Region {
            x: -1920,
            y: -200,
            w: 3840,
            h: 1280,
        };
        let top = Region {
            x: -2000,
            y: -150,
            w: 680,
            h: 450,
        };
        windows
            .children
            .insert(null_mut(), vec![(front, top), (back, desktop)]);
        windows.children.insert(
            front,
            vec![(
                child,
                Region {
                    x: -1990,
                    y: -190,
                    w: 300,
                    h: 160,
                },
            )],
        );
        assert_eq!(
            windows.hit(desktop, (0, 50), 0),
            (
                Some(Region {
                    x: 0,
                    y: 50,
                    w: 230,
                    h: 120
                }),
                1
            )
        );
        assert_eq!(
            windows.hit(desktop, (0, 50), 5).0,
            Some(Region {
                x: 0,
                y: 50,
                w: 600,
                h: 450
            })
        );
        assert_eq!(windows.hit(desktop, (230, 50), 0).1, 0);
        assert_eq!(windows.hit(desktop, (600, 50), 0).0.unwrap().w, 3840);
        assert_eq!(windows.hit(desktop, (3840, 50), 0), (None, 0));
    }
    #[test]
    fn blank_double_click_tracks_and_normalizes() {
        let mut d = Drag {
            anchor: Some((70, 120)),
            cursor: (30, 20),
            tracking: true,
            ..Default::default()
        };
        d.finish();
        assert_eq!(
            d.selected,
            Some(Region {
                x: 30,
                y: 20,
                w: 40,
                h: 100
            })
        );
        assert!(d.done);
        let mut d = Drag {
            anchor: Some((1, 1)),
            cursor: (2, 2),
            tracking: true,
            ..Default::default()
        };
        d.finish();
        assert!(!d.done);
        assert!(d.anchor.is_none());
    }
}
