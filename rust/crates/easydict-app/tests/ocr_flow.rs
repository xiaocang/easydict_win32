//! Opt-in desktop regression with an isolated profile and loopback-only translation fixture.
#![cfg(windows)]
use std::{
    fs,
    io::{BufRead, BufReader, Read, Write},
    net::TcpListener,
    process::{Child, Command},
    ptr::{null, null_mut},
    thread,
    time::{Duration, Instant},
};
use windows_sys::Win32::{
    Foundation::HWND,
    Graphics::{Dwm::DwmFlush, Gdi::*},
    System::LibraryLoader::GetModuleHandleW,
    UI::{HiDpi::*, WindowsAndMessaging::*},
};

struct App(Child);
impl Drop for App {
    fn drop(&mut self) {
        let _ = self.0.kill();
        let _ = self.0.wait();
    }
}

fn window(pid: u32, parent: HWND, class: *const u16, name: *const u16) -> HWND {
    unsafe {
        let mut h = null_mut();
        loop {
            h = FindWindowExW(parent, h, class, name);
            let mut owner = 0;
            if h.is_null() {
                return h;
            }
            GetWindowThreadProcessId(h, &mut owner);
            if owner == pid {
                return h;
            }
        }
    }
}

// Keep the fixture responsive while the other process owns the foreground.
fn wait_for<T>(what: &str, mut probe: impl FnMut() -> Option<T>) -> T {
    let start = Instant::now();
    loop {
        unsafe {
            let mut msg = std::mem::zeroed();
            while PeekMessageW(&mut msg, null_mut(), 0, 0, PM_REMOVE) != 0 {
                DispatchMessageW(&msg);
            }
        }
        if let Some(value) = probe() {
            return value;
        }
        assert!(start.elapsed() < Duration::from_secs(15), "timeout: {what}");
        thread::sleep(Duration::from_millis(25));
    }
}

