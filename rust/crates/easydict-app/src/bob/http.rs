//! HTTP readers never enter Boa. Its event loop pulls bounded, ordered callbacks
//! between promise jobs and timers, including for requests started inside a callback.
use super::*;
use base64::{Engine, engine::general_purpose::STANDARD as B64};
use reqwest::blocking::{Client, Request, Response};
use std::sync::{Arc, mpsc};

type Transport = Arc<dyn Fn(Request) -> reqwest::Result<Response> + Send + Sync>;

struct Message {
    id: u8,
    final_response: bool,
    payload: String,
}
pub(super) struct Http {
    client: Client,
    send: Transport,
    tx: mpsc::SyncSender<Message>,
    rx: mpsc::Receiver<Message>,
    calls: u8,
}

impl Http {
    pub fn new(client: Client) -> Self {
        let (tx, rx) = mpsc::sync_channel(4);
        let sender = client.clone();
        Self {
            client,
            send: Arc::new(move |r| sender.execute(r)),
            tx,
            rx,
            calls: 0,
        }
    }
    #[cfg(test)]
    pub fn with_transport(mut self, send: Transport) -> Self {
        self.send = send;
        self
    }

    pub fn start(&mut self, json: &str, stream: bool) -> Option<String> {
        if self.calls >= 16 {
            return None;
        }
        self.calls += 1;
        let id = self.calls;
        let req = request(&self.client, json)?;
        let send = self.send.clone();
        let tx = self.tx.clone();
        std::thread::Builder::new()
            .name("bob-http".into())
            .spawn(move || {
                let result = send(req).ok().and_then(|r| {
                    response(r, stream, |payload| {
                        tx.send(Message {
                            id,
                            final_response: false,
                            payload,
                        })
                        .ok()
                    })
                });
                let payload = result.unwrap_or_else(|| {
                    r#"{"error":"HTTPS request failed or response exceeded limit"}"#.into()
                });
                let _ = tx.send(Message {
                    id,
                    final_response: true,
                    payload,
                });
            })
            .ok()?;
        Some(id.to_string())
    }
    pub fn poll(&self, wait: Duration) -> Option<String> {
        let message = self.rx.recv_timeout(wait).ok()?;
        // Keep the already serialized payload intact instead of escaping it again.
        Some(format!(
            "{}:{}:{}",
            message.id,
            u8::from(message.final_response),
            message.payload
        ))
    }
}

fn request(client: &Client, s: &str) -> Option<Request> {
    let req: Value = serde_json::from_str(s).ok()?;
    let url = reqwest::Url::parse(req["url"].as_str()?).ok()?;
    if url.scheme() != "https" || !url.username().is_empty() || url.password().is_some() {
        return None;
    }
    let method = match req["method"].as_str()? {
        "GET" => reqwest::Method::GET,
        "POST" => reqwest::Method::POST,
        _ => return None,
    };
    let mut request = client.request(method, url);
    for (k, v) in req["header"].as_object()? {
        if !matches!(
            k.to_ascii_lowercase().as_str(),
            "host" | "connection" | "content-length" | "transfer-encoding" | "proxy-authorization"
        ) {
            request = request.header(k, v.as_str()?);
        }
    }
    if let Some(ms) = req["timeoutMs"].as_u64() {
        request = request.timeout(Duration::from_millis(ms.clamp(1, 20000)))
    }
    if let Some(b) = req["body"].as_str() {
        request = request.body(b.to_owned())
    } else if let Some(b) = req["bodyBase64"].as_str() {
        request = request.body(B64.decode(b).ok()?)
    }

    request.build().ok()
}

fn stream_body(mut body: impl Read, mut emit: impl FnMut(String) -> Option<()>) -> Option<()> {
    let mut decoder = encoding_rs::UTF_8.new_decoder_without_bom_handling();
    let mut buffer = [0; 8192];
    let mut total = 0;
    loop {
        let n = body.read(&mut buffer).ok()?;
        total += n;
        if total > 16 << 20 {
            return None;
        }
        let bytes = &buffer[..n];
        let mut text = String::with_capacity(decoder.max_utf8_buffer_length(n)?);
        let (status, _, _) = decoder.decode_to_string(bytes, &mut text, n == 0);
        if status != encoding_rs::CoderResult::InputEmpty {
            return None;
        }
        if n > 0 || !text.is_empty() {
            emit(json!({"text":text,"rawDataBase64":B64.encode(bytes)}).to_string())?;
        }
        if n == 0 {
            return Some(());
        }
    }
}

fn response(
    mut response: Response,
    stream: bool,
    emit: impl FnMut(String) -> Option<()>,
) -> Option<String> {
    let mut bytes = vec![];
    if stream {
        stream_body(&mut response, emit)?;
    } else {
        (&mut response)
            .take(4 * 1024 * 1024 + 1)
            .read_to_end(&mut bytes)
            .ok()?;
        if bytes.len() > 4 * 1024 * 1024 {
            return None;
        }
    }
    let headers: Options = response
        .headers()
        .iter()
        .filter_map(|(k, v)| Some((k.to_string(), v.to_str().ok()?.into())))
        .collect();
    Some(json!({"statusCode":response.status().as_u16(),"url":response.url().as_str(),"contentType":headers.get("content-type"),"headers":headers,"text":String::from_utf8_lossy(&bytes),"rawDataBase64":B64.encode(bytes.as_slice())}).to_string())
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn streaming_limits_and_truncated_utf8() {
        let mut text = String::new();
        let mut raw = Vec::new();
        let bytes = b"ABC\xf0\x9f";
        stream_body(&bytes[..], |chunk| {
            let v: Value = serde_json::from_str(&chunk).unwrap();
            text.push_str(v["text"].as_str().unwrap());
            raw.extend(B64.decode(v["rawDataBase64"].as_str().unwrap()).unwrap());
            Some(())
        })
        .unwrap();
        assert_eq!(text, "ABC\u{fffd}");
        assert_eq!(raw, bytes);
        let mut count = 0;
        assert!(
            stream_body(io::repeat(b'x').take((16 << 20) + 1), |_| {
                count += 1;
                Some(())
            })
            .is_none()
        );
        assert_eq!(count, 2048);
        assert!(stream_body(io::repeat(b'x'), |_| None).is_none());
    }
}
