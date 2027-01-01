//! Model lists are fetched only on an explicit refresh in the account editor.
use reqwest::{Url, blocking::Client};
use serde_json::Value;
use std::{
    collections::HashSet,
    io::Read,
    sync::{
        OnceLock,
        atomic::{AtomicBool, Ordering},
    },
    time::{Duration, Instant},
};

#[derive(Clone, Copy, PartialEq, Eq)]
pub enum Source<'a> {
    OpenAi(&'a str),
    Ollama(&'a str),
    DeepSeek,
    Kimi,
    Zhipu,
    OpenRouter,
    OrcaRouter,
}
type Result<T> = std::result::Result<T, &'static str>;
pub(super) const LIMIT: u64 = 8 * 1024 * 1024;
const UNSUPPORTED: &str = "目录接口不可用";

fn sibling(endpoint: &str, suffixes: &[&str], tail: &str) -> Result<Url> {
    let mut url = Url::parse(endpoint.trim()).map_err(|_| "请检查模型服务地址")?;
    if !matches!(url.scheme(), "http" | "https")
        || !url.username().is_empty()
        || url.password().is_some()
    {
        return Err("模型服务需要不含凭据的 HTTP 或 HTTPS 地址");
    }
    let path = url.path().trim_end_matches('/');
    let lower = path.to_ascii_lowercase();
    let base = suffixes
        .iter()
        .find_map(|suffix| lower.strip_suffix(suffix).map(|p| &path[..p.len()]))
        .unwrap_or(path);
    url.set_path(&format!("{base}{tail}"));
    url.set_query(None);
    url.set_fragment(None);
    Ok(url)
}

impl Source<'_> {
    fn request(self, key: &str) -> Result<(Url, Option<&str>)> {
        let url = match self {
            Self::OpenAi(endpoint) => sibling(
                if endpoint.trim().is_empty() {
                    super::OPENAI_DEFAULT_ENDPOINT
                } else {
                    endpoint
                },
                &["/chat/completions", "/responses"],
                "/models",
            )?,
            Self::Ollama(endpoint) => sibling(
                endpoint,
                &[
                    "/v1/chat/completions",
                    "/v1/responses",
                    "/chat/completions",
                    "/api/chat",
                    "/api/generate",
                    "/api/tags",
                    "/v1",
                ],
                "/api/tags",
            )?,
            fixed => Url::parse(match fixed {
                Self::DeepSeek => "https://api.deepseek.com/models",
                Self::Kimi => "https://api.moonshot.cn/v1/models",
                Self::Zhipu => "https://open.bigmodel.cn/api/paas/v4/models",
                Self::OpenRouter => "https://openrouter.ai/api/v1/models",
                Self::OrcaRouter => "https://api.orcarouter.ai/v1/models",
                _ => unreachable!(),
            })
            .unwrap(),
        };
        let auth = (!matches!(self, Self::Ollama(_) | Self::OpenRouter) && !key.trim().is_empty())
            .then_some(key.trim());
        Ok((url, auth))
    }
    pub fn fetch(self, key: &str, cancel: &AtomicBool) -> Result<Vec<String>> {
        let (url, auth) = self.request(key)?;
        if matches!(self, Self::Ollama(_)) {
            return ollama(url, cancel);
        }
        let official = matches!(self, Self::OpenAi(_)) && url.host_str() == Some("api.openai.com");
        models(&get(url, auth, Duration::from_secs(12), cancel)?, official)
    }
}

fn get(url: Url, auth: Option<&str>, timeout: Duration, cancel: &AtomicBool) -> Result<Value> {
    if cancel.load(Ordering::Acquire) {
        return Err("已取消");
    }
    static CLIENT: OnceLock<Client> = OnceLock::new();
    let client = CLIENT.get_or_init(|| {
        easydict_http::blocking()
            .redirect(reqwest::redirect::Policy::none())
            .connect_timeout(Duration::from_secs(5))
            .build()
            .expect("model catalog HTTP client")
    });
    fetch_json(client.get(url), auth, timeout, cancel)
}
pub(super) fn fetch_json(
    request: reqwest::blocking::RequestBuilder,
    auth: Option<&str>,
    timeout: Duration,
    cancel: &AtomicBool,
) -> Result<Value> {
    if cancel.load(Ordering::Acquire) {
        return Err("已取消");
    }
    let mut request = request.timeout(timeout);
    if let Some(key) = auth {
        request = request.bearer_auth(key)
    }
    let response = request
        .send()
        .map_err(|_| "无法读取模型列表，请检查网络和端点")?;
    catalog_status(response.status())?;
    let mut data = Vec::new();
    response
        .take(LIMIT + 1)
        .read_to_end(&mut data)
        .map_err(|_| "读取模型列表失败")?;
    if cancel.load(Ordering::Acquire) {
        return Err("已取消");
    }
    catalog_json(&data)
}
pub(super) fn catalog_status(status: reqwest::StatusCode) -> Result<()> {
    match status.as_u16() {
        200..=299 => {}
        401 | 403 => return Err("服务拒绝访问，请检查账户密钥"),
        404 | 405 => return Err(UNSUPPORTED),
        429 => return Err("请求过于频繁，请稍后重试"),
        _ => return Err("模型服务返回错误状态"),
    }
    Ok(())
}
pub(super) fn catalog_json(data: &[u8]) -> Result<Value> {
    if data.len() as u64 > LIMIT {
        return Err("模型列表超过 8 MiB");
    }
    serde_json::from_slice(data).map_err(|_| "无效的模型列表 JSON")
}

