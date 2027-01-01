use super::{Service::*, *};
use std::{
    io::{BufRead, BufReader, Write},
    net::TcpListener,
};

fn post(
    service: Service,
    request: &TranslationRequest,
    response: &str,
) -> (String, Value, TranslationResult) {
    let (headers, body, result) = exchange(service, request, 200, response);
    (headers, body, result.unwrap())
}

fn exchange(
    service: Service,
    request: &TranslationRequest,
    status: u16,
    response: &str,
) -> (String, Value, Result<TranslationResult, Error>) {
    let listener = TcpListener::bind("127.0.0.1:0").unwrap();
    let url = format!("http://{}/translation", listener.local_addr().unwrap());
    let url = if service == Volcano {
        url.trim_end_matches("translation").to_owned()
    } else {
        url
    };
    let response = response.to_owned();
    let server = std::thread::spawn(move || {
        let (mut stream, _) = listener.accept().unwrap();
        stream
            .set_read_timeout(Some(Duration::from_secs(4)))
            .unwrap();
        let mut reader = BufReader::new(&stream);
        let mut headers = String::new();
        let mut n = 0;
        for line in reader.by_ref().lines() {
            let line = line.unwrap().to_ascii_lowercase();
            if line.is_empty() {
                break;
            }
            if let Some(s) = line.strip_prefix("content-length:") {
                n = s.trim().parse().unwrap();
            }
            headers.push_str(&line);
            headers.push('\n');
        }
        assert!((1..=65536).contains(&n));
        let mut body = vec![0; n];
        reader.read_exact(&mut body).unwrap();
        write!(stream,"HTTP/1.1 {status} fixture\r\nContent-Type: application/json\r\nContent-Length: {}\r\nConnection: close\r\n\r\n{}",response.len(),response).unwrap();
        (headers, serde_json::from_slice(&body).unwrap())
    });
    let client = Client::builder()
        .no_proxy()
        .timeout(Duration::from_secs(5))
        .build()
        .unwrap();
    let result = service.send(&client, &url, "testId", " stub-token ", request);
    let (headers, body) = server.join().unwrap();
    if service == Volcano {
        assert!(headers.starts_with("post /?action=translatetext&version=2020-06-01 http/1.1\n"));
    } else {
        assert!(headers.starts_with("post /translation http/1.1\n"));
    }
    assert!(headers.contains("content-type: application/json"));
    (headers, body, result)
}

