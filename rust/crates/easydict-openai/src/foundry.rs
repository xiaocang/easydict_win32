//! Local-only transport for Windows Local AI's Foundry backend.
use super::*;
use reqwest::{Url, blocking::Client};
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

pub fn translate(
    endpoint: &str,
    model: &str,
    req: &TranslationRequest,
    delta: impl FnMut(&str),
) -> Result<TranslationResult, ProviderError> {
    let url = normalize(endpoint).map_err(|e| ProviderError::Upstream(e.into()))?;
    static HTTP: OnceLock<Client> = OnceLock::new();
    let mut provider =
        OpenAiCompatibleProvider::new("windows-local-ai", "Foundry Local", url.as_str(), "", model)
            .with_optional_api_key();
    provider.client = HTTP
        .get_or_init(|| {
            Client::builder()
                .no_proxy()
                .redirect(reqwest::redirect::Policy::none())
                .connect_timeout(Duration::from_secs(4))
                .timeout(Duration::from_secs(120))
                .build()
                .expect("local HTTP configuration")
        })
        .clone();
    provider.translate_stream(req, delta)
}

#[cfg(test)]
mod tests {
    use super::*;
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
