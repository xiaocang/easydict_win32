//! Isolated CLI regression. No user settings, provider credentials or internet needed.
#![cfg(windows)]
use std::{
    fs,
    io::{BufRead, BufReader, Read, Write},
    net::TcpListener,
    process::{Command, Stdio},
    thread,
    time::{Duration, Instant},
};

#[test]
fn long_doc_cli() {
    let dir = std::env::temp_dir().join(format!("长文档-{}", uuid::Uuid::new_v4()));
    fs::create_dir_all(dir.join("Easydict")).unwrap();
    let config = dir.join("Easydict/settings.json");
    let original = r#"{"LongDocEnableDocumentContextPass":true,"DocumentOutputMode":"Monolingual","LongDocPageRange":"2"}"#;
    fs::write(&config, original).unwrap();
    let call = |args: &[&str], code: i32| {
        let mut child = Command::new(
            std::env::var_os("EASYDICT_TEST_BINARY")
                .unwrap_or_else(|| env!("CARGO_BIN_EXE_easydict-rust").into()),
        )
        .current_dir(&dir)
        .env("LOCALAPPDATA", &dir)
        .env("NO_PROXY", "127.0.0.1")
        .env_remove("EASYDICT_LAYOUT_DETECTION_MODE")
        .env_remove("EASYDICT_LONGDOC_PAGE_RANGE")
        .args(args)
        .stdout(Stdio::piped())
        .stderr(Stdio::piped())
        .spawn()
        .unwrap();
        let start = Instant::now();
        while child.try_wait().unwrap().is_none() {
            if start.elapsed() > Duration::from_secs(35) {
                let _ = child.kill();
                panic!("CLI timeout")
            }
            thread::sleep(Duration::from_millis(20));
        }
        let out = child.wait_with_output().unwrap();
        let text = format!(
            "{}{}",
            String::from_utf8_lossy(&out.stdout),
            String::from_utf8_lossy(&out.stderr)
        );
        assert_eq!(out.status.code(), Some(code), "{text}");
        assert!(!text.contains("fixture-secret"));
        text
    };
    let cmd = "--translate-long-doc";
    assert!(call(&[cmd, "--help"], 0).contains("--list-services"));
    assert!(call(&["translate-long-doc", "--list-services"], 0).contains("ollama |"));
    for args in [
        vec![cmd, "--to", "auto", "a.txt"],
        vec![
            cmd,
            "--to",
            "zh",
            "-i",
            "none.txt",
            "--max-concurrency",
            "17",
        ],
        vec![cmd, "-i", "no.txt", "--vision-api-key", "fixture-secret"],
    ] {
        call(&args, 1);
    }
    let listener = TcpListener::bind("127.0.0.1:0").unwrap();
    let addr = listener.local_addr().unwrap();
    fs::write(dir.join("test.env"),format!("export OLLAMA_ENDPOINT=http://{addr}/v1/chat/completions\nOLLAMA_MODEL='fixture-model'\nEASYDICT_SERVICE_ID=ollama\nEASYDICT_LONGDOC_DOCUMENT_CONTEXT_PASS=false\nEASYDICT_DOCUMENT_OUTPUT_MODE=Both\nEASYDICT_LONGDOC_MAX_CONCURRENCY=1 # local\n")).unwrap();
    let server = thread::spawn(move || {
        let mut count = 0;
        for conn in listener.incoming() {
            let mut conn = conn.unwrap();
            let mut reader = BufReader::new(&mut conn);
            let mut n = 0;
            for line in reader.by_ref().lines() {
                let line = line.unwrap().to_ascii_lowercase();
                if line.is_empty() {
                    break;
                }
                if let Some(v) = line.strip_prefix("content-length: ") {
                    n = v.parse().unwrap()
                }
            }
            if n == 0 {
                break;
            }
            let mut buf = vec![0; n];
            reader.read_exact(&mut buf).unwrap();
            let body = String::from_utf8(buf).unwrap();
            assert!(body.contains("fixture-model"));
            assert!(!body.contains("protected.code"));
            assert!(!body.contains("ExcludedPage"));
            count += 1;
            if body.contains("BADBLOCK") {
                write!(
                    conn,
                    "HTTP/1.1 400 Bad Request\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"
                )
                .unwrap();
            } else {
                let reply = "data: {\"choices\":[{\"delta\":{\"content\":\"Translated\"}}]}\n\ndata: [DONE]\n\n";
                write!(conn,"HTTP/1.1 200 OK\r\nContent-Type: text/event-stream\r\nContent-Length: {}\r\nConnection: close\r\n\r\n{reply}",reply.len()).unwrap();
            }
        }
        count
    });
    let md = "# Hello\n\nAnother paragraph\n\n~~~\nprotected.code\n~~~";
    fs::write(dir.join("样例.markdown"), md).unwrap();
    let text = call(
        &[
            cmd,
            "样例.markdown",
            "-t",
            "English",
            "--from",
            "zh",
            "-e",
            "test.env",
            "--max-concurrency",
            "2",
        ],
        0,
    );
    assert!(
        text.contains("State: Completed") && text.contains("Bilingual output:"),
        "{text}"
    );
    let mono = fs::read_to_string(dir.join("样例_translated.md")).unwrap();
    assert!(mono.contains("# Translated") && mono.contains("protected.code"));
    let dual = fs::read_to_string(dir.join("样例_translated-bilingual.md")).unwrap();
    assert!(dual.contains("> # Hello") && dual.contains("# Translated"));
    call(
        &[
            cmd,
            "样例.markdown",
            "-t",
            "zh",
            "-o",
            "样例.markdown",
            "-e",
            "test.env",
        ],
        1,
    );
    assert_eq!(fs::read_to_string(dir.join("样例.markdown")).unwrap(), md);
    fs::write(dir.join("partial.txt"), "Hello\n\nBADBLOCK\n\nBye").unwrap();
    let partial = call(
        &[
            cmd,
            "-i",
            "partial.txt",
            "--to",
            "zh",
            "--output-mode",
            "mono",
            "-e",
            "test.env",
        ],
        2,
    );
    assert!(partial.contains("Failed chunk indexes: 2"), "{partial}");
    assert!(
        fs::read_to_string(dir.join("partial_translated.txt"))
            .unwrap()
            .contains("Translated")
    );
    fs::write(dir.join("input.txt"), "A sample document").unwrap();
    call(
        &[
            cmd,
            "input.txt",
            "-t",
            "en",
            "--output",
            "sub/read.pdf",
            "-e",
            "test.env",
            "--output-mode",
            "mono",
        ],
        0,
    );
    call(
        &[
            cmd,
            "sub/read.pdf",
            "--target-language",
            "zh",
            "--page",
            "1",
            "--layout",
            "heuristic",
            "-s",
            "ollama",
            "-e",
            "test.env",
            "--pdf-export-mode",
            "ContentStream",
        ],
        0,
    );
    for path in [
        "sub/read_translated.pdf",
        "sub/read_translated-bilingual.pdf",
    ] {
        assert!(fs::read(dir.join(path)).unwrap().starts_with(b"%PDF"));
    }
    let pages = dir.join("pages.pdf");
    fs::write(
        &pages,
        easydict_document::pdf::export(
            "",
            "ExcludedPage1\x0cIncludedPage2\x0cExcludedPage3\x0cIncludedPage4",
            false,
        )
        .unwrap(),
    )
    .unwrap();
    let translate = |extra: &[&str], output: &str, code| {
        let mut args = vec![
            cmd,
            "pages.pdf",
            "-t",
            "zh",
            "-e",
            "test.env",
            "--layout",
            "heuristic",
            "-o",
            output,
        ];
        args.extend(extra);
        call(&args, code)
    };
    let check_pages = |name: &str, count| {
        let reader = easydict_windows::ocr::PdfReader::open_for_capture(&dir.join(name)).unwrap();
        for page in 1..=count {
            let image = reader.layout_capture(page).unwrap();
            assert!(
                image.bgra.chunks_exact(4).any(|px| px[0] < 160),
                "blank {name} page {page}"
            );
        }
        assert!(
            reader.layout_capture(count + 1).is_err(),
            "{name} has extra pages"
        );
    };
    translate(&[], "saved.pdf", 0);
    check_pages("saved.pdf", 1);
    check_pages("saved-bilingual.pdf", 2);
    fs::OpenOptions::new()
        .append(true)
        .open(dir.join("test.env"))
        .unwrap()
        .write_all(b"EASYDICT_LONGDOC_PAGE_RANGE=4-999,2,4\n")
        .unwrap();
    translate(&[], "env.pdf", 0);
    check_pages("env.pdf", 2);
    check_pages("env-bilingual.pdf", 4);
    translate(&["--pages", "2,abc,2"], "explicit.pdf", 0);
    check_pages("explicit.pdf", 1);
    translate(&["--pages", "99"], "invalid.pdf", 1);
    assert!(!dir.join("invalid.pdf").exists());
    drop(std::net::TcpStream::connect(addr).unwrap());
    assert!(server.join().unwrap() >= 7);
    assert_eq!(fs::read_to_string(config).unwrap(), original);
    fs::remove_dir_all(dir).unwrap();
}