#[test]
fn caiyun_sends_text_only_and_combines_segments() {
    let req = TranslationRequest::new("Hello\nworld", "auto", "zh-tw");
    let (headers, mut body, result) = post(Caiyun, &req, r#"{"target":["你好",null,"，世界"]}"#);
    assert!(headers.contains("x-authorization: token stub-token\n"));
    let id = body.as_object_mut().unwrap().remove("request_id").unwrap();
    assert_eq!(
        uuid::Uuid::parse_str(id.as_str().unwrap())
            .unwrap()
            .get_version_num(),
        4
    );
    assert_eq!(
        body,
        json!({"source":["Hello\nworld"],"trans_type":"auto2zh-Hant","media":"text"})
    );
    assert_eq!(result.service, "Caiyun");
    assert_eq!(result.text, "你好，世界");
    assert_eq!(result.to, "zh-tw");
}

#[test]
fn niutrans_uses_legacy_codes_and_utf16_limit() {
    let req = TranslationRequest::new("😀".repeat(2500), "zh-tw", "tl");
    let (headers, body, result) = post(NiuTrans, &req, r#"{"tgt_text":"test"}"#);
    assert!(!headers.contains("stub-token"));
    assert_eq!(
        body,
        json!({"apikey":"stub-token","src_text":req.text,"from":"cht","to":"fil","source":"Easydict"})
    );
    assert_eq!(result.text, "test");
    assert_eq!(result.service, "NiuTrans");
    let mut long = req;
    long.text.push('x');
    let err = NiuTrans
        .send(
            &Client::new(),
            "http://127.0.0.1:1",
            "testId",
            "test",
            &long,
        )
        .unwrap_err();
    assert!(err.to_string().contains("5000"));
}

#[test]
fn empty_or_failed_responses_do_not_become_cached_translations() {
    for data in [
        json!({}),
        json!({"target":[" "],"tgt_text":" "}),
        json!({"target":[{}]}),
        json!({"error_code":13003,"tgt_text":"wrong","error_msg":"sensitive"}),
    ] {
        for service in [Caiyun, NiuTrans, Volcano] {
            assert!(
                !service
                    .parse(&data)
                    .unwrap_err()
                    .to_string()
                    .contains("sensitive")
            );
        }
    }
    for (code, reason) in [
        (13002, "密钥"),
        (13003, "密钥"),
        (13004, "余额"),
        (13005, "长度"),
    ] {
        for value in [json!(code), json!(code.to_string())] {
            let e = NiuTrans.parse(&json!({"error_code":value})).unwrap_err();
            assert!(e.to_string().contains(reason));
        }
    }
}

#[test]
fn language_matrix_and_invalid_requests() {
    for (service, count) in [(Caiyun, 18), (NiuTrans, 43), (Volcano, 42)] {
        assert_eq!(
            Language::ALL
                .iter()
                .filter(|&&l| service.supports(l))
                .count(),
            count
        );
        for l in Language::ALL {
            assert_eq!(service.code(l.code(), false).is_ok(), service.supports(l));
        }
        assert!(service.code("auto", true).is_err());
        assert!(service.code("invalid", false).is_err());
        let mut req = TranslationRequest::new("text", "en", "zh");
        assert!(
            service
                .translate("", &req)
                .unwrap_err()
                .to_string()
                .contains("密钥")
        );
        req.grammar = Some(true);
        assert!(
            service
                .translate("dummy", &req)
                .unwrap_err()
                .to_string()
                .contains("纠错")
        );
    }
}

#[test]
fn status_and_parse_failures_never_echo_api_keys() {
    let request = TranslationRequest::new("hello", "auto", "zh");
    for service in [Caiyun, NiuTrans, Volcano] {
        for (status, reason) in [
            (401, "密钥"),
            (403, "密钥"),
            (429, "频繁"),
            (503, "503"),
            (200, "JSON"),
        ] {
            let (_, body, result) = exchange(service, &request, status, "stub-token");
            if service == Caiyun {
                assert_eq!(body["trans_type"], "auto2zh");
            } else if service == Volcano {
                assert_eq!(
                    body,
                    serde_json::json!({"TargetLanguage":"zh","TextList":["hello"]})
                );
            } else {
                assert_eq!(body["from"], "auto");
                assert_eq!(body["to"], "zh");
            }
            let error = result.unwrap_err().to_string();
            assert!(error.contains(reason));
            assert!(!error.contains("stub-token"));
        }
    }
}

#[test]
fn volcano_autodetect_and_failure_handling() {
    let request = TranslationRequest::new("Hello", "auto", "zh-tw");
    let (headers, body, result) = post(
        Volcano,
        &request,
        r#"{"TranslationList":[{"Translation":"你好","DetectedSourceLanguage":"en"}]}"#,
    );
    assert_eq!(
        body,
        json!({"TargetLanguage":"zh-Hant","TextList":["Hello"]})
    );
    assert!(headers.contains("host: translate.volcengineapi.com\n"));
    assert!(headers.contains("authorization: hmac-sha256 credential=testid/"));
    assert!(!headers.contains("stub-token"));
    assert_eq!(
        (
            result.service.as_str(),
            result.from.as_str(),
            result.text.as_str()
        ),
        ("Volcano", "en", "你好")
    );
    let error = json!({"ResponseMetadata":{"Error":{"Code":"Denied","Message":"stub-token"}},"TranslationList":[{"Translation":"invalid"}]});
    assert!(
        !Volcano
            .parse(&error)
            .unwrap_err()
            .to_string()
            .contains("stub-token")
    );
    assert_eq!(Volcano.code("zh-classical", true).unwrap(), "lzh");
    assert!(Volcano.code("el", false).is_err());
    assert!(Volcano.code("tl", false).is_err());
    let long = TranslationRequest::new("😀".repeat(2501), "en", "zh");
    assert!(
        Volcano
            .translate_with_id("testId", "test", &long)
            .unwrap_err()
            .to_string()
            .contains("5000")
    );
    for id in ["", "a\r\nb", "key,other"] {
        assert!(
            Volcano
                .translate_with_id(id, "test", &request)
                .unwrap_err()
                .to_string()
                .contains("Access Key ID")
        );
    }
}
