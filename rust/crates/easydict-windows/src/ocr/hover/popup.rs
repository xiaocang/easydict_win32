//! A topmost, non-activating preview on the UI thread.
pub use super::strip::StripAction;
use super::*;
struct Content {
    dark: bool,
    strip: Option<strip::Strip>,
    clicked: Cell<usize>,
    word: String,
    body: String,
    readings: String,
    service: String,
    dpi: i32,
    open: Cell<bool>,
}

fn draw(dc: HDC, content: &Content, measure: bool) -> i32 {
    let color = |light, dark| if content.dark { dark } else { light };
    let px = |n: i32| n * content.dpi / 96;
    let mut y = px(12);
    unsafe {
        SetBkMode(dc, TRANSPARENT as i32);
        for (line, size, weight, color, limit) in [
            (&content.word, 20, 600, color(0x37271b, 0xffffff), 1),
            (&content.readings, 14, 400, color(0x755e15, 0xffdc85), 2),
            (&content.body, 16, 400, color(0x473729, 0xf0e9e3), 6),
            (&content.service, 13, 400, color(0x856c58, 0xd5c7bc), 1),
        ] {
            if line.is_empty() {
                continue;
            }
            let font = CreateFontW(
                -px(size),
                0,
                0,
                0,
                weight,
                0,
                0,
                0,
                1,
                0,
                0,
                5,
                0,
                windows_sys::w!("Microsoft YaHei UI"),
            );
            let previous = SelectObject(dc, font);
            let mut text: Vec<_> = line.encode_utf16().collect();
            let mut rect = RECT {
                left: px(16),
                top: y,
                right: px(304),
                bottom: y,
            };
            SetTextColor(dc, color);
            let flags = DT_NOPREFIX
                | if limit == 1 {
                    DT_SINGLELINE
                } else {
                    DT_WORDBREAK
                };
            DrawTextW(
                dc,
                text.as_mut_ptr(),
                text.len() as i32,
                &mut rect,
                flags | DT_CALCRECT,
            );
            rect.right = if size == 20 { px(222) } else { px(304) };
            rect.bottom = rect.bottom.clamp(y + px(size), y + px((size + 6) * limit));
            if !measure {
                DrawTextW(
                    dc,
                    text.as_mut_ptr(),
                    text.len() as i32,
                    &mut rect,
                    flags | DT_END_ELLIPSIS,
                );
            }
            if size == 20 && !measure {
                let mut button = RECT {
                    left: px(228),
                    right: px(308),
                    top: px(8),
                    bottom: px(43),
                };
                let bg = CreateSolidBrush(if content.dark { 0x59462a } else { 0xf5f4dc });
                FillRect(dc, &button, bg);
                DeleteObject(bg);
                SetTextColor(dc, if content.dark { 0xffdc85 } else { 0x755e15 });
                let mut label: Vec<_> = "打开 ↗".encode_utf16().collect();
                DrawTextW(
                    dc,
                    label.as_mut_ptr(),
                    label.len() as i32,
                    &mut button,
                    DT_SINGLELINE | DT_CENTER | DT_VCENTER,
                );
            }
            y = rect.bottom + px(8);
            SelectObject(dc, previous);
            DeleteObject(font);
        }
    }
    y + px(6)
}

