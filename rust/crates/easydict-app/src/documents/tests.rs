use super::*;
use slint::platform::{
    self,
    software_renderer::{MinimalSoftwareWindow, RepaintBufferType},
};
use std::{
    io::{BufRead, BufReader, Read, Write},
    net::TcpListener,
    sync::mpsc::{self, Sender},
    time::Duration,
};

type Task = Box<dyn FnOnce() + Send>;
#[derive(Clone)]
struct Headless(Sender<Task>);
impl platform::Platform for Headless {
    fn create_window_adapter(
        &self,
    ) -> Result<Rc<dyn platform::WindowAdapter>, slint::PlatformError> {
        Ok(MinimalSoftwareWindow::new(RepaintBufferType::NewBuffer))
    }
    fn new_event_loop_proxy(&self) -> Option<Box<dyn platform::EventLoopProxy>> {
        Some(Box::new(self.clone()))
    }
}
impl platform::EventLoopProxy for Headless {
    fn quit_event_loop(&self) -> Result<(), slint::EventLoopError> {
        Ok(())
    }
    fn invoke_from_event_loop(&self, task: Task) -> Result<(), slint::EventLoopError> {
        self.0
            .send(task)
            .map_err(|_| slint::EventLoopError::EventLoopTerminated)
    }
}

