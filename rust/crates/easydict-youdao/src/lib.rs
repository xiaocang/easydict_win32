//! Youdao official OpenAPI and free web protocols ported from YoudaoService.cs.
//!
//! Two requests are required: fetch a short-lived signing key, sign the
//! `webtranslate` form, then decrypt the URL-safe base64 AES-128-CBC response.
//! This is the same no-API-key path used by the WinUI default profile.

mod dictionary;
mod official;
use aes::Aes128;
use base64::Engine as _;
use cbc::cipher::{BlockDecryptMut, KeyIvInit, block_padding::Pkcs7};
use easydict_core::{
    Language, ProviderError, TranslationProvider, TranslationRequest, TranslationResult,
};
use easydict_http::timing::TimedSend;
use md5::{Digest as _, Md5};
pub use official::Official;
use serde::Deserialize;
use std::sync::Mutex;
use std::time::{Duration, Instant};

const KEY_ENDPOINT: &str = "https://dict.youdao.com/webtranslate/key";
const TRANSLATE_ENDPOINT: &str = "https://dict.youdao.com/webtranslate";
const INITIAL_SIGN_KEY: &str = "asdjnjfenknafdfsdfsd";
const AES_KEY_SOURCE: &str =
    "ydsecret://query/key/B*RGygVywfNBwpmBaZg*WT7SIOUP2T0C9WHMZN39j^DAdaZhAnxvGcCY6VYFwnHl";
const AES_IV_SOURCE: &str =
    "ydsecret://query/iv/C@lZe2YzHtZ2CYgaXKSVfsb7Y4QWHjITPPZ0nQp87fBeJ!Iv6v^6fvi2WN@bYpJ4";
const USER_AGENT: &str = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/120.0.0.0 Safari/537.36";

type Aes128CbcDec = cbc::Decryptor<Aes128>;

pub struct YoudaoProvider {
    client: reqwest::blocking::Client,
    sign_key: Mutex<Option<(String, Instant)>>,
}

impl Default for YoudaoProvider {
    fn default() -> Self {
        Self::new()
    }
}

impl YoudaoProvider {
    pub fn new() -> Self {
        let client = easydict_http::blocking()
            .timeout(Duration::from_secs(20))
            .connect_timeout(Duration::from_secs(8))
            .user_agent(USER_AGENT)
            .build()
            .expect("static HTTP client configuration");
        Self {
            client,
            sign_key: Mutex::new(None),
        }
    }

    pub fn translate_text(
        &self,
        text: &str,
        from: &str,
        to: &str,
    ) -> Result<TranslationResult, ProviderError> {
        self.translate(&TranslationRequest::new(
            text,
            youdao_language(from),
            youdao_language(to),
        ))
    }

    fn dynamic_sign_key(&self) -> Result<String, ProviderError> {
        let mut cache = self.sign_key.lock().expect("sign-key lock");
        if let Some((key, expires)) = cache.as_ref() {
            if Instant::now() < *expires {
                return Ok(key.clone());
            }
        }

        let mystic_time = now_millis();
        let sign = md5_hex(&format!(
            "client=fanyideskweb&mysticTime={mystic_time}&product=webfanyi&key={INITIAL_SIGN_KEY}"
        ));
        #[derive(Deserialize)]
        struct KeyResponse {
            code: Option<i32>,
            data: Option<KeyData>,
            msg: Option<String>,
        }
        #[derive(Deserialize)]
        #[serde(rename_all = "camelCase")]
        struct KeyData {
            secret_key: Option<String>,
        }

        let response = self
            .client
            .get(KEY_ENDPOINT)
            .query(&[
                ("keyid", "webfanyi-key-getter"),
                ("sign", &sign),
                ("client", "fanyideskweb"),
                ("product", "webfanyi"),
                ("appVersion", "1.0.0"),
                ("vendor", "web"),
                ("pointParam", "client,mysticTime,product"),
                ("mysticTime", &mystic_time),
                ("keyfrom", "fanyi.web"),
            ])
            .header("Referer", "https://fanyi.youdao.com/")
            .header("Origin", "https://fanyi.youdao.com")
            .send_timed()
            .map_err(network_error)?;
        let status = response.status();
        let body = response.text().map_err(network_error)?;
        if !status.is_success() {
            return Err(ProviderError::Upstream(format!(
                "Youdao key endpoint HTTP {status}"
            )));
        }
        let parsed: KeyResponse = serde_json::from_str(&body)
            .map_err(|e| ProviderError::Upstream(format!("invalid key response: {e}")))?;
        if parsed.code.unwrap_or(-1) != 0 {
            return Err(ProviderError::Upstream(format!(
                "Youdao key error {}: {}",
                parsed.code.unwrap_or(-1),
                parsed.msg.unwrap_or_default()
            )));
        }
        let key = parsed
            .data
            .and_then(|data| data.secret_key)
            .filter(|key| !key.is_empty())
            .ok_or_else(|| ProviderError::Upstream("missing Youdao secret key".into()))?;
        *cache = Some((key.clone(), Instant::now() + Duration::from_secs(300)));
        Ok(key)
    }
}

