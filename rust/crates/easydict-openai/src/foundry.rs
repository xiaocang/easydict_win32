//! Local-only transport for Windows Local AI's Foundry backend.
use super::*;
use reqwest::{Client, Url};
use std::sync::OnceLock;

pub const DEFAULT_MODEL: &str = "qwen2.5-0.5b";

pub fn normalize(raw: &str) -> Result<Url, &'static str> {
    let mut url = Url::parse(raw.trim()).map_err(|_| "Foundry Local 地址无效")?;
    let host = url.host_str().unwrap_or_default();
    if !matches!(url.scheme(), "http" | "https")
        || !url.username().is_empty()
        || url.password().is_some()
        || !(host == "localhost"
            || host
                .trim_matches(['[', ']'])
                .parse::<std::net::IpAddr>()
                .is_ok_and(|ip| ip.is_loopback()))
    {
        return Err("Foundry Local 只允许本机回环地址");
    }
    let path = url.path().trim_end_matches('/');
    let lower = path.to_ascii_lowercase();
    let route = if matches!(lower.as_str(), "/status" | "/openai/status")
        || lower.starts_with("/openai/load/")
    {
        "/v1/chat/completions".to_owned()
    } else if lower.ends_with("/chat/completions") {
        path.to_owned()
    } else if lower.ends_with("/v1") {
        format!("{path}/chat/completions")
    } else {
        format!("{path}/v1/chat/completions")
    };
    url.set_path(&route);
    url.set_query(None);
    url.set_fragment(None);
    Ok(url)
}

fn client() -> &'static Client {
    static HTTP: OnceLock<Client> = OnceLock::new();
    HTTP.get_or_init(|| {
        Client::builder()
            .no_proxy()
            .redirect(reqwest::redirect::Policy::none())
            .connect_timeout(Duration::from_secs(4))
            .timeout(Duration::from_secs(120))
            .build()
            .expect("local HTTP configuration")
    })
}

// Drive the request on the caller so UI callbacks can borrow local state.
// One shared I/O worker keeps pooled connections alive between queries.
fn wait<T>(cancelled: &dyn Fn() -> bool, task: impl Future<Output = T>) -> Option<T> {
    static RT: OnceLock<tokio::runtime::Runtime> = OnceLock::new();
    let rt = RT.get_or_init(|| {
        tokio::runtime::Builder::new_multi_thread()
            .worker_threads(1)
            .enable_all()
            .build()
            .expect("Foundry runtime")
    });
    rt.block_on(async {
        let mut task = std::pin::pin!(task);
        while !cancelled() {
            if let Ok(result) = tokio::time::timeout(Duration::from_millis(20), &mut task).await {
                return (!cancelled()).then_some(result);
            }
        }
        None
    })
}

pub fn models(endpoint: &str, cancelled: &dyn Fn() -> bool) -> Result<Vec<String>, &'static str> {
    let mut url = normalize(endpoint)?;
    let route = url.path();
    let path = format!(
        "{}/models",
        &route[..route.len() - "/chat/completions".len()]
    );
    url.set_path(&path);
    let data = wait(cancelled, async {
        let mut response = client()
            .get(url)
            .timeout(Duration::from_secs(4))
            .send()
            .await
            .map_err(|_| "无法读取模型列表，请检查网络和端点")?;
        catalog::catalog_status(response.status())?;
        let mut bytes = Vec::new();
        while let Some(chunk) = response.chunk().await.map_err(|_| "读取模型列表失败")? {
            if bytes.len() + chunk.len() > catalog::LIMIT as usize {
                return Err("模型列表超过 8 MiB");
            }
            bytes.extend_from_slice(&chunk);
        }
        catalog::catalog_json(&bytes)
    })
    .ok_or("已取消")??;
    let rows = data["data"]
        .as_array()
        .ok_or("Foundry Local 未返回模型列表")?;
    let mut seen = std::collections::HashSet::new();
    Ok(rows
        .iter()
        .filter_map(|row| row["id"].as_str())
        .map(str::trim)
        .filter(|id| !id.is_empty() && seen.insert(*id))
        .map(str::to_owned)
        .collect())
}

