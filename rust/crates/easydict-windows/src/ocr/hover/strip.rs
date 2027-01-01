//! Native, non-activating WinUI selection strip. All hit tests use the same
//! physical rectangles as the icons and tooltips, including fractional DPI.
use super::*;
use crate::tray_art::{Icon, index};
use std::time::Instant;
use windows_sys::Win32::{Foundation::SIZE, UI::Controls::*};

pub struct StripAction {
    pub title: String,
    pub icon: Option<&'static [u8]>,
    pub glyph: char,
}

fn button(slot: usize, dpi: i32) -> RECT {
    let left = if slot == 0 {
        0
    } else {
        35 + 32 * (slot as i32 - 1)
    };
    RECT {
        left: left * dpi / 96,
        top: 0,
        right: (left + 30) * dpi / 96,
        bottom: 30 * dpi / 96,
    }
}

pub(super) fn place(p: Position, width: i32, height: i32, work: RECT, dpi: i32) -> Position {
    Position(
        (p.0 + 8 * dpi / 96).min(work.right - width).max(work.left),
        (p.1 - 32 * dpi / 96)
            .min(work.bottom - height)
            .max(work.top),
    )
}

pub(super) struct Strip {
    pub width: i32,
    pub height: i32,
    dpi: i32,
    dark: bool,
    labels: Vec<Vec<u16>>,
    tooltip: Cell<HWND>,
    pressed: Cell<Option<usize>>,
    over: Cell<bool>,
    alpha: Cell<u8>,
    transition: Cell<(Instant, u8, u8)>,
    dc: HDC,
    bitmap: HBITMAP,
    old: HGDIOBJ,
}

impl Drop for Strip {
    fn drop(&mut self) {
        unsafe {
            SelectObject(self.dc, self.old);
            DeleteObject(self.bitmap);
            DeleteDC(self.dc);
        }
    }
}