impl TranslationProvider for YoudaoProvider {
    fn id(&self) -> &str {
        "youdao"
    }

    fn translate(&self, request: &TranslationRequest) -> Result<TranslationResult, ProviderError> {
        let text = request.text.trim();
        if text.is_empty() {
            return Err(ProviderError::Upstream("empty source text".into()));
        }
        let key = self.dynamic_sign_key()?;
        let mystic_time = now_millis();
        let sign = md5_hex(&format!(
            "client=fanyideskweb&mysticTime={mystic_time}&product=webfanyi&key={key}"
        ));
        let response = self
            .client
            .post(TRANSLATE_ENDPOINT)
            .header("Referer", "https://fanyi.youdao.com/")
            .header("Origin", "https://fanyi.youdao.com")
            .header("Cookie", "OUTFOX_SEARCH_USER_ID=0@0.0.0.0")
            .form(&[
                ("i", text),
                ("from", &request.from),
                ("to", &request.to),
                ("dictResult", "true"),
                ("keyid", "webfanyi"),
                ("sign", &sign),
                ("client", "fanyideskweb"),
                ("product", "webfanyi"),
                ("appVersion", "1.0.0"),
                ("vendor", "web"),
                ("pointParam", "client,mysticTime,product"),
                ("mysticTime", &mystic_time),
                ("keyfrom", "fanyi.web"),
            ])
            .send_timed()
            .map_err(network_error)?;
        let status = response.status();
        let body = response.text().map_err(network_error)?;
        if !status.is_success() {
            return Err(ProviderError::Upstream(format!(
                "Youdao translate endpoint HTTP {status}"
            )));
        }
        let json = if body.trim_start().starts_with('{') {
            body
        } else {
            decrypt_response(&body)?
        };
        let translated = parse_translation(&json)?;
        Ok(TranslationResult {
            explanation: None,
            dictionary: None,
            service: "Youdao".into(),
            text: translated,
            from: request.from.clone(),
            to: request.to.clone(),
        })
    }
}

fn now_millis() -> String {
    std::time::SystemTime::now()
        .duration_since(std::time::UNIX_EPOCH)
        .unwrap_or_default()
        .as_millis()
        .to_string()
}

fn md5_hex(input: &str) -> String {
    format!("{:x}", Md5::digest(input.as_bytes()))
}

fn decrypt_response(encrypted: &str) -> Result<String, ProviderError> {
    let key = Md5::digest(AES_KEY_SOURCE.as_bytes());
    let iv = Md5::digest(AES_IV_SOURCE.as_bytes());
    let engine = base64::engine::general_purpose::URL_SAFE_NO_PAD;
    let mut ciphertext = engine
        .decode(encrypted.trim())
        .or_else(|_| {
            let normalized = encrypted.trim().replace('-', "+").replace('_', "/");
            let padded = match normalized.len() % 4 {
                0 => normalized,
                n => normalized + &"=".repeat(4 - n),
            };
            base64::engine::general_purpose::STANDARD.decode(padded)
        })
        .map_err(|e| ProviderError::Upstream(format!("invalid Youdao ciphertext: {e}")))?;
    let plain = Aes128CbcDec::new_from_slices(&key, &iv)
        .map_err(|e| ProviderError::Upstream(format!("invalid AES parameters: {e}")))?
        .decrypt_padded_mut::<Pkcs7>(&mut ciphertext)
        .map_err(|e| ProviderError::Upstream(format!("cannot decrypt Youdao response: {e}")))?;
    String::from_utf8(plain.to_vec())
        .map_err(|e| ProviderError::Upstream(format!("Youdao response is not UTF-8: {e}")))
}