#[test]
fn document_window_import_translate_export() {
    let (tx, rx) = mpsc::channel();
    platform::set_platform(Box::new(Headless(tx))).unwrap();
    // Slint supports a single event-loop proxy per process. Exercise the
    // saved-items worker on this same UI thread before starting the server.
    crate::mdx::manage::verify(|| rx.recv_timeout(Duration::from_secs(5)).unwrap()());
    crate::anki::tests::verify(|| rx.recv_timeout(Duration::from_secs(5)).unwrap()());
    crate::tests::verify_saved_items(|| rx.recv_timeout(Duration::from_secs(5)).unwrap()());
    let server = TcpListener::bind("127.0.0.1:0").unwrap();
    let settings = easydict_core::AppSettings::default();
    let mut ollama = configured_ollama_config(&settings);
    ollama.endpoint = format!(
        "http://{}/v1/chat/completions",
        server.local_addr().unwrap()
    );
    let providers = Providers {
        presets: Default::default(),
        provider_keys: Default::default(),
        deepl_use_free_api: Default::default(),
        deepl_use_quality_optimized: Default::default(),
        gemini_model: Default::default(),
        ollama_config: Arc::new(Mutex::new(ollama)),
        openai_config: Arc::new(Mutex::new(configured_openai_config(&settings))),
        custom_openai_config: Arc::new(Mutex::new(configured_custom_openai_config(&settings))),
        glossary_terms: Arc::new(vec![("术语".into(), "词汇".into())].into()),
    };
    let dir = std::env::temp_dir().join(format!(
        "easydict-document-{}-{}",
        std::process::id(),
        std::time::SystemTime::now()
            .duration_since(std::time::UNIX_EPOCH)
            .unwrap()
            .as_nanos()
    ));
    std::fs::create_dir(&dir).unwrap();
    let input = dir.join("input.md");
    let output = dir.join("result.html");
    let destination = Rc::new(std::cell::RefCell::new(output.clone()));
    let source = "# Example\n\nExample\n\nRetryMe\n\n~~~\nprivate_code\n~~~\n";
    std::fs::write(&input, source).unwrap();
    let engine = Arc::new(AtomicU8::new(10));
    let selection = Rc::new(std::cell::RefCell::new(vec![input.clone()]));
    let create = || {
        install(
            providers.clone(),
            engine.clone(),
            Arc::new(AtomicU8::new(source_language_index("en"))),
            Arc::new(AtomicU8::new(language_index("zh"))),
            Arc::new(Mutex::new(
                SettingsFile::load_or_default(&dir.join("settings.json")).unwrap(),
            )),
            dir.join("jobs.db"),
            {
                let input = selection.clone();
                let output = destination.clone();
                move |_, save| {
                    if save {
                        vec![output.borrow().clone()]
                    } else {
                        input.borrow().clone()
                    }
                }
            },
        )
        .unwrap()
    };
    let settings_path = dir.join("settings.json");
    std::fs::write(
        &settings_path,
        r#"{"LongDocPageRange":" 2-6 ","UnknownKey":"kept"}"#,
    )
    .unwrap();
    let window = create();
    assert_eq!(window.get_pages(), "2-6");
    window.set_pages(" 3,5 ".into());
    window.invoke_pages_edited(window.get_pages());
    let drain = |window: &DocumentWindow| {
        while window.get_busy() {
            rx.recv_timeout(Duration::from_secs(10)).unwrap()();
        }
    };
    window.invoke_present();
    assert_eq!(window.get_concurrency(), 4);
    assert!(!window.get_persistent());
    assert!(!dir.join("jobs.db").exists());
    window.invoke_switch_store(true);
    assert!(window.get_persistent());
    assert!(window.get_can_prompt() && window.get_context_enabled());
    window.set_custom_prompt("Use concise {to}".into());
    window.set_concurrency(2);
    window.invoke_load();
    drain(&window);
    assert_eq!(window.get_pages(), " 3,5 ");
    assert_eq!(window.get_source(), source);
    assert!(window.get_markdown());
    engine.store(0, Ordering::Relaxed);
    window.invoke_start(false);
    assert!(!window.get_busy());
    engine.store(10, Ordering::Relaxed);
    window.invoke_present();
    let responder = std::thread::spawn(move || {
        let mut attempts = 0;
        let mut successes = 0;
        for i in 0..5 {
            let (mut stream, _) = server.accept().unwrap();
            stream
                .set_read_timeout(Some(Duration::from_secs(5)))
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
            let body = String::from_utf8(body).unwrap();
            assert!(!body.contains("private_code"));
            if i == 0 {
                assert!(
                    body.contains("Analyze this document page")
                        && body.contains("Example")
                        && body.contains("RetryMe")
                );
                let reply =
                    serde_json::json!({"summary":"Test guide","glossary":{"Example":"事例"}});
                let message =
                    serde_json::json!({"choices":[{"delta":{"content":reply.to_string()}}]});
                let data = format!("data: {message}\n\ndata: [DONE]\n\n");
                write!(stream,"HTTP/1.1 200 OK\r\nContent-Type: text/event-stream\r\nContent-Length: {}\r\nConnection: close\r\n\r\n{}",data.len(),data).unwrap();
                continue;
            }
            assert!(body.contains("Test guide") && body.contains("Use concise Chinese"));
            assert_eq!(body.contains("事例"), body.contains("Example"));
            if body.contains("RetryMe") {
                attempts += 1;
                if attempts <= 2 {
                    write!(
                        stream,
                        "HTTP/1.1 400 Bad Request\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"
                    )
                    .unwrap();
                    continue;
                }
            } else {
                assert!(body.contains("Example"));
                successes += 1;
            }
            let data =
                "data: {\"choices\":[{\"delta\":{\"content\":\"术语\"}}]}\n\ndata: [DONE]\n\n";
            write!(stream,"HTTP/1.1 200 OK\r\nContent-Type: text/event-stream\r\nContent-Length: {}\r\nConnection: close\r\n\r\n{}",data.len(),data).unwrap();
        }
        assert_eq!((successes, attempts), (1, 3));
    });
    window.invoke_start(false);
    drain(&window);
    assert!(window.get_retryable());
    assert_eq!(
        window.get_translation().as_str(),
        source.replace("Example", "词汇")
    );
    assert!(window.get_has_jobs());
    window.hide().unwrap();
    drop(window);
    let window = create();
    window.invoke_present();
    assert_eq!(window.get_concurrency(), 2);
    assert_eq!(window.get_pages(), "3,5");
    assert!(!window.get_has_jobs());
    window.invoke_switch_store(true);
    assert!(window.get_has_jobs());
    window.invoke_job_action(false);
    assert_eq!(window.get_pages(), "3,5");
    assert_eq!(window.get_source(), source);
    assert_eq!(
        window.get_translation().as_str(),
        source.replace("Example", "词汇")
    );
    assert!(window.get_retryable());
    assert!(window.get_context_enabled());
    assert_eq!(window.get_custom_prompt(), "Use concise {to}");
    window.set_custom_prompt("different".into());
    window.invoke_start(true);
    assert!(!window.get_busy());
    assert!(window.get_status().contains("已变化"));
    window.set_custom_prompt("Use concise {to}".into());
    window.invoke_start(true);
    drain(&window);
    assert!(!window.get_retryable());
    responder.join().unwrap();
    assert_eq!(
        window.get_translation().as_str(),
        source.replace("Example", "词汇").replace("RetryMe", "词汇")
    );
    window.invoke_save();
    drain(&window);
    let html = std::fs::read_to_string(&output).unwrap();
    assert!(html.contains("# Example") && html.contains("# 词汇") && html.contains("private_code"));
    assert_eq!(std::fs::read_to_string(&input).unwrap(), source);
    window.invoke_job_action(false);
    assert_eq!(window.get_pending_action(), 1);
    window.invoke_job_action(false);
    assert!(window.get_status().contains("result.html"));
    let pdf = dir.join("translated.pdf");
    *destination.borrow_mut() = pdf.clone();
    window.set_pdf_mode(2);
    window.invoke_save();
    drain(&window);
    assert!(std::fs::read(&pdf).unwrap().starts_with(b"%PDF"));
    let other = dir.join("translated-bilingual.pdf");
    assert!(std::fs::read(&other).unwrap().starts_with(b"%PDF"));
    std::fs::remove_file(pdf).unwrap();
    std::fs::remove_file(other).unwrap();
    // The loopback server is gone. A fresh job must use the two saved
    // spans, including the one written before reopening the database.
    window.set_source(source.into());
    window.invoke_start(false);
    drain(&window);
    assert!(
        window.get_status().contains("复用 2"),
        "{}",
        window.get_status()
    );
    assert_eq!(
        window.get_translation().as_str(),
        source.replace("Example", "词汇").replace("RetryMe", "词汇")
    );
    window.invoke_clear_cache();
    drain(&window);
    assert!(window.get_status().contains("已清空"));
    window.invoke_job_action(true);
    window.invoke_job_action(true);
    window.invoke_job_action(true);
    assert!(window.get_has_jobs());
    window.invoke_job_action(true);
    assert!(!window.get_has_jobs());
    window.hide().unwrap();
    drop(window);
    let old = dir.join("translation_cache.db");
    legacy::fixture(&old);
    let window = create();
    assert!(window.get_has_legacy() && !window.get_legacy_reuse());
    window.invoke_present();
    window.set_source("hello".into());
    window.set_custom_prompt("".into());
    window.set_context_enabled(false);
    window.set_legacy_reuse(true);
    window.invoke_start(false);
    drain(&window);
    assert_eq!(window.get_translation(), "你好");
    assert!(window.get_status().contains("原版缓存 1"));
    window.set_legacy_reuse(false);
    window.invoke_start(false);
    drain(&window);
    // The mock server is gone. A current-scope hit here would be a leak.
    assert!(window.get_retryable());
    assert_eq!(window.get_translation(), "hello");
    let a = dir.join("测试.txt");
    let b = dir.join("测试.md");
    let existing = dir.join("测试_translated.pdf");
    std::fs::write(&a, "hello").unwrap();
    std::fs::write(&b, "# hello").unwrap();
    std::fs::write(&existing, "original").unwrap();
    *selection.borrow_mut() = vec![a.clone(), dir.join("missing.txt"), b.clone(), input.clone()];
    window.invoke_load();
    window.invoke_remove_file(3);
    window.set_legacy_reuse(true);
    window.set_pdf_mode(2);
    window.invoke_start(false);
    drain(&window);
    let status = window.get_status();
    assert!(status.contains("完成 2 · 跳过 0 · 失败 1"), "{status}");
    assert_eq!(std::fs::read_to_string(&existing).unwrap(), "original");
    window.invoke_start(false);
    drain(&window);
    assert!(window.get_status().contains("跳过 2"));
    window.set_pages(" 2 ".into());
    window.invoke_pages_edited(window.get_pages());
    std::fs::remove_file(dir.join("测试_translated-2-bilingual.pdf")).unwrap();
    window.invoke_start(false);
    drain(&window);
    assert!(window.get_status().contains("完成 1 · 跳过 1 · 失败 1"));
    window.invoke_start(false);
    window.invoke_cancel();
    drain(&window);
    assert!(window.get_status().contains("已取消"));
    for n in [2, 3, 4] {
        for suffix in ["", "-bilingual"] {
            if n == 2 && !suffix.is_empty() {
                continue;
            }
            let path = dir.join(format!("测试_translated-{n}{suffix}.pdf"));
            assert!(std::fs::read(&path).unwrap().starts_with(b"%PDF"));
            std::fs::remove_file(path).unwrap();
        }
    }
    window.invoke_remove_file(-1);
    assert_eq!(window.get_source(), "hello");
    if std::env::var_os("EASYDICT_TEST_BINARY").is_some() {
        let path = dir.join("pages.pdf");
        std::fs::write(
            &path,
            document::pdf::export("", "first\x0chello\x0cthird", false).unwrap(),
        )
        .unwrap();
        *selection.borrow_mut() = vec![path.clone()];
        window.invoke_load();
        drain(&window);
        let text = window.get_source();
        assert!(
            text.contains("hello") && !text.contains("first") && !text.contains("third"),
            "{text}"
        );
        assert_eq!(window.get_imported_pages(), "2");
        window.set_pages("all".into());
        window.invoke_pages_edited(window.get_pages());
        window.set_legacy_reuse(true);
        window.invoke_start(false);
        drain(&window);
        window.invoke_job_action(false);
        if window.get_pending_action() == 1 {
            window.invoke_job_action(false);
        }
        assert_eq!(window.get_pages(), "2", "{}", window.get_status());
        assert_eq!(create().get_pages(), "all");
        std::fs::remove_file(path).unwrap();
    }
    window.set_pages("".into());
    window.invoke_pages_edited(window.get_pages());
    window.invoke_flush_pages();
    let saved = SettingsFile::load_or_default(&settings_path).unwrap();
    assert_eq!(saved.raw_string("LongDocPageRange"), Some(""));
    assert_eq!(saved.raw_string("UnknownKey"), Some("kept"));
    for path in [a, b, existing] {
        std::fs::remove_file(path).unwrap()
    }
    window.hide().unwrap();
    drop(window);
    std::fs::remove_file(old).unwrap();
    std::fs::remove_file(dir.join("jobs.db")).unwrap();
    std::fs::remove_file(input).unwrap();
    std::fs::remove_file(output).unwrap();
    let settings_path = dir.join("settings.json");
    assert_eq!(
        SettingsFile::load_or_default(&settings_path)
            .unwrap()
            .settings()
            .long_doc_max_concurrency,
        2
    );
    assert_eq!(
        SettingsFile::load_or_default(&settings_path)
            .unwrap()
            .settings()
            .document_output_mode,
        "Both"
    );
    std::fs::remove_file(settings_path).unwrap();
    std::fs::remove_dir(dir).unwrap();
}