unsafe extern "system" fn paint(hwnd: HWND, msg: u32, w: WPARAM, l: LPARAM) -> LRESULT {
    unsafe {
        if msg == WM_MOUSEACTIVATE {
            return MA_NOACTIVATE as LRESULT;
        }
        let data = GetWindowLongPtrW(hwnd, GWLP_USERDATA) as *const Content;
        if let Some(content) = data.as_ref() {
            if let Some(strip) = &content.strip {
                if strip.message(hwnd, msg, w, l, &content.clicked, &content.open) {
                    return 0;
                }
                return DefWindowProcW(hwnd, msg, w, l);
            }
            if msg == WM_LBUTTONDOWN {
                let x = (l as i16 as i32) * 96 / content.dpi;
                let y = ((l >> 16) as i16 as i32) * 96 / content.dpi;
                if (228..308).contains(&x) && (8..43).contains(&y) {
                    content.open.set(true);
                }
                return 0;
            }
        }
        if msg == WM_PAINT {
            let mut ps = zeroed();
            let dc = BeginPaint(hwnd, &mut ps);
            let content = GetWindowLongPtrW(hwnd, GWLP_USERDATA) as *const Content;
            if !content.is_null() {
                let mut rect = zeroed();
                GetClientRect(hwnd, &mut rect);
                SetDCBrushColor(dc, if (*content).dark { 0x282522 } else { 0xffffff });
                FillRect(dc, &rect, GetStockObject(DC_BRUSH) as _);
                draw(dc, &*content, false);
            }
            EndPaint(hwnd, &ps);
            return 0;
        }
        DefWindowProcW(hwnd, msg, w, l)
    }
}

enum Anchor {
    Selection(Position, Vec<StripAction>, String),
    Word(WordBounds),
}
fn place(b: WordBounds, width: i32, height: i32, work: RECT, gap: i32) -> Position {
    let x = b.left.min(work.right - width).max(work.left);
    let below = b.bottom + gap;
    let above = b.top - gap - height;
    let y = if below + height <= work.bottom {
        below
    } else if above >= work.top {
        above
    } else {
        work.bottom - height
    };
    Position(x, y.max(work.top))
}
fn safe_zone(b: WordBounds, r: RECT, margin: i32) -> WordBounds {
    WordBounds {
        left: b.left.min(r.left) - margin,
        top: b.top.min(r.top) - margin,
        right: b.right.max(r.right) + margin,
        bottom: b.bottom.max(r.bottom) + margin,
    }
}

