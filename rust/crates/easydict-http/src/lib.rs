//! HTTP routing is fixed before any provider connection pool is created.
//! Keep system proxy discovery untouched when no explicit proxy is enabled.
pub mod timing;
use easydict_core::AppSettings;
use reqwest::{Proxy, Url};
use std::sync::OnceLock;

static SETTINGS: OnceLock<Result<Option<Route>, &'static str>> = OnceLock::new();

#[derive(Clone)]
struct Route {
    endpoint: Url,
    local: bool,
    china: bool,
}

fn parse(s: &AppSettings) -> Result<Option<Route>, &'static str> {
    if !s.proxy_enabled {
        return Ok(None);
    }
    let endpoint = Url::parse(s.proxy_uri.trim())
        .ok()
        .filter(|u| {
            matches!(u.scheme(), "http" | "https")
                && u.host().is_some()
                && u.port() != Some(0)
                && u.path() == "/"
                && u.query().is_none()
                && u.fragment().is_none()
                && u.username().is_empty()
                && u.password().is_none()
        })
        .ok_or("请输入有效的 HTTP 或 HTTPS 代理地址，不能包含账号、密码、路径或参数。")?;
    Ok(Some(Route {
        endpoint,
        local: s.proxy_bypass_local,
        china: s.proxy_bypass_china,
    }))
}

pub fn validate(s: &AppSettings) -> Result<(), &'static str> {
    parse(s).map(drop)
}
pub fn init(s: &AppSettings) {
    SETTINGS.get_or_init(|| parse(s));
}

fn matches_domain(host: &str, domain: &str) -> bool {
    host == domain
        || host
            .strip_suffix(domain)
            .is_some_and(|prefix| prefix.ends_with('.'))
}
impl Route {
    fn bypass(&self, url: &Url) -> bool {
        let host = url.host_str().unwrap_or("").trim_end_matches('.');
        let ip = host.trim_matches(['[', ']']).parse::<std::net::IpAddr>();
        if self.local
            && ip.map_or_else(
                |_| !host.contains('.') || matches_domain(host, "localhost"),
                |ip| ip.is_loopback(),
            )
        {
            return true;
        }
        self.china
            && [
                "cn",
                "cn.bing.com",
                "youdao.com",
                "deepseek.com",
                "volces.com",
                "volcengine.com",
                "caiyunai.com",
                "niutrans.com",
                "baidu.com",
                "qq.com",
                "aliyuncs.com",
            ]
            .iter()
            .any(|domain| matches_domain(host, domain))
    }

    fn proxy(&self) -> Proxy {
        let route = self.clone();
        Proxy::custom(move |url| (!route.bypass(url)).then(|| route.endpoint.clone()))
    }
}

// A malformed enabled setting must not silently send text directly.
// Block connection attempts while leaving the settings UI and offline engines usable.
fn reject<T>(_: T) -> Result<T, std::io::Error> {
    Err(std::io::Error::other("Invalid HTTP proxy settings"))
}
pub fn blocking() -> reqwest::blocking::ClientBuilder {
    let builder = reqwest::blocking::Client::builder();
    match SETTINGS.get() {
        Some(Ok(Some(route))) => builder.proxy(route.proxy()),
        Some(Err(_)) => builder.connector_layer(tower::filter::FilterLayer::new(reject)),
        _ => builder,
    }
}
pub fn asynchronous() -> reqwest::ClientBuilder {
    let builder = reqwest::Client::builder();
    match SETTINGS.get() {
        Some(Ok(Some(route))) => builder.proxy(route.proxy()),
        Some(Err(_)) => builder.connector_layer(tower::filter::FilterLayer::new(reject)),
        _ => builder,
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn winui_settings_match_only_complete_domain_labels() {
        let mut settings: AppSettings = serde_json::from_str(
            r#"{"ProxyUri":"http://127.0.0.1:7890","ProxyEnabled":true,"ProxyBypassChina":true}"#,
        )
        .unwrap();
        let route = parse(&settings).unwrap().unwrap();
        let check =
            |host: &str| route.bypass(&Url::parse(&format!("https://{host}:8080/path")).unwrap());
        for host in [
            "cn.bing.com",
            "YOUDAO.COM",
            "api.deepseek.com",
            "a.b.com.cn",
            "api.qq.com.",
            "open.volces.com",
            "localhost",
            "intranet",
            "127.0.0.2",
            "[::1]",
        ] {
            assert!(check(host), "{host}");
        }
        for host in [
            "www.bing.com",
            "notyoudao.com",
            "youdao.com.example.org",
            "example.cn.org",
            "cn.bing.com.example.com",
            "localhost.example.com",
            "[2001:db8::1]",
        ] {
            assert!(!check(host), "{host}");
        }
        settings.proxy_bypass_local = false;
        settings.proxy_bypass_china = false;
        let route = parse(&settings).unwrap().unwrap();
        assert!(!route.bypass(&Url::parse("http://localhost").unwrap()));
        assert!(!route.bypass(&Url::parse("https://youdao.com").unwrap()));
    }

    #[test]
    fn rejects_invalid_endpoints_without_echoing_credentials() {
        let mut settings = AppSettings::default();
        assert!(parse(&settings).unwrap().is_none());
        settings.proxy_enabled = true;
        for url in [
            "",
            "localhost:123",
            "ftp://host",
            "http://user:secret@host",
            "https://host:0",
            "https://host/path",
            "http://host?q=secret",
            "https://host#secret",
        ] {
            settings.proxy_uri = url.into();
            assert!(!validate(&settings).unwrap_err().contains("secret"));
        }
        settings.proxy_uri = "https://proxy.example:443".into();
        assert!(validate(&settings).is_ok());
    }

    #[test]
    fn malformed_saved_proxy_blocks_connection() {
        let listener = std::net::TcpListener::bind("127.0.0.1:0").unwrap();
        listener.set_nonblocking(true).unwrap();
        init(&AppSettings {
            proxy_enabled: true,
            ..Default::default()
        });
        let client = blocking()
            .timeout(std::time::Duration::from_secs(2))
            .build()
            .unwrap();
        assert!(
            client
                .get(format!("http://{}", listener.local_addr().unwrap()))
                .send()
                .is_err()
        );
        assert_eq!(
            listener.accept().unwrap_err().kind(),
            std::io::ErrorKind::WouldBlock
        );
    }
}