// Vector outlines, a blank page, then the same outlines. No fonts or text
// operators, so every page must take the scan path.
#[derive(Clone, Copy)]
enum ScanFixture {
    Plain,
    Grid,
    RowSpan,
}

fn scan_page(kind: ScanFixture) -> Vec<u8> {
    let grid = !matches!(kind, ScanFixture::Plain);
    let shapes = "0 g 20 20 6 64 re 56 20 6 64 re 20 49 42 6 re f
70 20 6 64 re 70 78 40 6 re 70 49 34 6 re 70 20 40 6 re f
120 20 6 64 re 120 20 38 6 re 170 20 6 64 re 170 20 38 6 re f
220 25 6 54 re 256 25 6 54 re 225 78 32 6 re 225 20 32 6 re f\n";
    let shapes = if grid {
        let (mut commands, left_y) = if matches!(kind, ScanFixture::RowSpan) {
            // Caption outside the grid, centred label spanning both data rows.
            ("0 g 4 4 2 202 re 574 4 2 202 re 4 4 572 2 re 289 104 287 2 re 4 204 572 2 re 289 4 2 202 re f\n".to_string(),52)
        } else {
            // A full-width heading and an empty lower-left cell.
            ("0 g 4 4 2 304 re 574 4 2 304 re 4 4 572 2 re 4 104 572 2 re 4 204 572 2 re 4 306 572 2 re 289 4 2 202 re f\n".to_string(),100)
        };
        for (x, y) in [(0, 200), (0, left_y), (290, 100), (290, 0)] {
            commands += &format!("q 1 0 0 1 {x} {y} cm\n{shapes}Q\n");
        }
        commands
    } else {
        shapes.to_string()
    };
    let size = if grid { "580 312" } else { "290 104" };
    let mut pdf = "%PDF-1.4\n".to_string();
    let mut table = "0000000000 65535 f \n".to_string();
    for (i, object) in [
        "<< /Type /Catalog /Pages 2 0 R >>".into(),
        format!("<< /Type /Pages /Kids [3 0 R 4 0 R 5 0 R] /Count 3 /MediaBox [0 0 {size}] >>"),
        "<< /Type /Page /Parent 2 0 R /Contents 6 0 R /Resources << >> >>".into(),
        "<< /Type /Page /Parent 2 0 R /Contents 7 0 R /Resources << >> >>".into(),
        "<< /Type /Page /Parent 2 0 R /Contents 6 0 R /Resources << >> >>".into(),
        format!("<< /Length {} >>\nstream\n{shapes}endstream", shapes.len()),
        "<< /Length 1 >>\nstream\n\nendstream".into(),
    ]
    .into_iter()
    .enumerate()
    {
        table += &format!("{:010} 00000 n \n", pdf.len());
        pdf += &format!("{} 0 obj\n{object}\nendobj\n", i + 1);
    }
    let start = pdf.len();
    pdf += &format!(
        "xref\n0 8\n{table}trailer\n<< /Size 8 /Root 1 0 R >>\nstartxref\n{start}\n%%EOF\n"
    );
    pdf.into_bytes()
}

