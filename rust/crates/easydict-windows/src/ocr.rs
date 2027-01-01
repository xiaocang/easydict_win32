//! Interactive region capture and local Windows OCR. Run on a dedicated worker.
pub mod hover;
mod layout;
mod pdf;
pub use pdf::PdfReader;
use std::{
    cell::Cell,
    mem::{size_of, zeroed},
    ptr::{null, null_mut},
};
use windows::{
    Globalization::Language,
    Graphics::Imaging::{BitmapPixelFormat, SoftwareBitmap},
    Media::Ocr::OcrEngine,
    Storage::Streams::DataWriter,
    Win32::System::WinRT::{RO_INIT_MULTITHREADED, RoInitialize, RoUninitialize},
    core::HSTRING,
};
use windows_sys::Win32::{
    Foundation::{HWND, LPARAM, LRESULT, RECT, WPARAM},
    Graphics::{Dwm::DwmFlush, Gdi::*},
    System::LibraryLoader::GetModuleHandleW,
    UI::{
        HiDpi::*,
        Input::KeyboardAndMouse::{SetCapture, VK_ESCAPE},
        WindowsAndMessaging::*,
    },
};

type Point = (i32, i32);
#[derive(Clone, Copy, Debug, PartialEq)]
struct Region {
    x: i32,
    y: i32,
    w: i32,
    h: i32,
}

fn region(a: Point, b: Point) -> Option<Region> {
    let w = (a.0 - b.0).abs();
    let h = (a.1 - b.1).abs();
    (w >= 3 && h >= 3).then_some(Region {
        x: a.0.min(b.0),
        y: a.1.min(b.1),
        w,
        h,
    })
}

#[derive(Default, Clone, Copy)]
struct Drag {
    start: Option<Point>,
    end: Point,
    done: bool,
    selected: Option<Region>,
}
thread_local! {static DRAG:Cell<Drag> = Cell::default();}

unsafe extern "system" fn overlay(hwnd: HWND, msg: u32, w: WPARAM, l: LPARAM) -> LRESULT {
    let mut d = DRAG.get();
    let point = (l as i16 as i32, (l >> 16) as i16 as i32);
    unsafe {
        match msg {
            WM_LBUTTONDOWN => {
                SetCapture(hwnd);
                d.start = Some(point);
                d.end = point;
            }
            WM_MOUSEMOVE if d.start.is_some() => {
                d.end = point;
                InvalidateRect(hwnd, null(), 0);
            }
            WM_LBUTTONUP if d.start.is_some() => {
                d.selected = d.start.and_then(|a| region(a, point));
                d.done = true;
            }
            WM_KEYDOWN if w == VK_ESCAPE as usize => d.done = true,
            WM_RBUTTONDOWN | WM_CLOSE | WM_KILLFOCUS | WM_CANCELMODE | WM_CAPTURECHANGED => {
                d.done = true
            }
            WM_PAINT => {
                let mut ps = zeroed();
                let dc = BeginPaint(hwnd, &mut ps);
                FillRect(dc, &ps.rcPaint, GetStockObject(BLACK_BRUSH));
                if let Some(r) = d.start.and_then(|a| region(a, d.end)) {
                    let rect = RECT {
                        left: r.x,
                        top: r.y,
                        right: r.x + r.w,
                        bottom: r.y + r.h,
                    };
                    FillRect(dc, &rect, GetStockObject(WHITE_BRUSH));
                }
                EndPaint(hwnd, &ps);
                return 0;
            }
            _ => return DefWindowProcW(hwnd, msg, w, l),
        }
    }
    if d.done {
        // Synchronous focus changes can arrive inside GetMessage.
        unsafe {
            PostMessageW(hwnd, WM_NULL, 0, 0);
        }
    }
    DRAG.set(d);
    0
}

