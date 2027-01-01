//! WinUI-compatible Youdao OpenAPI v3 requests.
use super::{
    ProviderError, TranslationProvider, TranslationRequest, TranslationResult, YoudaoProvider,
    youdao_language,
};
use easydict_core::dictionary::{Definition, Dictionary};
use serde_json::Value;
use sha2::{Digest, Sha256};
use std::time::{Duration, SystemTime, UNIX_EPOCH};

const ENDPOINT: &str = "https://openapi.youdao.com/api";
type Answer = Result<TranslationResult, ProviderError>;

#[derive(Clone, Default)]
pub struct Official {
    pub enabled: bool,
    pub app_key: String,
    pub secret: String,
}

fn error(message: &str) -> ProviderError {
    ProviderError::Upstream(message.to_owned())
}

impl Official {
    pub fn active(&self) -> bool {
        self.enabled && !self.app_key.trim().is_empty() && !self.secret.trim().is_empty()
    }
    fn signature(&self, text: &str, salt: &str, time: &str) -> String {
        let mut hash = Sha256::new();
        hash.update(self.app_key.as_bytes());
        // WinUI counts UTF-16 code units, including a split surrogate at either edge.
        let n = text.encode_utf16().count();
        if n <= 20 {
            hash.update(text.as_bytes());
        } else {
            let first = text.encode_utf16().take(10).collect::<Vec<_>>();
            let last = text.encode_utf16().skip(n - 10).collect::<Vec<_>>();
            hash.update(String::from_utf16_lossy(&first).as_bytes());
            hash.update(n.to_string().as_bytes());
            hash.update(String::from_utf16_lossy(&last).as_bytes());
        }
        hash.update(salt.as_bytes());
        hash.update(time.as_bytes());
        hash.update(self.secret.as_bytes());
        hash.finalize().iter().map(|v| format!("{v:02x}")).collect()
    }
    /// Settings probes must never silently test the web service.
    pub fn test(&self) -> Answer {
        self.call(
            ENDPOINT,
            &TranslationRequest::new("hello", "en", "zh"),
            &|| false,
        )
    }
    fn call(&self, url: &str, req: &TranslationRequest, cancelled: &dyn Fn() -> bool) -> Answer {
        if req.text.trim().is_empty() {
            return Err(error("请输入翻译内容"));
        }
        if !self.active() {
            return Err(error("请先配置有道 App Key 和 App Secret"));
        }
        if cancelled() {
            return Err(error("翻译已取消"));
        }
        let salt = uuid::Uuid::new_v4().to_string();
        let time = SystemTime::now()
            .duration_since(UNIX_EPOCH)
            .map_err(|_| error("系统时间异常"))?
            .as_secs()
            .to_string();
        let signature = self.signature(&req.text, &salt, &time);
        // Share the connection pool across interactive queries and concurrent
        // document spans. No client or runtime is created in web-only mode.
        static HTTP: std::sync::OnceLock<Option<(tokio::runtime::Runtime, reqwest::Client)>> =
            std::sync::OnceLock::new();
        let (runtime, client) = HTTP
            .get_or_init(|| {
                let rt = tokio::runtime::Builder::new_multi_thread()
                    .worker_threads(1)
                    .enable_all()
                    .build()
                    .ok()?;
                let http = easydict_http::asynchronous()
                    .redirect(reqwest::redirect::Policy::none())
                    .connect_timeout(Duration::from_secs(8))
                    .timeout(Duration::from_secs(20))
                    .build()
                    .ok()?;
                Some((rt, http))
            })
            .as_ref()
            .ok_or_else(|| error("无法初始化有道请求"))?;
        runtime.block_on(async {
            let query = async {
                let network =
                    |_: reqwest::Error| ProviderError::Network("有道官方接口连接失败".into());
                let mut response = client
                    .post(url)
                    .form(&[
                        ("q", req.text.as_str()),
                        ("from", &youdao_language(&req.from)),
                        ("to", &youdao_language(&req.to)),
                        ("appKey", &self.app_key),
                        ("salt", &salt),
                        ("sign", &signature),
                        ("signType", "v3"),
                        ("curtime", &time),
                    ])
                    .send()
                    .await
                    .map_err(network)?;
                match response.status().as_u16() {
                    200..=299 => {}
                    401 | 403 => return Err(error("有道应用密钥无效或未授权")),
                    429 => return Err(error("有道请求过于频繁，请稍后再试")),
                    _ => return Err(error("有道官方接口请求失败")),
                }
                let mut body = vec![];
                while let Some(chunk) = response.chunk().await.map_err(network)? {
                    if body.len() + chunk.len() > 4 * 1024 * 1024 {
                        return Err(error("有道响应过大"));
                    }
                    body.extend_from_slice(&chunk);
                }
                parse(&body, req)
            };
            let mut pending = std::pin::pin!(query);
            loop {
                if cancelled() {
                    return Err(error("翻译已取消"));
                }
                if let Ok(result) =
                    tokio::time::timeout(Duration::from_millis(50), pending.as_mut()).await
                {
                    return result;
                }
            }
        })
    }
    fn route(
        &self,
        url: &str,
        req: &TranslationRequest,
        cancelled: &dyn Fn() -> bool,
        web: impl FnOnce() -> Answer,
    ) -> Answer {
        if self.active() {
            match self.call(url, req, cancelled) {
                Err(ProviderError::Network(_)) => {}
                result => return result,
            }
        }
        if cancelled() {
            return Err(error("翻译已取消"));
        }
        web()
    }
}