#[test]
#[ignore = "requires an extracted application in EASYDICT_TEST_BINARY, PP-OCR Medium and English Windows OCR"]
fn scanned_pages_use_the_local_worker_and_skip_blanks() {
    assert!(std::env::var_os("EASYDICT_TEST_BINARY").is_some());
    let path = std::env::temp_dir().join(format!("ed-scan-{}.pdf", std::process::id()));
    std::fs::write(&path, scan_page(ScanFixture::Plain)).unwrap();
    let cancel = AtomicBool::new(false);
    let grid = path.with_extension("grid.pdf");

    for engine in [3, 2] {
        let options = easydict_core::AppSettings {
            ocr_engine: engine,
            pp_ocr_v6_model_id: "PP-OCRv6_medium".into(),
            pp_ocr_v6_allow_fallback: false,
            ocr_language: if engine == 3 {
                "invalid-language"
            } else {
                "en-US"
            }
            .into(),
            ..Default::default()
        };
        let mut pages = Vec::new();
        let result = worker::import(&path, "", &options, &cancel, |n| pages.push(n)).unwrap();
        assert_eq!(pages, [1, 2, 3]);
        let text = result
            .text
            .split('\x0c')
            .map(|s| s.trim().replace(' ', "").to_uppercase())
            .collect::<Vec<_>>();
        assert_eq!(text, ["HELLO", "HELLO"], "engine {engine}");
        let origin = result.origin.unwrap();
        let meta = serde_json::to_value(&origin).unwrap();
        assert!(
            meta["scans"]["1"].is_object() && meta["scans"]["3"].is_object(),
            "{meta}"
        );
        assert!(meta["scans"]["2"].is_null());
        let out = path.with_extension(format!("translated-{engine}.pdf"));
        let (dual, fallback) = worker::render::save(
            &out,
            &result.text,
            "WORLD\n\n\x0c\n\nWORLD",
            Mode::Both,
            &cancel,
            Some((&path, &origin)),
            true,
        )
        .unwrap();
        assert!(fallback.is_empty(), "{fallback:?}");
        let dual = dual.unwrap();
        for (file, expected) in [
            (&out, vec!["WORLD", "WORLD"]),
            (&dual, vec!["HELLO", "WORLD", "HELLO", "WORLD"]),
        ] {
            let reader = easydict_windows::ocr::PdfReader::open(file, "en-US").unwrap();
            for (i, want) in expected.into_iter().enumerate() {
                let actual = reader.page_text(i as u32 + 1).unwrap();
                assert_eq!(
                    actual.trim().replace(' ', "").to_uppercase(),
                    want,
                    "{file:?} page {i}"
                );
            }
        }
        std::fs::remove_file(dual).unwrap();
        let (_, fallback) = worker::render::save(
            &out,
            &result.text,
            &format!("{}\n\n\x0c\n\nWORLD", "overflow ".repeat(30)),
            Mode::Monolingual,
            &cancel,
            Some((&path, &origin)),
            true,
        )
        .unwrap();
        assert_eq!(fallback, [1]);
        for kind in [ScanFixture::Grid, ScanFixture::RowSpan] {
            std::fs::write(&grid, scan_page(kind)).unwrap();
            let table = worker::import(&grid, "1", &options, &cancel, |_| {}).unwrap();
            let origin = table.origin.unwrap();
            let meta = serde_json::to_value(&origin).unwrap();
            assert_eq!(
                table.text.to_uppercase().replace(' ', ""),
                "HELLO\n\nHELLO\n\nHELLO\n\nHELLO",
                "engine {engine}: {meta}"
            );
            let cells = meta["scans"]["1"]["rows"].as_array().unwrap();
            assert_eq!(cells.len(), 4);
            if matches!(kind, ScanFixture::RowSpan) {
                assert!(cells[1][1].as_u64().unwrap() > cells[2][1].as_u64().unwrap());
            } else {
                assert_eq!(cells[1][1], cells[2][1]);
            }
            assert_eq!(cells[2][0], cells[3][0]);
            let (_, fallback) = worker::render::save(
                &out,
                &table.text,
                "TITLE\n\nFIRST\n\nNEXT\n\nLAST",
                Mode::Monolingual,
                &cancel,
                Some((&grid, &origin)),
                true,
            )
            .unwrap();
            assert!(fallback.is_empty(), "{fallback:?}");
            let reader = easydict_windows::ocr::PdfReader::open_for_capture(&out).unwrap();
            let img = reader.page_capture(1).unwrap();
            drop(reader);
            let dark = |x: usize, y: usize| {
                let col = x * img.width as usize / 580;
                let row = y * img.height as usize / 312;
                img.bgra[(row * img.width as usize + col) * 4] < 100
            };
            assert!(dark(290, 160) && dark(400, 107) && !dark(290, 50));
            if matches!(kind, ScanFixture::RowSpan) {
                assert!(dark(400, 207) && !dark(275, 207) && !dark(400, 5));
                assert!((15..260).any(|x| (185..222).any(|y| dark(x, y))));
            } else {
                assert!((15..270).all(|x| (230..280).all(|y| !dark(x, y))));
            }
            let check = document::import(&out, "", |_| true, |_| panic!("missing searchable text"))
                .unwrap();
            assert_eq!(
                check.text.split_whitespace().collect::<String>(),
                "TITLEFIRSTNEXTLAST"
            );
            std::fs::remove_file(&out).unwrap();
        }
    }
    std::fs::remove_file(grid).unwrap();
    std::fs::remove_file(path).unwrap();
}