fn select(on_show: impl FnOnce(HWND)) -> Result<Option<Region>, String> {
    unsafe {
        DRAG.set(Drag::default());
        let class = windows_sys::w!("EasydictRustOcrSelector");
        let instance = GetModuleHandleW(null());
        let wc = WNDCLASSW {
            lpfnWndProc: Some(overlay),
            hInstance: instance,
            lpszClassName: class,
            hCursor: LoadCursorW(null_mut(), IDC_CROSS),
            ..zeroed()
        };
        if RegisterClassW(&wc) == 0 {
            return Err(std::io::Error::last_os_error().to_string());
        }
        let x = GetSystemMetrics(SM_XVIRTUALSCREEN);
        let y = GetSystemMetrics(SM_YVIRTUALSCREEN);
        let hwnd = CreateWindowExW(
            WS_EX_TOPMOST | WS_EX_TOOLWINDOW | WS_EX_LAYERED,
            class,
            class,
            WS_POPUP,
            x,
            y,
            GetSystemMetrics(SM_CXVIRTUALSCREEN),
            GetSystemMetrics(SM_CYVIRTUALSCREEN),
            null_mut(),
            null_mut(),
            instance,
            null(),
        );
        let result = (|| {
            if hwnd.is_null() || SetLayeredWindowAttributes(hwnd, 0, 88, LWA_ALPHA) == 0 {
                return Err(std::io::Error::last_os_error().to_string());
            }
            ShowWindow(hwnd, SW_SHOW);
            SetForegroundWindow(hwnd);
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
            Ok(DRAG.get().selected.map(|r| Region {
                x: x + r.x,
                y: y + r.y,
                ..r
            }))
        })();
        if !hwnd.is_null() {
            DestroyWindow(hwnd);
        }
        UnregisterClassW(class, instance);
        DwmFlush();
        result
    }
}

// Top-down 32-bit DIB. Copy before releasing the selected bitmap and both DCs.
fn pixels(r: Region, paint: impl FnOnce(HDC, HDC) -> bool) -> Result<Vec<u8>, String> {
    unsafe {
        let screen = GetDC(null_mut());
        if screen.is_null() {
            return Err("无法读取桌面".into());
        }
        let dc = CreateCompatibleDC(screen);
        let mut info: BITMAPINFO = zeroed();
        info.bmiHeader.biSize = size_of::<BITMAPINFOHEADER>() as u32;
        info.bmiHeader.biWidth = r.w;
        info.bmiHeader.biHeight = -r.h;
        info.bmiHeader.biPlanes = 1;
        info.bmiHeader.biBitCount = 32;
        let mut bits = null_mut();
        let bitmap = CreateDIBSection(screen, &info, DIB_RGB_COLORS, &mut bits, null_mut(), 0);
        let result = (|| {
            if dc.is_null() || bitmap.is_null() || bits.is_null() {
                return Err("无法创建截图缓冲区".into());
            }
            let previous = SelectObject(dc, bitmap);
            if previous.is_null() {
                return Err("无法选择截图缓冲区".into());
            }
            let ok = paint(dc, screen) && GdiFlush() != 0;
            SelectObject(dc, previous);
            if !ok {
                return Err("截图失败".into());
            }
            let mut bytes =
                std::slice::from_raw_parts(bits.cast::<u8>(), r.w as usize * r.h as usize * 4)
                    .to_vec();
            for pixel in bytes.chunks_exact_mut(4) {
                pixel[3] = 255;
            }
            Ok(bytes)
        })();
        if !dc.is_null() {
            DeleteDC(dc);
        }
        if !bitmap.is_null() {
            DeleteObject(bitmap);
        }
        ReleaseDC(null_mut(), screen);
        result
    }
}

