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

// Run the same checks against an extracted release ZIP when requested.
fn desktop_binary() -> std::path::PathBuf {
    std::env::var_os("EASYDICT_TEST_BINARY")
        .map(Into::into)
        .unwrap_or_else(|| env!("CARGO_BIN_EXE_easydict-rust").into())
}

#[test]
#[cfg(target_env = "msvc")]
fn packaged_desktop_resources() {
    use std::os::windows::ffi::OsStrExt;
    use windows_sys::Win32::{Foundation::FreeLibrary, System::LibraryLoader::*};
    let exe = desktop_binary();
    let path = exe.as_os_str().encode_wide().chain([0]).collect::<Vec<_>>();
    // Verify the linked image, not just the input .ico and manifest.
    let mut image = [0u8; 4096];
    fs::File::open(exe).unwrap().read_exact(&mut image).unwrap();
    let pe = u32::from_le_bytes(image[60..64].try_into().unwrap()) as usize;
    assert_eq!(&image[pe..pe + 4], b"PE\0\0");
    assert_eq!(
        &image[pe + 24 + 68..pe + 24 + 70],
        &2u16.to_le_bytes(),
        "GUI subsystem"
    );
    unsafe {
        let module = LoadLibraryExW(
            path.as_ptr(),
            null_mut(),
            LOAD_LIBRARY_AS_DATAFILE | LOAD_LIBRARY_AS_IMAGE_RESOURCE,
        );
        assert!(!module.is_null());
        let manifest = FindResourceW(module, 1 as _, 24 as _);
        assert!(!manifest.is_null());
        let resource = LoadResource(module, manifest);
        assert!(!resource.is_null());
        let data = LockResource(resource);
        assert!(!data.is_null());
        let bytes = std::slice::from_raw_parts(
            data.cast::<u8>(),
            SizeofResource(module, manifest) as usize,
        );
        assert_eq!(bytes, include_bytes!("../app.manifest"));
        for size in [16, 32, 48, 256] {
            let icon = LoadImageW(module, 1 as _, IMAGE_ICON, size, size, LR_DEFAULTCOLOR);
            assert!(!icon.is_null(), "missing {size}px application icon");
            DestroyIcon(icon);
        }
        FreeLibrary(module);
    }
}

static DESKTOP: std::sync::Mutex<()> = std::sync::Mutex::new(());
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
    if std::env::var("EASYDICT_TEST_LIVE_BING").as_deref() == Ok("1") {
        // The local vision fixture supplies fixed text. Only this text goes to Bing.
        exercise("bing");
        return;
    }
    if std::env::var_os("EASYDICT_TEST_NLLB").is_some() {
        exercise("nllb");
        return;
    }
    if std::env::var_os("EASYDICT_TEST_NATIVE_SNIP").as_deref() == Some(std::ffi::OsStr::new("1")) {
        exercise("native");
        return;
    }
    for path in [
        "",
        "fallback",
        "/api/generate",
        "/v1/chat/completions",
        "/v1/responses",
    ] {
        exercise(path);
    }
}
#[test]
#[ignore = "needs interactive desktop, English OCR and free Ctrl+Alt+Shift+F23"]
fn screenshot_to_local_mdx_and_history() {
    exercise("mdx");
}

#[test]
#[ignore = "requires an installed Medium PP-OCRv6 model, interactive desktop and ONNX Runtime"]
fn local_ppocr_translation_without_windows_fallback() {
    exercise("ppocr");
}

#[test]
#[ignore = "needs interactive desktop, English OCR and free Ctrl+Alt+Shift+F23"]
fn screenshot_requests_word_choices_without_replacing_the_translation() {
    exercise("revision");
}

#[test]
#[ignore = "needs interactive desktop, English OCR and free Ctrl+Alt+Shift+F23"]
fn screenshot_routes_winui_accounts_and_isolates_cache() {
    exercise("accounts");
}

#[test]
#[ignore = "needs interactive desktop, English OCR and free Ctrl+Alt+Shift+F23"]
fn screenshot_foundry_local_translation_and_cache() {
    exercise("foundry");
}
#[test]
#[ignore = "needs interactive desktop, English OCR and free Ctrl+Alt+Shift+F23"]
fn screenshot_magpie_translation_and_cache() {
    exercise("magpie");
}

#[test]
#[ignore = "needs interactive desktop, English OCR and free Ctrl+Alt+Shift+F23"]
fn screenshot_doubao_translation_and_cache() {
    if !isolated_desktop("screenshot_doubao_translation_and_cache") {
        exercise("doubao");
    }
}

fn isolated_desktop(name: &str) -> bool {
    // Isolate foreground ownership from earlier tests that destroy their
    // active windows and leave Windows with no foreground test thread.
    if std::env::var_os("EASYDICT_FOCUS_FIXTURE").is_some() {
        return false;
    }
    let _desktop = DESKTOP.lock().unwrap_or_else(|e| e.into_inner());
    let status = Command::new(std::env::current_exe().unwrap())
        .args(["--exact", name, "--ignored", "--nocapture"])
        .env("EASYDICT_FOCUS_FIXTURE", "1")
        .status()
        .unwrap();
    assert!(status.success());
    true
}

#[test]
#[ignore = "needs interactive desktop, English OCR and free Ctrl+Alt+Shift+F23"]
fn screenshot_grammar_and_cached_explanation() {
    exercise("grammar");
}

// Follow the actual worker PID across repeated captures and parent exit.
// The ONNX runtime DLL in the isolated profile stays mapped until that exit.
fn workers(parent: u32) -> Vec<u32> {
    use windows_sys::Win32::{
        Foundation::{CloseHandle, INVALID_HANDLE_VALUE},
        System::Diagnostics::ToolHelp::*,
    };
    unsafe {
        let snap = CreateToolhelp32Snapshot(TH32CS_SNAPPROCESS, 0);
        assert_ne!(snap, INVALID_HANDLE_VALUE);
        let mut row: PROCESSENTRY32W = std::mem::zeroed();
        row.dwSize = std::mem::size_of_val(&row) as u32;
        let mut ids = vec![];
        let mut ok = Process32FirstW(snap, &mut row);
        while ok != 0 {
            if row.th32ParentProcessID == parent
                && String::from_utf16_lossy(&row.szExeFile)
                    .trim_end_matches('\0')
                    .eq_ignore_ascii_case("easydict-rust.exe")
            {
                ids.push(row.th32ProcessID)
            }
            ok = Process32NextW(snap, &mut row);
        }
        CloseHandle(snap);
        ids
    }
}