fn parse_translation(json: &str) -> Result<String, ProviderError> {
    let value: serde_json::Value = serde_json::from_str(json)
        .map_err(|e| ProviderError::Upstream(format!("invalid Youdao JSON: {e}")))?;
    if let Some(code) = value.get("code") {
        let numeric = code
            .as_i64()
            .or_else(|| code.as_str().and_then(|s| s.parse().ok()))
            .unwrap_or(0);
        if numeric != 0 {
            return Err(ProviderError::Upstream(format!(
                "Youdao translation error code {numeric}"
            )));
        }
    }
    let mut output = String::new();
    if let Some(items) = value.get("translateResult").and_then(|v| v.as_array()) {
        for item in items {
            if let Some(segments) = item.as_array() {
                for segment in segments {
                    if let Some(text) = segment.get("tgt").and_then(|v| v.as_str()) {
                        output.push_str(text);
                    }
                }
            } else if let Some(text) = item.get("tgt").and_then(|v| v.as_str()) {
                output.push_str(text);
            }
        }
    }
    if output.is_empty() {
        let preview: String = json.chars().take(300).collect();
        return Err(ProviderError::Upstream(format!(
            "Youdao returned no translation: {preview}"
        )));
    }
    Ok(output)
}

fn network_error(error: reqwest::Error) -> ProviderError {
    if error.is_timeout() || error.is_connect() || error.is_request() {
        ProviderError::Network(error.to_string())
    } else {
        ProviderError::Upstream(error.to_string())
    }
}

/// Maps UI/domain language names to Youdao web API codes. Accepts both canonical
/// names and existing short codes, keeping settings portable from WinUI.
pub fn youdao_language(language: &str) -> String {
    match language.trim().to_ascii_lowercase().as_str() {
        "" | "auto" => "auto",
        "zh" | "zh-cn" | "zh-chs" | "simplifiedchinese" | "simplified chinese" => "zh-CHS",
        "zh-tw" | "zh-hk" | "zh-cht" | "traditionalchinese" | "traditional chinese" => "zh-CHT",
        "en" | "english" => "en",
        "ja" | "japanese" => "ja",
        "ko" | "korean" => "ko",
        "fr" | "french" => "fr",
        "es" | "spanish" => "es",
        "pt" | "portuguese" => "pt",
        "it" | "italian" => "it",
        "de" | "german" => "de",
        "ru" | "russian" => "ru",
        "ar" | "arabic" => "ar",
        "sv" | "swedish" => "sv",
        "th" | "thai" => "th",
        "nl" | "dutch" => "nl",
        "id" | "indonesian" => "id",
        "vi" | "vietnamese" => "vi",
        "hi" | "hindi" => "hi",
        other => other,
    }
    .to_owned()
}

/// Legacy Youdao free-web language set. `Auto` is accepted for source detection.
pub fn supports_language(language: Language) -> bool {
    matches!(
        language,
        Language::Auto
            | Language::SimplifiedChinese
            | Language::TraditionalChinese
            | Language::English
            | Language::Japanese
            | Language::Korean
            | Language::French
            | Language::Spanish
            | Language::Portuguese
            | Language::Italian
            | Language::German
            | Language::Russian
            | Language::Arabic
            | Language::Swedish
            | Language::Thai
            | Language::Dutch
            | Language::Indonesian
            | Language::Vietnamese
            | Language::Hindi
    )
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn maps_short_and_long_language_names() {
        assert_eq!(youdao_language("auto"), "auto");
        assert_eq!(youdao_language("SimplifiedChinese"), "zh-CHS");
        assert_eq!(youdao_language("English"), "en");
        assert_eq!(youdao_language("fr"), "fr");
    }

    #[test]
    fn language_support_matches_legacy_youdao_set() {
        assert!(supports_language(Language::Auto));
        assert!(supports_language(Language::Hindi));
        assert!(supports_language(Language::TraditionalChinese));
        assert!(!supports_language(Language::Romanian));
        assert!(!supports_language(Language::ClassicalChinese));
    }

    #[test]
    fn parses_nested_and_flat_translate_results() {
        assert_eq!(
            parse_translation(r#"{"translateResult":[[{"src":"hello","tgt":"你好"}]]}"#).unwrap(),
            "你好"
        );
        assert_eq!(
            parse_translation(r#"{"translateResult":[{"tgt":"你好"},{"tgt":"世界"}]}"#).unwrap(),
            "你好世界"
        );
        assert!(parse_translation(r#"{"translateResult":[]}"#).is_err());
        assert!(parse_translation(r#"{"code":"50","translateResult":[]}"#).is_err());
    }

    #[test]
    #[ignore = "requires live Youdao network access"]
    fn live_translates_hello_to_chinese() {
        let result = YoudaoProvider::new()
            .translate_text("hello", "auto", "zh-CHS")
            .expect("Youdao live translation");
        assert!(!result.text.trim().is_empty());
        assert_ne!(result.text, "hello");
        println!("Youdao live result: {}", result.text);
    }
}