// RoUninitialize must run on the thread that called RoInitialize.
struct Runtime(std::marker::PhantomData<std::rc::Rc<()>>);
impl Runtime {
    fn start() -> Result<Self, String> {
        // Keep the MTA alive between short-lived workers. WinRT activation
        // factories cached by windows-rs can outlive the first OCR request.
        static MTA: std::sync::OnceLock<Result<(), String>> = std::sync::OnceLock::new();
        MTA.get_or_init(|| {
            unsafe { windows::Win32::System::Com::CoIncrementMTAUsage() }
                .map(|_| ())
                .map_err(|e| e.to_string())
        })
        .clone()?;
        unsafe { RoInitialize(RO_INIT_MULTITHREADED) }.map_err(|e| e.to_string())?;
        Ok(Self(std::marker::PhantomData))
    }
}
impl Drop for Runtime {
    fn drop(&mut self) {
        unsafe { RoUninitialize() }
    }
}

pub fn installed_languages() -> Result<Vec<String>, String> {
    let _runtime = Runtime::start()?;
    let list = OcrEngine::AvailableRecognizerLanguages().map_err(|e| e.to_string())?;
    Ok(list
        .into_iter()
        .filter_map(|lang| lang.LanguageTag().ok().map(|s| s.to_string()))
        .collect())
}

fn engine(tag: &str) -> Result<OcrEngine, String> {
    let tag = tag.trim();
    if !tag.is_empty() && !tag.eq_ignore_ascii_case("auto") {
        if let Ok(engine) = Language::CreateLanguage(&HSTRING::from(tag))
            .and_then(|lang| OcrEngine::TryCreateFromLanguage(&lang))
        {
            return Ok(engine);
        }
    }
    OcrEngine::TryCreateFromUserProfileLanguages()
        .map_err(|_| "未找到 OCR 引擎，请在 Windows 语言设置中安装文字识别功能".into())
}

fn retry_region(r: Region, max: i32, mut heights: Vec<f64>) -> Option<Region> {
    if r.w <= 0 || r.h <= 0 || max <= 0 {
        return None;
    }
    heights.retain(|h| h.is_finite() && *h > 0.);
    heights.sort_unstable_by(f64::total_cmp);
    let n = heights.len();
    let desired = if n == 0 {
        2.0
    } else {
        let median = (heights[(n - 1) / 2] + heights[n / 2]) / 2.;
        if median >= 26. {
            return None;
        }
        (40. / median).min(4.)
    };
    let scale = desired
        .min(max as f64 / r.w.max(r.h) as f64)
        .min((16_000_000. / (r.w as f64 * r.h as f64)).sqrt());
    if scale < 1.25 {
        return None;
    }
    let w = (r.w as f64 * scale).round_ties_even() as i32;
    let h = (r.h as f64 * scale).round_ties_even() as i32;
    Some(Region { x: 0, y: 0, w, h })
}

// Bilinear BGRA sampling at pixel centres, matching OcrImageScaling.ScaleBgra.
fn upscale(bytes: &[u8], src: Region, dst: Region) -> Vec<u8> {
    fn samples(from: i32, to: i32) -> Vec<(usize, usize, f64)> {
        let ratio = from as f64 / to as f64;
        (0..to)
            .map(|i| {
                let pos = ((i as f64 + 0.5) * ratio - 0.5).clamp(0., (from - 1) as f64);
                let a = pos as usize;
                (a, (a + 1).min(from as usize - 1), pos.fract())
            })
            .collect()
    }
    let xs = samples(src.w, dst.w);
    let mut out = Vec::with_capacity(dst.w as usize * dst.h as usize * 4);
    let row = src.w as usize * 4;
    for (y0, y1, fy) in samples(src.h, dst.h) {
        for &(x0, x1, fx) in &xs {
            for c in 0..4 {
                let interpolate = |y| {
                    bytes[y * row + x0 * 4 + c] as f64 * (1. - fx)
                        + bytes[y * row + x1 * 4 + c] as f64 * fx
                };
                out.push(
                    (interpolate(y0) * (1. - fy) + interpolate(y1) * fy).round_ties_even() as u8,
                );
            }
        }
    }
    out
}