fn exercise(path: &str) {
    let bing = path == "bing";
    let path = if bing { "/v1/responses" } else { path };
    let grammar = path == "grammar";
    let doubao = path == "doubao";
    let _desktop = DESKTOP.lock().unwrap_or_else(|e| e.into_inner());
    let vision = TcpListener::bind("127.0.0.1:0").unwrap();
    vision.set_nonblocking(true).unwrap();
    let target = format!("http://{}{path}", vision.local_addr().unwrap());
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
    if path == "ppocr" {
        let root = easydict_ppocr::models::root().unwrap();
        let worker = "Programs/Easydict/workers/ocr";
        let dll = std::path::PathBuf::from(std::env::var_os("LOCALAPPDATA").unwrap())
            .join(worker)
            .join("onnxruntime.dll");
        if dll.is_file() {
            fs::create_dir_all(profile.join(worker)).unwrap();
            fs::copy(dll, profile.join(worker).join("onnxruntime.dll")).unwrap();
        }
        let dest = dir.join("Models/PpOcrV6/PP-OCRv6_medium");
        fs::create_dir_all(&dest).unwrap();
        for file in ["det.onnx", "rec.onnx", "det.yml", "rec.yml", ".complete"] {
            fs::copy(root.join("PP-OCRv6_medium").join(file), dest.join(file)).unwrap();
        }
    }
    let mut settings = serde_json::json!({
        "PpOcrV6ModelId":"PP-OCRv6_medium","PpOcrV6AllowFallback":(path=="fallback"),
        "RustUseWindowsSnipping":path=="native",
        "ClipboardMonitoring":path=="native","AutoTranslate":path=="native",
        "EnableSilentOcrHotkey":path=="native","SilentOcrHotkey":"Ctrl+Alt+Shift+F24",
        "OcrEngine":(match path {"ppocr"|"fallback"=>3,""|"mdx"|"nllb"|"native"|"grammar"|"doubao"|"magpie"|"foundry"|"accounts"|"revision"=>0,"/api/generate"=>1,_=>2}),
        "OcrModel":"glm-ocr","OcrEndpoint":target,"RustOcrAllowedEndpoint":target,
        "OcrApiKey":"test-secret",
        "MarkdownResultRenderingEnabled":doubao,
        "AiWordRefinementLabEnabled":path=="revision",
        "HistoryEnabled":true,"EnableOcrTranslateHotkey":true,
        "OcrTranslateHotkey":"Ctrl+Alt+Shift+F23","OcrLanguage":"en-US",
        "SelectedLanguages":["en","zh"],
        "FirstLanguage":"en","SecondLanguage":(if grammar{"en"}else{"zh"}),"RustAutoDirection":false,"RustSelectedService":"custom-openai",
        "GrammarIncludeExplanations":true,"DomainGlossaryEnabled":true,"CustomGlossaryTerms":"World => Planet",
        "MainWindowEnabledServices":["custom-openai"],"MiniWindowEnabledServices":["ollama"],"OllamaEndpoint":endpoint
    });
    if path == "/v1/responses" {
        settings["RustAutoDirection"] = true.into();
    }
    if doubao || grammar {
        // Use different preferences so the outbound request and grammar
        // routing verify that OCR honors the saved manual selectors.
        settings["FirstLanguage"] = "zh".into();
        settings["SecondLanguage"] = "en".into();
        settings["AutoSelectTargetLanguage"] = true.into();
        settings["RustManualLanguages"] =
            serde_json::json!(["en", if grammar { "en" } else { "zh" }]);
    }
    if bing {
        settings["MiniWindowEnabledServices"] = serde_json::json!(["bing"]);
        settings["EnableInternationalServices"] = false.into();
        settings["DomainGlossaryEnabled"] = false.into();
    }
    if path == "mdx" {
        let dict = dir.join("fruit.mdx");
        fs::write(&dict, include_bytes!("../src/mdx/fruit.mdx")).unwrap();
        fs::write(
            dir.join("fruit.mdd"),
            include_bytes!("../src/mdx/fruit.mdd"),
        )
        .unwrap();
        settings["MiniWindowEnabledServices"] = serde_json::json!(["mdx::fruit"]);
        settings["ImportedMdxDictionaries"] =
            serde_json::json!([{"ServiceId":"mdx::fruit","DisplayName":"Fruit","FilePath":dict}]);
    }
    if path == "accounts" {
        settings["AiServiceProfilesSchemaVersion"] = 1.into();
        settings["AiServiceProfiles"] = serde_json::json!([]);
        for (id, service) in [
            ("one", "custom-openai"),
            ("two", "ai-profile:two"),
            ("disabled", "ai-profile:disabled"),
        ] {
            settings["AiServiceProfiles"].as_array_mut().unwrap().push(serde_json::json!({
                "ProfileId":id,"ProviderType":"custom-openai","ServiceId":service,"Name":"Shared label","ConfigurationRevision":1,
                "IsEnabled":id!="disabled","Configuration":{"model":"same-model","endpoint":endpoint}
            }));
            settings[format!("AiProfileSecret:{id}:apiKey")] =
                easydict_windows::credentials::protect(&format!("test-{id}"))
                    .unwrap()
                    .into();
        }
        settings["MiniWindowEnabledServices"] =
            serde_json::json!(["ai-profile:disabled", "ai-profile:two", "custom-openai"]);
        settings["MiniWindowServiceEnabledQuery"] = serde_json::json!({"custom-openai":false});
    }
    if path == "nllb" {
        let src = std::path::PathBuf::from(std::env::var_os("EASYDICT_TEST_NLLB").unwrap());
        let target = dir.join("Models/nllb-200-distilled-600M");
        fs::create_dir_all(&target).unwrap();
        for name in [
            "encoder_model_quantized.onnx",
            "decoder_model_quantized.onnx",
            "sentencepiece.bpe.model",
            "tokenizer.json",
            "config.json",
        ] {
            fs::hard_link(src.join(name), target.join(name)).unwrap();
        }
        fs::copy(
            src.parent().unwrap().join("onnxruntime.dll"),
            dir.join("Models/onnxruntime.dll"),
        )
        .unwrap();
        settings["MiniWindowEnabledServices"] = serde_json::json!(["openvino-local-ai"]);
        settings["OpenVinoDevice"] = "Auto".into();
        settings["EnableInternationalServices"] = false.into();
        settings["DomainGlossaryEnabled"] = false.into();
    }
    if path == "foundry" {
        settings["MiniWindowEnabledServices"] = serde_json::json!(["windows-local-ai"]);
        settings["LocalAIProvider"] = "FoundryLocal".into();
        settings["FoundryLocalEndpoint"] =
            format!("http://{}/openai/status", listener.local_addr().unwrap()).into();
        settings["FoundryLocalModel"] = "fixture-foundry".into();
        settings["EnableInternationalServices"] = false.into();
    }
    if path == "magpie" {
        settings["MiniWindowEnabledServices"] = serde_json::json!(["magpie"]);
        settings["RustMagpieEndpoint"] = endpoint.as_str().into();
        settings["RustMagpieModel"] = "fixture-magpie".into();
    }
    if doubao {
        settings["MiniWindowEnabledServices"] = serde_json::json!(["doubao"]);
        settings["DoubaoModel"] = "seed-local".into();
        settings["DoubaoEndpoint"] =
            format!("http://{}/api/v3/responses", listener.local_addr().unwrap()).into();
    }
    fs::write(dir.join("settings.json"), settings.to_string()).unwrap();
    let spawn = || {
        App(Command::new(desktop_binary())
            .env("LOCALAPPDATA", &profile)
            .env(
                "CUSTOM_OPENAI_ENDPOINT",
                "http://127.0.0.1:1/v1/chat/completions",
            )
            .env_remove("DOUBAO_ENDPOINT")
            .env_remove("DOUBAO_MODEL")
            .env("DOUBAO_API_KEY", "test-doubao")
            .env("OLLAMA_ENDPOINT", &endpoint)
            .env("NO_PROXY", "127.0.0.1")
            .spawn()
            .unwrap())
    };
    let app = spawn();
    let pid = app.0.id();
    let wait_window = |pid, parent, class, name| {
        wait_for("app window", || {
            let hwnd = window(pid, parent, class, name);
            (!hwnd.is_null()).then_some(hwnd)
        })
    };
    let (fixture, font) = unsafe {
        SetThreadDpiAwarenessContext(DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2);
        let fixture = CreateWindowExW(
            WS_EX_TOPMOST | WS_EX_TOOLWINDOW,
            windows_sys::w!("STATIC"),
            if path == "mdx" {
                windows_sys::w!("APPLE")
            } else {
                windows_sys::w!("HELLO WORLD")
            },
            WS_POPUP | WS_VISIBLE | 0x201, // SS_CENTER | SS_CENTERIMAGE
            60,
            if path == "native" { 300 } else { 60 },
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
    let capture = |pid, first, recognized: &str| unsafe {
        let listener_window = wait_window(
            pid,
            HWND_MESSAGE,
            windows_sys::w!("STATIC"),
            windows_sys::w!("EasydictRustHotkey"),
        );
        let main = wait_window(
            pid,
            null_mut(),
            null(),
            windows_sys::w!("Easydict · Rust rewrite"),
        );

        let shortcut = if path == "native" && recognized.is_empty() {
            4
        } else {
            3
        };
        // Each registration has its own identically named message window.
        // Only the subclass registered for this shortcut consumes the message.
        if path == "native" {
            wait_for("visible before native snip", || {
                (IsWindowVisible(main) != 0).then_some(())
            });
            // The system host finishes dismissing asynchronously after publication.
            if !first {
                let idle = Instant::now();
                wait_for("native host to settle", || {
                    (idle.elapsed() >= Duration::from_millis(1500)).then_some(())
                });
            }
            let mut hwnd = listener_window;
            let mut count = 0;
            while !hwnd.is_null() {
                let mut owner = 0;
                GetWindowThreadProcessId(hwnd, &mut owner);
                if owner == pid {
                    assert_ne!(PostMessageW(hwnd, WM_HOTKEY, shortcut, 0), 0);
                    count += 1;
                }
                hwnd = FindWindowExW(
                    HWND_MESSAGE,
                    hwnd,
                    windows_sys::w!("STATIC"),
                    windows_sys::w!("EasydictRustHotkey"),
                );
            }
            assert!(count >= 2, "both screenshot shortcuts must register");
            eprintln!("Select only the HELLO WORLD fixture with Windows Snipping Tool");
            wait_for("native snip started", || {
                (IsWindowVisible(main) == 0).then_some(())
            });
            wait_for("native snip ended", || {
                (IsWindowVisible(main) != 0).then_some(())
            });
            return;
        }
        assert_ne!(PostMessageW(listener_window, WM_HOTKEY, shortcut, 0), 0);
        let overlay = wait_window(
            pid,
            null_mut(),
            windows_sys::w!("EasydictRustOcrSelector"),
            null(),
        );
        assert_eq!(IsWindowVisible(main), 0);
        let point = |x: i32, y: i32| {
            ((x - GetSystemMetrics(SM_XVIRTUALSCREEN))
                | ((y - GetSystemMetrics(SM_YVIRTUALSCREEN)) << 16)) as isize
        };
        let overlay = if path == "/api/generate" && first && recognized == "OLDER TEXT" {
            // Replacing a selection also needs to exit its nested Win32 prompt.
            PostMessageW(overlay, WM_RBUTTONDOWN, 0, 0);
            wait_for("pending exit prompt", || {
                let dialog = window(
                    pid,
                    null_mut(),
                    windows_sys::w!("#32770"),
                    windows_sys::w!("Easydict"),
                );
                (!dialog.is_null()
                    && IsWindowVisible(dialog) != 0
                    && GetWindow(dialog, GW_OWNER) == overlay)
                    .then_some(())
            });
            PostMessageW(listener_window, WM_HOTKEY, 3, 0);
            let next = wait_for("replacement overlay", || {
                let h = window(
                    pid,
                    null_mut(),
                    windows_sys::w!("EasydictRustOcrSelector"),
                    null(),
                );
                (!h.is_null() && h != overlay && IsWindowVisible(h) != 0).then_some(h)
            });
            assert_eq!(IsWindow(overlay), 0);
            PostMessageW(next, WM_LBUTTONDOWN, 1, point(62, 62));
            PostMessageW(next, WM_MOUSEMOVE, 1, point(658, 178));
            PostMessageW(next, WM_LBUTTONUP, 0, point(658, 178));
            let (mut stalled, _, _) = receive(&vision);
            // Supply a partial body then stop sending data. The next invocation
            // must close this socket without waiting for the 120s HTTP timeout.
            stalled
                .write_all(b"HTTP/1.1 200 OK\r\nContent-Length: 500\r\n\r\n{")
                .unwrap();
            PostMessageW(listener_window, WM_HOTKEY, 3, 0);
            let closed = stalled.read(&mut [0]);
            assert!(
                matches!(closed, Ok(0))
                    || closed.is_err_and(|e| matches!(
                        e.kind(),
                        std::io::ErrorKind::ConnectionReset | std::io::ErrorKind::ConnectionAborted
                    ))
            );
            assert!(listener.accept().is_err(), "stale OCR reached translation");
            wait_window(
                pid,
                null_mut(),
                windows_sys::w!("EasydictRustOcrSelector"),
                null(),
            )
        } else {
            overlay
        };
        if path.is_empty() && first {
            PostMessageW(overlay, WM_MOUSEMOVE, 0, point(100, 100));
            PostMessageW(overlay, WM_LBUTTONDOWN, 1, point(100, 100));
            PostMessageW(overlay, WM_LBUTTONUP, 0, point(100, 100));
            PostMessageW(overlay, WM_LBUTTONDBLCLK, 1, point(100, 100));
        } else {
            PostMessageW(overlay, WM_LBUTTONDOWN, 1, point(62, 62));
            PostMessageW(overlay, WM_MOUSEMOVE, 1, point(658, 178));
            PostMessageW(overlay, WM_LBUTTONUP, 0, point(658, 178));
        }
        if path.starts_with('/') {
            serve_vision(&vision, path, first, recognized);
            wait_for("OCR completed", || {
                (IsWindowVisible(main) != 0).then_some(())
            });
        }
    };
    // Hold one response open, repeat the same screenshot, then submit
    // a new one. The duplicate must not consume the second worker slot.
    let stale = if path == "/api/generate" {
        capture(pid, true, "OLDER TEXT");
        let (stream, req, _) = receive(&listener);
        assert!(req["messages"].to_string().contains("OLDER TEXT"));
        capture(pid, false, "OLDER TEXT");
        Some(stream)
    } else {
        None
    };
    if path == "mdx" {
        capture(pid, true, "APPLE");
        let history = dir.join("rust-history.json");
        let rows = wait_for("local MDX screenshot history", || {
            serde_json::from_slice::<Vec<serde_json::Value>>(&fs::read(&history).ok()?)
                .ok()
                .filter(|r| !r.is_empty())
        });
        assert_eq!(rows.len(), 1);
        let row = &rows[0];
        assert_eq!(row["source"].as_str().unwrap().trim(), "APPLE");
        assert_eq!(row["kind"], "screenshot_translation");
        assert_eq!(row["service_id"], "mdx::fruit");
        assert_eq!(row["service"], "Fruit");
        assert_eq!(row["translation"], "苹果 & pear\nfruit!");
        assert_eq!(row["from"], "en");
        assert_eq!(row["to"], "zh");
        for forbidden in ["fruit.mdx", "fruit.mdd", "<img", "<script", "%20pear"] {
            assert!(!row.to_string().contains(forbidden));
        }
        assert!(listener.accept().is_err() && vision.accept().is_err());
        drop(app);
        unsafe {
            DestroyWindow(fixture);
            DeleteObject(font);
        }
        fs::remove_dir_all(profile).unwrap();
        return;
    }
    capture(pid, true, "HELLO WORLD");
    if path == "foundry" {
        let (mut stream, _) = wait_for("Foundry model list", || listener.accept().ok());
        stream.set_nonblocking(false).unwrap();
        stream
            .set_read_timeout(Some(Duration::from_secs(4)))
            .unwrap();
        let mut lines = BufReader::new(&stream).lines();
        assert_eq!(lines.next().unwrap().unwrap(), "GET /v1/models HTTP/1.1");
        for line in lines {
            let line = line.unwrap();
            if line.is_empty() {
                break;
            }
            assert!(!line.to_ascii_lowercase().starts_with("authorization:"));
        }
        let body = r#"{"data":[{"id":"fixture-foundry-instruct-cpu"},{"id":"fixture-foundry-instruct-npu"}]}"#;
        write!(stream,"HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: {}\r\nConnection: close\r\n\r\n{}",body.len(),body).unwrap();
    }
    let response = if bing || path == "nllb" {
        String::new()
    } else {
        let (mut stream, request, headers) = receive(&listener);
        if path == "foundry" {
            assert!(!headers.contains("authorization:"));
            assert_eq!(request["model"], "fixture-foundry-instruct-npu");
            assert_eq!(request["stream"], true);
        }
        if path == "magpie" {
            assert!(headers.contains("authorization: bearer magpie-easydict"));
            assert_eq!(request["model"], "fixture-magpie");
            assert_eq!(request["temperature"], 0.3);
        }
        if path == "accounts" {
            assert!(headers.contains("authorization: bearer test-two"));
            assert_eq!(request["model"], "same-model");
        }
        let input = if doubao {
            assert!(headers.contains("/api/v3/responses"));
            assert!(headers.contains("authorization: bearer test-doubao"));
            assert_eq!(request["model"], "seed-local");
            let part = &request["input"][0]["content"][0];
            assert_eq!(
                part["translation_options"],
                serde_json::json!({"source_language":"en","target_language":"zh"})
            );
            &part["text"]
        } else {
            assert!(headers.contains("/v1/chat/completions"));
            &request["messages"]
        };
        assert!(!request.to_string().contains("base64"));
        assert!(
            input
                .to_string()
                .to_uppercase()
                .replace(' ', "")
                .contains("HELLOWORLD")
        );
        let response = if doubao {
            "event: response.output_text.delta\ndata: {\"delta\":\"## 译文\\n\\n**你好，\"}\n\nevent: response.output_text.delta\ndata: {\"delta\":\"世界**\\n\\n| A | B |\\n|---|---|\\n| 一 | 二 |\"}\n\ndata: [DONE]\n\n"
        } else if grammar {
            assert!(
                request["messages"][0]["content"]
                    .as_str()
                    .unwrap()
                    .contains("Never translate")
            );
            assert!(
                request["messages"][1]["content"]
                    .as_str()
                    .unwrap()
                    .contains("Correct the grammar")
            );
            "data: {\"choices\":[{\"delta\":{\"content\":\"Hello, World!\\n--\"}}]}\n\ndata: {\"choices\":[{\"delta\":{\"content\":\"-\\nAdd punctuation.\"}}]}\n\ndata: [DONE]\n\n"
        } else {
            "data: {\"choices\":[{\"delta\":{\"content\":\"你好，世界\"}}]}\n\ndata: [DONE]\n\n"
        };
        write!(stream,"HTTP/1.1 200 OK\r\nContent-Type: text/event-stream\r\nContent-Length: {}\r\nConnection: close\r\n\r\n{}",response.len(),response).unwrap();
        drop(stream);
        response.to_owned()
    };
    let history = dir.join("rust-history.json");
    let record = wait_for("translated history entry", || {
        let rows: Vec<serde_json::Value> =
            serde_json::from_slice(&fs::read(&history).ok()?).ok()?;
        rows.into_iter().next()
    });
    if path == "/v1/responses" {
        assert_eq!(record["source"], "HELLO WORLD means 你好世界 in Chinese.");
        assert_eq!(record["to"], "zh");
    }
    if path == "accounts" {
        assert_eq!(record["service"], "Shared label");
        assert_eq!(record["service_id"], "ai-profile:two");
    }
    if path == "foundry" {
        assert_eq!(record["service"], "Foundry Local");
        assert_eq!(record["service_id"], "windows-local-ai");
    }
    if path == "magpie" {
        assert_eq!(record["service"], "Magpie");
    }
    if doubao {
        assert_eq!(record["service"], "Doubao");
    }
    if grammar {
        assert_eq!(record["kind"], "grammar");
        assert_eq!(record["translation"], "Hello, World!");
        assert_eq!(record["explanation"], "Add punctuation.");
        assert_eq!(record["from"], "en");
        assert_eq!(record["to"], "en");
    } else {
        assert_eq!(record["kind"], "screenshot_translation");
        if bing {
            assert_eq!(record["service"], "Bing Translate");
            assert_eq!(record["service_id"], "bing");
            assert!(
                record["translation"].as_str().unwrap().contains("世界"),
                "{record}"
            );
            assert!(listener.accept().is_err());
        } else if path == "nllb" {
            assert_eq!(record["service"], "OpenVINO NLLB");
            assert_eq!(record["service_id"], "windows-local-ai");
            assert!(
                record["translation"].as_str().unwrap().contains("世界"),
                "{record}"
            );
            assert!(listener.accept().is_err());
        } else if doubao {
            assert_eq!(
                record["translation"],
                "## 译文\n\n**你好，世界**\n\n| A | B |\n|---|---|\n| 一 | 二 |"
            );
        } else {
            assert_eq!(record["translation"], "你好，世界");
        }
    }
    assert!(
        record["source"]
            .as_str()
            .unwrap()
            .to_uppercase()
            .replace(' ', "")
            .contains("HELLOWORLD")
    );
    if path == "revision" {
        let (mut stream, req, _) = receive(&listener);
        assert!(
            req["messages"][0]["content"]
                .as_str()
                .unwrap()
                .contains("Split TranslatedText")
        );
        let data: serde_json::Value =
            serde_json::from_str(req["messages"][1]["content"].as_str().unwrap()).unwrap();
        assert_eq!(data["SourceText"], record["source"]);
        assert_eq!(data["TranslatedText"], "你好，世界");
        assert_eq!(data["Context"], "");
        let words = serde_json::json!([{"Text":"你好","Alternatives":["您好"]},{"Text":"，世界","Alternatives":[]}]);
        let event = serde_json::json!({"choices":[{"delta":{"content":words.to_string()}}]});
        let body = format!("data: {event}\n\ndata: [DONE]\n\n");
        write!(stream,"HTTP/1.1 200 OK\r\nContent-Type: text/event-stream\r\nContent-Length: {}\r\nConnection: close\r\n\r\n{}",body.len(),body).unwrap();
        drop(stream);
        thread::sleep(Duration::from_millis(450));
        let rows: Vec<serde_json::Value> =
            serde_json::from_slice(&fs::read(&history).unwrap()).unwrap();
        assert_eq!(rows, [record]);
        assert!(listener.accept().is_err());
        drop(app);
        unsafe {
            DestroyWindow(fixture);
            DeleteObject(font);
        }
        fs::remove_dir_all(profile).unwrap();
        return;
    }
    if let Some(mut old) = stale {
        let late = response.replace("你好，世界", "旧译文");
        write!(old,"HTTP/1.1 200 OK\r\nContent-Type: text/event-stream\r\nContent-Length: {}\r\nConnection: close\r\n\r\n{}",late.len(),late).unwrap();
    }
    // Move the isolated ledger aside to observe a fresh save even within
    // the same clock second. The running app still holds the first record.
    let warm = workers(pid);
    // Vision APIs run in-process. Windows, PP-OCR and the Windows fallback
    // must each retain exactly one reusable local worker.
    assert_eq!(warm.len(), usize::from(!path.starts_with('/')), "{path}");
    fs::rename(&history, dir.join("first.json")).unwrap();
    capture(pid, false, "HELLO WORLD");
    let cached = wait_for("cached OCR translation", || {
        assert!(listener.accept().is_err(), "duplicate provider request");
        let rows: Vec<serde_json::Value> =
            serde_json::from_slice(&fs::read(&history).ok()?).ok()?;
        Some(rows)
    });
    assert_eq!(cached.len(), 1);
    assert_eq!(cached[0]["kind"], record["kind"]);
    assert_eq!(cached[0]["explanation"], record["explanation"]);
    assert_eq!(cached[0]["translation"], record["translation"]);
    assert_eq!(
        workers(pid),
        warm,
        "worker changed between identical captures"
    );
    if path == "native" {
        fs::rename(&history, dir.join("second.json")).unwrap();
        capture(pid, false, "");
        wait_for("silent OCR clipboard", || {
            use easydict_windows::clipboard::{read_text_at, sequence_number};
            let sequence = sequence_number();
            let text = read_text_at(sequence).ok()??;
            assert!(read_text_at(sequence.wrapping_sub(1)).unwrap().is_none());
            (text
                .trim()
                .replace(' ', "")
                .eq_ignore_ascii_case("HELLOWORLD"))
            .then_some(())
        });
        // Allow several monitor ticks to catch delayed feedback into translation.
        thread::sleep(Duration::from_millis(450));
        assert!(!history.exists(), "silent OCR wrote history");
        assert!(listener.accept().is_err(), "silent OCR reached translation");
        assert_eq!(workers(pid), warm);
    }
    if doubao {
        let main = wait_window(
            pid,
            null_mut(),
            null(),
            windows_sys::w!("Easydict · Rust rewrite"),
        );
        let activate = |target| unsafe {
            // Only the two test windows share input for the focus transfer.
            use windows_sys::Win32::System::Threading::{AttachThreadInput, GetCurrentThreadId};
            let app_thread = GetWindowThreadProcessId(main, null_mut());
            let test_thread = GetCurrentThreadId();
            assert_ne!(AttachThreadInput(test_thread, app_thread, 1), 0);
            SetForegroundWindow(target);
            AttachThreadInput(test_thread, app_thread, 0);
        };
        activate(main);
        wait_for("translation panel active", || unsafe {
            (GetForegroundWindow() == main).then_some(())
        });
        thread::sleep(Duration::from_millis(200));
        activate(fixture);
        wait_for("test fixture active", || unsafe {
            (GetForegroundWindow() == fixture).then_some(())
        });
        wait_for(
            "translated panel hides or minimizes on focus loss",
            || unsafe { (IsWindowVisible(main) == 0 || IsIconic(main) != 0).then_some(()) },
        );
    }
    drop(app);
    wait_for("OCR worker exit", || workers(pid).is_empty().then_some(()));
    if bing
        || path.is_empty()
        || grammar
        || matches!(path, "magpie" | "accounts" | "foundry" | "nllb")
    {
        assert!(dir.join("rust-translation-cache.db").is_file());
        fs::rename(&history, dir.join("second.json")).unwrap();
        let restarted = spawn();
        capture(restarted.0.id(), false, "HELLO WORLD");
        let restored = wait_for("cached OCR after process restart", || {
            assert!(
                listener.accept().is_err(),
                "provider request on persistent hit"
            );
            let rows: Vec<serde_json::Value> =
                serde_json::from_slice(&fs::read(&history).ok()?).ok()?;
            rows.into_iter().next()
        });
        for field in [
            "kind",
            "translation",
            "explanation",
            "service",
            "service_id",
        ] {
            assert_eq!(restored[field], record[field]);
        }
        drop(restarted);
    }
    if path == "accounts" {
        // Same source, display name, model and endpoint. Account and revision
        // changes must each independently bypass the earlier cached response.
        for (revision, id) in [(2, "two"), (1, "one")] {
            fs::rename(&history, dir.join(format!("before-{id}.json"))).unwrap();
            settings["AiServiceProfiles"][1]["ConfigurationRevision"] = revision.into();
            if id == "one" {
                settings["MiniWindowEnabledServices"] = serde_json::json!(["custom-openai"]);
                settings["MiniWindowServiceEnabledQuery"] = serde_json::json!({});
            }
            fs::write(dir.join("settings.json"), settings.to_string()).unwrap();
            let app = spawn();
            capture(app.0.id(), false, "HELLO WORLD");
            let (mut stream, req, headers) = receive(&listener);
            assert!(headers.contains(&format!("authorization: bearer test-{id}")));
            assert_eq!(req["model"], "same-model");
            let body = response.replace("你好，世界", id);
            write!(stream,"HTTP/1.1 200 OK\r\nContent-Type: text/event-stream\r\nContent-Length: {}\r\nConnection: close\r\n\r\n{}",body.len(),body).unwrap();
            drop(stream);
            wait_for("account-specific result", || {
                let rows: Vec<serde_json::Value> =
                    serde_json::from_slice(&fs::read(&history).ok()?).ok()?;
                assert_eq!(
                    rows.first()?["service_id"],
                    if id == "one" {
                        "custom-openai"
                    } else {
                        "ai-profile:two"
                    }
                );
                (rows.first()?["translation"] == id).then_some(())
            });
            drop(app);
        }
    }
    unsafe {
        DestroyWindow(fixture);
        DeleteObject(font);
    }
    fs::remove_dir_all(profile).unwrap();
}

fn receive(listener: &TcpListener) -> (std::net::TcpStream, serde_json::Value, String) {
    let (stream, _) = wait_for("translation request", || listener.accept().ok());
    stream.set_nonblocking(false).unwrap();
    stream
        .set_read_timeout(Some(Duration::from_secs(3)))
        .unwrap();
    let mut reader = BufReader::new(&stream);
    let mut size = 0;
    let mut headers = String::new();
    for line in reader.by_ref().lines() {
        let line = line.unwrap();
        headers.push_str(&line.to_lowercase());
        if line.is_empty() {
            break;
        }
        if let Some(n) = line.to_lowercase().strip_prefix("content-length:") {
            size = n.trim().parse().unwrap();
        }
    }
    assert!((1..=2_000_000).contains(&size));
    let mut body = vec![0; size];
    reader.read_exact(&mut body).unwrap();
    let request: serde_json::Value = serde_json::from_slice(&body).unwrap();
    (stream, request, headers)
}

fn serve_vision(listener: &TcpListener, path: &str, first: bool, recognized: &str) {
    use base64::{Engine as _, engine::general_purpose::STANDARD};
    use serde_json::json;
    let (mut stream, body, headers) = receive(listener);
    assert!(headers.starts_with(&format!("post {path} ")));
    assert_eq!(body["model"], "glm-ocr");
    assert_eq!(
        headers.contains("authorization: bearer test-secret"),
        path != "/api/generate"
    );
    let (image, reply) = match path {
        "/api/generate" => {
            assert_eq!(body["stream"], false);
            assert_eq!(body["think"], false);
            (&body["images"][0], json!({"response":recognized}))
        }
        "/v1/responses" => {
            assert_eq!(body["store"], false);
            assert_eq!(body["max_output_tokens"], 512);
            (
                &body["input"][0]["content"][1]["image_url"],
                json!({"status":"completed","output":[{"type":"message","content":[{"type":"output_text","text":"HELLO WORLD means 你好世界 in Chinese."}]}]}),
            )
        }
        _ => {
            assert_eq!(body["max_tokens"], 512);
            if first {
                assert_eq!(body["thinking"]["type"], "disabled");
                let error = json!({"error":{"param":"thinking"}}).to_string();
                write!(
                    stream,
                    "HTTP/1.1 400 Bad Request\r\nContent-Length: {}\r\nConnection: close\r\n\r\n{}",
                    error.len(),
                    error
                )
                .unwrap();
                let (retry, next, _) = receive(listener);
                stream = retry;
                assert_eq!(next["max_tokens"], 512);
                assert!(next.get("thinking").is_none());
            } else {
                assert!(body.get("thinking").is_none())
            }
            let partial =
                json!({"choices":[{"finish_reason":"length","message":{"content":"cut"}}]})
                    .to_string();
            write!(
                stream,
                "HTTP/1.1 200 OK\r\nContent-Length: {}\r\nConnection: close\r\n\r\n{}",
                partial.len(),
                partial
            )
            .unwrap();
            let (retry, next, _) = receive(listener);
            stream = retry;
            assert_eq!(next["max_tokens"], 1024);
            assert!(next.get("thinking").is_none());
            assert_eq!(next["messages"], body["messages"]);
            (
                &body["messages"][1]["content"][0]["image_url"]["url"],
                json!({"choices":[{"message":{"content":"HELLO WORLD"},"finish_reason":"stop"}]}),
            )
        }
    };
    let data = image.as_str().unwrap();
    let b64 = if path == "/api/generate" {
        data
    } else {
        data.strip_prefix("data:image/png;base64,").unwrap()
    };
    let bytes = STANDARD.decode(b64).unwrap();
    let mut reader = png::Decoder::new(std::io::Cursor::new(bytes))
        .read_info()
        .unwrap();
    let mut pixels = vec![0; reader.output_buffer_size().unwrap()];
    let info = reader.next_frame(&mut pixels).unwrap();
    assert_eq!((info.width, info.height), (596, 116));
    let channels = match info.color_type {
        png::ColorType::Grayscale => 1,
        png::ColorType::Rgb => 3,
        other => panic!("unexpected image format {other:?}"),
    };
    assert!(pixels.chunks_exact(channels).any(|px| px[0] < 64));
    assert!(pixels.chunks_exact(channels).any(|px| px[0] > 190));
    let response = reply.to_string();
    write!(stream,"HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: {}\r\nConnection: close\r\n\r\n{}",response.len(),response).unwrap();
}

#[test]
#[ignore = "requires an interactive desktop"]
fn shared_panel_restores_outer_dips_and_preserves_legacy_profiles() {
    let _desktop = DESKTOP.lock().unwrap_or_else(|e| e.into_inner());
    // GetWindowRect otherwise returns virtualized coordinates for the test runner.
    unsafe {
        SetThreadDpiAwarenessContext(DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2);
    }
    let profile = std::env::temp_dir().join(format!("easydict-frame-{}", uuid::Uuid::new_v4()));
    let dir = profile.join("Easydict");
    fs::create_dir_all(&dir).unwrap();
    let path = dir.join("settings.json");
    fs::write(&path,r#"{"AppIconId":"wen","TrayIconId":"e","AppTheme":"Dark","WindowWidth":430,"WindowHeight":503,"CloseToBackground":false,"AlwaysOnTop":true,"MiniWindowXDips":-960,"FixedWindowIsPinned":false}"#).unwrap();
    let start = |w: f64, h: f64| {
        let app = App(Command::new(desktop_binary())
            .env("LOCALAPPDATA", &profile)
            .spawn()
            .unwrap());
        let hwnd = wait_for("shared window DIP dimensions and pin", || unsafe {
            let hwnd = window(
                app.0.id(),
                null_mut(),
                null(),
                windows_sys::w!("Easydict · Rust rewrite"),
            );
            if hwnd.is_null() || GetWindowLongW(hwnd, GWL_EXSTYLE) as u32 & WS_EX_TOPMOST == 0 {
                return None;
            }
            let (actual_w, actual_h) = easydict_windows::window::dimensions(hwnd as isize)?;
            ((actual_w - w).abs() < 1. && (actual_h - h).abs() < 1.).then_some(hwnd)
        });
        wait_for("small and large application icons", || unsafe {
            let dpi = GetDpiForWindow(hwnd);
            for (kind, metric) in [(ICON_SMALL, SM_CXSMICON), (ICON_BIG, SM_CXICON)] {
                let icon = SendMessageW(hwnd, WM_GETICON, kind as usize, 0) as HICON;
                let mut info: ICONINFO = std::mem::zeroed();
                if icon.is_null() || GetIconInfo(icon, &mut info) == 0 {
                    return None;
                }
                let mut bitmap: BITMAP = std::mem::zeroed();
                let bytes = GetObjectW(
                    info.hbmColor,
                    size_of::<BITMAP>() as i32,
                    (&mut bitmap as *mut BITMAP).cast(),
                );
                DeleteObject(info.hbmColor);
                DeleteObject(info.hbmMask);
                if bytes == 0 || bitmap.bmWidth != GetSystemMetricsForDpi(metric, dpi).max(16) {
                    return None;
                }
            }
            Some(())
        });
        // Let Slint apply both size constraints before checking the settled frame.
        thread::sleep(Duration::from_millis(650));
        let (actual_w, actual_h) = easydict_windows::window::dimensions(hwnd as isize).unwrap();
        assert!(
            (actual_w - w).abs() < 1. && (actual_h - h).abs() < 1.,
            "expected {w} x {h}, got {actual_w} x {actual_h}"
        );
        (app, hwnd)
    };
    let (mut app, hwnd) = start(430., 503.);
    wait_for("narrow toolbar replaces the system caption", || unsafe {
        let mut frame = std::mem::zeroed::<windows_sys::Win32::Foundation::RECT>();
        let mut origin = std::mem::zeroed::<windows_sys::Win32::Foundation::POINT>();
        GetWindowRect(hwnd, &mut frame);
        ClientToScreen(hwnd, &mut origin);
        let scale = GetDpiForWindow(hwnd) as f64 / 96.;
        let hit = |x: f64, y: f64| {
            let x = origin.x + (x * scale).round() as i32;
            let y = origin.y + (y * scale).round() as i32;
            SendMessageW(hwnd, WM_NCHITTEST, 0, ((x & 65535) | (y << 16)) as isize) as u32
        };
        (origin.y == frame.top
            && hit(30., 22.) == HTCLIENT
            && hit(110., 22.) == HTCAPTION
            && hit(110., 2.) == HTTOP
            && hit(350., 22.) == HTCLIENT
            && hit(110., 80.) == HTCLIENT)
            .then_some(())
    });
    unsafe {
        let scale = GetDpiForWindow(hwnd) as f64 / 96.;
        assert_ne!(
            SetWindowPos(
                hwnd,
                null_mut(),
                0,
                0,
                (499. * scale).round() as i32,
                (551. * scale).round() as i32,
                SWP_NOACTIVATE | SWP_NOMOVE | SWP_NOZORDER
            ),
            0
        );
        assert_ne!(PostMessageW(hwnd, WM_CLOSE, 0, 0), 0);
    }
    assert!(wait_for("shared window close", || app.0.try_wait().unwrap()).success());
    let data: serde_json::Value = serde_json::from_slice(&fs::read(&path).unwrap()).unwrap();
    assert_eq!(data["AppIconId"], "wen");
    assert_eq!(data["TrayIconId"], "e");
    assert_eq!(data["MiniWindowXDips"], -960);
    assert_eq!(data["FixedWindowIsPinned"], false);
    assert!((data["WindowWidthDips"].as_f64().unwrap() - 499.).abs() < 1.);
    assert!((data["WindowHeightDips"].as_f64().unwrap() - 551.).abs() < 1.);
    let (app, _) = start(499., 551.);
    drop(app);
    fs::remove_dir_all(profile).unwrap();
}

#[test]
#[ignore = "requires Explorer notification area and an interactive Windows desktop"]
fn startup_tray_show_and_ocr_activation() {
    let _desktop = DESKTOP.lock().unwrap_or_else(|e| e.into_inner());
    let profile = std::env::temp_dir().join(format!(
        "easydict-activation-{}-{}",
        std::process::id(),
        std::time::SystemTime::now()
            .duration_since(std::time::UNIX_EPOCH)
            .unwrap()
            .as_nanos()
    ));
    let dir = profile.join("Easydict");
    fs::create_dir_all(&dir).unwrap();
    fs::write(dir.join("settings.json"),r#"{"MinimizeToTray":true,"MinimizeToTrayOnStartup":true,"CloseToBackground":true,"EnableShowWindowHotkey":true,"ShowWindowHotkey":"Ctrl+Alt+Shift+F22"}"#).unwrap();
    let spawn = |args: &[&str]| {
        App(Command::new(desktop_binary())
            .args(args)
            .env("LOCALAPPDATA", &profile)
            .spawn()
            .unwrap())
    };
    let primary = spawn(&["--startup"]);
    let pid = primary.0.id();
    let main = || {
        window(
            pid,
            null_mut(),
            null(),
            windows_sys::w!("Easydict · Rust rewrite"),
        )
    };
    let visible = || unsafe { IsWindowVisible(main()) != 0 };
    let signal = |args: &[&str]| {
        let mut other = spawn(args);
        assert!(wait_for("secondary process exits", || other.0.try_wait().unwrap()).success());
    };
    wait_for("primary ready", || {
        dir.join("rust-history.json").exists().then_some(())
    });
    signal(&["--startup"]);
    thread::sleep(Duration::from_millis(500));
    // Explorer can reject registration on managed desktops. The callback
    // window only survives a successful Shell_NotifyIconW(NIM_ADD).
    let tray = window(
        pid,
        null_mut(),
        windows_sys::w!("STATIC"),
        windows_sys::w!("EasydictRustTray"),
    );
    if std::env::var_os("EASYDICT_TEST_REQUIRE_TRAY").is_some() {
        assert!(
            !tray.is_null(),
            "Explorer did not accept the portable tray icon"
        );
    }
    if tray.is_null() {
        assert!(
            visible(),
            "tray unavailable: startup must leave the primary accessible"
        );
        unsafe {
            PostMessageW(main(), WM_CLOSE, 0, 0);
        }
        wait_for("background close", || (!visible()).then_some(()));
    } else {
        assert!(
            !visible(),
            "startup must be hidden when the tray icon is present"
        );
        unsafe {
            assert_ne!(
                PostMessageW(tray, WM_APP + 0x311, 1, WM_LBUTTONUP as isize),
                0
            );
        }
        wait_for("tray callback shows window", || visible().then_some(()));
        unsafe {
            PostMessageW(main(), WM_CLOSE, 0, 0);
        }
        wait_for("background close with tray", || (!visible()).then_some(()));
    }
    signal(&[]);
    wait_for("manual launch restores primary", || visible().then_some(()));
    assert!(window(pid, null_mut(), null(), windows_sys::w!("Easydict · 设置")).is_null());
    unsafe {
        PostMessageW(main(), WM_SYSCOMMAND, SC_MINIMIZE as usize, 0);
    }
    if tray.is_null() {
        wait_for("fallback taskbar minimum", || unsafe {
            (visible() && IsIconic(main()) != 0).then_some(())
        });
    } else {
        wait_for("minimize to tray", || (!visible()).then_some(()));
    }
    signal(&[]);
    wait_for("restore from minimum", || unsafe {
        (visible() && IsIconic(main()) == 0).then_some(())
    });
    let cancel = |owner: u32| {
        let overlay = wait_for("OCR activation", || {
            let h = window(
                owner,
                null_mut(),
                windows_sys::w!("EasydictRustOcrSelector"),
                null(),
            );
            (!h.is_null()).then_some(h)
        });
        unsafe {
            PostMessageW(overlay, WM_RBUTTONDOWN, 0, 0);
            for choice in [IDNO, IDYES] {
                let dialog = wait_for("OCR exit confirmation", || {
                    let h = window(
                        owner,
                        null_mut(),
                        windows_sys::w!("#32770"),
                        windows_sys::w!("Easydict"),
                    );
                    (!h.is_null() && GetWindow(h, GW_OWNER) == overlay && IsWindowVisible(h) != 0)
                        .then_some(h)
                });
                assert_ne!(PostMessageW(dialog, WM_COMMAND, choice as usize, 0), 0);
                wait_for("confirmation dismissed", || {
                    (IsWindow(dialog) == 0
                        && (choice == IDYES
                            || windows_sys::Win32::UI::Input::KeyboardAndMouse::IsWindowEnabled(
                                overlay,
                            ) != 0))
                        .then_some(())
                });
                if choice == IDNO {
                    assert_ne!(IsWindowVisible(overlay), 0);
                    PostMessageW(
                        overlay,
                        WM_KEYDOWN,
                        windows_sys::Win32::UI::Input::KeyboardAndMouse::VK_ESCAPE as usize,
                        0,
                    );
                }
            }
        }
        wait_for("OCR cancel", || unsafe {
            (IsWindow(overlay) == 0).then_some(())
        });
    };
    for arg in ["--ocr-translate", "easydict://ocr-translate/"] {
        signal(&[arg]);
        cancel(pid);
        wait_for("main restored", || visible().then_some(()));
    }
    // Exercise the packaged native host with actual redirected binary pipes.
    // Cargo's standalone app test builds only the desktop binary.
    let bridge = desktop_binary().with_file_name("easydict-native-bridge.exe");
    let browser = || {
        use std::process::Stdio;
        let mut child = Command::new(&bridge)
            .arg("chrome-extension://dmokdfinnomehfpmhoeekomncpobgagf/")
            .env("LOCALAPPDATA", &profile)
            .stdin(Stdio::piped())
            .stdout(Stdio::piped())
            .spawn()
            .unwrap();
        let msg = br#"{"action":"ocr-translate"}"#;
        let mut stdin = child.stdin.take().unwrap();
        stdin.write_all(&(msg.len() as u32).to_le_bytes()).unwrap();
        stdin.write_all(msg).unwrap();
        drop(stdin);
        let out = child.wait_with_output().unwrap();
        assert!(out.status.success());
        let len = u32::from_le_bytes(out.stdout[..4].try_into().unwrap()) as usize;
        assert_eq!(out.stdout.len(), len + 4);
        let response: serde_json::Value = serde_json::from_slice(&out.stdout[4..]).unwrap();
        assert_eq!(response["action"], "ocr-translate");
        response["success"].as_bool().unwrap()
    };
    if std::env::var_os("EASYDICT_TEST_BINARY").is_some() {
        assert!(browser());
        cancel(pid);
        wait_for("browser OCR restored", || visible().then_some(()));
    }
    drop(primary);
    if std::env::var_os("EASYDICT_TEST_BINARY").is_some() {
        assert!(!browser());
    }
    for entry in ["--ocr-translate", "easydict://ocr-translate/"] {
        let cold = spawn(&[entry]);
        cancel(cold.0.id());
        drop(cold);
    }
    fs::write(
        dir.join("settings.json"),
        r#"{"MinimizeToTray":false,"CloseToBackground":true,"EnableShowWindowHotkey":false}"#,
    )
    .unwrap();
    let no_key = spawn(&["--startup"]);
    let hwnd = wait_for("primary without shortcut", || {
        let h = window(
            no_key.0.id(),
            null_mut(),
            null(),
            windows_sys::w!("Easydict · Rust rewrite"),
        );
        (!h.is_null() && unsafe { IsWindowVisible(h) != 0 }).then_some(h)
    });
    let has_tray = !window(
        no_key.0.id(),
        null_mut(),
        windows_sys::w!("STATIC"),
        windows_sys::w!("EasydictRustTray"),
    )
    .is_null();
    unsafe {
        PostMessageW(hwnd, WM_CLOSE, 0, 0);
    }
    wait_for("background restore path", || unsafe {
        (if has_tray {
            IsWindowVisible(hwnd) == 0
        } else {
            IsWindowVisible(hwnd) != 0 && IsIconic(hwnd) != 0
        })
        .then_some(())
    });
    drop(no_key);
    fs::remove_dir_all(profile).unwrap();
}

#[test]
#[ignore = "requires a stationary pointer and interactive desktop with English OCR"]
fn hover_word_to_nonactivating_preview() {
    let _desktop = DESKTOP.lock().unwrap_or_else(|e| e.into_inner());
    let listener = TcpListener::bind("127.0.0.1:0").unwrap();
    listener.set_nonblocking(true).unwrap();
    let endpoint = format!(
        "http://{}/v1/chat/completions",
        listener.local_addr().unwrap()
    );
    let profile = std::env::temp_dir().join(format!(
        "hover-{}-{}",
        std::process::id(),
        std::time::SystemTime::now()
            .duration_since(std::time::UNIX_EPOCH)
            .unwrap()
            .as_nanos()
    ));
    let dir = profile.join("Easydict");
    fs::create_dir_all(&dir).unwrap();
    let config = serde_json::json!({
        "HoverWordLookupEnabled":true,"HoverWordLookupModifier":"None",
        "HoverWordLookupDelayMs":350,"HoverWordLookupUseOcrFallback":true,
        "HoverWordLookupServiceId":"ollama","OllamaEndpoint":endpoint,
        "MiniWindowEnabledServices":["ollama","custom-openai","openai"],
        "MiniWindowServiceEnabledQuery":{"openai":false},
        "MainWindowEnabledServices":["custom-openai"],
        "CustomOpenAiEndpoint":endpoint,
        "OcrLanguage":"en-US","FirstLanguage":"zh","SecondLanguage":"en",
        "HistoryEnabled":true,"EnableTranslateSelectionHotkey":false,
        "EnableOcrTranslateHotkey":false,"EnableSilentOcrHotkey":false
    });
    fs::write(dir.join("settings.json"), config.to_string()).unwrap();
    struct Fixture(HWND, HGDIOBJ);
    impl Drop for Fixture {
        fn drop(&mut self) {
            unsafe {
                DestroyWindow(self.0);
                DeleteObject(self.1);
            }
        }
    }
    let fixture = unsafe {
        SetThreadDpiAwarenessContext(DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2);
        let mut p = std::mem::zeroed();
        assert_ne!(GetCursorPos(&mut p), 0);

        // WindowFromPoint skips STATIC labels and can hit the translator beneath.
        let hwnd = CreateWindowExW(
            WS_EX_TOOLWINDOW | WS_EX_TOPMOST | WS_EX_NOACTIVATE,
            windows_sys::w!("BUTTON"),
            windows_sys::w!("WORLD"),
            WS_POPUP | WS_VISIBLE,
            p.x - 260,
            p.y - 75,
            520,
            150,
            null_mut(),
            null_mut(),
            GetModuleHandleW(null()),
            null(),
        );
        assert!(!hwnd.is_null());
        let font = CreateFontW(
            38,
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
        SendMessageW(hwnd, WM_SETFONT, font as usize, 1);
        UpdateWindow(hwnd);
        DwmFlush();
        assert_eq!(WindowFromPoint(p), hwnd);
        Fixture(hwnd, font)
    };
    let app = App(Command::new(desktop_binary())
        .env("LOCALAPPDATA", &profile)
        .env("OPENAI_ENDPOINT", &endpoint)
        .env("OPENAI_API_KEY", "test-only")
        .env("CUSTOM_OPENAI_API_KEY", "test-only")
        .env("CUSTOM_OPENAI_ENDPOINT", &endpoint)
        .env("OLLAMA_ENDPOINT", endpoint)
        .env("NO_PROXY", "127.0.0.1")
        .spawn()
        .unwrap());
    let (mut stream, request, _) = receive(&listener);
    assert!(
        request["messages"]
            .to_string()
            .to_uppercase()
            .contains("WORLD")
    );
    assert!(!request.to_string().contains("base64"));
    let preview = || {
        window(
            app.0.id(),
            null_mut(),
            windows_sys::w!("EasydictRustHover"),
            null(),
        )
    };
    let loading = wait_for("loading preview", || {
        let h = preview();
        (!h.is_null()).then_some(h)
    });
    let response = "data: {\"choices\":[{\"delta\":{\"content\":\"你好\"}}]}\n\ndata: [DONE]\n\n";
    write!(stream,"HTTP/1.1 200 OK\r\nContent-Type: text/event-stream\r\nContent-Length: {}\r\nConnection: close\r\n\r\n{}",response.len(),response).unwrap();
    drop(stream);
    let translated = wait_for("translated preview", || {
        let h = preview();
        (!h.is_null() && h != loading && unsafe { IsWindowVisible(h) } != 0).then_some(h)
    });
    unsafe {
        assert_ne!(IsWindowVisible(translated), 0);
        assert_ne!(translated, GetForegroundWindow());
    }
    // First launch creates an empty ledger as a migration marker.
    assert_eq!(
        fs::read_to_string(dir.join("rust-history.json")).unwrap(),
        "[]"
    );
    assert!(listener.accept().is_err());
    unsafe {
        let dpi = GetDpiForWindow(translated) as isize;
        assert_ne!(
            PostMessageW(
                translated,
                WM_LBUTTONDOWN,
                1,
                (268 * dpi / 96) | ((22 * dpi / 96) << 16)
            ),
            0
        );
    }
    wait_for("hover button to dismiss popup", || {
        preview().is_null().then_some(())
    });
    // Both auto rows must start before either response is released.
    let first = receive(&listener);
    let second = receive(&listener);
    for (mut stream, mini, _) in [second, first] {
        assert!(
            mini["messages"]
                .to_string()
                .to_uppercase()
                .contains("WORLD")
        );
        write!(stream,"HTTP/1.1 200 OK\r\nContent-Type: text/event-stream\r\nContent-Length: {}\r\nConnection: close\r\n\r\n{}",response.len(),response).unwrap();
        drop(stream);
    }
    wait_for("mini profile result", || {
        assert!(listener.accept().is_err(), "manual service was called");
        let rows: Vec<serde_json::Value> =
            serde_json::from_slice(&fs::read(dir.join("rust-history.json")).ok()?).ok()?;
        if rows.len() < 2 {
            return None;
        }
        assert_eq!(rows.len(), 2);
        for expected in ["ollama", "custom"] {
            assert!(rows.iter().any(|row| {
                row["service"]
                    .as_str()
                    .unwrap()
                    .to_lowercase()
                    .contains(expected)
                    && row["translation"] == "你好"
            }));
        }
        Some(())
    });
    assert!(preview().is_null());
    drop(app);
    drop(fixture);
    fs::remove_dir_all(profile).unwrap();
}

#[test]
#[ignore = "needs an interactive Windows desktop for the Slint practice selection"]
fn quick_start_offline_then_selected_text_practice() {
    let _desktop = DESKTOP.lock().unwrap_or_else(|e| e.into_inner());
    let listener = TcpListener::bind("127.0.0.1:0").unwrap();
    listener.set_nonblocking(true).unwrap();
    // Keep the origin local and idle. Only the configured proxy answers.
    let origin = TcpListener::bind("127.0.0.1:0").unwrap();
    origin.set_nonblocking(true).unwrap();
    let endpoint = format!(
        "http://{}/v1/chat/completions",
        origin.local_addr().unwrap()
    );
    let proxy = format!("http://{}", listener.local_addr().unwrap());
    let profile = std::env::temp_dir().join(format!(
        "easydict-practice-{}-{}",
        std::process::id(),
        std::time::SystemTime::now()
            .duration_since(std::time::UNIX_EPOCH)
            .unwrap()
            .as_nanos()
    ));
    let dir = profile.join("Easydict");
    fs::create_dir_all(&dir).unwrap();
    let path = dir.join("settings.json");
    fs::write(
        &path,
        serde_json::json!({
            "QuickStartAutoShowPending":true,
            "ProxyEnabled":true,"ProxyUri":proxy,"ProxyBypassLocal":false,
            "MiniWindowEnabledServices":["ollama"],"OllamaEndpoint":endpoint,
            "FirstLanguage":"en","SecondLanguage":"zh"
        })
        .to_string(),
    )
    .unwrap();
    let launch = || {
        App(Command::new(desktop_binary())
            .env("LOCALAPPDATA", &profile)
            .env("OLLAMA_ENDPOINT", &endpoint)
            .env("SLINT_BACKEND", "winit-software")
            .env("NO_PROXY", "127.0.0.1")
            .spawn()
            .unwrap())
    };
    let flag = |key: &str| -> Option<bool> {
        let settings: serde_json::Value = serde_json::from_slice(&fs::read(&path).ok()?).ok()?;
        settings[key].as_bool()
    };
    unsafe {
        SetThreadDpiAwarenessContext(DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2);
    }
    let main = |app: &App| {
        wait_for("quick start window", || {
            let h = window(
                app.0.id(),
                null_mut(),
                null(),
                windows_sys::w!("Easydict · Rust rewrite"),
            );
            (!h.is_null() && unsafe { IsWindowVisible(h) } != 0).then_some(h)
        })
    };
    let app = launch();
    let hwnd = main(&app);
    wait_for("first launch saved", || {
        flag("QuickStartHasBeenShown").filter(|f| *f)
    });
    assert_eq!(flag("QuickStartAutoShowPending"), Some(false));
    let mut rect = unsafe { std::mem::zeroed() };
    unsafe {
        assert_ne!(GetClientRect(hwnd, &mut rect), 0);
    }
    let post = |msg, down: bool, x: i32, y: i32| unsafe {
        let point = (x * rect.right / 900) | ((y * rect.bottom / 950) << 16);
        assert_ne!(PostMessageW(hwnd, msg, down as usize, point as isize), 0);
        thread::sleep(Duration::from_millis(45));
    };
    let click = |x, y| {
        post(WM_MOUSEMOVE, false, x, y);
        post(WM_LBUTTONDOWN, true, x, y);
        post(WM_LBUTTONUP, false, x, y);
        thread::sleep(Duration::from_millis(150));
    };
    thread::sleep(Duration::from_millis(500));
    click(650, 205);
    click(140, 835);
    click(730, 835);
    assert!(listener.accept().is_err(), "offline preview sent a request");
    // Start within the text, past the inset at the left edge of the card.
    post(WM_MOUSEMOVE, false, 76, 270);
    post(WM_LBUTTONDOWN, true, 76, 270);
    for x in (85..=220).step_by(15) {
        post(WM_MOUSEMOVE, true, x, 270);
    }
    post(WM_LBUTTONUP, false, 220, 270);
    click(420, 365);
    let (mut stream, body, headers) = receive(&listener);
    assert!(headers.starts_with(&format!("post {endpoint} http/1.1")));
    assert_eq!(
        origin.accept().unwrap_err().kind(),
        std::io::ErrorKind::WouldBlock
    );
    let content = body["messages"][1]["content"].as_str().unwrap();
    assert!(
        content.contains("small") && !content.contains("difference"),
        "{content}"
    );
    let response = "data: {\"choices\":[{\"delta\":{\"content\":\"小改变\"}}]}\n\ndata: [DONE]\n\n";
    write!(stream,"HTTP/1.1 200 OK\r\nContent-Type: text/event-stream\r\nContent-Length: {}\r\nConnection: close\r\n\r\n{}",response.len(),response).unwrap();
    drop(stream);
    wait_for("successful selection practice", || {
        flag("QuickStartPracticeSucceeded").filter(|f| *f)
    });
    assert_eq!(flag("SupportInvitationWasShown"), Some(true));
    drop(app);
    let saved = fs::metadata(&path).unwrap().modified().unwrap();
    let app = launch();
    main(&app);
    thread::sleep(Duration::from_millis(500));
    // Re-opening the guide writes progress. Ordinary second launch must leave it alone.
    assert_eq!(fs::metadata(&path).unwrap().modified().unwrap(), saved);
    assert!(
        !dir.join("rust-history.json").is_file()
            || !fs::read_to_string(dir.join("rust-history.json"))
                .unwrap()
                .contains("小改变")
    );
    assert!(listener.accept().is_err());
    drop(app);
    fs::remove_dir_all(profile).unwrap();
}

#[test]
#[ignore = "launches the desktop executable with an isolated history ledger"]
fn startup_expires_ocr_history_without_deleting_favorites() {
    let _desktop = DESKTOP.lock().unwrap_or_else(|e| e.into_inner());
    let now = std::time::SystemTime::now()
        .duration_since(std::time::UNIX_EPOCH)
        .unwrap();
    let profile = std::env::temp_dir().join(format!(
        "easydict-expiry-{}-{}",
        std::process::id(),
        now.as_nanos()
    ));
    let dir = profile.join("Easydict");
    fs::create_dir_all(&dir).unwrap();
    fs::write(
        dir.join("settings.json"),
        r#"{"HistoryRetentionDays":1,"HistoryEnabled":false}"#,
    )
    .unwrap();
    let file = dir.join("rust-history.json");
    let old = now.as_secs() - 2 * 86400;
    let row = |source: &str, created_at: u64| {
        serde_json::json!({
            "kind":"screenshot_translation","created_at":created_at,"service":"Local",
            "source":source,"translation":"你好","from":"en","to":"zh"
        })
    };
    let mut starred = row("saved", old);
    starred["favorite"] = true.into();
    starred["pinned"] = true.into();
    starred["tags"] = serde_json::json!(["OCR"]);
    starred["note"] = "work".into();
    let rows = [row("recent", now.as_secs()), starred, row("expired", old)];
    fs::write(&file, serde_json::to_vec(&rows).unwrap()).unwrap();
    let app = App(Command::new(desktop_binary())
        .env("LOCALAPPDATA", &profile)
        .spawn()
        .unwrap());
    let kept = wait_for("startup pruning", || {
        let rows: Vec<serde_json::Value> = serde_json::from_slice(&fs::read(&file).ok()?).ok()?;
        (rows.len() == 2).then_some(rows)
    });
    assert_eq!(kept[0]["source"], "recent");
    assert_eq!(kept[0]["hidden"], false);
    assert_eq!(kept[1]["source"], "saved");
    assert_eq!(kept[1]["hidden"], true);
    for field in ["favorite", "pinned", "tags", "note", "kind", "translation"] {
        assert_eq!(kept[1][field], rows[1][field]);
    }
    drop(app);
    fs::remove_dir_all(profile).unwrap();
}

#[test]
#[ignore = "interactive desktop, stationary pointer, double-clicks a local EDIT fixture"]
fn mouse_selection_to_mini() {
    if std::env::var_os("EASYDICT_TEST_MOUSE_SELECTION").is_none() {
        return;
    }
    use windows_sys::Win32::UI::Input::KeyboardAndMouse::*;
    let _desktop = DESKTOP.lock().unwrap_or_else(|e| e.into_inner());
    let listener = TcpListener::bind("127.0.0.1:0").unwrap();
    listener.set_nonblocking(true).unwrap();
    let endpoint = format!(
        "http://{}/v1/chat/completions",
        listener.local_addr().unwrap()
    );
    let profile = std::env::temp_dir().join(format!(
        "easydict-selection-{}-{}",
        std::process::id(),
        std::time::SystemTime::now()
            .duration_since(std::time::UNIX_EPOCH)
            .unwrap()
            .as_nanos()
    ));
    let dir = profile.join("Easydict");
    fs::create_dir_all(&dir).unwrap();
    let service_action = std::env::var_os("EASYDICT_TEST_MOUSE_ACTION").is_some();
    fs::write(
        dir.join("settings.json"),
        serde_json::json!({
            "TextActions":[{"Id":"service:ollama","Title":"Ollama","Type":"RunService","ServiceId":"ollama","ShowOnPopButton":true}],
            "MiniWindowServiceEnabledQuery":{"ollama":!service_action,"custom-openai":service_action},
            "MouseSelectionTranslate":true,"MouseSelectionPopDelayMs":220,
            "HoverWordLookupEnabled":true,"HoverWordLookupModifier":"None",
            "HoverWordLookupServiceId":"mdx::fixture","HoverWordLookupUseOcrFallback":false,
            "HoverWordLookupDelayMs":350,"AppTheme":"Dark",
            "MainWindowEnabledServices":[],"MiniWindowEnabledServices":["ollama","custom-openai"],"HistoryEnabled":true,
            "FirstLanguage":"en","SecondLanguage":"zh","OllamaEndpoint":endpoint,
            "ClipboardMonitoring":false,"QuickStartHasBeenShown":true
        })
        .to_string(),
    )
    .unwrap();
    let app = App(Command::new(desktop_binary())
        .env("LOCALAPPDATA", &profile)
        .env("OLLAMA_ENDPOINT", &endpoint)
        .env("CUSTOM_OPENAI_ENDPOINT", &endpoint)
        .env("CUSTOM_OPENAI_API_KEY", "test-only")
        .env("NO_PROXY", "127.0.0.1")
        .env_remove("EASYDICT_DEBUG_DISABLE_MOUSE_SELECTION_TRANSLATE")
        .spawn()
        .unwrap());
    wait_for("main window", || {
        let h = window(
            app.0.id(),
            null_mut(),
            null(),
            windows_sys::w!("Easydict · Rust rewrite"),
        );
        (!h.is_null()).then_some(())
    });
    thread::sleep(Duration::from_millis(500));
    unsafe {
        SetThreadDpiAwarenessContext(DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2);
        let mut pt = std::mem::zeroed();
        assert_ne!(GetCursorPos(&mut pt), 0);
        let module = GetModuleHandleW(null());
        let host = CreateWindowExW(
            WS_EX_TOPMOST | WS_EX_TOOLWINDOW,
            windows_sys::w!("STATIC"),
            null(),
            WS_POPUP | WS_VISIBLE,
            pt.x - 35,
            pt.y - 9,
            300,
            80,
            null_mut(),
            null_mut(),
            module,
            null(),
        );
        assert!(!host.is_null());
        let edit = CreateWindowExW(
            0,
            windows_sys::w!("EDIT"),
            windows_sys::w!("translation example"),
            WS_CHILD | WS_VISIBLE,
            0,
            0,
            300,
            80,
            host,
            null_mut(),
            module,
            null(),
        );
        assert!(!edit.is_null());
        SetForegroundWindow(host);
        SetFocus(edit);
        UpdateWindow(host);
        let clicks = [
            MOUSEEVENTF_LEFTDOWN,
            MOUSEEVENTF_LEFTUP,
            MOUSEEVENTF_LEFTDOWN,
            MOUSEEVENTF_LEFTUP,
        ]
        .map(|flags| {
            let mut input: INPUT = std::mem::zeroed();
            input.r#type = INPUT_MOUSE;
            input.Anonymous.mi.dwFlags = flags;
            input
        });
        let mut current = std::mem::zeroed();
        assert_ne!(GetCursorPos(&mut current), 0);
        assert_eq!((current.x, current.y), (pt.x, pt.y));
        assert_eq!(GetForegroundWindow(), host);
        assert_eq!(WindowFromPoint(current), edit);
        assert_eq!(
            SendInput(4, clicks.as_ptr(), std::mem::size_of::<INPUT>() as i32),
            4
        );
        let popup = wait_for("selection pop button", || {
            let h = window(
                app.0.id(),
                null_mut(),
                windows_sys::w!("EasydictRustSelection"),
                null(),
            );
            (!h.is_null() && IsWindowVisible(h) != 0).then_some(h)
        });
        // Pump the fixture's UIA messages past the hover dwell time. The selection
        // toolbar must retain priority even without a hover modifier.
        let start = Instant::now();
        wait_for("selection retains priority", || {
            let preview = window(
                app.0.id(),
                null_mut(),
                windows_sys::w!("EasydictRustHover"),
                null(),
            );
            assert!(preview.is_null() || IsWindowVisible(preview) == 0);
            assert_ne!(IsWindowVisible(popup), 0);
            (start.elapsed() > Duration::from_millis(750)).then_some(())
        });
        assert_eq!(GetForegroundWindow(), host);
        assert_eq!(
            listener.accept().unwrap_err().kind(),
            std::io::ErrorKind::WouldBlock
        );
        let x = if service_action { 50 } else { 15 };
        let dpi = GetDpiForWindow(popup) as isize;
        // Check native hit testing as well as dispatch. Alpha-zero areas
        // of a layered window would otherwise click through to the source.
        let mut bounds = std::mem::zeroed();
        assert_ne!(GetWindowRect(popup, &mut bounds), 0);
        assert_eq!(bounds.right - bounds.left, (65 * dpi / 96) as i32);
        assert_eq!(bounds.bottom - bounds.top, (30 * dpi / 96) as i32);
        for offset in [1, 15, 36, 50] {
            let p = windows_sys::Win32::Foundation::POINT {
                x: bounds.left + (offset * dpi / 96) as i32,
                y: bounds.top + (15 * dpi / 96) as i32,
            };
            assert_eq!(WindowFromPoint(p), popup);
        }
        let hit = ((15 * dpi / 96) << 16) | (x * dpi / 96);
        PostMessageW(popup, WM_LBUTTONDOWN, 1, hit);
        PostMessageW(popup, WM_LBUTTONUP, 0, hit);
        let (mut stream, request, _) = receive(&listener);
        let text = request["messages"][1]["content"].as_str().unwrap();
        assert!(text.contains("translation") && !text.contains("example"));
        let response =
            "data: {\"choices\":[{\"delta\":{\"content\":\"译文\"}}]}\n\ndata: [DONE]\n\n";
        write!(stream,"HTTP/1.1 200 OK\r\nContent-Type: text/event-stream\r\nContent-Length: {}\r\nConnection: close\r\n\r\n{}",response.len(),response).unwrap();
        drop(stream);
        wait_for("selected service result", || {
            assert!(
                listener.accept().is_err(),
                "another service received the selection"
            );
            let rows: Vec<serde_json::Value> =
                serde_json::from_slice(&fs::read(dir.join("rust-history.json")).ok()?).ok()?;
            let row = rows.first()?;
            assert!(
                row["service"]
                    .as_str()
                    .unwrap()
                    .to_ascii_lowercase()
                    .contains("ollama")
            );
            assert_eq!(row["translation"], "译文");
            Some(())
        });
        DestroyWindow(host);
    }
    drop(app);
    fs::remove_dir_all(profile).unwrap();
}

#[test]
#[ignore = "interactive desktop and free Ctrl+Alt+Shift+F24"]
fn selection_shortcut_discards_stale_focus_and_reads_edit_without_copy() {
    if isolated_desktop("selection_shortcut_discards_stale_focus_and_reads_edit_without_copy") {
        return;
    }
    use windows_sys::Win32::UI::Input::KeyboardAndMouse::SetFocus;
    let _desktop = DESKTOP.lock().unwrap_or_else(|e| e.into_inner());
    let profile = std::env::temp_dir().join(format!("easydict-shortcut-{}", uuid::Uuid::new_v4()));
    let dir = profile.join("Easydict");
    fs::create_dir_all(&dir).unwrap();
    let listener = TcpListener::bind("127.0.0.1:0").unwrap();
    listener.set_nonblocking(true).unwrap();
    let endpoint = format!(
        "http://{}/v1/chat/completions",
        listener.local_addr().unwrap()
    );
    fs::write(
        dir.join("settings.json"),
        serde_json::json!({
            "EnableTranslateSelectionHotkey":true,"TranslateSelectionHotkey":"Ctrl+Alt+Shift+F24",
            "MouseSelectionTranslate":false,"HoverWordLookupEnabled":false,
            "MainWindowEnabledServices":["ollama"],"RustSelectedService":"ollama",
            "FirstLanguage":"en","SecondLanguage":"zh","RustAutoDirection":false,
            "ClipboardMonitoring":false,"QuickStartHasBeenShown":true,"OllamaEndpoint":endpoint
        })
        .to_string(),
    )
    .unwrap();
    let app = App(Command::new(desktop_binary())
        .env("LOCALAPPDATA", &profile)
        .env("OLLAMA_ENDPOINT", &endpoint)
        .env("NO_PROXY", "127.0.0.1")
        .spawn()
        .unwrap());
    let key = wait_for("selection shortcut", || {
        let hwnd = window(
            app.0.id(),
            HWND_MESSAGE,
            windows_sys::w!("STATIC"),
            windows_sys::w!("EasydictRustHotkey"),
        );
        (!hwnd.is_null()).then_some(hwnd)
    });
    thread::sleep(Duration::from_millis(450));
    unsafe {
        let fixture = || {
            let module = GetModuleHandleW(null());
            let host = CreateWindowExW(
                WS_EX_TOOLWINDOW | WS_EX_TOPMOST,
                windows_sys::w!("STATIC"),
                null(),
                WS_POPUP | WS_VISIBLE,
                100,
                100,
                300,
                60,
                null_mut(),
                null_mut(),
                module,
                null(),
            );
            assert!(!host.is_null());
            let edit = CreateWindowExW(
                0,
                windows_sys::w!("EDIT"),
                windows_sys::w!("orchard example"),
                WS_CHILD | WS_VISIBLE,
                0,
                0,
                300,
                60,
                host,
                null_mut(),
                module,
                null(),
            );
            assert!(!edit.is_null());
            SetForegroundWindow(host);
            SetFocus(edit);
            SendMessageW(edit, 0xb1, 0, 7);
            assert_eq!(GetForegroundWindow(), host);
            host
        };
        let first = fixture();
        let baseline = easydict_windows::clipboard::sequence_number();
        // Synchronous dispatch fixes the source before a second window in
        // the same process takes focus during the shortcut's settling delay.
        SendMessageW(key, WM_HOTKEY, 2, 0);
        let second = fixture();
        let started = Instant::now();
        wait_for("stale selection ignored", || {
            assert!(listener.accept().is_err());
            assert_eq!(GetForegroundWindow(), second);
            (started.elapsed() >= Duration::from_millis(650)).then_some(())
        });
        SendMessageW(key, WM_HOTKEY, 2, 0);
        let (mut stream, request, _) = receive(&listener);
        let prompt = request["messages"][1]["content"].as_str().unwrap();
        assert!(prompt.contains("orchard") && !prompt.contains("example"));
        assert_eq!(baseline, easydict_windows::clipboard::sequence_number());
        let body = "data: {\"choices\":[{\"delta\":{\"content\":\"果园\"}}]}\n\ndata: [DONE]\n\n";
        write!(stream,"HTTP/1.1 200 OK\r\nContent-Type: text/event-stream\r\nContent-Length: {}\r\nConnection: close\r\n\r\n{}",body.len(),body).unwrap();
        DestroyWindow(second);
        DestroyWindow(first);
    }
    drop(app);
    fs::remove_dir_all(profile).unwrap();
}

#[test]
#[ignore = "requires an interactive Windows desktop and free Ctrl+Alt+F17/F18 with Shift variants"]
fn shift_profile_shortcuts_toggle_shared_window_without_capture() {
    if isolated_desktop("shift_profile_shortcuts_toggle_shared_window_without_capture") {
        return;
    }
    let _desktop = DESKTOP.lock().unwrap_or_else(|e| e.into_inner());
    let profile = std::env::temp_dir().join(format!("easydict-toggle-{}", uuid::Uuid::new_v4()));
    let dir = profile.join("Easydict");
    fs::create_dir_all(&dir).unwrap();
    fs::write(dir.join("settings.json"),r#"{"EnableShowMiniWindowHotkey":true,"ShowMiniWindowHotkey":"Ctrl＋Alt＋F17","EnableShowFixedWindowHotkey":true,"ShowFixedWindowHotkey":"Ctrl Alt F18","CloseToBackground":false,"AlwaysOnTop":true,"MouseSelectionTranslate":false}"#).unwrap();
    let app = App(Command::new(desktop_binary())
        .env("LOCALAPPDATA", &profile)
        .spawn()
        .unwrap());
    let pid = app.0.id();
    let main = wait_for("shared panel", || unsafe {
        let h = window(
            pid,
            null_mut(),
            null(),
            windows_sys::w!("Easydict · Rust rewrite"),
        );
        (!h.is_null() && IsWindowVisible(h) != 0).then_some(h)
    });
    let press = |id| unsafe {
        let mut count = 0;
        let mut h = null_mut();
        loop {
            h = FindWindowExW(
                HWND_MESSAGE,
                h,
                windows_sys::w!("STATIC"),
                windows_sys::w!("EasydictRustHotkey"),
            );
            if h.is_null() {
                break;
            }
            let mut owner = 0;
            GetWindowThreadProcessId(h, &mut owner);
            if owner == pid {
                assert_ne!(PostMessageW(h, WM_HOTKEY, id, 0), 0);
                count += 1;
            }
        }
        assert_eq!(count, 4);
    };
    thread::sleep(Duration::from_millis(700));
    // Request Mini on a foreground window we own, then toggle before
    // its capture delay expires. The pending callback must not reopen it.
    let host = unsafe {
        let h = CreateWindowExW(
            WS_EX_TOOLWINDOW,
            windows_sys::w!("STATIC"),
            null(),
            WS_POPUP | WS_VISIBLE,
            10,
            10,
            100,
            40,
            null_mut(),
            null_mut(),
            GetModuleHandleW(null()),
            null(),
        );
        assert!(!h.is_null());
        SetForegroundWindow(h);
        assert_eq!(GetForegroundWindow(), h);
        h
    };
    press(5);
    for id in [7, 8] {
        press(id);
        wait_for("Shift hides shared panel", || unsafe {
            (IsWindowVisible(main) == 0).then_some(())
        });
        thread::sleep(Duration::from_millis(400));
        assert_eq!(unsafe { IsWindowVisible(main) }, 0);
        if id == 7 {
            unsafe {
                DestroyWindow(host);
            }
        }
        press(id);
        wait_for("Shift restores shared panel", || unsafe {
            (IsWindowVisible(main) != 0 && IsIconic(main) == 0).then_some(())
        });
    }
    drop(app);
    fs::remove_dir_all(profile).unwrap();
}
