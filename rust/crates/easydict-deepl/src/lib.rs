//! DeepL provider ported from the WinUI DeepLService.
//!
//! Keyless mode uses DeepL's public iOS one-shot protocol first. An optional
//! official API key enables `/v2/translate` and web-to-API fallback. The
//! unofficial web protocol can change independently; its app version is
//! refreshed from the same validated App Store lookup as the .NET service.

use easydict_core::{
    Language, ProviderError, TranslationProvider, TranslationRequest, TranslationResult,
};
use easydict_http::timing::TimedSend;
use serde::Deserialize;
use serde_json::{Value, json};
use std::sync::{Mutex, OnceLock};
use std::time::{Duration, Instant};

const FREE_API_HOST: &str = "https://api-free.deepl.com";
const PRO_API_HOST: &str = "https://api.deepl.com";
const WEB_ENDPOINT: &str = "https://oneshot-free.www.deepl.com/v1/translate";

const IOS_OS_VERSION: &str = "26.0";
const IOS_APP_BUILD: &str = "5443737";
const IOS_CFNETWORK_VERSION: &str = "3826.600.41";
const IOS_DARWIN_VERSION: &str = "25.0.0";
const MAX_WEB_TEXT_LENGTH: usize = 1500;

const APP_VERSION_LOOKUP_URL: &str = "https://itunes.apple.com/lookup?id=1552407475&country=us";
const APP_STORE_TRACK_ID: i64 = 1552407475;
const APP_STORE_BUNDLE_ID: &str = "com.linguee.DeepLMobileTranslator";
const APP_STORE_SELLER: &str = "DeepL SE";
const FALLBACK_APP_VERSION: &str = "26.58";
const APP_VERSION_CACHE_LIFETIME: Duration = Duration::from_secs(24 * 60 * 60);
const APP_VERSION_RETRY_BACKOFF: Duration = Duration::from_secs(15 * 60);
const APP_VERSION_LOOKUP_TIMEOUT: Duration = Duration::from_secs(3);

const WEB_ONE_SHOT_LANGUAGES: &[&str] = &[
    "ZH", "ZH-HANT", "EN", "JA", "KO", "FR", "ES", "PT", "IT", "DE", "RU", "NL", "PL", "BG", "CS",
    "DA", "ET", "FI", "EL", "HU", "ID", "LV", "LT", "NB", "RO", "SK", "SL", "SV", "TR", "UK", "VI",
    "AR", "HE",
];

#[derive(Default)]
struct AppVersionCache {
    version: Option<String>,
    fetched_at: Option<Instant>,
    last_attempt: Option<Instant>,
}

static APP_VERSION_CACHE: OnceLock<Mutex<AppVersionCache>> = OnceLock::new();

pub struct DeepLProvider {
    client: reqwest::blocking::Client,
    api_key: Option<String>,
    api_base: String,
    web_endpoint: String,
    use_web_first: bool,
    use_quality_optimized: bool,
    fixed_app_version: Option<String>,
    instance_id: String,
    session_id: String,
}

/// DeepL covers the legacy catalog except Classical Chinese; auto is accepted
/// for source detection.
pub fn supports_language(language: Language) -> bool {
    language != Language::ClassicalChinese
}

impl DeepLProvider {
    pub fn new(api_key: impl Into<String>) -> Self {
        let key = api_key.into();
        let trimmed = key.trim();
        let api_key = if trimmed.is_empty() {
            None
        } else {
            Some(trimmed.to_owned())
        };
        let api_base = if trimmed.ends_with(":fx") {
            FREE_API_HOST
        } else {
            PRO_API_HOST
        };
        let client = easydict_http::blocking()
            .timeout(Duration::from_secs(60))
            .connect_timeout(Duration::from_secs(10))
            .build()
            .expect("static HTTP client configuration");
        Self {
            client,
            api_key,
            api_base: api_base.to_owned(),
            web_endpoint: WEB_ENDPOINT.to_owned(),
            use_web_first: true,
            use_quality_optimized: false,
            fixed_app_version: None,
            instance_id: uuid::Uuid::new_v4().to_string(),
            session_id: uuid::Uuid::new_v4().to_string(),
        }
    }

    pub fn with_web_first(mut self, enabled: bool) -> Self {
        self.use_web_first = enabled && !self.use_quality_optimized;
        self
    }