#[test]
#[ignore = "requires the compiled application in EASYDICT_TEST_BINARY"]
fn isolated_pdf_selection_cancellation_and_recovery() {
    assert!(std::env::var_os("EASYDICT_TEST_BINARY").is_some());
    let path = std::env::temp_dir().join(format!("独立解析-{}.PDF", std::process::id()));
    let options = easydict_core::AppSettings {
        ocr_language: "invalid-language".into(),
        ..Default::default()
    };
    let cancel = AtomicBool::new(false);
    std::fs::write(&path, b"not a pdf").unwrap();
    let err = worker::import(&path, "", &options, &cancel, |_| {})
        .err()
        .unwrap();
    assert!(err.contains("PDF 读取失败"), "{err}");
    let bytes = document::pdf::export("", "first\x0csecond", false).unwrap();
    std::fs::write(&path, bytes).unwrap();
    let error = worker::import(&path, "", &options, &cancel, |_| {
        cancel.store(true, Ordering::Release)
    })
    .err()
    .unwrap();
    assert_eq!(error, "已取消读取");
    cancel.store(false, Ordering::Release);
    let mut pages = vec![];
    let result = worker::import(&path, "2", &options, &cancel, |n| pages.push(n)).unwrap();
    assert_eq!(pages, [2]);
    assert!(
        result.text.contains("second") && !result.text.contains("first"),
        "{}",
        result.text
    );
    let direct = document::import(&path, "2", |_| true, |_| panic!()).unwrap();
    assert_eq!(result.text, direct.text);
    assert_eq!(
        serde_json::to_value(result.origin).unwrap(),
        serde_json::to_value(direct.origin).unwrap()
    );
    std::fs::remove_file(path).unwrap();
}

