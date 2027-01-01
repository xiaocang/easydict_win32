use super::*;

// A selected bitmap must be restored before it can be freed.
struct Surface {
    dc: HDC,
    bitmap: HBITMAP,
    old: HGDIOBJ,
}
impl Surface {
    fn new(screen: HDC, r: Region) -> Result<Self, String> {
        unsafe {
            let dc = CreateCompatibleDC(screen);
            if dc.is_null() {
                return Err("无法创建截图画布".into());
            }
            let bitmap = CreateCompatibleBitmap(screen, r.w, r.h);
            let old = if bitmap.is_null() {
                null_mut()
            } else {
                SelectObject(dc, bitmap)
            };
            if old.is_null() {
                DeleteDC(dc);
                if !bitmap.is_null() {
                    DeleteObject(bitmap);
                }
                return Err("无法分配桌面截图，请检查可用内存".into());
            }
            Ok(Self { dc, bitmap, old })
        }
    }
}
impl Drop for Surface {
    fn drop(&mut self) {
        unsafe {
            SelectObject(self.dc, self.old);
            DeleteObject(self.bitmap);
            DeleteDC(self.dc);
        }
    }
}

pub(super) struct Frame {
    source: Surface,
    buffer: Surface,
    tips: Tips,
}
impl Frame {
    pub(super) fn capture(r: Region) -> Result<Self, String> {
        // Bound the combined frozen desktop and double buffer to 512 MiB at 32 bpp.
        if r.w < 11 || r.h < 11 || i64::from(r.w) * i64::from(r.h) > 67_108_864 {
            return Err("虚拟桌面尺寸超出截图范围".into());
        }
        unsafe {
            let screen = GetDC(null_mut());
            if screen.is_null() {
                return Err("无法读取桌面".into());
            }
            let result = (|| {
                let source = Surface::new(screen, r)?;
                if BitBlt(
                    source.dc,
                    0,
                    0,
                    r.w,
                    r.h,
                    screen,
                    r.x,
                    r.y,
                    SRCCOPY | CAPTUREBLT,
                ) == 0
                {
                    return Err("截图失败".into());
                }
                let buffer = Surface::new(screen, r)?;
                Ok(Self {
                    source,
                    buffer,
                    tips: Tips::new(r),
                })
            })();
            ReleaseDC(null_mut(), screen);
            result
        }
    }

    pub(super) fn crop(&self, r: Region) -> Result<Vec<u8>, String> {
        pixels(r, |dc, _| unsafe {
            BitBlt(dc, 0, 0, r.w, r.h, self.source.dc, r.x, r.y, SRCCOPY) != 0
        })
    }

    pub(super) fn paint(&self, out: HDC, dirty: RECT, desktop: Region, d: Drag) {
        let dc = self.buffer.dc;
        let src = self.source.dc;
        let (x, y, w, h) = (
            dirty.left,
            dirty.top,
            dirty.right - dirty.left,
            dirty.bottom - dirty.top,
        );
        if w <= 0 || h <= 0 {
            return;
        }
        unsafe {
            let save = SaveDC(dc);
            IntersectClipRect(dc, x, y, x + w, y + h);
            let area = Region { x, y, w, h };
            if !d.highlight.is_some_and(|r| r.intersect(area) == Some(area)) {
                FillRect(dc, &dirty, GetStockObject(BLACK_BRUSH));
                if GdiAlphaBlend(
                    dc,
                    x,
                    y,
                    w,
                    h,
                    src,
                    x,
                    y,
                    w,
                    h,
                    BLENDFUNCTION {
                        BlendOp: 0,
                        BlendFlags: 0,
                        SourceConstantAlpha: 160,
                        AlphaFormat: 0,
                    },
                ) == 0
                {
                    BitBlt(dc, x, y, w, h, src, x, y, SRCCOPY);
                }
            }
            SetBkMode(dc, TRANSPARENT as i32);
            SetTextColor(dc, 0xffffff);
            SelectObject(dc, GetStockObject(DEFAULT_GUI_FONT));
            let brush = GetStockObject(DC_BRUSH);
            if let Some(r) = d.highlight {
                BitBlt(dc, r.x, r.y, r.w, r.h, src, r.x, r.y, SRCCOPY);
                SetDCBrushColor(dc, 0xff9910);
                FrameRect(dc, &r.rect(), brush);
                if r.w > 3 && r.h > 3 {
                    FrameRect(
                        dc,
                        &Region {
                            x: r.x + 1,
                            y: r.y + 1,
                            w: r.w - 2,
                            h: r.h - 2,
                        }
                        .rect(),
                        brush,
                    );
                }
                if d.moving() {
                    let label = label_box(r, desktop);
                    FillRect(dc, &label.rect(), brush);
                    text(dc, label.x + 5, label.y + 3, &format!("{} × {}", r.w, r.h));
                }
            }
            let panel = panel(desktop, d.cursor);
            let (mx, my) = (panel.x + 2, panel.y + 2);
            let (cx, cy) = d.cursor;
            SetDCBrushColor(dc, 0x303030);
            FillRect(dc, &panel.rect(), brush);
            let sx = (cx - 5).clamp(0, desktop.w - 11);
            let sy = (cy - 5).clamp(0, desktop.h - 11);
            SetStretchBltMode(dc, COLORONCOLOR);
            StretchBlt(dc, mx, my, 88, 88, src, sx, sy, 11, 11, SRCCOPY);
            let (px, py) = (mx + (cx - sx) * 8 + 4, my + (cy - sy) * 8 + 4);
            SetDCBrushColor(dc, 0xff9910);
            for r in [
                Region {
                    x: px - 8,
                    y: py,
                    w: 17,
                    h: 1,
                },
                Region {
                    x: px,
                    y: py - 8,
                    w: 1,
                    h: 17,
                },
            ] {
                FillRect(dc, &r.rect(), brush);
            }
            text(
                dc,
                mx + 2,
                my + 89,
                &format!("{}, {}", cx + desktop.x, cy + desktop.y),
            );
            let color = GetPixel(src, cx, cy);
            SetDCBrushColor(dc, color);
            FillRect(
                dc,
                &Region {
                    x: mx + 3,
                    y: my + 107,
                    w: 12,
                    h: 12,
                }
                .rect(),
                brush,
            );
            text(
                dc,
                mx + 19,
                my + 104,
                &format!(
                    "#{:02X}{:02X}{:02X}",
                    color & 255,
                    (color >> 8) & 255,
                    (color >> 16) & 255
                ),
            );
            self.tips.draw(dc, area, d.moving());
            RestoreDC(dc, save);
            BitBlt(out, x, y, w, h, dc, x, y, SRCCOPY);
        }
    }
}