#[test]
#[ignore = "needs interactive Windows desktop, English OCR and free Ctrl+Alt+Shift+F23"]
fn screenshot_to_local_translation_and_history() {
    let listener = TcpListener::bind("127.0.0.1:0").unwrap();
    listener.set_nonblocking(true).unwrap();
    let endpoint = format!(
        "http://{}/v1/chat/completions",
        listener.local_addr().unwrap()
    );
    let profile = std::env::temp_dir().join(format!(
        "easydict-ocr-{}-{}",
        std::process::id(),
        std::time::SystemTime::now()
            .duration_since(std::time::UNIX_EPOCH)
            .unwrap()
            .as_nanos()
    ));
    fs::create_dir(&profile).unwrap();
    let dir = profile.join("Easydict");
    fs::create_dir(&dir).unwrap();
    let settings = serde_json::json!({
        "HistoryEnabled":true,"EnableOcrTranslateHotkey":true,
        "OcrTranslateHotkey":"Ctrl+Alt+Shift+F23","OcrLanguage":"en-US",
        "FirstLanguage":"en","SecondLanguage":"zh","RustSelectedService":"ollama",
        "MainWindowEnabledServices":["ollama"],"OllamaEndpoint":endpoint
    });
    fs::write(dir.join("settings.json"), settings.to_string()).unwrap();
    let app = App(Command::new(env!("CARGO_BIN_EXE_easydict-rust"))
        .env("LOCALAPPDATA", &profile)
        .env("OLLAMA_ENDPOINT", endpoint)
        .env("NO_PROXY", "127.0.0.1")
        .spawn()
        .unwrap());
    let pid = app.0.id();
    let wait_window = |parent, class, name| {
        wait_for("app window", || {
            let hwnd = window(pid, parent, class, name);
            (!hwnd.is_null()).then_some(hwnd)
        })
    };
    let listener_window = wait_window(
        HWND_MESSAGE,
        windows_sys::w!("STATIC"),
        windows_sys::w!("EasydictRustHotkey"),
    );
    let main = wait_window(
        null_mut(),
        null(),
        windows_sys::w!("Easydict · Rust rewrite"),
    );
    let (fixture, font) = unsafe {
        SetThreadDpiAwarenessContext(DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2);
        let fixture = CreateWindowExW(
            WS_EX_TOPMOST | WS_EX_TOOLWINDOW,
            windows_sys::w!("STATIC"),
            windows_sys::w!("HELLO WORLD"),
            WS_POPUP | WS_VISIBLE | 0x201, // SS_CENTER | SS_CENTERIMAGE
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
        (fixture, font)
    };
    let capture = || unsafe {
        assert_ne!(PostMessageW(listener_window, WM_HOTKEY, 3, 0), 0);
        let overlay = wait_window(
            null_mut(),
            windows_sys::w!("EasydictRustOcrSelector"),
            null(),
        );
        assert_eq!(IsWindowVisible(main), 0);
        let point = |x: i32, y: i32| {
            ((x - GetSystemMetrics(SM_XVIRTUALSCREEN))
                | ((y - GetSystemMetrics(SM_YVIRTUALSCREEN)) << 16)) as isize
        };
        PostMessageW(overlay, WM_LBUTTONDOWN, 1, point(62, 62));
        PostMessageW(overlay, WM_MOUSEMOVE, 1, point(658, 178));
        PostMessageW(overlay, WM_LBUTTONUP, 0, point(658, 178));
    };
    capture();
    let (mut stream, _) = wait_for("Ollama request", || listener.accept().ok());
    stream.set_nonblocking(false).unwrap();
    stream
        .set_read_timeout(Some(Duration::from_secs(3)))
        .unwrap();
    let mut reader = BufReader::new(&stream);
    let mut size = 0;
    for line in reader.by_ref().lines() {
        let line = line.unwrap();
        if line.is_empty() {
            break;
        }
        if let Some(n) = line.to_lowercase().strip_prefix("content-length:") {
            size = n.trim().parse().unwrap();
        }
    }
    assert!((1..=65536).contains(&size));
    let mut body = vec![0; size];
    reader.read_exact(&mut body).unwrap();
    let request: serde_json::Value = serde_json::from_slice(&body).unwrap();
    assert!(
        request["messages"]
            .to_string()
            .to_uppercase()
            .replace(' ', "")
            .contains("HELLOWORLD")
    );
    let response =
        "data: {\"choices\":[{\"delta\":{\"content\":\"你好，世界\"}}]}\n\ndata: [DONE]\n\n";
    write!(stream,"HTTP/1.1 200 OK\r\nContent-Type: text/event-stream\r\nContent-Length: {}\r\nConnection: close\r\n\r\n{}",response.len(),response).unwrap();
    drop(stream);
    let history = dir.join("rust-history.json");
    let record = wait_for("translated history entry", || {
        let rows: Vec<serde_json::Value> =
            serde_json::from_slice(&fs::read(&history).ok()?).ok()?;
        rows.into_iter().next()
    });
    assert_eq!(record["kind"], "screenshot_translation");
    assert_eq!(record["translation"], "你好，世界");
    assert!(
        record["source"]
            .as_str()
            .unwrap()
            .to_uppercase()
            .replace(' ', "")
            .contains("HELLOWORLD")
    );
    // Move the isolated ledger aside to observe a fresh save even within
    // the same clock second. The running app still holds the first record.
    fs::rename(&history, dir.join("first.json")).unwrap();
    capture();
    let cached = wait_for("cached OCR translation", || {
        assert!(listener.accept().is_err(), "duplicate provider request");
        let rows: Vec<serde_json::Value> =
            serde_json::from_slice(&fs::read(&history).ok()?).ok()?;
        Some(rows)
    });
    assert_eq!(cached.len(), 1);
    assert_eq!(cached[0]["kind"], "screenshot_translation");
    assert_eq!(cached[0]["translation"], record["translation"]);
    unsafe {
        DestroyWindow(fixture);
        DeleteObject(font);
    }
    drop(app);
    fs::remove_dir_all(profile).unwrap();
}
