use super::*;
#[test]
#[ignore = "contacts Bing Translate using a fixed public phrase"]
fn live_bing() {
    for international in [false, true] {
        let r = translate(
            international,
            &TranslationRequest::new("hello world", "auto", "zh"),
            &|| false,
        )
        .unwrap();
        assert!(!r.text.trim().is_empty() && r.text != "hello world");
    }
}

use std::{
    io::{BufRead, BufReader, Write},
    net::TcpListener,
};

const PAGE: &str = r#"<script>IG:"session";var params_AbusePreventionHelper = [123,"local-test",3600000];</script><div data-iid="translator.10">"#;
const DATA: &str =
    r#"[{"detectedLanguage":{"language":"zh-Hant"},"translations":[{"text":"tea"}]}]"#;

fn server(replies: Vec<(u16, &'static str)>) -> (String, std::thread::JoinHandle<Vec<String>>) {
    let socket = TcpListener::bind("127.0.0.1:0").unwrap();
    let origin = format!("http://{}", socket.local_addr().unwrap());
    socket.set_nonblocking(true).unwrap();
    let handle = std::thread::spawn(move || {
        let start = Instant::now();
        let mut requests = vec![];
        for (status, response) in replies {
            let mut stream = loop {
                if let Ok((stream, _)) = socket.accept() {
                    break stream;
                }
                assert!(start.elapsed() < Duration::from_secs(6));
                std::thread::sleep(Duration::from_millis(5));
            };
            // On Windows an accepted socket inherits the listener's nonblocking
            // mode. Wait for the request bytes even if accept wins the race.
            stream.set_nonblocking(false).unwrap();
            stream
                .set_read_timeout(Some(Duration::from_secs(3)))
                .unwrap();
            let mut input = BufReader::new(&stream);
            let mut header = String::new();
            let mut length = 0;
            for line in input.by_ref().lines() {
                let line = line.unwrap();
                if line.is_empty() {
                    break;
                }
                if let Some(v) = line.to_lowercase().strip_prefix("content-length:") {
                    length = v.trim().parse().unwrap();
                }
                header.push_str(&line);
                header.push('\n');
            }
            let mut payload = vec![0; length];
            input.read_exact(&mut payload).unwrap();
            requests.push(header + &String::from_utf8(payload).unwrap());
            write!(stream,"HTTP/1.1 {status} test\r\nContent-Length: {}\r\nConnection: close\r\n\r\n{response}",response.len()).unwrap();
        }
        requests
    });
    (origin, handle)
}
fn client() -> Client {
    Client::builder()
        .no_proxy()
        .timeout(Duration::from_secs(4))
        .build()
        .unwrap()
}
#[test]
fn reuses_form_refreshes_once_and_encodes_text() {
    let (url, handle) = server(vec![
        (200, PAGE),
        (200, DATA),
        (401, ""),
        (200, PAGE),
        (200, DATA),
    ]);
    let client = client();
    let site = Site::default();
    for _ in 0..2 {
        let r = site
            .send(
                &client,
                &url,
                &TranslationRequest::new("茶 & +", "auto", "en"),
                &|| false,
            )
            .unwrap();
        assert_eq!(r.text, "tea");
        assert_eq!(r.from, Language::TraditionalChinese.code());
        assert_eq!(r.to, "en");
    }
    let req = handle.join().unwrap();
    assert!(req[0].starts_with("GET /translator "));
    assert!(req[3].starts_with("GET /translator "));
    for (i, n) in [1, 2, 4].into_iter().enumerate() {
        let data = &req[n];
        assert!(data.starts_with("POST /ttranslatev3?"));
        assert!(data.contains("IG=session&IID=translator.10"));
        assert!(data.contains(&format!("SFX={i} ")));
        assert!(data.contains(
            "fromLang=auto-detect&to=en&text=%E8%8C%B6+%26+%2B&token=local-test&key=123"
        ));
    }
}
#[test]
fn stops_on_cancel_and_rate_limit_without_echoing_responses() {
    let (url, handle) = server(vec![(200, PAGE), (429, "private")]);
    let site = Site::default();
    let client = client();
    let r = TranslationRequest::new("tea", "en", "zh");
    let cancelled = std::cell::Cell::new(false);
    let err = site
        .send(&client, &url, &r, &|| cancelled.replace(true))
        .unwrap_err();
    assert!(err.to_string().contains("取消"));
    let err = site
        .send(&client, &url, &r, &|| false)
        .unwrap_err()
        .to_string();
    assert!(err.contains("频繁") && !err.contains("private"));
    assert_eq!(handle.join().unwrap().len(), 2);
}
#[test]
fn restricts_sites_languages_and_lengths() {
    for url in [
        "http://cn.bing.com",
        "https://www.bing.com.example.org",
        "https://www.bing.com:8443",
    ] {
        assert!(!origin_allowed(&Url::parse(url).unwrap()));
    }
    assert!(origin_allowed(&Url::parse(CHINA).unwrap()));
    assert_eq!(code("zh", true).unwrap(), "zh-Hans");
    assert_eq!(code("tl", true).unwrap(), "fil");
    assert_eq!(code("no", true).unwrap(), "nb");
    assert!(code("auto", true).is_err());
    assert!(code("unknown", false).is_err());
    assert!(!supports(Language::Slovak));
    let r = TranslationRequest::new("🍏".repeat(1501), "en", "zh");
    assert!(
        Site::default()
            .send(&client(), "", &r, &|| false)
            .unwrap_err()
            .to_string()
            .contains("3000")
    );
    assert!(Form::parse(CHINA.into(), "<html>").is_err());
}