fn prefer_retry(original: &str, retry: &str) -> bool {
    let score = |s: &str| {
        s.chars()
            .filter(|c| !c.is_whitespace())
            .map(char::len_utf16)
            .sum::<usize>()
    };
    score(retry) > score(original)
}

fn recognize(
    engine: &OcrEngine,
    r: Region,
    data: &[u8],
    max: i32,
) -> windows::core::Result<String> {
    let (first, heights) = recognize_pass(engine, r, data)?;
    if let Some(larger) = retry_region(r, max, heights) {
        if let Ok((second, _)) = recognize_pass(engine, larger, &upscale(data, r, larger)) {
            if prefer_retry(&first, &second) {
                return Ok(second);
            }
        }
    }
    Ok(first)
}

fn recognize_words(
    engine: &OcrEngine,
    r: Region,
    data: &[u8],
) -> windows::core::Result<windows::Media::Ocr::OcrResult> {
    let writer = DataWriter::new()?;
    writer.WriteBytes(data)?;
    let bitmap = SoftwareBitmap::CreateCopyFromBuffer(
        &writer.DetachBuffer()?,
        BitmapPixelFormat::Bgra8,
        r.w,
        r.h,
    )?;
    engine.RecognizeAsync(&bitmap)?.join()
}

fn recognize_pass(
    engine: &OcrEngine,
    r: Region,
    data: &[u8],
) -> windows::core::Result<(String, Vec<f64>)> {
    let result = recognize_words(engine, r, data)?;
    let rotated = result
        .TextAngle()
        .and_then(|angle| angle.Value())
        .unwrap_or_default()
        .abs()
        > 0.5;
    let mut lines = Vec::new();
    for line in result.Lines()? {
        let mut words = Vec::new();
        let mut left = f64::INFINITY;
        let mut top = f64::INFINITY;
        let mut bottom = f64::NEG_INFINITY;
        for word in line.Words()? {
            let rect = word.BoundingRect()?;
            left = left.min(rect.X.into());
            top = top.min(rect.Y.into());
            bottom = bottom.max(f64::from(rect.Y) + f64::from(rect.Height));
            words.push(layout::Word {
                text: word.Text()?.to_string(),
                x: rect.X.into(),
                width: rect.Width.into(),
            });
        }
        if words.is_empty() {
            left = 0.;
            top = 0.;
            bottom = 0.;
        }
        lines.push(layout::Line {
            text: layout::merge_words(&words, rotated),
            x: left,
            y: top,
            height: bottom - top,
        });
    }
    let heights = lines.iter().map(|line| line.height).collect();
    Ok((layout::merge_lines(lines), heights))
}

/// None means the user cancelled. Empty recognition never starts translation.
pub fn capture_and_recognize(tag: &str) -> Result<Option<String>, String> {
    capture_with(tag, |_| {})
}

fn capture_with(tag: &str, on_show: impl FnOnce(HWND)) -> Result<Option<String>, String> {
    let _runtime = Runtime::start()?;
    let engine = engine(tag)?;
    let max = OcrEngine::MaxImageDimension().map_err(|e| e.to_string())? as i32;
    let Some((r, data)) = capture_pixels(max, on_show)? else {
        return Ok(None);
    };
    let text = recognize(&engine, r, &data, max).map_err(|e| e.to_string())?;
    if text.trim().is_empty() {
        return Err("未识别到文字，请重新框选".into());
    }
    Ok(Some(text))
}

/// Capture a selected region as opaque, top-down BGRA without requiring a Windows OCR language.
pub fn capture_image() -> Result<Option<Capture>, String> {
    Ok(capture_pixels(8192, |_| {})?.map(|(r, bgra)| Capture {
        width: r.w as u32,
        height: r.h as u32,
        bgra,
    }))
}
pub struct Capture {
    pub width: u32,
    pub height: u32,
    pub bgra: Vec<u8>,
}