#[test]
#[ignore = "requires the compiled application in EASYDICT_TEST_BINARY"]
fn isolated_pdf_render_preserves_layout_and_cancellation() {
    assert!(std::env::var_os("EASYDICT_TEST_BINARY").is_some());
    let dir = std::env::temp_dir().join(format!("ed-render-{}", std::process::id()));
    std::fs::create_dir(&dir).unwrap();
    let source = dir.join("原文.pdf");
    let out = dir.join("译文.pdf");
    std::fs::write(
        &source,
        document::pdf::export("", "first\x0csecond", false).unwrap(),
    )
    .unwrap();
    let cancel = AtomicBool::new(false);
    let input = worker::import(&source, "2", &Default::default(), &cancel, |_| {}).unwrap();
    let layout = Some((source.as_path(), input.origin.as_ref().unwrap()));
    let (other, _) = worker::render::save(
        &out,
        &input.text,
        "translated",
        Mode::Both,
        &cancel,
        layout,
        false,
    )
    .unwrap();
    let other = other.unwrap();
    for path in [&out, &other] {
        let item = worker::import(path, "", &Default::default(), &cancel, |_| {}).unwrap();
        assert!(item.text.contains("translated"), "{}", item.text);
        assert_eq!(item.text.contains("second"), path == &other);
        assert!(!item.text.contains("first"));
    }
    let before = std::fs::read(&out).unwrap();
    std::fs::write(&source, b"modified").unwrap();
    let err = worker::render::save(
        &out,
        &input.text,
        "changed",
        Mode::Bilingual,
        &cancel,
        layout,
        true,
    )
    .unwrap_err();
    assert!(err.contains("已变更"), "{err}");
    let long = "many pages of text\n".repeat(50000);
    std::thread::scope(|s| {
        s.spawn(|| {
            std::thread::sleep(Duration::from_millis(50));
            cancel.store(true, Ordering::Release);
        });
        let err = worker::render::save(&out, &long, &long, Mode::Bilingual, &cancel, None, true)
            .unwrap_err();
        assert_eq!(err, "已取消导出");
    });
    assert_eq!(std::fs::read(&out).unwrap(), before);
    for file in [source, out, other] {
        std::fs::remove_file(file).unwrap()
    }
    std::fs::remove_dir(dir).unwrap();
}

