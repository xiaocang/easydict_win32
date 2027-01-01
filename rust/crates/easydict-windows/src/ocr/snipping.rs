//! Native ms-screenclip capture. Read only a new bitmap from this snip.
mod dib;
use super::{Capture, CaptureStop};
use std::{
    mem::size_of,
    ptr::{null, null_mut},
    time::{Duration, Instant},
};
use windows_sys::Win32::{
    Foundation::HWND,
    Graphics::Gdi::*,
    System::DataExchange::*,
    UI::{
        Input::KeyboardAndMouse::{GetAsyncKeyState, VK_ESCAPE, VK_RBUTTON},
        Shell::ShellExecuteW,
        WindowsAndMessaging::{GetForegroundWindow, GetWindowThreadProcessId, SW_SHOWNORMAL},
    },
};

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
enum Source {
    Snipping,
    Proxy,
    Other,
    Unknown,
}

fn classify(path: &str, win: &str, programs: &str) -> Source {
    let path = path.to_ascii_lowercase();
    let Some((dir, name)) = path.rsplit_once('\\') else {
        return Source::Other;
    };
    let system = format!("{}\\system32", win.to_ascii_lowercase());
    if dir == system && name == "svchost.exe" {
        return Source::Proxy;
    }
    let system_apps = format!("{}\\systemapps\\", win.to_ascii_lowercase());
    let apps = format!(
        "{}\\windowsapps\\microsoft.screensketch_",
        programs.to_ascii_lowercase()
    );
    if (dir == system || dir.starts_with(&system_apps) || dir.starts_with(&apps))
        && matches!(
            name,
            "snippingtool.exe" | "screenclippinghost.exe" | "screensketch.exe"
        )
    {
        Source::Snipping
    } else {
        Source::Other
    }
}

fn source(window: HWND) -> Source {
    if window.is_null() {
        return Source::Unknown;
    }
    let mut pid = 0;
    unsafe {
        GetWindowThreadProcessId(window, &mut pid);
    }
    let Some(path) = crate::selection::process_image_path(pid) else {
        return Source::Unknown;
    };
    classify(
        &path,
        &std::env::var("SystemRoot").unwrap_or_default(),
        &std::env::var("ProgramFiles").unwrap_or_default(),
    )
}

#[derive(Default)]
struct Session {
    seen: bool,
    closed: bool,
    last: u32,
    proxy_sequence: Option<u32>,
}

#[derive(Debug, PartialEq, Eq)]
enum Action {
    Wait,
    Read,
    Cancel,
}
impl Session {
    fn observe(&mut self, front: Source, owner: Source, seq: u32) -> Action {
        let closing = self.seen && !self.closed && matches!(front, Source::Other | Source::Proxy);
        self.closed |= closing;
        self.seen |= front == Source::Snipping || owner == Source::Snipping;
        let changed = self.last != seq;
        if changed {
            self.last = seq;
            self.proxy_sequence =
                (closing || (!self.closed && front == Source::Snipping)).then_some(seq);
        }
        if owner == Source::Snipping || (owner == Source::Proxy && self.proxy_sequence == Some(seq))
        {
            Action::Read
        } else if self.closed && changed {
            Action::Cancel
        } else {
            Action::Wait
        }
    }
}

fn keys() -> [bool; 2] {
    [VK_ESCAPE, VK_RBUTTON].map(|k| unsafe { GetAsyncKeyState(k as i32) < 0 })
}

pub fn capture_native_until(stop: &CaptureStop) -> Result<Option<Capture>, String> {
    if stop.cancelled() {
        return Ok(None);
    }
    let baseline = unsafe { GetClipboardSequenceNumber() };
    let mut session = Session {
        last: baseline,
        ..Default::default()
    };
    let mut down = keys();
    let launched = unsafe {
        ShellExecuteW(
            null_mut(),
            null(),
            windows_sys::w!("ms-screenclip:"),
            null(),
            null(),
            SW_SHOWNORMAL,
        )
    };
    if launched as isize <= 32 {
        return Err("无法启动 Windows 截图工具，请检查安装或关闭系统截图选项".into());
    }
    let start = Instant::now();
    let mut closed = None;
    let mut foreground = (null_mut(), Source::Unknown);
    while start.elapsed() < Duration::from_secs(60) {
        std::thread::sleep(Duration::from_millis(50));
        let now = keys();
        if stop.cancelled() || (now[0] && !down[0]) || (now[1] && !down[1]) {
            return Ok(None);
        }
        down = now;
        // Avoid opening the same foreground process on every 50 ms tick.
        // Always resolve the actual clipboard owner again while locked.
        let hwnd = unsafe { GetForegroundWindow() };
        let seq = unsafe { GetClipboardSequenceNumber() };
        let seq_changed = seq != session.last;
        if foreground.0 != hwnd || foreground.1 == Source::Unknown || seq_changed {
            foreground = (hwnd, source(hwnd));
        }
        let front = foreground.1;
        let owner = if seq == baseline {
            Source::Unknown
        } else {
            source(unsafe { GetClipboardOwner() })
        };
        match session.observe(front, owner, seq) {
            Action::Read => {
                if let Some(image) = read(seq, owner)? {
                    return Ok(Some(image));
                }
            }
            Action::Cancel => return Ok(None),
            Action::Wait => {}
        }
        if session.closed
            && closed.get_or_insert_with(Instant::now).elapsed() >= Duration::from_secs(2)
        {
            return Ok(None);
        }
    }
    Err("等待 Windows 截图超时，请重试或关闭系统截图选项".into())
}

