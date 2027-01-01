use super::*;
use reqwest::{Url, blocking::Client};
use std::{io::Read, sync::OnceLock, time::Instant};

pub const DEFAULT: &str = "http://127.0.0.1:3425/v1/chat/completions";
const LOCAL_KEY: &str = "magpie-easydict";

#[derive(Clone)]
pub struct Gateway {
    pub endpoint: String,
    pub model: String,
    pub key: String,
    pub remote: bool,
}
impl Default for Gateway {
    fn default() -> Self {
        Self {
            endpoint: DEFAULT.into(),
            model: String::new(),
            key: String::new(),
            remote: false,
        }
    }
}

fn client() -> Client {
    static CLIENT: OnceLock<Client> = OnceLock::new();
    CLIENT
        .get_or_init(|| {
            Client::builder()
                .no_proxy()
                .redirect(reqwest::redirect::Policy::none())
                .timeout(Duration::from_secs(60))
                .connect_timeout(Duration::from_secs(10))
                .build()
                .expect("Magpie client")
        })
        .clone()
}

impl Gateway {
    fn address(&self) -> Result<(Url, bool), &'static str> {
        let mut url = Url::parse(self.endpoint.trim()).map_err(|_| "Magpie 网关地址无效")?;
        if !matches!(url.scheme(), "http" | "https")
            || !url.username().is_empty()
            || url.password().is_some()
            || url.query().is_some()
            || url.fragment().is_some()
        {
            return Err("Magpie 需要不含凭据、参数和片段的 HTTP 或 HTTPS 地址");
        }
        let host = url.host_str().ok_or("Magpie 需要主机名")?;
        let local = host == "localhost"
            || host
                .trim_matches(['[', ']'])
                .parse::<std::net::IpAddr>()
                .is_ok_and(|ip| ip.is_loopback());
        if !local
            && (!self.remote
                || url.scheme() != "https"
                || matches!(self.key.trim(), "" | LOCAL_KEY))
        {
            return Err("远程 Magpie 需要启用远程访问、HTTPS 和专用密钥");
        }
        if url.path() == "/" {
            url.set_path("/v1/chat/completions");
        }
        Ok((url, local))
    }
    pub fn validate(&self) -> Result<(), &'static str> {
        self.address().map(|_| ())
    }
    pub fn configured(&self) -> bool {
        !self.model.trim().is_empty() && self.validate().is_ok()
    }
    pub fn translate(
        &self,
        req: &TranslationRequest,
        delta: impl FnMut(&str),
    ) -> Result<TranslationResult, ProviderError> {
        let (url, local) = self
            .address()
            .map_err(|e| ProviderError::Upstream(e.into()))?;
        if self.model.trim().is_empty() {
            return Err(ProviderError::Upstream("请先为 Magpie 选择模型".into()));
        }
        let key = if local && self.key.trim().is_empty() {
            LOCAL_KEY
        } else {
            self.key.trim()
        };
        let mut provider =
            OpenAiCompatibleProvider::new("magpie", "Magpie", url.as_str(), key, self.model.trim());
        provider.client = client();
        provider.translate_stream(req, delta)
    }
    pub fn models(
        &self,
        cancel: &std::sync::atomic::AtomicBool,
    ) -> Result<Vec<String>, &'static str> {
        let (mut url, _) = self.address()?;
        let path = url.path().trim_end_matches('/');
        let lower = path.to_ascii_lowercase();
        let base = if let Some(prefix) = lower.strip_suffix("/chat/completions") {
            path[..prefix.len()].to_owned()
        } else if lower.ends_with("/v1") {
            path.to_owned()
        } else {
            format!("{path}/v1")
        };
        url.set_path(&format!("{base}/models"));
        let auth = (!self.key.trim().is_empty()).then(|| self.key.trim());
        let json =
            crate::catalog::fetch_json(client().get(url), auth, Duration::from_secs(12), cancel)?;
        crate::catalog::models(&json, false)
    }
    pub fn discover(
        &self,
        cancelled: &std::sync::atomic::AtomicBool,
    ) -> Result<Vec<String>, &'static str> {
        let (mut url, local) = self.address()?;
        if url.path() != "/v1/chat/completions" {
            return Err("连接 Magpie 请使用网关根地址或 /v1/chat/completions");
        }
        let deadline = Instant::now() + Duration::from_secs(4);
        fn read_json(
            request: reqwest::blocking::RequestBuilder,
            deadline: Instant,
        ) -> Result<serde_json::Value, &'static str> {
            let remaining = deadline
                .checked_duration_since(Instant::now())
                .ok_or("Magpie 连接超时")?;
            let response = request
                .timeout(remaining)
                .send()
                .map_err(|_| "无法连接 Magpie，请检查网关地址和运行状态")?;
            match response.status().as_u16() {
                200..=299 => {}
                401 | 403 => return Err("Magpie 拒绝访问，请检查密钥"),
                _ => return Err("Magpie 网关响应异常"),
            }
            const LIMIT: u64 = 512 * 1024;
            let mut bytes = Vec::new();
            response
                .take(LIMIT + 1)
                .read_to_end(&mut bytes)
                .map_err(|_| "读取 Magpie 响应失败")?;
            if bytes.len() as u64 > LIMIT {
                return Err("Magpie 响应超过 512 KiB");
            }
            serde_json::from_slice(&bytes).map_err(|_| "Magpie 响应格式错误")
        }
        let fetch = |request| {
            if cancelled.load(std::sync::atomic::Ordering::Acquire) {
                return Err("连接已取消");
            }
            read_json(request, deadline)
        };
        url.set_path("/api/hello");
        let hello = fetch(client().get(url.clone()))?;
        if !hello["name"]
            .as_str()
            .is_some_and(|s| s.eq_ignore_ascii_case("magpie"))
        {
            return Err("此地址未返回 Magpie 网关标识");
        }
        url.set_path("/v1/models");
        let catalog =
            fetch(
                client()
                    .get(url)
                    .bearer_auth(if local { LOCAL_KEY } else { self.key.trim() }),
            )?;
        let mut seen = std::collections::HashSet::new();
        let models: Vec<_> = catalog["data"]
            .as_array()
            .into_iter()
            .flatten()
            .filter_map(|item| item["id"].as_str())
            .map(str::trim)
            .filter(|id| !id.is_empty() && seen.insert(*id))
            .map(str::to_owned)
            .collect();
        if models.is_empty() {
            Err("Magpie 未返回可用模型")
        } else {
            Ok(models)
        }
    }
}