fn free(item: &Value, id: &str) -> bool {
    let lower = id.to_ascii_lowercase();
    let zero = |v: &Value| v.as_f64().or_else(|| v.as_str()?.parse::<f64>().ok()) == Some(0.);
    matches!(lower.as_str(), "openrouter/free" | "orcarouter/free")
        || lower.ends_with(":free")
        || lower.ends_with("-free")
        || (zero(&item["pricing"]["prompt"]) && zero(&item["pricing"]["completion"]))
}

pub(super) fn models(json: &Value, official: bool) -> Result<Vec<String>> {
    let entries = json
        .as_array()
        .or_else(|| json["data"].as_array())
        .ok_or("响应中没有模型列表")?;
    let mut ids = Vec::new();
    let mut seen = HashSet::new();
    for entry in entries {
        let Some(id) = entry["id"]
            .as_str()
            .map(str::trim)
            .filter(|s| !s.is_empty())
        else {
            continue;
        };
        if !seen.insert(id) {
            continue;
        }
        let lower = id.to_ascii_lowercase();
        if official
            && [
                "embedding",
                "tts",
                "whisper",
                "transcribe",
                "dall-e",
                "moderation",
                "image",
                "audio",
                "sora",
                "realtime",
            ]
            .iter()
            .any(|s| lower.contains(s))
        {
            continue;
        }
        ids.push((!free(entry, id), id));
    }
    ids.sort_unstable();
    Ok(ids.into_iter().map(|(_, id)| id.to_owned()).collect())
}

fn cloud(id: &str) -> bool {
    id.ends_with(":cloud") || id.ends_with("-cloud")
}
fn tags(json: &Value, recommended: bool) -> Result<Vec<String>> {
    let entries = json[if recommended {
        "recommendations"
    } else {
        "models"
    }]
    .as_array()
    .ok_or("Ollama 响应中没有模型列表")?;
    let mut seen = HashSet::new();
    Ok(entries
        .iter()
        .filter_map(|item| {
            let model = item["model"].as_str();
            let id = if recommended {
                model
            } else {
                item["name"].as_str().or(model)
            }?
            .trim();
            (!id.is_empty() && (!recommended || cloud(id)) && seen.insert(id))
                .then(|| id.to_owned())
        })
        .collect())
}

fn recommendations(url: &Url, cancel: &AtomicBool) -> Result<Vec<String>> {
    let deadline = Instant::now() + Duration::from_secs(3);
    let suggestions = url
        .join("experimental/model-recommendations")
        .map_err(|_| UNSUPPORTED)?;
    match get(suggestions, None, Duration::from_secs(3), cancel) {
        Ok(body) => tags(&body, true),
        Err(UNSUPPORTED) => {
            let remaining = deadline
                .checked_duration_since(Instant::now())
                .ok_or(UNSUPPORTED)?;
            let body = get(
                Url::parse("https://ollama.com/api/tags").unwrap(),
                None,
                remaining,
                cancel,
            )?;
            Ok(tags(&body, false)?
                .into_iter()
                .map(|id| {
                    if cloud(&id) {
                        id
                    } else if id.contains(':') {
                        format!("{id}-cloud")
                    } else {
                        format!("{id}:cloud")
                    }
                })
                .collect())
        }
        Err(e) => Err(e),
    }
}
fn ollama(url: Url, cancel: &AtomicBool) -> Result<Vec<String>> {
    std::thread::scope(|scope| {
        let suggestions = (url.host_str() != Some("ollama.com"))
            .then(|| scope.spawn(|| recommendations(&url, cancel)));
        let local = get(url.clone(), None, Duration::from_secs(12), cancel)
            .and_then(|body| tags(&body, false));
        let optional = suggestions
            .and_then(|t| t.join().ok()?.ok())
            .unwrap_or_default();
        if optional.is_empty() {
            return local;
        }
        let mut ids = local.unwrap_or_default();
        ids.extend(optional);
        let mut seen = HashSet::new();
        ids.retain(|s| seen.insert(s.clone()));
        Ok(ids)
    })
}

