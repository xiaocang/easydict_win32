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
    let server = TcpListener::bind("127.0.0.1:0").unwrap();
    let settings = easydict_core::AppSettings::default();
    let mut ollama = configured_ollama_config(&settings);
    ollama.endpoint = format!(
        "http://{}/v1/chat/completions",
        server.local_addr().unwrap()
    );
    let providers = Providers {
        provider_keys: Default::default(),
        deepl_use_free_api: Default::default(),
        deepl_use_quality_optimized: Default::default(),
        gemini_model: Default::default(),
        ollama_config: Arc::new(Mutex::new(ollama)),
        openai_config: Arc::new(Mutex::new(configured_openai_config(&settings))),
        custom_openai_config: Arc::new(Mutex::new(configured_custom_openai_config(&settings))),
        glossary_terms: Arc::new(vec![("术语".into(), "词汇".into())]),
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
    let source = "# Example\n\nExample\n\n~~~\nprivate_code\n~~~\n";
    std::fs::write(&input, source).unwrap();
    let main = AppWindow::new().unwrap();
    let engine = Arc::new(AtomicU8::new(10));
    let window = install(
        &main,
        providers,
        engine.clone(),
        Arc::new(AtomicU8::new(source_language_index("en"))),
        Arc::new(AtomicU8::new(language_index("zh"))),
        || "en-US".to_owned(),
        {
            let input = input.clone();
            let output = output.clone();
            move |_, save| Some(if save { output.clone() } else { input.clone() })
        },
    )
    .unwrap();
    let drain = || {
        while window.get_busy() {
            rx.recv_timeout(Duration::from_secs(10)).unwrap()();
        }
    };
    main.invoke_open_documents();
    window.invoke_load();
    drain();
    assert_eq!(window.get_source(), source);
    assert!(window.get_markdown());
    engine.store(0, Ordering::Relaxed);
    window.invoke_start();
    assert!(!window.get_busy());
    engine.store(10, Ordering::Relaxed);
    main.invoke_open_documents();
    let responder = std::thread::spawn(move || {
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
        assert!(body.contains("Example") && !body.contains("private_code"));
        let data = "data: {\"choices\":[{\"delta\":{\"content\":\"术语\"}}]}\n\ndata: [DONE]\n\n";
        write!(stream,"HTTP/1.1 200 OK\r\nContent-Type: text/event-stream\r\nContent-Length: {}\r\nConnection: close\r\n\r\n{}",data.len(),data).unwrap();
    });
    window.invoke_start();
    drain();
    responder.join().unwrap();
    assert_eq!(
        window.get_translation().as_str(),
        source.replace("Example", "词汇")
    );
    window.invoke_save();
    let html = std::fs::read_to_string(&output).unwrap();
    assert!(html.contains("# Example") && html.contains("# 词汇") && html.contains("private_code"));
    assert_eq!(std::fs::read_to_string(&input).unwrap(), source);
    std::fs::remove_file(input).unwrap();
    std::fs::remove_file(output).unwrap();
    std::fs::remove_dir(dir).unwrap();
}
