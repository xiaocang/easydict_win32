//! WinUI-compatible S256 browser login. Only the authorization code crosses
//! the loopback listener. The verifier and returned API key stay in the app.
use super::Result;
use base64::{Engine, engine::general_purpose::URL_SAFE_NO_PAD as B64};
use reqwest::{Client, Url};
use sha2::{Digest, Sha256};
use std::{
    sync::atomic::{AtomicBool, Ordering},
    time::Duration,
};
use tokio::{
    io::{AsyncReadExt, AsyncWriteExt},
    net::{TcpListener, TcpStream},
    time::timeout,
};

const EXCHANGE: &str = "https://api.orcarouter.ai/api/v1/auth/keys";
const TITLE: &str = "Easydict for Windows";
const FAILED: &str = "OrcaRouter 授权失败，请重新登录";
const INVALID: &str = "未收到有效的 OrcaRouter 密钥";
const TIMEOUT: &str = "OrcaRouter 登录超时";

fn token() -> Result<String> {
    let mut bytes = [0; 32];
    getrandom::fill(&mut bytes).map_err(|_| "无法初始化登录会话")?;
    Ok(B64.encode(bytes))
}

fn authorize(port: u16, verifier: &str, state: &str) -> Url {
    let mut url = Url::parse("https://www.orcarouter.ai/auth").unwrap();
    url.query_pairs_mut()
        .append_pair("callback_url", &format!("http://127.0.0.1:{port}/cb"))
        .append_pair(
            "code_challenge",
            &B64.encode(Sha256::digest(verifier.as_bytes())),
        )
        .append_pair("code_challenge_method", "S256")
        .append_pair("state", state)
        .append_pair("app_name", TITLE)
        .append_pair("ref", "ref_a42265f998f62828c4d6");
    url
}

fn callback(request: &str, port: u16, state: &str) -> Option<Result<String>> {
    let mut lines = request.split("\r\n");
    let mut first = lines.next()?.split_ascii_whitespace();
    if first.next()? != "GET" {
        return None;
    }
    let query = first.next()?.strip_prefix("/cb?")?;
    if !matches!(first.next()?, "HTTP/1.1" | "HTTP/1.0") || first.next().is_some() {
        return None;
    }
    let mut hosts = lines
        .filter_map(|s| s.split_once(':'))
        .filter(|(k, _)| k.eq_ignore_ascii_case("host"));
    if hosts.next()?.1.trim() != format!("127.0.0.1:{port}") || hosts.next().is_some() {
        return None;
    }
    let mut url = Url::parse("http://127.0.0.1/").ok()?;
    url.set_query(Some(query));
    let (mut nonce, mut code, mut error) = (None, None, false);
    for (k, v) in url.query_pairs() {
        match k.as_ref() {
            "state" if nonce.is_none() => nonce = Some(v.into_owned()),
            "code" if code.is_none() => code = Some(v.into_owned()),
            "error" => error = true,
            "state" | "code" => return None,
            _ => {}
        }
    }
    if nonce.as_deref() != Some(state) {
        return None;
    }
    if error {
        return Some(Err("OrcaRouter 未授权登录"));
    }
    Some(
        code.filter(|s| !s.trim().is_empty() && !s.chars().any(char::is_control))
            .ok_or(FAILED),
    )
}

async fn receive(mut stream: TcpStream, port: u16, state: &str) -> Option<Result<String>> {
    let mut buffer = [0; 16384];
    let mut n = 0;
    let result = loop {
        let count = stream.read(&mut buffer[n..]).await.ok()?;
        if count == 0 {
            return None;
        }
        n += count;
        if let Some(end) = buffer[..n].windows(4).position(|b| b == b"\r\n\r\n") {
            break callback(std::str::from_utf8(&buffer[..end]).ok()?, port, state);
        }
    };
    let (status, text) = match &result {
        Some(Ok(_)) => ("200 OK", "已收到授权，请返回 Easydict 查看登录结果。"),
        Some(Err(_)) => ("400 Bad Request", "未完成授权，请返回 Easydict。"),
        None => ("400 Bad Request", "无效的登录回调。"),
    };
    let reply = format!(
        "HTTP/1.1 {status}\r\nContent-Type: text/plain; charset=utf-8\r\nCache-Control: no-store\r\nReferrer-Policy: no-referrer\r\nConnection: close\r\nContent-Length: {}\r\n\r\n{text}",
        text.len()
    );
    let _ = stream.write_all(reply.as_bytes()).await;
    result
}

