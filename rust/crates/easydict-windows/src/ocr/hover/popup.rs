//! A topmost, non-activating preview on the UI thread.
use super::*;
struct Content {
    selection: bool,
    actions: Vec<String>,
    clicked: Cell<usize>,
    word: String,
    body: String,
    readings: String,
    service: String,
    dpi: i32,
    open: Cell<bool>,
}

fn draw(dc: HDC, content: &Content, measure: bool) -> i32 {
    let px = |n: i32| n * content.dpi / 96;
    let mut y = px(12);
    unsafe {
        SetBkMode(dc, TRANSPARENT as i32);
        if content.selection {
            if !measure {
                let mut rect = RECT {
                    left: 0,
                    top: 0,
                    right: px(36),
                    bottom: px(36),
                };
                let brush = CreateSolidBrush(0xd16b29);
                FillRect(dc, &rect, brush);
                DeleteObject(brush);
                let font = CreateFontW(
                    -px(19),
                    0,
                    0,
                    0,
                    600,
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
                let old = SelectObject(dc, font);
                SetTextColor(dc, 0xffffff);
                let mut text = ['译' as u16];
                DrawTextW(
                    dc,
                    text.as_mut_ptr(),
                    1,
                    &mut rect,
                    DT_SINGLELINE | DT_CENTER | DT_VCENTER,
                );
                SetTextColor(dc, 0x473729);
                for (index, title) in content.actions.iter().enumerate() {
                    let start = 36 + index as i32 * 80;
                    let mut bounds = RECT {
                        left: px(start + 4),
                        top: 0,
                        right: px(start + 76),
                        bottom: px(36),
                    };
                    let mut label: Vec<_> = title.encode_utf16().collect();
                    DrawTextW(
                        dc,
                        label.as_mut_ptr(),
                        label.len() as i32,
                        &mut bounds,
                        DT_SINGLELINE | DT_CENTER | DT_VCENTER | DT_END_ELLIPSIS | DT_NOPREFIX,
                    );
                }
                SelectObject(dc, old);
                DeleteObject(font);
            }
            return px(36);
        }
        for (line, size, weight, color, limit) in [
            (&content.word, 20, 600, 0x37271b, 1),
            (&content.readings, 14, 400, 0x755e15, 2),
            (&content.body, 16, 400, 0x473729, 6),
            (&content.service, 13, 400, 0x856c58, 1),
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
                let bg = CreateSolidBrush(0xf5f4dc);
                FillRect(dc, &button, bg);
                DeleteObject(bg);
                SetTextColor(dc, 0x755e15);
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
        if msg == WM_LBUTTONDOWN {
            let data = GetWindowLongPtrW(hwnd, GWLP_USERDATA) as *const Content;
            if let Some(content) = data.as_ref() {
                let x = (l as i16 as i32) * 96 / content.dpi;
                let y = ((l >> 16) as i16 as i32) * 96 / content.dpi;
                if content.selection || ((228..308).contains(&x) && (8..43).contains(&y)) {
                    if content.selection && x >= 36 {
                        let index = (x - 36) as usize / 80;
                        if index >= content.actions.len() {
                            return 0;
                        }
                        content.clicked.set(index + 1);
                    } else {
                        content.clicked.set(0);
                    }
                    content.open.set(true);
                }
            }
            return 0;
        }
        if msg == WM_PAINT {
            let mut ps = zeroed();
            let dc = BeginPaint(hwnd, &mut ps);
            let content = GetWindowLongPtrW(hwnd, GWLP_USERDATA) as *const Content;
            if !content.is_null() {
                let mut rect = zeroed();
                GetClientRect(hwnd, &mut rect);
                FillRect(dc, &rect, GetStockObject(WHITE_BRUSH) as _);
                draw(dc, &*content, false);
            }
            EndPaint(hwnd, &ps);
            return 0;
        }
        DefWindowProcW(hwnd, msg, w, l)
    }
}

pub struct Popup {
    hwnd: HWND,
    content: Box<Content>,
}
impl Popup {
    pub fn show(
        p: Position,
        word: &str,
        readings: &str,
        body: &str,
        service: &str,
    ) -> Option<Self> {
        Self::create(p, word, readings, body, service, false, vec![])
    }
    pub fn selection(p: Position, word: &str, actions: Vec<String>) -> Option<Self> {
        Self::create(p, word, "", "", "", true, actions)
    }
    fn create(
        p: Position,
        word: &str,
        readings: &str,
        body: &str,
        service: &str,
        selection: bool,
        actions: Vec<String>,
    ) -> Option<Self> {
        unsafe {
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
                style: CS_DROPSHADOW,
                hInstance: module,
                lpszClassName: class,
                hCursor: LoadCursorW(null_mut(), if selection { IDC_HAND } else { IDC_ARROW }),
                ..zeroed()
            });
            let hwnd = CreateWindowExW(
                WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW | WS_EX_TOPMOST,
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
            let content = Box::new(Content {
                selection,
                actions,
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
            let dc = GetDC(hwnd);
            let height = draw(dc, &content, true);
            ReleaseDC(hwnd, dc);
            let width = if selection {
                (36 + 80 * content.actions.len() as i32) * dpi / 96
            } else {
                320 * dpi / 96
            };
            let gap = 20 * dpi / 96;
            let work = monitor.rcWork;
            let x = (p.0 - gap).min(work.right - width).max(work.left);
            let y = if p.1 + gap + height <= work.bottom {
                p.1 + gap
            } else {
                (p.1 - height - gap).max(work.top)
            };
            let region = CreateRoundRectRgn(0, 0, width + 1, height + 1, gap, gap);
            if SetWindowRgn(hwnd, region, 0) == 0 {
                DeleteObject(region);
            }
            let popup = Self { hwnd, content };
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
        unsafe {
            let mut r = zeroed();
            if GetWindowRect(self.hwnd, &mut r) == 0 {
                return false;
            }
            let gap = 20 * self.content.dpi / 96;
            (r.left - gap..=r.right + gap).contains(&p.0)
                && (r.top - gap..=r.bottom + gap).contains(&p.1)
        }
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
    #[ignore = "requires an interactive desktop"]
    fn selection_button_opens_once_without_activating() {
        unsafe {
            let before = GetForegroundWindow();
            let button =
                Popup::selection(Position(200, 200), "sample", vec!["A".into(), "B".into()])
                    .unwrap();
            UpdateWindow(button.hwnd);
            assert!(button.take_open().is_none());
            SendMessageW(button.hwnd, WM_LBUTTONDOWN, 1, 0x00100010);
            assert_eq!(button.take_open().as_deref(), Some("sample"));
            assert_eq!(button.clicked(), 0);
            SendMessageW(
                button.hwnd,
                WM_LBUTTONDOWN,
                1,
                0x00100000 | (130 * button.content.dpi / 96) as isize,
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
                Position(100, 100),
                "hello",
                "英 /həˈləʊ/  美 /həˈloʊ/",
                "你好",
                "Test",
            )
            .unwrap();
            UpdateWindow(popup.hwnd);
            assert_eq!(before, GetForegroundWindow());
            let mut r = zeroed();
            assert_ne!(GetWindowRect(popup.hwnd, &mut r), 0);
            assert!(popup.contains(Position(r.left + 30, r.top + 20)));
            let hwnd = popup.hwnd;
            drop(popup);
            assert_eq!(IsWindow(hwnd), 0);
        }
    }
}