impl YoudaoProvider {
    pub fn query(
        &self,
        official: &Official,
        request: &TranslationRequest,
        interactive: bool,
        cancelled: &dyn Fn() -> bool,
    ) -> Answer {
        official.route(ENDPOINT, request, cancelled, || {
            if interactive {
                self.lookup(request)
            } else {
                self.translate(request)
            }
        })
    }
}

fn parse(bytes: &[u8], request: &TranslationRequest) -> Answer {
    let data: Value = serde_json::from_slice(bytes).map_err(|_| error("有道响应格式无效"))?;
    let code = &data["errorCode"];
    match code
        .as_str()
        .and_then(|s| s.parse::<u32>().ok())
        .or_else(|| code.as_u64().and_then(|n| n.try_into().ok()))
    {
        Some(0) => {}
        Some(401 | 108) => return Err(error("有道应用密钥无效或未授权")),
        Some(411) => return Err(error("有道请求过于频繁，请稍后再试")),
        Some(n) => return Err(error(&format!("有道官方接口错误 {n}"))),
        None => return Err(error("有道响应缺少有效状态码")),
    }
    let strings = |value: &Value| {
        value
            .as_array()
            .into_iter()
            .flatten()
            .filter_map(Value::as_str)
            .map(str::trim)
            .filter(|s| !s.is_empty())
            .map(str::to_owned)
            .collect::<Vec<_>>()
    };
    let text = strings(&data["translation"]).join(" ");
    if text.is_empty() {
        return Err(error("有道没有返回译文"));
    }
    let basic = &data["basic"];
    let phonetic = |name: &str| basic[name].as_str().unwrap_or_default().trim().to_string();
    let definitions = strings(&basic["explains"])
        .into_iter()
        .map(|line| {
            let (pos, meaning) = line
                .split_once(". ")
                .filter(|(p, m)| !p.is_empty() && p.encode_utf16().count() <= 10 && !m.is_empty())
                .unwrap_or(("", &line));
            Definition {
                pos: pos.into(),
                meanings: vec![meaning.into()],
            }
        })
        .collect();
    let dictionary = Dictionary {
        us: phonetic("us-phonetic"),
        uk: phonetic("uk-phonetic"),
        definitions,
        ..Default::default()
    }
    .boxed();
    let mut from = request.from.clone();
    if youdao_language(&from) == "auto"
        && let Some((code, _)) = data["l"].as_str().and_then(|s| s.split_once('2'))
    {
        let code = youdao_language(code);
        if matches!(
            code.as_str(),
            "zh-CHS"
                | "zh-CHT"
                | "en"
                | "ja"
                | "ko"
                | "fr"
                | "es"
                | "pt"
                | "it"
                | "de"
                | "ru"
                | "ar"
                | "sv"
                | "th"
                | "nl"
                | "id"
                | "vi"
                | "hi"
        ) {
            from = code
        }
    }
    Ok(TranslationResult {
        service: "Youdao".into(),
        text,
        from,
        to: request.to.clone(),
        dictionary,
        explanation: None,
    })
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::{
        io::{BufRead, BufReader, Read, Write},
        net::TcpListener,
    };
    fn keys() -> Official {
        Official {
            enabled: true,
            app_key: "app".into(),
            secret: "secret".into(),
        }
    }
    #[test]
    fn v3_uses_winui_utf16_edges() {
        for (input, expected) in [
            (
                "hello",
                "7663eff532d251908c402945c0075f8dc5cb21be0d6b13285f7c98acf9bbc6f3",
            ),
            (
                "abcdefghij0123456789klmnopqrst",
                "abf44c986dd5f7f56a01348d3f305b11bf0344cc8a8e3411fea54007e20aa106",
            ),
            (
                "123456789😀abcdefghijklmnop",
                "a6b457b08f05f36209f627f970f8d9c62d7a14f7d5f0ba1d71a4ecef68361190",
            ),
        ] {
            assert_eq!(keys().signature(input, "salt", "1700000000"), expected)
        }
    }
    #[test]
    fn sends_form_and_reads_dictionary() {
        let server = TcpListener::bind("127.0.0.1:0").unwrap();
        let url = format!("http://{}/api", server.local_addr().unwrap());
        let task = std::thread::spawn(move || {
            let (mut socket, _) = server.accept().unwrap();
            let mut reader = BufReader::new(&socket);
            let mut size = 0;
            loop {
                let mut line = String::new();
                assert!(reader.read_line(&mut line).unwrap() > 0);
                if line == "\r\n" {
                    break;
                }
                if let Some(n) = line.to_ascii_lowercase().strip_prefix("content-length:") {
                    size = n.trim().parse().unwrap()
                }
            }
            let mut body = vec![0; size];
            reader.read_exact(&mut body).unwrap();
            let reply = r#"{"errorCode":"0","l":"en2zh-CHS","translation":["你","好"],"basic":{"us-phonetic":"US","uk-phonetic":"UK","explains":["n. 招呼","你好"]}}"#;
            write!(
                socket,
                "HTTP/1.1 200 OK\r\nContent-Length: {}\r\nConnection: close\r\n\r\n{}",
                reply.len(),
                reply
            )
            .unwrap();
            String::from_utf8(body).unwrap()
        });
        let request = TranslationRequest::new("hello & +", "auto", "zh");
        let result = keys()
            .route(&url, &request, &|| false, || panic!())
            .unwrap();
        let form = task.join().unwrap();
        assert!(form.contains("q=hello+%26+%2B&from=auto&to=zh-CHS&appKey=app"));
        assert!(!form.contains("secret"));
        let fields: std::collections::HashMap<_, _> = form
            .split('&')
            .map(|p| p.split_once('=').unwrap())
            .collect();
        assert_eq!(fields["signType"], "v3");
        assert_eq!(
            fields["sign"],
            keys().signature(&request.text, fields["salt"], fields["curtime"])
        );
        assert_eq!(result.text, "你 好");
        assert_eq!(result.from, "en");
        let dict = result.dictionary.unwrap();
        assert_eq!((dict.us.as_str(), dict.uk.as_str()), ("US", "UK"));
        assert_eq!(dict.definitions[0].pos, "n");
        assert_eq!(dict.definitions[1].meanings, ["你好"]);
    }
    #[test]
    fn rejection_never_falls_back_to_web() {
        let server = TcpListener::bind("127.0.0.1:0").unwrap();
        let url = format!("http://{}/api", server.local_addr().unwrap());
        let task = std::thread::spawn(move || {
            let (mut client, _) = server.accept().unwrap();
            let mut data = [0; 2048];
            assert!(client.read(&mut data).unwrap() > 0);
            let body = r#"{"errorCode":"411","message":"secret"}"#;
            write!(
                client,
                "HTTP/1.1 200 OK\r\nContent-Length: {}\r\nConnection: close\r\n\r\n{}",
                body.len(),
                body
            )
            .unwrap();
        });
        let error = keys()
            .route(
                &url,
                &TranslationRequest::new("hello", "en", "zh"),
                &|| false,
                || panic!("must not retry quota failures"),
            )
            .unwrap_err();
        assert!(error.to_string().contains("频繁"));
        task.join().unwrap();
    }
    #[test]
    fn errors_are_redacted_and_cancellation_never_calls_web() {
        let req = TranslationRequest::new("abc", "en", "zh");
        for code in ["108", "411", "401", "secret"] {
            let bytes = format!(r#"{{"errorCode":"{code}","errorMsg":"secret"}}"#);
            let err = parse(bytes.as_bytes(), &req).unwrap_err();
            assert!(matches!(err, ProviderError::Upstream(_)));
            assert!(!err.to_string().contains("secret"));
        }
        let url = "http://127.0.0.1:0";
        assert!(keys().route(url, &req, &|| true, || panic!()).is_err());
        for config in [Official::default(), keys()] {
            let e = config
                .route(url, &req, &|| false, || Err(error("web")))
                .unwrap_err();
            assert!(e.to_string().contains("web"));
        }
    }
}