async fn browser(open: impl FnOnce(&str) -> bool) -> Result<(String, String)> {
    let listener = TcpListener::bind(("127.0.0.1", 0))
        .await
        .map_err(|_| "无法启动本机登录回调")?;
    let port = listener.local_addr().map_err(|_| FAILED)?.port();
    let verifier = token()?;
    let state = token()?;
    if !open(authorize(port, &verifier, &state).as_str()) {
        return Err("无法打开默认浏览器");
    }
    loop {
        let (stream, _) = listener.accept().await.map_err(|_| FAILED)?;
        if let Ok(Some(code)) = timeout(Duration::from_secs(2), receive(stream, port, &state)).await
        {
            return Ok((code?, verifier));
        }
    }
}

fn key(bytes: &[u8]) -> Result<String> {
    let v: serde_json::Value = serde_json::from_slice(bytes).map_err(|_| INVALID)?;
    for obj in [&v, &v["data"]] {
        for name in ["key", "api_key", "apiKey"] {
            if let Some(k) = obj[name].as_str().map(str::trim).filter(|k| {
                !k.is_empty() && k.len() <= 8192 && k.bytes().all(|b| b.is_ascii_graphic())
            }) {
                return Ok(k.to_owned());
            }
        }
    }
    Err(INVALID)
}

async fn exchange(client: Client, url: &str, code: String, verifier: String) -> Result<String> {
    let mut response = client
        .post(url)
        .header("Accept", "application/json")
        .header("HTTP-Referer", "https://github.com/xiaocang/easydict_win32")
        .header("X-Title", TITLE)
        .json(&serde_json::json!({"code":code,"code_verifier":verifier}))
        .send()
        .await
        .map_err(|_| "无法连接 OrcaRouter")?;
    if !response.status().is_success() {
        return Err(FAILED);
    }
    let mut bytes = Vec::new();
    while let Some(chunk) = response.chunk().await.map_err(|_| INVALID)? {
        if bytes.len() + chunk.len() > 65536 {
            return Err(INVALID);
        }
        bytes.extend_from_slice(&chunk);
    }
    key(&bytes)
}

async fn cancellable<T>(
    cancel: &AtomicBool,
    limit: Duration,
    task: impl Future<Output = Result<T>>,
) -> Result<T> {
    let mut task = std::pin::pin!(timeout(limit, task));
    loop {
        if cancel.load(Ordering::Acquire) {
            return Err("登录已取消");
        }
        if let Ok(result) = timeout(Duration::from_millis(60), &mut task).await {
            return result.map_err(|_| TIMEOUT)?;
        }
    }
}

pub(super) fn login(cancel: &AtomicBool) -> Result<String> {
    tokio::runtime::Builder::new_current_thread()
        .enable_all()
        .build()
        .map_err(|_| FAILED)?
        .block_on(cancellable(cancel, Duration::from_secs(300), async {
            let (code, verifier) = browser(easydict_windows::activation::open_web_url).await?;
            let client = easydict_http::asynchronous()
                .redirect(reqwest::redirect::Policy::none())
                .timeout(Duration::from_secs(30))
                .build()
                .map_err(|_| FAILED)?;
            exchange(client, EXCHANGE, code, verifier).await
        }))
}