pub struct Popup {
    zone: WordBounds,
    hwnd: HWND,
    content: Box<Content>,
}
impl Popup {
    pub fn show(
        bounds: WordBounds,
        word: &str,
        readings: &str,
        body: &str,
        service: &str,
        dark: bool,
    ) -> Option<Self> {
        Self::create(Anchor::Word(bounds), word, readings, body, service, dark)
    }
    pub fn selection(
        p: Position,
        word: &str,
        actions: Vec<StripAction>,
        dark: bool,
        style: &str,
    ) -> Option<Self> {
        Self::create(
            Anchor::Selection(p, actions, style.to_owned()),
            word,
            "",
            "",
            "",
            dark,
        )
    }
    fn create(
        anchor: Anchor,
        word: &str,
        readings: &str,
        body: &str,
        service: &str,
        dark: bool,
    ) -> Option<Self> {
        unsafe {
            let selection = matches!(anchor, Anchor::Selection(..));
            let p = match anchor {
                Anchor::Selection(p, ..) => p,
                Anchor::Word(b) => Position(b.left.midpoint(b.right), b.top.midpoint(b.bottom)),
            };
            let class = if selection {
                windows_sys::w!("EasydictRustSelection")
            } else {
                windows_sys::w!("EasydictRustHover")
            };
            let module = GetModuleHandleW(null());
            let mut monitor: MONITORINFO = zeroed();
            monitor.cbSize = size_of::<MONITORINFO>() as u32;
            if GetMonitorInfoW(
                MonitorFromPoint(p.point(), MONITOR_DEFAULTTONEAREST),
                &mut monitor,
            ) == 0
            {
                return None;
            }
            RegisterClassW(&WNDCLASSW {
                lpfnWndProc: Some(paint),
                style: if selection { 0 } else { CS_DROPSHADOW },
                hInstance: module,
                lpszClassName: class,
                hCursor: LoadCursorW(null_mut(), if selection { IDC_HAND } else { IDC_ARROW }),
                ..zeroed()
            });
            let hwnd = CreateWindowExW(
                WS_EX_NOACTIVATE
                    | WS_EX_TOOLWINDOW
                    | WS_EX_TOPMOST
                    | if selection { WS_EX_LAYERED } else { 0 },
                class,
                null(),
                WS_POPUP,
                p.0,
                p.1,
                1,
                1,
                null_mut(),
                null_mut(),
                module,
                null(),
            );
            if hwnd.is_null() {
                return None;
            }
            let dpi = GetDpiForWindow(hwnd).max(96) as i32;
            let (bounds, strip) = match anchor {
                Anchor::Selection(_, actions, style) => {
                    let Some(strip) = strip::Strip::new(actions, dark, &style, dpi) else {
                        DestroyWindow(hwnd);
                        return None;
                    };
                    (
                        WordBounds {
                            left: p.0,
                            top: p.1,
                            right: p.0,
                            bottom: p.1,
                        },
                        Some(strip),
                    )
                }
                Anchor::Word(b) => (b, None),
            };
            let content = Box::new(Content {
                dark,
                strip,
                clicked: Cell::new(0),
                word: word.to_owned(),
                readings: readings.chars().take(128).collect(),
                body: body.chars().take(512).collect(),
                service: service.to_owned(),
                dpi,
                open: Cell::new(false),
            });
            // The allocation stays stable until Drop disconnects the window.
            SetWindowLongPtrW(hwnd, GWLP_USERDATA, (&*content as *const Content) as isize);
            let work = monitor.rcWork;
            let (width, height, Position(x, y)) = if let Some(strip) = &content.strip {
                (
                    strip.width,
                    strip.height,
                    strip::place(p, strip.width, strip.height, work, dpi),
                )
            } else {
                let dc = GetDC(hwnd);
                let height = draw(dc, &content, true);
                ReleaseDC(hwnd, dc);
                let width = 320 * dpi / 96;
                (
                    width,
                    height,
                    place(bounds, width, height, work, 8 * dpi / 96),
                )
            };
            let zone = safe_zone(
                bounds,
                RECT {
                    left: x,
                    top: y,
                    right: x + width,
                    bottom: y + height,
                },
                12 * dpi / 96,
            );
            if !selection {
                let gap = 20 * dpi / 96;
                let region = CreateRoundRectRgn(0, 0, width + 1, height + 1, gap, gap);
                if SetWindowRgn(hwnd, region, 0) == 0 {
                    DeleteObject(region);
                }
            }
            let popup = Self {
                hwnd,
                content,
                zone,
            };
            if let Some(strip) = &popup.content.strip {
                if !strip.show(hwnd, Position(x, y)) {
                    return None;
                }
                strip.tips(hwnd);
            }
            if SetWindowPos(
                hwnd,
                HWND_TOPMOST,
                x,
                y,
                width,
                height,
                SWP_NOACTIVATE | SWP_SHOWWINDOW,
            ) == 0
            {
                return None;
            }
            Some(popup)
        }
    }
    pub fn clicked(&self) -> usize {
        self.content.clicked.get()
    }
    pub fn take_open(&self) -> Option<String> {
        self.content
            .open
            .replace(false)
            .then(|| self.content.word.clone())
    }
    pub fn contains(&self, p: Position) -> bool {
        (self.zone.left..=self.zone.right).contains(&p.0)
            && (self.zone.top..=self.zone.bottom).contains(&p.1)
    }
}
impl Drop for Popup {
    fn drop(&mut self) {
        unsafe {
            SetWindowLongPtrW(self.hwnd, GWLP_USERDATA, 0);
            DestroyWindow(self.hwnd);
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn placement_respects_negative_monitors_edges_and_long_words() {
        let work = RECT {
            left: -1920,
            top: -100,
            right: 0,
            bottom: 980,
        };
        let word = WordBounds::new(-510.3, 150.7, 480., 39.);
        assert_eq!(place(word, 320, 175, work, 8), Position(-511, 198));
        let popup = RECT {
            left: -511,
            top: 198,
            right: -191,
            bottom: 373,
        };
        assert_eq!(
            safe_zone(word, popup, 12),
            WordBounds {
                left: -523,
                top: 138,
                right: -18,
                bottom: 385
            }
        );
        let bottom = WordBounds::new(-128., 930., 50., 26.);
        assert_eq!(place(bottom, 320, 175, work, 8), Position(-320, 747));
        assert_eq!(place(bottom, 2000, 1100, work, 8), Position(-1920, -100));
        let top = WordBounds::new(-1930., -150., 200., 12.);
        assert_eq!(place(top, 300, 250, work, 8), Position(-1920, -100));
    }
    #[test]
    #[ignore = "requires an interactive desktop"]
    fn selection_button_opens_once_without_activating() {
        unsafe {
            let before = GetForegroundWindow();
            let button = Popup::selection(
                Position(200, 200),
                "sample",
                ["A", "B"]
                    .map(|s| StripAction {
                        title: s.into(),
                        icon: None,
                        glyph: 'A',
                    })
                    .into(),
                true,
                "default",
            )
            .unwrap();
            UpdateWindow(button.hwnd);
            assert_eq!(button.content.strip.as_ref().unwrap().tip_count(), 3);
            let mut bounds = zeroed();
            assert_ne!(GetWindowRect(button.hwnd, &mut bounds), 0);
            let dpi = button.content.dpi;
            assert_eq!(bounds.right - bounds.left, 97 * dpi / 96);
            assert_eq!(bounds.bottom - bounds.top, 30 * dpi / 96);
            let separator = 0x00100000 | (32 * dpi / 96) as isize;
            SendMessageW(button.hwnd, WM_LBUTTONDOWN, 1, separator);
            SendMessageW(button.hwnd, WM_LBUTTONUP, 0, separator);
            SendMessageW(button.hwnd, WM_LBUTTONDOWN, 1, 0x00100010);
            SendMessageW(button.hwnd, WM_CANCELMODE, 0, 0);
            SendMessageW(button.hwnd, WM_LBUTTONUP, 0, 0x00100010);
            assert!(button.take_open().is_none());
            SendMessageW(button.hwnd, WM_LBUTTONDOWN, 1, 0x00100010);
            assert!(button.take_open().is_none());
            SendMessageW(button.hwnd, WM_LBUTTONUP, 0, 0x00100010);
            assert_eq!(button.take_open().as_deref(), Some("sample"));
            assert_eq!(button.clicked(), 0);
            SendMessageW(button.hwnd, WM_LBUTTONDOWN, 1, 0x00100010);
            SendMessageW(button.hwnd, WM_LBUTTONUP, 0, 0x0010ffff);
            assert!(button.take_open().is_none());
            SendMessageW(
                button.hwnd,
                WM_LBUTTONDOWN,
                1,
                0x00100000 | (80 * button.content.dpi / 96) as isize,
            );
            assert!(button.take_open().is_none());
            SendMessageW(
                button.hwnd,
                WM_LBUTTONUP,
                0,
                0x00100000 | (80 * button.content.dpi / 96) as isize,
            );
            assert_eq!(button.take_open().as_deref(), Some("sample"));
            assert_eq!(button.clicked(), 2);
            assert!(button.take_open().is_none());
            assert_eq!(before, GetForegroundWindow());
        }
    }
    #[test]
    #[ignore = "requires an interactive desktop"]
    fn popup_does_not_activate() {
        unsafe {
            let before = GetForegroundWindow();
            let popup = Popup::show(
                WordBounds::new(100., 100., 110., 25.),
                "hello",
                "英 /həˈləʊ/  美 /həˈloʊ/",
                "你好",
                "Test",
                true,
            )
            .unwrap();
            UpdateWindow(popup.hwnd);
            assert_eq!(before, GetForegroundWindow());
            let mut r = zeroed();
            assert_ne!(GetWindowRect(popup.hwnd, &mut r), 0);
            assert!(popup.contains(Position(r.left + 30, r.top + 20)));
            assert!(popup.contains(Position(200, 110)));
            assert!(popup.contains(Position(160, 127)));
            assert!(!popup.contains(Position(r.right + 100, r.bottom + 100)));
            let hwnd = popup.hwnd;
            drop(popup);
            assert_eq!(IsWindow(hwnd), 0);
        }
    }
}