/// Reuse the selected pixels when an alternative local model fails.
pub fn recognize_image(image: &Capture, tag: &str) -> Result<String, String> {
    RecognitionSession::new(tag)?.recognize(image)
}

/// Single-threaded recognizer. Only the engine survives between frames.
/// Field order releases the WinRT object before its apartment guard.
pub struct RecognitionSession {
    engine: OcrEngine,
    max: u32,
    _runtime: Runtime,
}

impl RecognitionSession {
    pub fn new(tag: &str) -> Result<Self, String> {
        let runtime = Runtime::start()?;
        Ok(Self {
            engine: engine(tag)?,
            max: OcrEngine::MaxImageDimension().map_err(|e| e.to_string())?,
            _runtime: runtime,
        })
    }
    pub fn recognize(&self, image: &Capture) -> Result<String, String> {
        let max = self.max;
        if image.width == 0
            || image.height == 0
            || image.width > max
            || image.height > max
            || image.bgra.len() != image.width as usize * image.height as usize * 4
        {
            return Err("图像尺寸不适用于 Windows OCR".into());
        }
        let r = Region {
            x: 0,
            y: 0,
            w: image.width as i32,
            h: image.height as i32,
        };
        recognize(&self.engine, r, &image.bgra, max as i32).map_err(|e| e.to_string())
    }
}