#[cfg(test)]
mod tests {
    use super::*;
    use serde_json::json;
    #[test]
    fn catalog_urls_and_authentication() {
        for suffix in [
            "chat/completions",
            "responses/",
            "RESPONSES?key=secret#section",
        ] {
            let endpoint = format!("https://fixture.invalid/proxy/v1/{suffix}");
            let (url, auth) = Source::OpenAi(&endpoint).request("account").unwrap();
            assert_eq!(url.as_str(), "https://fixture.invalid/proxy/v1/models");
            assert_eq!(auth, Some("account"));
        }
        assert!(Source::OpenAi("wrong").request("account").is_err());
        assert!(
            Source::OpenAi("https://user@host")
                .request("account")
                .is_err()
        );
        assert_eq!(
            Source::OpenAi("").request("").unwrap().0.as_str(),
            "https://api.openai.com/v1/models"
        );
        assert_eq!(Source::OpenRouter.request("never-forward").unwrap().1, None);
        for source in [
            Source::DeepSeek,
            Source::Kimi,
            Source::Zhipu,
            Source::OrcaRouter,
        ] {
            let (url, auth) = source.request("private").unwrap();
            assert_eq!(auth, Some("private"));
            assert_eq!(url.scheme(), "https");
            assert!(url.path().ends_with("/models"));
        }
        for suffix in [
            "v1/chat/completions",
            "v1/responses",
            "api/chat",
            "api/generate",
            "api/tags",
            "v1",
        ] {
            let address = format!("http://localhost:11434/base/{suffix}");
            let (url, auth) = Source::Ollama(&address).request("local").unwrap();
            assert_eq!(auth, None);
            assert_eq!(url.path(), "/base/api/tags");
        }
    }
    #[test]
    fn free_first_without_hiding_custom_models() {
        let list = json!([{"id":"alpha"},{"id":"image-chat"},{"id":"z","pricing":{"prompt":"0","completion":0}},{"id":"alpha"},{"id":"x:free"},{"id":"openrouter/free"},{"id":"beta","pricing":{"completion":0}},null,{"id":""},{}]);
        assert_eq!(
            models(&list, false).unwrap(),
            [
                "openrouter/free",
                "x:free",
                "z",
                "alpha",
                "beta",
                "image-chat"
            ]
        );
        assert_eq!(
            models(&json!({"data":list}), true).unwrap(),
            ["openrouter/free", "x:free", "z", "alpha", "beta"]
        );
        assert!(models(&json!({"error":"secret"}), true).is_err());
    }
    #[test]
    fn ollama_preserves_local_order_and_skips_download_suggestions() {
        assert_eq!(
            tags(
                &json!({"models":[{"name":"b","model":"ignored"},{"model":"a"},{"name":"b"}]}),
                false
            )
            .unwrap(),
            ["b", "a"]
        );
        assert_eq!(tags(&json!({"recommendations":[{"model":"x:cloud"},{"model":"y:7b-cloud"},{"model":"download"},{"model":"x:cloud"}]}),true).unwrap(),["x:cloud","y:7b-cloud"]);
    }
    #[test]
    fn ollama_merges_local_and_recommended_without_credentials() {
        use std::{
            io::{BufRead, BufReader, Write},
            net::TcpListener,
        };
        let listener = TcpListener::bind("127.0.0.1:0").unwrap();
        let url = format!(
            "http://{}/v1/chat/completions",
            listener.local_addr().unwrap()
        );
        let server = std::thread::spawn(move || {
            for _ in 0..2 {
                let (mut stream, _) = listener.accept().unwrap();
                let request = BufReader::new(&stream)
                    .lines()
                    .map(|l| l.unwrap())
                    .take_while(|l| !l.is_empty())
                    .collect::<Vec<_>>()
                    .join("\n");
                assert!(!request.to_lowercase().contains("authorization"));
                let body = if request.starts_with("GET /api/tags ") {
                    r#"{"models":[{"name":"test-local"},{"name":"test:cloud"}]}"#
                } else {
                    assert!(request.starts_with("GET /api/experimental/model-recommendations "));
                    r#"{"recommendations":[{"model":"test:cloud"},{"model":"more:cloud"}]}"#
                };
                write!(
                    stream,
                    "HTTP/1.1 200 OK\r\nConnection: close\r\nContent-Length: {}\r\n\r\n{body}",
                    body.len()
                )
                .unwrap();
            }
        });
        assert_eq!(
            Source::Ollama(&url)
                .fetch("private", &AtomicBool::new(false))
                .unwrap(),
            ["test-local", "test:cloud", "more:cloud"]
        );
        server.join().unwrap();
    }
}