fn read(seq: u32, owner: Source) -> Result<Option<Capture>, String> {
    const CF_BITMAP: u32 = 2;
    struct Guard;
    impl Drop for Guard {
        fn drop(&mut self) {
            unsafe {
                CloseClipboard();
            }
        }
    }
    unsafe {
        if OpenClipboard(null_mut()) == 0 {
            return Ok(None);
        }
        let _guard = Guard;
        if GetClipboardSequenceNumber() != seq || source(GetClipboardOwner()) != owner {
            return Ok(None);
        }
        let mut image = if let Some(img) = dib::clipboard() {
            img
        } else {
            let bitmap = GetClipboardData(CF_BITMAP);
            if bitmap.is_null() {
                return Ok(None);
            }
            copy_bitmap(bitmap)?
        };
        if GetClipboardSequenceNumber() != seq || source(GetClipboardOwner()) != owner {
            return Ok(None);
        }
        drop(_guard);
        opaque(&mut image);
        Ok(Some(image))
    }
}

// Clipboard alpha is unspecified. Normalize only after releasing the lock.
fn opaque(image: &mut Capture) {
    for alpha in image.bgra.iter_mut().skip(3).step_by(4) {
        *alpha = 255
    }
}

// The caller owns the bitmap or holds the clipboard open for the entire read.
unsafe fn copy_bitmap(bitmap: HBITMAP) -> Result<Capture, String> {
    let mut info: BITMAP = unsafe { std::mem::zeroed() };
    if unsafe {
        GetObjectW(
            bitmap,
            size_of::<BITMAP>() as i32,
            (&mut info as *mut BITMAP).cast(),
        )
    } == 0
    {
        return Err("无法读取 Windows 截图尺寸".into());
    }
    let (w, h) = (info.bmWidth, info.bmHeight);
    if !(1..=8192).contains(&w) || !(1..=8192).contains(&h) || w * h > 16_777_216 {
        return Err("截图过大，请缩小选区".into());
    }
    let mut data = vec![0u8; (w * h * 4) as usize];
    let mut format = BITMAPINFO {
        bmiHeader: BITMAPINFOHEADER {
            biSize: size_of::<BITMAPINFOHEADER>() as u32,
            biWidth: w,
            biHeight: -h,
            biPlanes: 1,
            biBitCount: 32,
            biCompression: BI_RGB,
            ..unsafe { std::mem::zeroed() }
        },
        ..unsafe { std::mem::zeroed() }
    };
    unsafe {
        let dc = GetDC(null_mut());
        if dc.is_null() {
            return Err("无法获取屏幕设备".into());
        }
        let lines = GetDIBits(
            dc,
            bitmap,
            0,
            h as u32,
            data.as_mut_ptr().cast(),
            &mut format,
            DIB_RGB_COLORS,
        );
        ReleaseDC(null_mut(), dc);
        if lines != h {
            return Err("无法读取 Windows 截图".into());
        }
    }
    Ok(Capture {
        width: w as u32,
        height: h as u32,
        bgra: data,
    })
}

#[cfg(test)]
mod tests {
    use super::*;
    use Action::*;
    use Source::*;
    #[test]
    fn native_owner_and_late_proxy() {
        let mut s = Session::default();
        assert_eq!(s.observe(Other, Other, 1), Wait);
        assert_eq!(s.observe(Snipping, Proxy, 1), Wait);
        assert_eq!(s.observe(Other, Proxy, 2), Read);
        assert_eq!(s.observe(Other, Proxy, 2), Read);
        assert_eq!(s.observe(Other, Proxy, 3), Cancel);
        let mut s = Session::default();
        assert_eq!(s.observe(Snipping, Unknown, 0), Wait);
        assert_eq!(s.observe(Other, Unknown, 0), Wait);
        assert_eq!(s.observe(Other, Snipping, 3), Read);
    }
    #[test]
    fn rejects_unrelated_clipboard_and_lookalike_names() {
        let mut s = Session::default();
        assert_eq!(s.observe(Unknown, Proxy, 1), Wait);
        assert_eq!(s.observe(Snipping, Other, 2), Wait);
        assert_eq!(s.observe(Other, Other, 3), Cancel);
        let check = |path| classify(path, r"C:\Windows", r"C:\Program Files");
        assert_eq!(check(r"C:\Windows\System32\SVCHOST.exe"), Proxy);
        assert_eq!(
            check(r"C:\Windows\SystemApps\Shell\ScreenClippingHost.exe"),
            Snipping
        );
        assert_eq!(
            check(
                r"C:\Program Files\WindowsApps\Microsoft.ScreenSketch_1.2\SnippingTool\SnippingTool.exe"
            ),
            Snipping
        );
        assert_eq!(check(r"C:\Temp\SnippingTool.exe"), Other);
        assert_eq!(check(r"C:\Windows\System32x\svchost.exe"), Other);
    }
    #[test]
    fn reads_top_down_opaque_bgra_without_touching_clipboard() {
        let pixels = [0x00ff0000u32, 0x000000ff];
        unsafe {
            let bitmap = CreateBitmap(1, 2, 1, 32, pixels.as_ptr().cast());
            assert!(!bitmap.is_null());
            let image = copy_bitmap(bitmap);
            DeleteObject(bitmap);
            let mut image = image.unwrap();
            opaque(&mut image);
            assert_eq!((image.width, image.height), (1, 2));
            assert_eq!(image.bgra, [0, 0, 255, 255, 255, 0, 0, 255]);
        }
    }
    #[test]
    fn cancelled_before_launch() {
        let stop = CaptureStop::default();
        stop.cancel();
        assert!(capture_native_until(&stop).unwrap().is_none());
    }
}