fn text(dc: HDC, x: i32, y: i32, s: &str) {
    let wide: Vec<u16> = s.encode_utf16().collect();
    unsafe {
        TextOutW(dc, x, y, wide.as_ptr(), wide.len() as i32);
    }
}
fn panel(desktop: Region, (cx, cy): Point) -> Region {
    let (w, h) = (92, 124);
    let x = if cx + 20 + w <= desktop.w {
        cx + 20
    } else {
        (cx - w - 20).max(0)
    };
    let y = if cy + 20 + h <= desktop.h {
        cy + 20
    } else {
        (cy - h - 20).max(0)
    };
    Region { x, y, w, h }
}
fn label_box(r: Region, desktop: Region) -> Region {
    Region {
        x: r.x.min((desktop.w - 110).max(0)),
        y: if r.y >= 22 { r.y - 22 } else { r.y },
        w: 110,
        h: 22,
    }
}

// The common mouse-move path only repaints two magnifier-sized rectangles.
pub(super) fn invalidate(hwnd: HWND, scene: &Scene, old: Drag, new: Drag) {
    let desktop = scene.desktop;
    if old.moving() != new.moving() {
        unsafe {
            InvalidateRect(hwnd, &scene.frame.tips.area.rect(), 0);
        }
    }
    if old.cursor == new.cursor && old.highlight == new.highlight && old.moving() == new.moving() {
        return;
    }
    unsafe {
        for d in [old, new] {
            InvalidateRect(hwnd, &panel(desktop, d.cursor).rect(), 0);
            if old.highlight != new.highlight || old.moving() != new.moving() {
                if let Some(r) = d.highlight {
                    InvalidateRect(hwnd, &r.rect(), 0);
                    InvalidateRect(hwnd, &label_box(r, desktop).rect(), 0);
                }
            }
        }
    }
}

struct Tips {
    font: HFONT,
    area: Region,
    labels: [Vec<u16>; 2],
}
impl Tips {
    fn new(desktop: Region) -> Self {
        unsafe {
            let dpi = GetDpiForSystem().max(96) as i32;
            let font = CreateFontW(
                -14 * dpi / 72,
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
                4,
                0,
                windows_sys::w!("Segoe UI"),
            );
            let width = GetSystemMetrics(SM_CXSCREEN);
            let w = (570 * dpi / 96).min(width);
            let area = Region {
                x: (width - w) / 2 - desktop.x,
                y: 20 - desktop.y,
                w,
                h: 28 * dpi / 96 + 16,
            };
            let labels = [
                "拖动选择区域  |  双击选择窗口  |  滚轮切换窗口  |  Esc 退出",
                "右键或 Esc 取消",
            ]
            .map(|s| s.encode_utf16().collect());
            Self { font, area, labels }
        }
    }
    fn draw(&self, dc: HDC, dirty: Region, selecting: bool) {
        if self.area.intersect(dirty).is_none() {
            return;
        }
        unsafe {
            if !self.font.is_null() {
                SelectObject(dc, self.font);
            }
            let label = &self.labels[selecting as usize];
            let mut size = zeroed();
            GetTextExtentPoint32W(dc, label.as_ptr(), label.len() as i32, &mut size);
            let mut r = self.area.rect();
            let pad = ((self.area.w - size.cx - 32) / 2).max(0);
            r.left += pad;
            r.right -= pad;
            SetDCBrushColor(dc, 0x303030);
            FillRect(dc, &r, GetStockObject(DC_BRUSH));
            DrawTextW(
                dc,
                label.as_ptr(),
                label.len() as i32,
                &mut r,
                DT_CENTER | DT_VCENTER | DT_SINGLELINE | DT_NOPREFIX,
            );
        }
    }
}
impl Drop for Tips {
    fn drop(&mut self) {
        if !self.font.is_null() {
            unsafe {
                DeleteObject(self.font);
            }
        }
    }
}