impl Strip {
    pub fn new(actions: Vec<StripAction>, dark: bool, style: &str, dpi: i32) -> Option<Self> {
        let last = button(actions.len(), dpi);
        let (width, height) = (last.right, last.bottom);
        let labels = std::iter::once("翻译")
            .chain(actions.iter().map(|a| a.title.as_str()))
            .map(|s| s.encode_utf16().take(256).chain([0]).collect())
            .collect();
        let base = if dark { 209 } else { 191 };
        unsafe {
            let mut info: BITMAPINFO = zeroed();
            info.bmiHeader.biSize = size_of::<BITMAPINFOHEADER>() as u32;
            info.bmiHeader.biWidth = width * 2;
            info.bmiHeader.biHeight = -height;
            info.bmiHeader.biPlanes = 1;
            info.bmiHeader.biBitCount = 32;
            let dc = CreateCompatibleDC(null_mut());
            if dc.is_null() {
                return None;
            }
            let mut bits = null_mut();
            let bitmap = CreateDIBSection(dc, &info, DIB_RGB_COLORS, &mut bits, null_mut(), 0);
            if bitmap.is_null() {
                DeleteDC(dc);
                return None;
            }
            let old = SelectObject(dc, bitmap);
            let strip = Self {
                width,
                height,
                dpi,
                dark,
                labels,
                tooltip: Cell::new(null_mut()),
                pressed: Cell::new(None),
                over: Cell::new(false),
                alpha: Cell::new(base),
                transition: Cell::new((Instant::now(), base, base)),
                dc,
                bitmap,
                old,
            };
            if old.is_null() || bits.is_null() {
                return None;
            }
            // Composite the same art over black and white to recover premultiplied
            // alpha for both GDI font glyphs and icons with legacy AND masks.
            if PatBlt(dc, 0, 0, width, height, BLACKNESS) == 0
                || PatBlt(dc, width, 0, width, height, WHITENESS) == 0
            {
                return None;
            }
            let px = |n| n * dpi / 96;
            let font = CreateFontW(
                -px(16),
                0,
                0,
                0,
                400,
                0,
                0,
                0,
                1,
                0,
                0,
                ANTIALIASED_QUALITY as u32,
                0,
                windows_sys::w!("Segoe MDL2 Assets"),
            );
            let previous = SelectObject(dc, font);
            SetBkMode(dc, TRANSPARENT as i32);
            SetTextColor(dc, if dark { 0xffffff } else { 0x202020 });
            if !actions.is_empty() {
                for dx in [0, width] {
                    let divider = RECT {
                        left: dx + px(32),
                        right: dx + px(33),
                        top: px(6),
                        bottom: px(24),
                    };
                    SetDCBrushColor(dc, if dark { 0xb0b0b0 } else { 0x707070 });
                    FillRect(dc, &divider, GetStockObject(DC_BRUSH) as _);
                }
            }
            for slot in 0..=actions.len() {
                let action = slot.checked_sub(1).map(|i| &actions[i]);
                let size = px(if slot == 0 { 25 } else { 16 });
                let icon = match action {
                    None => Icon::sized(index(style), dark, size),
                    Some(a) => a.icon.and_then(|png| Icon::resource(png, size)),
                };
                let glyph = action.map_or('\u{e8c1}', |a| a.glyph);
                for dx in [0, width] {
                    let mut rect = button(slot, dpi);
                    rect.left += dx;
                    rect.right += dx;
                    if let Some(icon) = &icon {
                        DrawIconEx(
                            dc,
                            (rect.left + rect.right - size) / 2,
                            (height - size) / 2,
                            icon.0,
                            size,
                            size,
                            0,
                            null_mut(),
                            DI_NORMAL,
                        );
                    } else {
                        let mut buf = [0u16; 2];
                        let text = glyph.encode_utf16(&mut buf);
                        DrawTextW(
                            dc,
                            text.as_mut_ptr(),
                            text.len() as i32,
                            &mut rect,
                            DT_SINGLELINE | DT_CENTER | DT_VCENTER | DT_NOPREFIX,
                        );
                    }
                }
            }
            SelectObject(dc, previous);
            DeleteObject(font);
            if GdiFlush() == 0 {
                return None;
            }
            // SAFETY: the selected top-down DIB has 2*width BGRA pixels per
            // row, and both halves were initialized and flushed above.
            let data =
                std::slice::from_raw_parts_mut(bits.cast::<u8>(), (width * height * 8) as usize);
            for row in data.chunks_exact_mut(width as usize * 8) {
                let (black, white) = row.split_at_mut(width as usize * 4);
                for (b, w) in black.chunks_exact_mut(4).zip(white.chunks_exact(4)) {
                    // A fully transparent pixel passes clicks through a layered
                    // window. Keep the entire logical button hit-testable.
                    let diff = (0..3).map(|i| w[i].saturating_sub(b[i])).min().unwrap();
                    b[3] = (255 - diff).max(2);
                }
            }
            Some(strip)
        }
    }
    pub fn show(&self, hwnd: HWND, p: Position) -> bool {
        let size = SIZE {
            cx: self.width,
            cy: self.height,
        };
        let blend = BLENDFUNCTION {
            BlendOp: AC_SRC_OVER as u8,
            BlendFlags: 0,
            SourceConstantAlpha: self.alpha.get(),
            AlphaFormat: AC_SRC_ALPHA as u8,
        };
        unsafe {
            UpdateLayeredWindow(
                hwnd,
                null_mut(),
                &p.point(),
                &size,
                self.dc,
                &Position(0, 0).point(),
                0,
                &blend,
                ULW_ALPHA,
            ) != 0
        }
    }
    #[cfg(test)]
    pub fn tip_count(&self) -> isize {
        unsafe { SendMessageW(self.tooltip.get(), TTM_GETTOOLCOUNT, 0, 0) }
    }
    pub fn tips(&self, hwnd: HWND) {
        unsafe {
            InitCommonControlsEx(&INITCOMMONCONTROLSEX {
                dwSize: size_of::<INITCOMMONCONTROLSEX>() as u32,
                dwICC: ICC_BAR_CLASSES,
            });
            let tip = CreateWindowExW(
                WS_EX_TOPMOST | WS_EX_NOACTIVATE,
                TOOLTIPS_CLASSW,
                null(),
                WS_POPUP | TTS_ALWAYSTIP | TTS_NOPREFIX,
                0,
                0,
                0,
                0,
                hwnd,
                null_mut(),
                GetModuleHandleW(null()),
                null(),
            );
            if tip.is_null() {
                return;
            }
            self.tooltip.set(tip);
            for (id, label) in self.labels.iter().enumerate() {
                // The owned tooltip dies with hwnd, before the labels are freed.
                let info = TTTOOLINFOW {
                    // V2 size also works without the v6 common-controls manifest.
                    cbSize: std::mem::offset_of!(TTTOOLINFOW, lpReserved) as u32,
                    uFlags: TTF_SUBCLASS | TTF_TRANSPARENT,
                    hwnd,
                    uId: id + 1,
                    rect: button(id, self.dpi),
                    lpszText: label.as_ptr().cast_mut(),
                    ..zeroed()
                };
                SendMessageW(tip, TTM_ADDTOOLW, 0, &info as *const _ as isize);
            }
        }
    }
    fn hit(&self, l: LPARAM) -> Option<usize> {
        let (x, y) = (l as i16 as i32, (l >> 16) as i16 as i32);
        if !(0..self.height).contains(&y) {
            return None;
        }
        (0..self.labels.len()).find(|&i| {
            let r = button(i, self.dpi);
            (r.left..r.right).contains(&x)
        })
    }
    fn transition(&self, hwnd: HWND) {
        let target = match (self.dark, self.pressed.get().is_some(), self.over.get()) {
            (false, true, _) => 173,
            (true, true, _) => 194,
            (false, _, true) => 230,
            (true, _, true) => 240,
            (false, _, _) => 191,
            (true, _, _) => 209,
        };
        if self.transition.get().2 != target {
            self.transition
                .set((Instant::now(), self.alpha.get(), target));
            unsafe {
                SetTimer(hwnd, 1, 16, None);
            }
        }
    }
    pub fn message(
        &self,
        hwnd: HWND,
        msg: u32,
        w: WPARAM,
        l: LPARAM,
        clicked: &Cell<usize>,
        open: &Cell<bool>,
    ) -> bool {
        unsafe {
            match msg {
                WM_MOUSEMOVE => {
                    if !self.over.replace(true) {
                        TrackMouseEvent(&mut TRACKMOUSEEVENT {
                            cbSize: size_of::<TRACKMOUSEEVENT>() as u32,
                            dwFlags: TME_LEAVE,
                            hwndTrack: hwnd,
                            dwHoverTime: 0,
                        });
                    }
                }
                WM_MOUSELEAVE => self.over.set(false),
                WM_LBUTTONDOWN => {
                    self.pressed.set(self.hit(l));
                    if self.pressed.get().is_some() {
                        SetCapture(hwnd);
                    }
                }
                WM_LBUTTONUP => {
                    let slot = self.pressed.take();
                    if GetCapture() == hwnd {
                        ReleaseCapture();
                    }
                    if let Some(slot) = slot
                        && Some(slot) == self.hit(l)
                    {
                        clicked.set(slot);
                        open.set(true);
                    }
                }
                WM_CAPTURECHANGED => self.pressed.set(None),
                WM_CANCELMODE => {
                    self.pressed.set(None);
                    if GetCapture() == hwnd {
                        ReleaseCapture();
                    }
                }
                WM_TIMER if w == 1 => {
                    let (start, from, to) = self.transition.get();
                    let elapsed = start.elapsed().as_millis().min(160) as i32;
                    let value = from as i32 + (to as i32 - from as i32) * elapsed / 160;
                    if self.alpha.replace(value as u8) != value as u8 {
                        let mut r = zeroed();
                        if GetWindowRect(hwnd, &mut r) != 0 {
                            self.show(hwnd, Position(r.left, r.top));
                        }
                    }
                    if elapsed == 160 {
                        KillTimer(hwnd, 1);
                    }
                    return true;
                }
                _ => return false,
            }
            self.transition(hwnd);
            true
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn work_area_clamps_edges_and_scales_offsets() {
        let work = RECT {
            left: -1920,
            top: -300,
            right: 0,
            bottom: 780,
        };
        assert_eq!(
            place(Position(-600, 150), 195, 45, work, 144),
            Position(-588, 102)
        );
        assert_eq!(
            place(Position(-2, -299), 195, 45, work, 144),
            Position(-195, -300)
        );
        assert_eq!(
            place(Position(-1928, 800), 195, 45, work, 144),
            Position(-1916, 735)
        );
    }
    #[test]
    fn fractional_dpi_buttons_match_icons_and_skip_gaps() {
        let png = include_bytes!(
            "../../../../../../dotnet/src/Easydict.WinUI/Assets/ServiceIcons/Ollama.scale-200.png"
        );
        for dpi in [96, 120, 144, 168, 192] {
            assert!(Icon::resource(png, 16 * dpi / 96).is_some());
            let strip = Strip::new(
                vec![
                    StripAction {
                        title: "Ollama".into(),
                        icon: Some(png),
                        glyph: '?',
                    },
                    StripAction {
                        title: "Search".into(),
                        icon: None,
                        glyph: '\u{e721}',
                    },
                ],
                false,
                "wen",
                dpi,
            )
            .unwrap();
            assert_eq!((strip.width, strip.height), (97 * dpi / 96, 30 * dpi / 96));
            for i in 0..3 {
                let r = button(i, dpi);
                assert_eq!(strip.hit(r.left as isize), Some(i));
                assert_eq!(strip.hit(r.right as isize - 1), Some(i));
                assert_eq!(strip.hit(r.right as isize), None);
                // The transparent margins must still receive mouse input.
                let mut bm: BITMAP = unsafe { zeroed() };
                assert_ne!(
                    unsafe {
                        GetObjectW(
                            strip.bitmap,
                            size_of::<BITMAP>() as i32,
                            (&mut bm as *mut BITMAP).cast(),
                        )
                    },
                    0
                );
                assert!(!bm.bmBits.is_null());
                let pixels = unsafe {
                    std::slice::from_raw_parts(
                        bm.bmBits.cast::<u8>(),
                        (bm.bmWidthBytes * bm.bmHeight.abs()) as usize,
                    )
                };
                let mut max_alpha = 0;
                for row in pixels.chunks_exact(bm.bmWidthBytes as usize) {
                    for x in r.left..r.right {
                        let alpha = row[x as usize * 4 + 3];
                        assert!(alpha >= 2);
                        max_alpha = max_alpha.max(alpha);
                    }
                }
                assert!(max_alpha > 200, "missing artwork in button {i}");
            }
            assert_eq!(strip.hit((strip.height as isize) << 16), None);
        }
    }
}