#[test]
#[ignore = "requires DocLayout-YOLO, English Windows OCR and EASYDICT_TEST_BINARY"]
fn scanned_columns_keep_heading_order_and_figure() {
    // Synthetic raster with a full-width heading, two columns of English
    // prose and a blue bar chart in place of the second right-hand paragraph.
    let path =
        std::path::Path::new(env!("CARGO_MANIFEST_DIR")).join("tests/fixtures/two-columns.pdf");
    let cancel = AtomicBool::new(false);
    let mut options = easydict_core::AppSettings {
        ocr_language: "en-US".into(),
        ..Default::default()
    };
    let result = worker::import(&path, "", &options, &cancel, |_| {}).unwrap();
    let origin = result.origin.unwrap();
    let meta = serde_json::to_value(&origin).unwrap();
    let info = &meta["scans"]["1"];
    let rows = info["rows"].as_array().expect("missing local layout");
    assert_eq!(rows.len(), 71);
    let mid = info["width"].as_u64().unwrap() / 2;
    assert!(rows[..41].iter().all(|r| r[0].as_u64().unwrap() < mid));
    assert!(rows[41..].iter().all(|r| r[0].as_u64().unwrap() > mid));
    let out = std::env::temp_dir().join(format!("ed-columns-{}.pdf", std::process::id()));
    let translated = (0..71)
        .map(|i| format!("Row {i}"))
        .collect::<Vec<_>>()
        .join("\n\n");
    let (_, fallback) = worker::render::save(
        &out,
        &result.text,
        &translated,
        Mode::Monolingual,
        &cancel,
        Some((&path, &origin)),
        true,
    )
    .unwrap();
    assert!(fallback.is_empty());
    let reader = easydict_windows::ocr::PdfReader::open_for_capture(&out).unwrap();
    let page = reader.page_capture(1).unwrap();
    drop(reader);
    let offset = ((page.height as usize * 600 / 1680) * page.width as usize
        + page.width as usize * 700 / 1240)
        * 4;
    assert!(page.bgra[offset] > page.bgra[offset + 2] + 20);
    let text = document::import(&out, "", |_| true, |_| panic!())
        .unwrap()
        .text;
    assert!(text.contains("Row 70"));
    std::fs::remove_file(out).unwrap();
    options.layout_detection_mode = "Heuristic".into();
    let plain = worker::import(&path, "", &options, &cancel, |_| {}).unwrap();
    assert!(!plain.text.is_empty());
    assert!(serde_json::to_value(plain.origin).unwrap()["scans"].is_null());
}