pub fn resolve<'a>(ids: &'a [String], model: &str) -> Option<&'a str> {
    if model.is_empty() {
        return None;
    }
    if let Some(exact) = ids.iter().find(|id| id.eq_ignore_ascii_case(model)) {
        return Some(exact);
    }
    let prefix = format!("{}-instruct-", model.to_ascii_lowercase());
    ids.iter()
        .filter_map(|id| {
            let lower = id.to_ascii_lowercase();
            lower.starts_with(&prefix).then(|| {
                let rank = ["-npu", "-gpu", "-cpu"]
                    .iter()
                    .position(|device| lower.contains(device))
                    .unwrap_or(3);
                (rank, id.as_str())
            })
        })
        .min_by_key(|(rank, _)| *rank)
        .map(|(_, id)| id)
}

pub fn translate(
    endpoint: &str,
    model: &str,
    req: &TranslationRequest,
    mut delta: impl FnMut(&str),
    cancelled: &dyn Fn() -> bool,
) -> Result<TranslationResult, ProviderError> {
    let url = normalize(endpoint).map_err(|e| ProviderError::Upstream(e.into()))?;
    let provider =
        OpenAiCompatibleProvider::new("windows-local-ai", "Foundry Local", url.as_str(), "", model)
            .with_optional_api_key();
    let body = provider.chat_body(req, true)?;
    wait(cancelled, async {
        let mut response = client()
            .post(url)
            .header("Accept", "text/event-stream")
            .json(&body)
            .send()
            .await
            .map_err(network_error)?;
        let status = response.status();
        if !status.is_success() {
            let payload = response.text().await.map_err(network_error)?;
            let message = format!(
                "Foundry Local streaming HTTP {status}: {}",
                api_error_message(&payload)
            );
            return Err(if matches!(status.as_u16(), 404 | 503) {
                ProviderError::FoundryUnavailable(message)
            } else {
                ProviderError::Upstream(message)
            });
        }
        let mut accumulated = String::new();
        let mut pending = Vec::new();
        // SSE lines and even individual UTF-8 code points may span HTTP chunks.
        'stream: loop {
            let chunk = response.chunk().await.map_err(network_error)?;
            let bytes = chunk.as_deref().unwrap_or(b"\n");
            for part in bytes.split_inclusive(|&b| b == b'\n') {
                if cancelled() {
                    return Err(ProviderError::Upstream("翻译已取消".into()));
                }
                if pending.len() + part.len() > 8 * 1024 * 1024 {
                    return Err(ProviderError::Upstream("Foundry Local 响应行过长".into()));
                }
                pending.extend_from_slice(part);
                if pending.ends_with(b"\n") {
                    let line = std::str::from_utf8(&pending).map_err(|_| {
                        ProviderError::Upstream("Foundry Local 响应编码无效".into())
                    })?;
                    if provider.consume_chat_line(line, &mut accumulated, &mut delta)? {
                        break 'stream;
                    }
                    pending.clear();
                }
            }
            if chunk.is_none() {
                break;
            }
        }
        provider.finish_chat(req, accumulated)
    })
    .ok_or_else(|| ProviderError::Upstream("翻译已取消".into()))?
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::io::{BufRead, Read, Write};
    use std::sync::atomic::{AtomicBool, Ordering};

    fn server(
        handler: impl FnOnce(std::net::TcpStream) + Send + 'static,
    ) -> (String, std::thread::JoinHandle<()>) {
        let listener = std::net::TcpListener::bind("127.0.0.1:0").unwrap();
        let url = format!("http://{}", listener.local_addr().unwrap());
        let thread = std::thread::spawn(move || {
            let (mut socket, _) = listener.accept().unwrap();
            socket
                .set_read_timeout(Some(Duration::from_secs(3)))
                .unwrap();
            let mut reader = std::io::BufReader::new(&mut socket);
            let mut length = 0;
            loop {
                let mut line = String::new();
                assert_ne!(reader.read_line(&mut line).unwrap(), 0);
                if line == "\r\n" {
                    break;
                }
                if let Some(size) = line.to_lowercase().strip_prefix("content-length:") {
                    length = size.trim().parse().unwrap();
                }
            }
            reader.read_exact(&mut vec![0; length]).unwrap();
            handler(socket);
        });
        (url, thread)
    }

    fn assert_closed(mut socket: std::net::TcpStream) {
        match socket.read(&mut [0]) {
            Ok(0) => {}
            Err(e)
                if matches!(
                    e.kind(),
                    std::io::ErrorKind::ConnectionReset | std::io::ErrorKind::ConnectionAborted
                ) => {}
            other => panic!("cancelled request still connected: {other:?}"),
        }
    }

    #[test]
    fn service_recovery_is_distinct_from_request_errors() {
        for (code, recover) in [(404, true), (503, true), (400, false), (401, false)] {
            let (url, worker) = server(move |mut socket| {
                write!(
                    socket,
                    "HTTP/1.1 {code} Error\r\nContent-Length: 2\r\nConnection: close\r\n\r\n{{}}"
                )
                .unwrap();
            });
            let error = translate(
                &url,
                "test",
                &TranslationRequest::new("hello", "en", "zh"),
                |_| panic!(),
                &|| false,
            )
            .unwrap_err();
            worker.join().unwrap();
            assert_eq!(
                matches!(error, ProviderError::FoundryUnavailable(_)),
                recover
            );
            assert!(error.to_string().contains(&code.to_string()));
        }
    }

    #[test]
    fn cancel_before_headers_disconnects_catalog_and_chat() {
        for catalog in [true, false] {
            let flag = std::sync::Arc::new(AtomicBool::new(false));
            let stop = flag.clone();
            let (url, worker) = server(move |socket| {
                stop.store(true, Ordering::Release);
                assert_closed(socket);
            });
            let cancelled = || flag.load(Ordering::Acquire);
            if catalog {
                assert_eq!(models(&url, &cancelled).unwrap_err(), "已取消");
            } else {
                let err = translate(
                    &url,
                    "test",
                    &TranslationRequest::new("hello", "en", "zh"),
                    |_| panic!(),
                    &cancelled,
                )
                .unwrap_err();
                assert!(err.to_string().contains("已取消"));
            }
            worker.join().unwrap();
        }
    }

    #[test]
    fn split_utf8_and_cancel_stalled_stream() {
        let (url, worker) = server(|mut socket| {
            socket.write_all(b"HTTP/1.1 200 OK\r\nContent-Type: text/event-stream\r\nConnection: close\r\n\r\n").unwrap();
            let bytes = "data: {\"choices\":[{\"delta\":{\"content\":\"译\"}}]}\r\n".as_bytes();
            let cut = bytes.iter().position(|b| !b.is_ascii()).unwrap() + 1;
            socket.write_all(&bytes[..cut]).unwrap();
            std::thread::sleep(Duration::from_millis(30));
            socket.write_all(&bytes[cut..]).unwrap();
            assert_closed(socket);
        });
        let stop = AtomicBool::new(false);
        let mut output = String::new();
        let err = translate(
            &url,
            "test",
            &TranslationRequest::new("hello", "en", "zh"),
            |s| {
                output.push_str(s);
                stop.store(true, Ordering::Release);
            },
            &|| stop.load(Ordering::Acquire),
        )
        .unwrap_err();
        assert!(err.to_string().contains("已取消"));
        assert_eq!(output, "译");
        worker.join().unwrap();
    }

    #[test]
    fn exact_id_precedes_device_rank_and_ties_keep_catalog_order() {
        let mut ids = [
            "q-instruct-other",
            "q-instruct-cpu",
            "q-instruct-gpu",
            "q-instruct-openvino-npu-2",
            "q-instruct-npu-1",
            "Q",
        ]
        .map(str::to_owned)
        .to_vec();
        assert_eq!(resolve(&ids, "q"), Some("Q"));
        ids.pop();
        assert_eq!(resolve(&ids, "Q"), Some("q-instruct-openvino-npu-2"));
        for size in (1..=3).rev() {
            assert_eq!(resolve(&ids[..size], "q"), Some(ids[size - 1].as_str()));
        }
        assert_eq!(resolve(&ids, "q-in"), None);
    }

    #[test]
    fn maps_runtime_urls_to_chat_and_rejects_remote_hosts() {
        for suffix in [
            "",
            "/",
            "/v1/",
            "/v1/chat/completions",
            "/openai/status?verbose=true",
            "/openai/load/qwen",
            "/status",
        ] {
            assert_eq!(
                normalize(&format!("http://127.0.0.1:5555{suffix}"))
                    .unwrap()
                    .as_str(),
                "http://127.0.0.1:5555/v1/chat/completions"
            );
        }
        assert_eq!(
            normalize("http://[::1]:81/prefix/v1").unwrap().path(),
            "/prefix/v1/chat/completions"
        );
        for url in [
            "https://localhost.example.net",
            "http://localhost@192.168.0.1",
            "file:///a",
            "http://user@localhost",
            "http://[::]",
        ] {
            assert!(normalize(url).is_err());
        }
    }
}