    pub fn with_quality_optimized(mut self, enabled: bool) -> Self {
        self.use_quality_optimized = enabled;
        if enabled {
            self.use_web_first = false;
        }
        self
    }

    fn app_version(&self) -> String {
        match &self.fixed_app_version {
            Some(version) => version.clone(),
            None => current_app_version(),
        }
    }

    fn translate_api(
        &self,
        request: &TranslationRequest,
        target_language: &'static str,
        source_language: Option<&'static str>,
    ) -> Result<TranslationResult, ProviderError> {
        let key = self.api_key.as_deref().ok_or_else(|| {
            ProviderError::Upstream("DeepL API key is required for API mode".into())
        })?;
        let target_code = api_target_language(target_language);
        let source_code = source_language.map(api_source_language);
        let mut form = vec![
            ("text", request.text.as_str()),
            ("target_lang", target_code),
        ];
        if let Some(source_code) = source_code {
            form.push(("source_lang", source_code));
        }
        if self.use_quality_optimized {
            form.push(("model_type", "quality_optimized"));
        }
        let response = self
            .client
            .post(format!("{}/v2/translate", self.api_base))
            .header("Authorization", format!("DeepL-Auth-Key {key}"))
            .form(&form)
            .send_timed()
            .map_err(network_error)?;
        let status = response.status();
        let payload = response.text().map_err(network_error)?;
        if !status.is_success() {
            let message = extract_error_message(&payload);
            return Err(ProviderError::Upstream(match message {
                Some(message) => {
                    format!("DeepL API error: {} ({message})", status.as_u16())
                }
                None => format!("DeepL API error: {}", status.as_u16()),
            }));
        }
        Ok(parse_translation_result(&payload, request, "DeepL")?)
    }

    fn translate_web(
        &self,
        request: &TranslationRequest,
        target_language: &'static str,
        source_language: Option<&'static str>,
    ) -> Result<TranslationResult, ProviderError> {
        if request.text.encode_utf16().count() > MAX_WEB_TEXT_LENGTH {
            return Err(ProviderError::Upstream(format!(
                "DeepL web translation is limited to {MAX_WEB_TEXT_LENGTH} UTF-16 code units per request"
            )));
        }
        let target_code = one_shot_target_language(target_language);
        let source_code = source_language.map(one_shot_source_language);
        let app_version = self.app_version();
        let mut payload = json!({
            "text": [request.text.as_str()],
            "target_lang": target_code,
            "usage_type": "translate",
            "app_information": {
                "os": "iOS",
                "os_version": IOS_OS_VERSION,
                "app_version": app_version.as_str(),
                "app_build": IOS_APP_BUILD,
                "instance_id": self.instance_id.as_str(),
            },
        });
        if let Some(source_code) = source_code {
            payload["source_lang"] = Value::String(source_code);
        }
        let response = self
            .client
            .post(&self.web_endpoint)
            .header("Authorization", "None")
            .header("Accept", "*/*")
            .header("Accept-Language", "en-US,en;q=0.9")
            .header(
                "User-Agent",
                format!(
                    "DeepL/{app_version} CFNetwork/{IOS_CFNETWORK_VERSION} Darwin/{IOS_DARWIN_VERSION}"
                ),
            )
            .header("x-app-os-version", IOS_OS_VERSION)
            .header("x-app-instance-id", self.instance_id.as_str())
            .header("x-app-session-id", self.session_id.as_str())
            .json(&payload)
            .send_timed()
            .map_err(network_error)?;
        let status = response.status();
        let payload = response.text().map_err(network_error)?;
        if !status.is_success() {
            let detail =
                extract_error_message(&payload).unwrap_or_else(|| "Unknown error".to_owned());
            if status == reqwest::StatusCode::FORBIDDEN && is_outdated_client_detail(&detail) {
                return Err(ProviderError::Upstream(format!(
                    "DeepL web client version is outdated: {detail}"
                )));
            }
            return Err(ProviderError::Upstream(format!(
                "DeepL web translation failed: {} ({detail})",
                status.as_u16()
            )));
        }
        let result = parse_translation_result(&payload, request, "DeepL")?;
        if is_outdated_client_text(&result.text) {
            return Err(ProviderError::Upstream(
                "DeepL web client version is outdated".into(),
            ));
        }
        Ok(result)
    }
}

impl TranslationProvider for DeepLProvider {
    fn id(&self) -> &str {
        "deepl"
    }

