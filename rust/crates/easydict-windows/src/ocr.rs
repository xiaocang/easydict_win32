//! Interactive region capture and local Windows OCR. Run on a dedicated worker.
mod bitmap;
pub mod hover;
mod layout;
mod pdf;
mod selector;
mod snipping;
pub use pdf::PdfReader;
pub use selector::CaptureStop;
pub use snipping::capture_native_until;
use std::{
    cell::Cell,
    mem::{size_of, zeroed},
    ptr::{null, null_mut},
};
use windows::{
    Globalization::Language,
    Graphics::Imaging::SoftwareBitmap,
    Media::Ocr::OcrEngine,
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

pub fn installed_languages() -> Result<Vec<(String, String)>, String> {
    let _runtime = Runtime::start()?;
    let list = OcrEngine::AvailableRecognizerLanguages().map_err(|e| e.to_string())?;
    Ok(list
        .into_iter()
        .filter_map(|lang| {
            let tag = lang.LanguageTag().ok()?.to_string();
            let name = lang
                .DisplayName()
                .map(|s| s.to_string())
                .unwrap_or_else(|_| tag.clone());
            Some((tag, name))
        })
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

// Original scalar implementation for pixel equivalence and timing tests.
#[cfg(test)]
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

// Extremely long strips can produce an empty WinRT result even below its
// dimension limit. Keep a margin around all non-background pixels, ignoring
// the unused alpha channel. Ordinary captures need no scan.
fn trim_strip(r: Region, data: &[u8]) -> Option<(Region, &[u8])> {
    if r.w.max(r.h) < 8 * r.w.min(r.h) {
        return Some((r, data));
    }
    let stride = r.w as usize * 4;
    let background = &data[..3];
    let different = |p: &[u8]| &p[..3] != background;
    let (mut left, mut top, mut right, mut bottom) = (r.w, r.h, 0, 0);
    for (y, row) in data.chunks_exact(stride).enumerate() {
        let mut pixels = row.chunks_exact(4);
        if let Some(x) = pixels.position(different) {
            left = left.min(x as i32);
            let tail = row.chunks_exact(4).rev().position(different).unwrap();
            right = right.max(r.w - tail as i32);
            top = top.min(y as i32);
            bottom = y as i32 + 1;
        }
    }
    if right == 0 {
        return None;
    }
    left = (left - 24).max(0);
    top = (top - 24).max(0);
    let w = (right + 24).min(r.w) - left;
    let h = (bottom + 24).min(r.h) - top;
    Some((
        Region { w, h, ..r },
        &data[top as usize * stride + left as usize * 4..],
    ))
}

fn fit_to_engine(r: Region, max: i32) -> Region {
    let longest = r.w.max(r.h);
    if longest <= max {
        return r;
    }
    let scale = max as f64 / longest as f64;
    let fit = |n| ((n as f64 * scale).round_ties_even() as i32).max(1);
    Region {
        w: fit(r.w),
        h: fit(r.h),
        ..r
    }
}

fn recognize(
    engine: &OcrEngine,
    r: Region,
    data: &[u8],
    max: i32,
) -> windows::core::Result<String> {
    let stride = r.w as usize * 4;
    let Some((r, data)) = trim_strip(r, data) else {
        return Ok(String::new());
    };
    let prepare = |dst| bitmap::prepare_rows(data, stride, r, dst);
    let target = fit_to_engine(r, max);
    let first = recognize_pass(engine, &prepare(target)?)?;
    // A fitted frame already touches the engine limit, so no larger retry fits.
    if target != r {
        return Ok(first.0);
    }
    Ok(refine(engine, r, max, first, prepare))
}

fn refine(
    engine: &OcrEngine,
    r: Region,
    max: i32,
    (first, heights): (String, Vec<f64>),
    prepare: impl FnOnce(Region) -> windows::core::Result<SoftwareBitmap>,
) -> String {
    if let Some(larger) = retry_region(r, max, heights) {
        if let Ok((second, _)) = prepare(larger).and_then(|bitmap| recognize_pass(engine, &bitmap))
        {
            if prefer_retry(&first, &second) {
                return second;
            }
        }
    }
    first
}

fn recognize_pass(
    engine: &OcrEngine,
    bitmap: &SoftwareBitmap,
) -> windows::core::Result<(String, Vec<f64>)> {
    let result = engine.RecognizeAsync(bitmap)?.join()?;
    let rotated = result
        .TextAngle()
        .and_then(|angle| angle.Value())
        .unwrap_or_default()
        .abs()
        > 0.5;
    let mut lines = Vec::new();
    for line in result.Lines()? {
        let mut words = layout::Words::default();
        let mut left = f64::INFINITY;
        let mut top = f64::INFINITY;
        let mut bottom = f64::NEG_INFINITY;
        for word in line.Words()? {
            let rect = word.BoundingRect()?;
            left = left.min(rect.X.into());
            top = top.min(rect.Y.into());
            bottom = bottom.max(f64::from(rect.Y) + f64::from(rect.Height));
            words.push(&word.Text()?, rect.X.into(), rect.Width.into(), rotated);
        }
        let text = words.finish().unwrap_or_else(|| {
            left = 0.;
            top = 0.;
            bottom = 0.;
            String::new()
        });
        lines.push(layout::Line {
            text,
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
    let Some((r, data)) = capture_pixels(8192, on_show)? else {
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
    capture_image_until(&CaptureStop::default())
}

pub fn capture_image_until(stop: &CaptureStop) -> Result<Option<Capture>, String> {
    unsafe {
        SetThreadDpiAwarenessContext(DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2);
    }
    Ok(
        selector::select(8192, stop, |_| {})?.map(|(r, bgra)| Capture {
            width: r.w as u32,
            height: r.h as u32,
            bgra,
        }),
    )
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
            || max == 0
            || image.width > 8192
            || image.height > 8192
            || image.width * image.height > 16_777_216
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
    selector::select(max, &CaptureStop::default(), on_show)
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
            let stop = CaptureStop::default();
            let interrupted = selector::select(4096, &stop, |hwnd| {
                std::thread::scope(|scope| {
                    scope.spawn(|| stop.cancel());
                });
                PostMessageW(hwnd, WM_CLOSE, 0, 0);
            });
            assert!(interrupted.unwrap().is_none());
            assert!(stop.cancelled());
            assert!(
                selector::select(4096, &stop, |_| panic!("cancelled capture reopened"))
                    .unwrap()
                    .is_none()
            );
            let cancel = capture_with("en-US", |hwnd| {
                PostMessageW(hwnd, WM_CLOSE, 0, 0);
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
            // Change the window after the selector appears. OCR must still use
            // the frozen frame, including when double-clicking a detected window.
            let frozen = capture_with("en-US", |hwnd| {
                SetWindowTextW(fixture, windows_sys::w!("CHANGED"));
                UpdateWindow(fixture);
                let pt = ((100 - GetSystemMetrics(SM_XVIRTUALSCREEN))
                    | ((100 - GetSystemMetrics(SM_YVIRTUALSCREEN)) << 16))
                    as isize;
                PostMessageW(hwnd, WM_MOUSEMOVE, 0, pt);
                PostMessageW(hwnd, WM_LBUTTONDOWN, 1, pt);
                PostMessageW(hwnd, WM_LBUTTONUP, 0, pt);
                PostMessageW(hwnd, WM_LBUTTONDBLCLK, 1, pt);
                PostMessageW(hwnd, WM_CLOSE, 0, 0);
            });
            let child = CreateWindowExW(
                0,
                windows_sys::w!("STATIC"),
                windows_sys::w!("INNER"),
                WS_CHILD | WS_VISIBLE,
                10,
                10,
                150,
                40,
                fixture,
                null_mut(),
                GetModuleHandleW(null()),
                null(),
            );
            assert!(!child.is_null());
            let detect = |up: bool| {
                capture_pixels(4096, |hwnd| {
                    let pt = ((100 - GetSystemMetrics(SM_XVIRTUALSCREEN))
                        | ((100 - GetSystemMetrics(SM_YVIRTUALSCREEN)) << 16))
                        as isize;
                    let screen = 100 | (100 << 16);
                    PostMessageW(hwnd, WM_LBUTTONDOWN, 1, pt);
                    PostMessageW(hwnd, WM_MOUSEMOVE, 1, pt + 20);
                    PostMessageW(hwnd, WM_KEYDOWN, VK_ESCAPE as usize, 0);
                    PostMessageW(hwnd, WM_MOUSEWHEEL, (-120i16 as u16 as usize) << 16, screen);
                    if up {
                        PostMessageW(hwnd, WM_MOUSEWHEEL, 120 << 16, screen);
                    }
                    PostMessageW(hwnd, WM_LBUTTONDBLCLK, 1, pt);
                    PostMessageW(hwnd, WM_CLOSE, 0, 0);
                })
            };
            let outer = detect(false);
            let inner = detect(true);
            DestroyWindow(fixture);
            DeleteObject(font);
            assert_eq!(cancel.unwrap(), None);
            assert!(
                frozen
                    .unwrap()
                    .unwrap()
                    .to_uppercase()
                    .replace(' ', "")
                    .contains("HELLOWORLD")
            );
            assert_eq!(
                outer.unwrap().unwrap().0,
                Region {
                    x: 60,
                    y: 60,
                    w: 600,
                    h: 120
                }
            );
            assert_eq!(
                inner.unwrap().unwrap().0,
                Region {
                    x: 70,
                    y: 70,
                    w: 150,
                    h: 40
                }
            );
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
    fn strip_bounds_ignore_alpha_and_preserve_isolated_pixels() {
        for (w, h) in [(1024, 100), (100, 1024)] {
            let r = Region { x: 0, y: 0, w, h };
            let mut bytes = vec![255; (w * h * 4) as usize];
            bytes[3] = 0;
            assert!(trim_strip(r, &bytes).is_none());
            let index = |x: i32, y: i32| ((y * w + x) * 4) as usize;
            bytes[index(50, 50)] = 254;
            let (crop, data) = trim_strip(r, &bytes).unwrap();
            assert_eq!((crop.w, crop.h), (49, 49));
            assert_eq!(data[index(24, 24)], 254);
            bytes[index(0, 1)] = 0;
            bytes[index(w - 1, h - 1)] = 0;
            assert_eq!(trim_strip(r, &bytes).unwrap(), (r, bytes.as_slice()));
        }
    }

    #[test]
    fn fits_wide_and_tall_frames_without_enlarging_or_cropping() {
        let r = Region {
            x: 0,
            y: 0,
            w: 8192,
            h: 1920,
        };
        assert_eq!(
            fit_to_engine(r, 4096),
            Region {
                w: 4096,
                h: 960,
                ..r
            }
        );
        assert_eq!(
            fit_to_engine(Region { w: 1, h: 8192, ..r }, 4096),
            Region { w: 1, h: 4096, ..r }
        );
        assert_eq!(fit_to_engine(r, 8192), r);
        assert_eq!(fit_to_engine(r, 9000), r);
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
        // Place text on the far right to catch any truncation to engine width.
        let wide = 8192usize;
        let mut frame = Capture {
            width: wide as u32,
            height: image.height,
            bgra: vec![255; wide * r.h as usize * 4],
        };
        for (dst, src) in frame
            .bgra
            .chunks_exact_mut(wide * 4)
            .zip(image.bgra.chunks_exact(r.w as usize * 4))
        {
            dst[(wide - r.w as usize) * 4..].copy_from_slice(src);
        }
        let result = session.recognize(&frame).unwrap();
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