fn capture_pixels(
    max: i32,
    on_show: impl FnOnce(HWND),
) -> Result<Option<(Region, Vec<u8>)>, String> {
    unsafe {
        SetThreadDpiAwarenessContext(DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2);
    }
    let Some(r) = select(on_show)? else {
        return Ok(None);
    };
    if r.w > max || r.h > max {
        return Err(format!("选区过大，请将宽高限制在 {max} 像素内"));
    }
    if i64::from(r.w) * i64::from(r.h) > 16_777_216 {
        return Err("选区超过 1600 万像素，请缩小选区".into());
    }
    let data = pixels(r, |dc, screen| unsafe {
        BitBlt(dc, 0, 0, r.w, r.h, screen, r.x, r.y, SRCCOPY | CAPTUREBLT) != 0
    })?;
    Ok(Some((r, data)))
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    #[ignore = "shows a temporary test window and requires English OCR"]
    fn desktop_region_and_cancel() {
        const SS_CENTER: u32 = 1;
        const SS_CENTERIMAGE: u32 = 0x200;
        unsafe {
            SetThreadDpiAwarenessContext(DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2);
            let fixture = CreateWindowExW(
                WS_EX_TOPMOST | WS_EX_TOOLWINDOW,
                windows_sys::w!("STATIC"),
                windows_sys::w!("HELLO WORLD"),
                WS_POPUP | WS_VISIBLE | SS_CENTER | SS_CENTERIMAGE,
                60,
                60,
                600,
                120,
                null_mut(),
                null_mut(),
                GetModuleHandleW(null()),
                null(),
            );
            assert!(!fixture.is_null());
            let font = CreateFontW(
                54,
                0,
                0,
                0,
                400,
                0,
                0,
                0,
                0,
                0,
                0,
                0,
                0,
                windows_sys::w!("Arial"),
            );
            SendMessageW(fixture, WM_SETFONT, font as usize, 1);
            UpdateWindow(fixture);
            DwmFlush();
            let cancel = capture_with("en-US", |hwnd| {
                PostMessageW(hwnd, WM_KEYDOWN, VK_ESCAPE as usize, 0);
            });
            let reading = capture_with("en-US", |hwnd| {
                let point = |x: i32, y: i32| {
                    ((x - GetSystemMetrics(SM_XVIRTUALSCREEN))
                        | ((y - GetSystemMetrics(SM_YVIRTUALSCREEN)) << 16))
                        as isize
                };
                PostMessageW(hwnd, WM_LBUTTONDOWN, 1, point(658, 178));
                PostMessageW(hwnd, WM_MOUSEMOVE, 1, point(62, 62));
                PostMessageW(hwnd, WM_LBUTTONUP, 0, point(62, 62));
            });
            DestroyWindow(fixture);
            DeleteObject(font);
            assert_eq!(cancel.unwrap(), None);
            let text = reading.unwrap().unwrap();
            assert!(text.to_uppercase().replace(' ', "").contains("HELLOWORLD"));
        }
    }

    #[test]
    fn retry_follows_median_engine_and_memory_limits() {
        let r = Region {
            x: 0,
            y: 0,
            w: 100,
            h: 50,
        };
        assert_eq!(retry_region(r, 4096, vec![0., -1.]).unwrap().w, 200);
        assert_eq!(retry_region(r, 4096, vec![3.]).unwrap().w, 400);
        assert_eq!(retry_region(r, 4096, vec![30., 10.]).unwrap().w, 200);
        assert_eq!(retry_region(r, 4096, vec![1., 26., 27.]), None);
        assert_eq!(retry_region(r, 124, vec![]), None);
        assert_eq!(retry_region(r, 125, vec![]).unwrap().w, 125);
        let big = Region {
            w: 2500,
            h: 2500,
            ..r
        };
        assert_eq!(retry_region(big, 8000, vec![]).unwrap().w, 4000);
        assert!(prefer_retry("a b", "abc"));
        assert!(!prefer_retry("ab", "a  b\n"));
    }

    #[test]
    fn resampling_clamps_edges_and_interpolates_channels() {
        let r = Region {
            x: 0,
            y: 0,
            w: 2,
            h: 1,
        };
        let out = upscale(
            &[0, 40, 80, 255, 100, 80, 0, 255],
            r,
            Region { w: 4, h: 2, ..r },
        );
        assert_eq!(
            &out[..16],
            &[
                0, 40, 80, 255, 25, 50, 60, 255, 75, 70, 20, 255, 100, 80, 0, 255
            ]
        );
        assert_eq!(out[..16], out[16..]);
    }

    #[test]
    fn reverse_drag_and_negative_origin() {
        assert_eq!(
            region((50, 60), (-30, 10)),
            Some(Region {
                x: -30,
                y: 10,
                w: 80,
                h: 50
            })
        );
        assert_eq!(region((0, 0), (2, 60)), None);
        assert_eq!(region((1, 1), (1, 1)), None);
    }

    #[test]
    #[ignore = "requires Windows English OCR language pack and a desktop"]
    fn recognizes_generated_text() {
        let session = RecognitionSession::new("en-US").unwrap();
        let r = Region {
            x: 0,
            y: 0,
            w: 600,
            h: 120,
        };
        let data = pixels(r, |dc, _| unsafe {
            PatBlt(dc, 0, 0, r.w, r.h, WHITENESS);
            let font = CreateFontW(
                54,
                0,
                0,
                0,
                400,
                0,
                0,
                0,
                0,
                0,
                0,
                0,
                0,
                windows_sys::w!("Arial"),
            );
            let old = SelectObject(dc, font);
            let text: Vec<u16> = "HELLO WORLD".encode_utf16().collect();
            let ok = TextOutW(dc, 20, 20, text.as_ptr(), text.len() as i32);
            SelectObject(dc, old);
            DeleteObject(font);
            ok != 0
        })
        .unwrap();
        let mut image = Capture {
            width: r.w as u32,
            height: r.h as u32,
            bgra: data,
        };
        let result = session.recognize(&image).unwrap();
        assert!(
            result
                .to_uppercase()
                .replace(' ', "")
                .contains("HELLOWORLD"),
            "{result}"
        );
        image.bgra.fill(255);
        assert!(session.recognize(&image).unwrap().trim().is_empty());
        image.bgra.pop();
        assert!(session.recognize(&image).is_err());
    }
}