    fn translate(&self, request: &TranslationRequest) -> Result<TranslationResult, ProviderError> {
        if request.text.trim().is_empty() {
            return Err(ProviderError::Upstream("empty source text".into()));
        }
        let target_language =
            canonical_language(&request.to).ok_or(ProviderError::UnsupportedLanguage)?;
        let source_language = if is_auto(&request.from) {
            None
        } else {
            Some(canonical_language(&request.from).ok_or(ProviderError::UnsupportedLanguage)?)
        };
        if self.use_web_first && web_supports_request(source_language, target_language) {
            match self.translate_web(request, target_language, source_language) {
                Ok(result) => return Ok(result),
                Err(web_error) => {
                    if self.api_key.is_some() {
                        return self.translate_api(request, target_language, source_language);
                    }
                    return Err(web_error);
                }
            }
        }
        self.translate_api(request, target_language, source_language)
    }
}

#[derive(Deserialize)]
struct DeepLResponse {
    translations: Option<Vec<DeepLTranslation>>,
}

#[derive(Deserialize)]
struct DeepLTranslation {
    text: String,
}

fn parse_translation_result(
    payload: &str,
    request: &TranslationRequest,
    display_name: &str,
) -> Result<TranslationResult, ProviderError> {
    let response: DeepLResponse = serde_json::from_str(payload)
        .map_err(|_| ProviderError::Upstream("Invalid response from DeepL API".into()))?;
    let first = response
        .translations
        .and_then(|translations| translations.into_iter().next())
        .ok_or_else(|| ProviderError::Upstream("Invalid response from DeepL API".into()))?;
    Ok(TranslationResult {
        explanation: None,
        dictionary: None,
        service: display_name.to_owned(),
        text: first.text,
        from: request.from.clone(),
        to: request.to.clone(),
    })
}

fn network_error(error: reqwest::Error) -> ProviderError {
    if error.is_timeout() || error.is_connect() || error.is_request() {
        ProviderError::Network(error.to_string())
    } else {
        ProviderError::Upstream(error.to_string())
    }
}

fn extract_error_message(payload: &str) -> Option<String> {
    let root: Value = serde_json::from_str(payload).ok()?;
    let mut parts = Vec::new();
    for key in ["title", "message"] {
        if let Some(value) = root.get(key).and_then(Value::as_str) {
            let value = value.trim();
            if !value.is_empty() {
                parts.push(value.to_owned());
            }
        }
    }
    if parts.is_empty() {
        None
    } else {
        Some(parts.join(": "))
    }
}

fn is_outdated_client_detail(detail: &str) -> bool {
    let detail = detail.to_ascii_lowercase();
    detail.contains("outdated") || detail.contains("client version")
}

fn is_outdated_client_text(text: &str) -> bool {
    let text = text.to_ascii_lowercase();
    text.contains("older version of deepl") && text.contains("update to the latest version")
}

fn is_auto(code: &str) -> bool {
    matches!(
        code.trim().to_ascii_lowercase().as_str(),
        "" | "auto" | "automatic"
    )
}

fn canonical_language(code: &str) -> Option<&'static str> {
    let normalized = code.trim().to_ascii_lowercase().replace('_', "-");
    let canonical = match normalized.as_str() {
        "zh" | "zh-cn" | "zh-chs" | "zh-hans" | "chinese" | "simplifiedchinese"
        | "chinese-simplified" => "ZH",
        "zh-tw" | "zh-cht" | "zh-hant" | "zh-hk" | "traditionalchinese" | "chinese-traditional" => {
            "ZH-HANT"
        }
        "en" | "en-us" | "en-gb" | "english" => "EN",
        "ja" | "jp" | "japanese" => "JA",
        "ko" | "kr" | "korean" => "KO",
        "fr" | "french" => "FR",
        "es" | "spanish" => "ES",
        "pt" | "pt-pt" | "pt-br" | "portuguese" => "PT",
        "it" | "italian" => "IT",
        "de" | "german" => "DE",
        "ru" | "russian" => "RU",
        "nl" | "dutch" => "NL",
        "pl" | "polish" => "PL",
        "bg" | "bulgarian" => "BG",
        "cs" | "czech" => "CS",
        "da" | "danish" => "DA",
        "et" | "estonian" => "ET",
        "fi" | "finnish" => "FI",
        "el" | "greek" => "EL",
        "hu" | "hungarian" => "HU",
        "id" | "indonesian" => "ID",
        "lv" | "latvian" => "LV",
        "lt" | "lithuanian" => "LT",
        "no" | "nb" | "norwegian" => "NB",
        "ro" | "romanian" => "RO",
        "sk" | "slovak" => "SK",
        "sl" | "slovenian" => "SL",
        "sv" | "swedish" => "SV",
        "tr" | "turkish" => "TR",
        "uk" | "ukrainian" => "UK",
        "vi" | "vietnamese" => "VI",
        "ar" | "arabic" => "AR",
        "th" | "thai" => "TH",
        "he" | "hebrew" => "HE",
        "ta" | "tamil" => "TA",
        "te" | "telugu" => "TE",
        "hi" | "hindi" => "HI",
        "bn" | "bengali" => "BN",
        "ur" | "urdu" => "UR",
        "ms" | "malay" => "MS",
        "fa" | "persian" => "FA",
        "tl" | "fil" | "filipino" | "tagalog" => "TL",
        _ => return None,
    };
    Some(canonical)
}