#[cfg(test)]
mod tests {
    use super::*;
    use serde_json::json;
    use std::collections::HashMap;
    #[test]
    fn accepts_supported_keys_and_rejects_ambiguous_callbacks() {
        for name in ["apiKey", "api_key", "key"] {
            let v = json!({(name):"fixture"});
            assert_eq!(key(v.to_string().as_bytes()).unwrap(), "fixture");
            assert_eq!(
                key(json!({"data":v}).to_string().as_bytes()).unwrap(),
                "fixture"
            );
        }
        assert!(key(br#"{"key":" \n "}"#).is_err());
        for line in [
            "GET /other?code=c&state=s",
            "POST /cb?code=c&state=s",
            "GET /cb?state=s&state=t&code=c",
            "GET /cb?state=s&code=x&code=c",
            "GET /cb?code=c",
        ] {
            assert!(callback(&format!("{line} HTTP/1.1\r\nHost: 127.0.0.1:9"), 9, "s").is_none());
        }
        assert!(callback("GET /cb?state=s&code=c HTTP/1.1\r\nHost: other", 9, "s").is_none());
        assert!(
            callback(
                "GET /cb?state=s&error=denied HTTP/1.1\r\nHost: 127.0.0.1:9",
                9,
                "s"
            )
            .unwrap()
            .is_err()
        );
    }
    #[test]
    fn loopback_login_and_exchange() {
        tokio::runtime::Builder::new_current_thread().enable_all().build().unwrap().block_on(async{
            let client=Client::builder().no_proxy().timeout(Duration::from_secs(3)).build().unwrap();
            let mut params=HashMap::new();
            let (code,verifier)=timeout(Duration::from_secs(6),browser(|link|{
                let url=Url::parse(link).unwrap();
                assert_eq!(url.host_str(),Some("www.orcarouter.ai"));
                params=url.query_pairs().into_owned().collect::<HashMap<String,String>>();
                let cb=params["callback_url"].clone();
                assert!(cb.starts_with("http://127.0.0.1:") && cb.ends_with("/cb"));
                let state=params["state"].clone();
                let client=client.clone();
                tokio::spawn(async move {
                    let wrong=client.get(format!("{cb}?state=wrong&code=no")).send().await.unwrap();
                    assert_eq!(wrong.status(),400);
                    let ok=client.get(format!("{cb}?state={state}&code=a%2Bb")).send().await.unwrap();
                    assert_eq!(ok.status(),200);
                });
                true
            })).await.unwrap().unwrap();
            assert_eq!(code,"a+b");
            assert_eq!(verifier.len(),43);
            assert_ne!(params["state"],verifier);
            assert_eq!(params["code_challenge_method"],"S256");
            assert_eq!(params["code_challenge"],B64.encode(Sha256::digest(verifier.as_bytes())));
            assert!(!params.contains_key("code_verifier"));
            let server=TcpListener::bind("127.0.0.1:0").await.unwrap();
            let uri=format!("http://{}/api/v1/auth/keys",server.local_addr().unwrap());
            let expected=json!({"code":"a+b","code_verifier":verifier});
            let mock=tokio::spawn(async move {
                let (mut conn,_)=server.accept().await.unwrap();
                let mut req=vec![];
                loop {
                    req.push(conn.read_u8().await.unwrap());
                    if req.ends_with(b"\r\n\r\n"){break}
                }
                let headers=String::from_utf8(req).unwrap().to_lowercase();
                assert!(headers.starts_with("post /api/v1/auth/keys "));
                assert!(headers.contains("x-title: easydict for windows"));
                let len=headers.lines().find_map(|l|l.strip_prefix("content-length: ")).unwrap().parse().unwrap();
                let mut body=vec![0;len];
                conn.read_exact(&mut body).await.unwrap();
                assert_eq!(serde_json::from_slice::<serde_json::Value>(&body).unwrap(),expected);
                conn.write_all(b"HTTP/1.1 200 OK\r\nConnection: close\r\n\r\n{\"data\":{\"api_key\":\"fake\"}}").await.unwrap();
            });
            assert_eq!(exchange(client,&uri,code,verifier).await.unwrap(),"fake");
            mock.await.unwrap();
        });
    }

    #[test]
    fn cancel_and_timeout_release_callback_port() {
        tokio::runtime::Builder::new_current_thread()
            .enable_all()
            .build()
            .unwrap()
            .block_on(async {
                for cancel in [true, false] {
                    let flag = AtomicBool::new(false);
                    let mut port = 0;
                    let result = cancellable(
                        &flag,
                        Duration::from_millis(120),
                        browser(|s| {
                            let url = Url::parse(s).unwrap();
                            let cb = url.query_pairs().find(|p| p.0 == "callback_url").unwrap().1;
                            port = Url::parse(&cb).unwrap().port().unwrap();
                            flag.store(cancel, Ordering::Release);
                            true
                        }),
                    )
                    .await;
                    assert_eq!(
                        result.unwrap_err(),
                        if cancel { "登录已取消" } else { TIMEOUT }
                    );
                    assert_ne!(port, 0);
                    TcpListener::bind(("127.0.0.1", port)).await.unwrap();
                }
            });
    }
}