#[test]
#[ignore = "requires local DocLayout-YOLO, TATR, English Windows OCR and EASYDICT_TEST_BINARY"]
fn scanned_borderless_table() {
    let path =
        std::path::Path::new(env!("CARGO_MANIFEST_DIR")).join("tests/fixtures/borderless.pdf");
    let cancel = AtomicBool::new(false);
    let mut options = easydict_core::AppSettings {
        ocr_language: "en-US".into(),
        ..Default::default()
    };
    let result = worker::import(&path, "", &options, &cancel, |_| {}).unwrap();
    let origin = result.origin.unwrap();
    let info = serde_json::to_value(&origin).unwrap();
    let rows = info["scans"]["1"]["rows"]
        .as_array()
        .expect("missing table geometry");
    assert_eq!(rows.len(), 73, "{}", result.text);
    for row in rows[1..].chunks_exact(6) {
        assert!(row.windows(2).all(|p| p[0][0].as_u64() < p[1][0].as_u64()));
    }
    // Installed OCR language packs differ (e.g. i vs 1). Check the
    // actual first data row and final column in addition to geometry.
    let values = result
        .text
        .lines()
        .filter(|v| !v.trim().is_empty())
        .collect::<Vec<_>>();
    assert_eq!(
        &values[7..13],
        &["Toronto", "214", "309", "482", "273", "351"]
    );
    assert_eq!(values.last(), Some(&"248"));
    let out = std::env::temp_dir().join(format!("ed-borderless-{}.pdf", std::process::id()));
    let translated = (0..73)
        .map(|i| format!("Cell {i}"))
        .collect::<Vec<_>>()
        .join("\n\n");
    let (_, fallback) = worker::render::save(
        &out,
        &result.text,
        &translated,
        Mode::Monolingual,
        &cancel,
        Some((&path, &origin)),
        true,
    )
    .unwrap();
    assert!(fallback.is_empty());
    let exported = document::import(&out, "", |_| true, |_| panic!())
        .unwrap()
        .text;
    assert!(exported.contains("Cell 72"));
    std::fs::remove_file(&out).unwrap();
    options.enable_tatr_table_structure = false;
    let plain = worker::import(&path, "", &options, &cancel, |_| {}).unwrap();
    assert!(!plain.text.is_empty());
    assert_ne!(
        serde_json::to_value(plain.origin).unwrap()["scans"]["1"]["rows"]
            .as_array()
            .map(Vec::len),
        Some(73)
    );
}

#[test]
#[ignore = "requires DocLayout-YOLO and EASYDICT_TEST_BINARY"]
fn native_columns_use_original_text_and_restore_order() {
    let path =
        std::path::Path::new(env!("CARGO_MANIFEST_DIR")).join("tests/fixtures/native-columns.pdf");
    let cancel = AtomicBool::new(false);
    let mut options = easydict_core::AppSettings {
        layout_detection_mode: "Heuristic".into(),
        ..Default::default()
    };
    let plain = worker::import(&path, "", &options, &cancel, |_| {}).unwrap();
    let baseline: Vec<_> = plain.text.split("\n\n").collect();
    assert_eq!(baseline.len(), 73);
    assert!(baseline[2].starts_with("Second group 01"));
    let expected = std::iter::once(baseline[0])
        .chain(baseline[1..].iter().step_by(2).copied())
        .chain(baseline[2..].iter().step_by(2).copied())
        .collect::<Vec<_>>()
        .join("\n\n");
    for mode in ["Auto", "OnnxLocal"] {
        options.layout_detection_mode = mode.into();
        let result = worker::import(&path, "", &options, &cancel, |_| {}).unwrap();
        assert_eq!(result.text, expected);
        let origin = result.origin.unwrap();
        let data = serde_json::to_value(&origin).unwrap();
        assert!(data["scans"].is_null());
        assert_eq!(data["order"]["1"].as_array().unwrap().len(), 73);
        let out = std::env::temp_dir().join(format!("ed-native-{}-{mode}.pdf", std::process::id()));
        let translated = (0..73)
            .map(|i| format!("Line {i}"))
            .collect::<Vec<_>>()
            .join("\n\n");
        let (_, fallback) = worker::render::save(
            &out,
            &result.text,
            &translated,
            Mode::Monolingual,
            &cancel,
            Some((&path, &origin)),
            true,
        )
        .unwrap();
        assert!(fallback.is_empty());
        let text = document::import(&out, "", |_| true, |_| panic!())
            .unwrap()
            .text;
        assert!(text.contains("Line 72"));
        std::fs::remove_file(out).unwrap();
    }
}

#[test]
#[ignore = "requires EASYDICT_TEST_BINARY"]
fn pdf_formula_rules_across_workers() {
    let path =
        std::path::Path::new(env!("CARGO_MANIFEST_DIR")).join("tests/fixtures/native-columns.pdf");
    let cancel = AtomicBool::new(false);
    let options = easydict_core::AppSettings {
        layout_detection_mode: "Heuristic".into(),
        formula_char_pattern: ".".into(),
        ..Default::default()
    };
    let input = worker::import(&path, "", &options, &cancel, |_| {}).unwrap();
    assert!(input.text.contains("Second group 01"));
    let report = worker::translation::translate(
        &input.text,
        Format::Text,
        &cancel,
        2,
        document::Completed::for_import(input.origin.as_ref()),
        |_| Err("formula leaked".into()),
        |_, _| {},
    )
    .unwrap();
    assert_eq!(report.progress.total, 0);
    assert_eq!(report.text, input.text);
}