fn api_source_language(language: &'static str) -> &'static str {
    match language {
        "ZH" | "ZH-HANT" => "ZH",
        "EN" => "EN",
        "PT" => "PT",
        value => value,
    }
}

fn api_target_language(language: &'static str) -> &'static str {
    match language {
        "EN" => "EN-US",
        "PT" => "PT-PT",
        value => value,
    }
}

fn one_shot_source_language(language: &'static str) -> String {
    match language {
        "ZH" | "ZH-HANT" => "zh".to_owned(),
        "EN" => "en".to_owned(),
        "PT" => "pt".to_owned(),
        "NB" => "nb".to_owned(),
        value => value.to_ascii_lowercase(),
    }
}

fn one_shot_target_language(language: &'static str) -> String {
    match language {
        "ZH" => "zh-Hans".to_owned(),
        "ZH-HANT" => "zh-Hant".to_owned(),
        "EN" => "en-US".to_owned(),
        "PT" => "pt-PT".to_owned(),
        "NB" => "nb".to_owned(),
        value => value.to_ascii_lowercase(),
    }
}

fn web_supports_request(source_language: Option<&str>, target_language: &str) -> bool {
    WEB_ONE_SHOT_LANGUAGES.contains(&target_language)
        && source_language.is_none_or(|source| WEB_ONE_SHOT_LANGUAGES.contains(&source))
}

fn current_app_version() -> String {
    let cache = APP_VERSION_CACHE.get_or_init(|| Mutex::new(AppVersionCache::default()));
    let Ok(mut cache) = cache.lock() else {
        return FALLBACK_APP_VERSION.to_owned();
    };
    let now = Instant::now();
    if let (Some(version), Some(fetched_at)) = (&cache.version, cache.fetched_at) {
        if now.duration_since(fetched_at) < APP_VERSION_CACHE_LIFETIME {
            return version.clone();
        }
    }
    if let Some(last_attempt) = cache.last_attempt {
        if now.duration_since(last_attempt) < APP_VERSION_RETRY_BACKOFF {
            return cache
                .version
                .clone()
                .unwrap_or_else(|| FALLBACK_APP_VERSION.to_owned());
        }
    }
    cache.last_attempt = Some(now);
    match fetch_latest_app_version() {
        Some(version) => {
            cache.version = Some(version.clone());
            cache.fetched_at = Some(Instant::now());
            version
        }
        None => cache
            .version
            .clone()
            .unwrap_or_else(|| FALLBACK_APP_VERSION.to_owned()),
    }
}

fn fetch_latest_app_version() -> Option<String> {
    let client = easydict_http::blocking()
        .timeout(APP_VERSION_LOOKUP_TIMEOUT)
        .connect_timeout(APP_VERSION_LOOKUP_TIMEOUT)
        .build()
        .ok()?;
    let response = client.get(APP_VERSION_LOOKUP_URL).send_timed().ok()?;
    if !response.status().is_success() {
        return None;
    }
    let payload = response.text().ok()?;
    let root: Value = serde_json::from_str(&payload).ok()?;
    parse_app_version(&root)
}

fn parse_app_version(root: &Value) -> Option<String> {
    if root.get("resultCount").and_then(Value::as_i64) != Some(1) {
        return None;
    }
    let results = root.get("results")?.as_array()?;
    if results.len() != 1 {
        return None;
    }
    let app = &results[0];
    if app.get("trackId").and_then(Value::as_i64) != Some(APP_STORE_TRACK_ID)
        || app.get("bundleId").and_then(Value::as_str) != Some(APP_STORE_BUNDLE_ID)
        || app.get("artistName").and_then(Value::as_str) != Some(APP_STORE_SELLER)
    {
        return None;
    }
    let version = app.get("version").and_then(Value::as_str)?;
    valid_app_version(version).then(|| version.to_owned())
}

fn valid_app_version(version: &str) -> bool {
    let parts: Vec<&str> = version.split('.').collect();
    (2..=4).contains(&parts.len())
        && parts
            .iter()
            .all(|part| !part.is_empty() && part.bytes().all(|byte| byte.is_ascii_digit()))
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::io::{Read, Write};
    use std::net::TcpListener;

    fn one_shot_server(status: &str, body: &str) -> (String, std::thread::JoinHandle<String>) {
        let listener = TcpListener::bind("127.0.0.1:0").unwrap();
        let base = format!("http://{}", listener.local_addr().unwrap());
        let response = format!(
            "HTTP/1.1 {status}\r\nContent-Type: application/json\r\nContent-Length: {}\r\nConnection: close\r\n\r\n{body}",
            body.as_bytes().len()
        );
        let handle = std::thread::spawn(move || {
            let (mut stream, _) = listener.accept().unwrap();
            let mut bytes = vec![0u8; 32768];
            let read = stream.read(&mut bytes).unwrap();
            let request = String::from_utf8_lossy(&bytes[..read]).to_string();
            stream.write_all(response.as_bytes()).unwrap();
            stream.flush().unwrap();
            request
        });
        (base, handle)
    }

    fn mock_provider(api_base: impl Into<String>) -> DeepLProvider {
        DeepLProvider::new("test-key:fx")
            .with_api_base(api_base)
            .with_web_first(false)
    }

    impl DeepLProvider {
        fn with_api_base(mut self, base: impl Into<String>) -> Self {
            self.api_base = base.into();
            self
        }

        fn with_web_endpoint(mut self, endpoint: impl Into<String>) -> Self {
            self.web_endpoint = endpoint.into();
            self
        }

        fn with_fixed_app_version(mut self, version: impl Into<String>) -> Self {
            self.fixed_app_version = Some(version.into());
            self
        }
    }

    #[test]
    fn selects_deepl_host_from_key_suffix_and_normalizes_modes() {
        assert_eq!(DeepLProvider::new("free-key:fx").api_base, FREE_API_HOST);
        assert_eq!(DeepLProvider::new("pro-key").api_base, PRO_API_HOST);
        assert!(DeepLProvider::new("").use_web_first);
        let quality = DeepLProvider::new("free-key:fx")
            .with_web_first(true)
            .with_quality_optimized(true);
        assert!(quality.use_quality_optimized);
        assert!(!quality.use_web_first);
    }

    #[test]
    fn language_support_matches_deepl_capabilities_except_classical_chinese() {
        assert!(supports_language(Language::Auto));
        assert!(supports_language(Language::Thai));
        assert!(supports_language(Language::Filipino));
        assert!(!supports_language(Language::ClassicalChinese));
        for language in Language::ALL {
            assert_eq!(
                supports_language(language),
                language != Language::ClassicalChinese
            );
        }
    }

    #[test]
    fn language_mapping_covers_variants_and_rejects_unknown_codes() {
        assert_eq!(canonical_language("zh-CHS"), Some("ZH"));
        assert_eq!(canonical_language("zh-Hant"), Some("ZH-HANT"));
        assert_eq!(canonical_language("jp"), Some("JA"));
        assert_eq!(canonical_language("unknown"), None);
        assert_eq!(api_target_language("EN"), "EN-US");
        assert_eq!(api_target_language("PT"), "PT-PT");
        assert_eq!(api_target_language("ZH-HANT"), "ZH-HANT");
        assert_eq!(api_source_language("ZH-HANT"), "ZH");
        assert_eq!(one_shot_target_language("ZH"), "zh-Hans");
        assert_eq!(one_shot_source_language("ZH-HANT"), "zh");
        assert_eq!(one_shot_target_language("EN"), "en-US");
        assert_eq!(one_shot_source_language("PT"), "pt");
        assert!(web_supports_request(None, "ZH"));
        assert!(!web_supports_request(Some("TH"), "EN"));
    }

    #[test]
    fn official_api_request_matches_legacy_auth_form_and_parses_text() {
        let (base, server) = one_shot_server(
            "200 OK",
            r#"{"translations":[{"text":"你好","detected_source_language":"EN"}]}"#,
        );
        let provider = mock_provider(base);
        let result = provider
            .translate(&TranslationRequest::new("hello", "en", "zh-CHS"))
            .unwrap();
        assert_eq!(result.service, "DeepL");
        assert_eq!(result.text, "你好");
        assert_eq!(result.from, "en");
        assert_eq!(result.to, "zh-CHS");
        let request = server.join().unwrap();
        let lower = request.to_ascii_lowercase();
        assert!(lower.contains("authorization: deepl-auth-key test-key:fx"));
        assert!(lower.contains("content-type: application/x-www-form-urlencoded"));
        assert!(request.contains("text=hello"));
        assert!(request.contains("target_lang=ZH"));
        assert!(request.contains("source_lang=EN"));
        assert!(!request.contains("model_type="));
    }

    #[test]
    fn quality_optimized_mode_adds_model_type() {
        let (base, server) =
            one_shot_server("200 OK", r#"{"translations":[{"text":"こんにちは"}]}"#);
        let provider = mock_provider(base).with_quality_optimized(true);
        assert!(!provider.use_web_first);
        let result = provider
            .translate(&TranslationRequest::new("hello", "auto", "ja"))
            .unwrap();
        assert_eq!(result.text, "こんにちは");
        let request = server.join().unwrap();
        assert!(request.contains("model_type=quality_optimized"));
        assert!(request.contains("target_lang=JA"));
        assert!(!request.contains("source_lang="));
    }

    #[test]
    fn keyless_web_request_uses_one_shot_profile_and_headers() {
        let (base, server) = one_shot_server(
            "200 OK",
            r#"{"translations":[{"text":"你好","detected_source_language":"EN"}]}"#,
        );
        let provider = DeepLProvider::new("")
            .with_web_endpoint(format!("{base}/v1/translate"))
            .with_fixed_app_version("26.99");
        let result = provider
            .translate(&TranslationRequest::new("hello", "en", "zh-CHS"))
            .unwrap();
        assert_eq!(result.text, "你好");
        let request = server.join().unwrap();
        let lower = request.to_ascii_lowercase();
        assert!(lower.contains("authorization: none"));
        assert!(lower.contains("user-agent: deepl/26.99 cfnetwork/3826.600.41 darwin/25.0.0"));
        assert!(lower.contains("x-app-os-version: 26.0"));
        let body = request.split("\r\n\r\n").nth(1).unwrap();
        let payload: Value = serde_json::from_str(body).unwrap();
        assert_eq!(payload["text"][0], "hello");
        assert_eq!(payload["target_lang"], "zh-Hans");
        assert_eq!(payload["source_lang"], "en");
        assert_eq!(payload["usage_type"], "translate");
        assert_eq!(payload["app_information"]["app_version"], "26.99");
        let instance_id = payload["app_information"]["instance_id"].as_str().unwrap();
        assert!(uuid::Uuid::parse_str(instance_id).is_ok());
        assert!(lower.contains(&format!("x-app-instance-id: {instance_id}")));
        assert!(lower.contains("x-app-session-id: "));
    }

    #[test]
    fn keyless_web_request_omits_auto_source_language() {
        let (base, server) = one_shot_server("200 OK", r#"{"translations":[{"text":"你好"}]}"#);
        let provider = DeepLProvider::new("")
            .with_web_endpoint(format!("{base}/v1/translate"))
            .with_fixed_app_version("26.63");
        provider
            .translate(&TranslationRequest::new("hello", "auto", "zh-CHS"))
            .unwrap();
        let request = server.join().unwrap();
        let body = request.split("\r\n\r\n").nth(1).unwrap();
        let payload: Value = serde_json::from_str(body).unwrap();
        assert!(payload.get("source_lang").is_none());
        assert_eq!(payload["target_lang"], "zh-Hans");
    }

    #[test]
    fn web_failure_falls_back_to_official_api_when_key_is_configured() {
        let (web_base, web) = one_shot_server(
            "403 Forbidden",
            r#"{"title":"OutdatedClient","message":"Update the DeepL client."}"#,
        );
        let (api_base, api) = one_shot_server("200 OK", r#"{"translations":[{"text":"你好"}]}"#);
        let provider = DeepLProvider::new("test-key:fx")
            .with_web_endpoint(format!("{web_base}/v1/translate"))
            .with_api_base(api_base)
            .with_fixed_app_version("26.58");
        let result = provider
            .translate(&TranslationRequest::new("hello", "en", "zh-CHS"))
            .unwrap();
        assert_eq!(result.text, "你好");
        assert!(
            web.join()
                .unwrap()
                .to_ascii_lowercase()
                .contains("authorization: none")
        );
        let api_request = api.join().unwrap().to_ascii_lowercase();
        assert!(api_request.contains("authorization: deepl-auth-key test-key:fx"));
        assert!(api_request.contains("target_lang=zh"));
    }

    #[test]
    fn keyless_web_failure_reports_outdated_client_without_fallback() {
        let (web_base, web) = one_shot_server(
            "403 Forbidden",
            r#"{"title":"OutdatedClient","message":"Update the DeepL client."}"#,
        );
        let provider = DeepLProvider::new("")
            .with_web_endpoint(format!("{web_base}/v1/translate"))
            .with_fixed_app_version("26.58");
        let error = provider
            .translate(&TranslationRequest::new("hello", "en", "zh-CHS"))
            .unwrap_err()
            .to_string();
        assert!(error.contains("client version is outdated"));
        assert!(error.contains("OutdatedClient"));
        web.join().unwrap();
    }

    #[test]
    fn official_api_error_keeps_detail_but_not_key_and_requires_key_when_web_disabled() {
        let (base, server) =
            one_shot_server("403 Forbidden", r#"{"message":"Authorization failed"}"#);
        let provider = mock_provider(base);
        let error = provider
            .translate(&TranslationRequest::new("hello", "en", "zh-CHS"))
            .unwrap_err()
            .to_string();
        assert!(error.contains("403"));
        assert!(error.contains("Authorization failed"));
        assert!(!error.contains("test-key:fx"));
        server.join().unwrap();
        let missing_key = DeepLProvider::new("").with_web_first(false);
        assert!(
            missing_key
                .translate(&TranslationRequest::new("hello", "en", "zh-CHS"))
                .unwrap_err()
                .to_string()
                .contains("API key is required")
        );
    }

    #[test]
    fn web_text_limit_counts_utf16_code_units() {
        let provider = DeepLProvider::new("");
        let emoji_text = "😀".repeat(751);
        assert!(emoji_text.encode_utf16().count() > MAX_WEB_TEXT_LENGTH);
        let error = provider
            .translate(&TranslationRequest::new(emoji_text, "en", "zh-CHS"))
            .unwrap_err()
            .to_string();
        assert!(error.contains("1500 UTF-16 code units"));
    }

    #[test]
    fn app_store_version_parser_validates_identity_and_version_shape() {
        let valid = json!({
            "resultCount": 1,
            "results": [{
                "trackId": 1552407475,
                "bundleId": "com.linguee.DeepLMobileTranslator",
                "artistName": "DeepL SE",
                "version": "26.63"
            }]
        });
        assert_eq!(parse_app_version(&valid), Some("26.63".to_owned()));
        let mut wrong_bundle = valid.clone();
        wrong_bundle["results"][0]["bundleId"] = json!("com.example.clone");
        assert_eq!(parse_app_version(&wrong_bundle), None);
        let mut wrong_track = valid.clone();
        wrong_track["results"][0]["trackId"] = json!(1);
        assert_eq!(parse_app_version(&wrong_track), None);
        let mut wrong_version = valid;
        wrong_version["results"][0]["version"] = json!("26.63-beta");
        assert_eq!(parse_app_version(&wrong_version), None);
        assert!(valid_app_version("26.0.1"));
        assert!(!valid_app_version("26"));
        assert!(!valid_app_version("26.1.2.3.4"));
    }

    #[test]
    #[ignore = "live App Store lookup"]
    fn live_fetches_current_deepl_ios_version() {
        let version = fetch_latest_app_version().expect("App Store lookup should succeed");
        println!("DeepL current iOS version={version}");
        assert!(valid_app_version(&version));
    }

    #[test]
    #[ignore = "live keyless DeepL web translation"]
    fn live_translates_through_keyless_web_endpoint() {
        let provider = DeepLProvider::new("");
        let result = provider
            .translate(&TranslationRequest::new("hello", "en", "zh-CHS"))
            .unwrap();
        println!("DeepL web: hello -> {}", result.text);
        assert!(!result.text.trim().is_empty());
    }
}
