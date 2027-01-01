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

pub fn models(
    endpoint: &str,
    cancel: &std::sync::atomic::AtomicBool,
) -> Result<Vec<String>, &'static str> {
    let mut url = normalize(endpoint)?;
    let route = url.path();
    let path = format!(
        "{}/models",
        &route[..route.len() - "/chat/completions".len()]
    );
    url.set_path(&path);
    let data = crate::catalog::fetch_json(client().get(url), None, Duration::from_secs(4), cancel)?;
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
    delta: impl FnMut(&str),
) -> Result<TranslationResult, ProviderError> {
    let url = normalize(endpoint).map_err(|e| ProviderError::Upstream(e.into()))?;
    let mut provider =
        OpenAiCompatibleProvider::new("windows-local-ai", "Foundry Local", url.as_str(), "", model)
            .with_optional_api_key();
    provider.client = client().clone();
    provider.translate_stream(req, delta)
}

#[cfg(test)]
mod tests {
    use super::*;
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
