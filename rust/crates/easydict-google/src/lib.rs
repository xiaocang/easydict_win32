//! Google gtx provider, the secondary non-key translation engine in the WinUI
//! build. The simple `dj=1` response is parsed locally; the more elaborate
//! retry/cooldown web endpoint from the .NET client is not ported yet.

use easydict_core::{
    Language, ProviderError, TranslationProvider, TranslationRequest, TranslationResult,
};
use std::time::Duration;

const ENDPOINT: &str = "https://translate.googleapis.com/translate_a/single";
const WEB_FALLBACK_ENDPOINT: &str = "https://translate-pa.googleapis.com/v1/translateHtml";
// Public browser-frontend key mirrored from the existing .NET client. Both the
// gtx and HTML endpoints are undocumented and can be rate-limited upstream.
const WEB_FALLBACK_API_KEY: &str = "AIzaSyATBXajvzQLTDHEQbcpq0Ihe0vWDHmO520";
const USER_AGENT: &str = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/133.0.0.0 Safari/537.36";

pub struct GoogleProvider {
    client: reqwest::blocking::Client,
}

impl Default for GoogleProvider {
    fn default() -> Self {
        Self::new()
    }
}

impl GoogleProvider {
    pub fn new() -> Self {
        let client = reqwest::blocking::Client::builder()
            .timeout(Duration::from_secs(20))
            .connect_timeout(Duration::from_secs(8))
            .user_agent(USER_AGENT)
            .build()
            .expect("static HTTP client configuration");
        Self { client }
    }

    pub fn translate_text(
        &self,
        text: &str,
        from: &str,
        to: &str,
    ) -> Result<TranslationResult, ProviderError> {
        self.translate(&TranslationRequest::new(
            text,
            google_language(from),
            google_language(to),
        ))
    }
}

impl TranslationProvider for GoogleProvider {
    fn id(&self) -> &str {
        "google"
    }

    fn translate(&self, request: &TranslationRequest) -> Result<TranslationResult, ProviderError> {
        let text = request.text.trim();
        if text.is_empty() {
            return Err(ProviderError::Upstream("empty source text".into()));
        }
        let response = self
            .client
            .get(ENDPOINT)
            .query(&[
                ("client", "gtx"),
                ("sl", &request.from),
                ("tl", &request.to),
                ("dt", "t"),
                ("dt", "bd"),
                ("dt", "at"),
                ("dt", "ex"),
                ("dt", "ld"),
                ("dt", "md"),
                ("dt", "qca"),
                ("dt", "rw"),
                ("dt", "rm"),
                ("dt", "ss"),
                ("dj", "1"),
                ("ie", "UTF-8"),
                ("oe", "UTF-8"),
                ("q", text),
            ])
            .header("Accept", "*/*")
            .header("Accept-Language", "en-US,en;q=0.9")
            .send()
            .map_err(network_error)?;
        let status = response.status();
        let body = response.text().map_err(network_error)?;
        if status.as_u16() == 429 {
            return self.translate_via_web_html(text, &request.from, &request.to);
        }
        if !status.is_success() {
            return Err(ProviderError::Upstream(format!(
                "Google translate HTTP {status}"
            )));
        }
        let value: serde_json::Value = serde_json::from_str(&body)
            .map_err(|e| ProviderError::Upstream(format!("invalid Google JSON: {e}")))?;
        let translated = parse_translation_value(&value)?;
        Ok(TranslationResult {
            explanation: None,
            dictionary: if easydict_core::dictionary::is_word_query(text) {
                dictionary(&value)
            } else {
                None
            },
            service: "Google Translate".into(),
            text: translated,
            from: value
                .get("src")
                .and_then(|v| v.as_str())
                .unwrap_or(&request.from)
                .to_owned(),
            to: request.to.clone(),
        })
    }
}

impl GoogleProvider {
    fn translate_via_web_html(
        &self,
        text: &str,
        from: &str,
        to: &str,
    ) -> Result<TranslationResult, ProviderError> {
        let payload = serde_json::json!([[[encode_for_translate_html(text)], from, to], "wt_lib"])
            .to_string();
        let response = self
            .client
            .post(WEB_FALLBACK_ENDPOINT)
            .header("Content-Type", "application/json+protobuf")
            .header("X-Goog-Api-Key", WEB_FALLBACK_API_KEY)
            .header("Accept", "*/*")
            .header("Accept-Language", "en-US,en;q=0.9")
            .body(payload)
            .send()
            .map_err(network_error)?;
        let status = response.status();
        let body = response.text().map_err(network_error)?;
        if !status.is_success() {
            return Err(ProviderError::Upstream(format!(
                "Google gtx HTTP 429; web fallback HTTP {status}"
            )));
        }
        let value: serde_json::Value = serde_json::from_str(&body)
            .map_err(|e| ProviderError::Upstream(format!("invalid Google fallback JSON: {e}")))?;
        let chunks = value
            .get(0)
            .and_then(|v| v.as_array())
            .ok_or_else(|| ProviderError::Upstream("unexpected Google fallback shape".into()))?;
        let mut html = String::new();
        for chunk in chunks {
            if let Some(part) = chunk.as_str() {
                html.push_str(part);
            }
        }
        let translated = decode_from_translate_html(&html);
        if translated.is_empty() {
            return Err(ProviderError::Upstream(
                "Google web fallback returned empty text".into(),
            ));
        }
        let detected = value
            .get(1)
            .and_then(|v| v.get(0))
            .and_then(|v| v.as_str())
            .unwrap_or(from);
        Ok(TranslationResult {
            explanation: None,
            dictionary: None,
            service: "Google Translate".into(),
            text: translated,
            from: detected.to_owned(),
            to: to.to_owned(),
        })
    }
}

fn encode_for_translate_html(text: &str) -> String {
    text.replace('&', "&amp;")
        .replace('<', "&lt;")
        .replace('>', "&gt;")
        .replace("\r\n", "<br>")
        .replace('\r', "<br>")
        .replace('\n', "<br>")
}

fn decode_from_translate_html(html: &str) -> String {
    let lowered = html.to_ascii_lowercase();
    let mut normalized = String::with_capacity(html.len());
    let mut index = 0;
    while index < html.len() {
        if lowered[index..].starts_with("<br>") {
            normalized.push('\n');
            index += 4;
        } else if lowered[index..].starts_with("<br/>") {
            normalized.push('\n');
            index += 5;
        } else if lowered[index..].starts_with("<br />") {
            normalized.push('\n');
            index += 6;
        } else {
            let ch = html[index..].chars().next().unwrap();
            normalized.push(ch);
            index += ch.len_utf8();
        }
    }
    normalized
        .replace("&lt;", "<")
        .replace("&gt;", ">")
        .replace("&quot;", "\"")
        .replace("&#39;", "'")
        .replace("&amp;", "&")
}

fn dictionary(value: &serde_json::Value) -> Option<Box<easydict_core::dictionary::Dictionary>> {
    use easydict_core::dictionary::{Definition, Dictionary};
    let mut data = Dictionary::default();
    let items = |key: &str| value[key].as_array().into_iter().flatten();
    for sentence in items("sentences") {
        for (key, dest) in [
            ("src_translit", &mut data.source_reading),
            ("translit", &mut data.target_reading),
        ] {
            if let Some(text) = sentence[key].as_str() {
                dest.push_str(text.trim());
            }
        }
    }
    for group in items("dict") {
        let mut meanings = Vec::new();
        for text in group["terms"]
            .as_array()
            .into_iter()
            .flatten()
            .filter_map(|s| s.as_str())
            .chain(
                group["entry"]
                    .as_array()
                    .into_iter()
                    .flatten()
                    .filter_map(|row| row["word"].as_str()),
            )
        {
            let text = text.trim();
            if !text.is_empty() && !meanings.iter().any(|m| m == text) {
                meanings.push(text.to_owned());
            }
        }
        if !meanings.is_empty() {
            data.definitions.push(Definition {
                pos: group["pos"].as_str().unwrap_or_default().trim().into(),
                meanings,
            });
        }
    }
    for group in items("alternative_translations") {
        for item in group["alternative"].as_array().into_iter().flatten() {
            if let Some(word) = item["word_postproc"]
                .as_str()
                .or_else(|| item["word"].as_str())
                .map(str::trim)
                .filter(|s| !s.is_empty())
            {
                data.alternatives.push(word.into());
            }
        }
    }
    for example in value["examples"]["example"]
        .as_array()
        .into_iter()
        .flatten()
        .take(5)
    {
        if let Some(text) = example["text"]
            .as_str()
            .map(str::trim)
            .filter(|s| !s.is_empty())
        {
            data.examples.push(decode_from_translate_html(
                &text.replace("<b>", "").replace("</b>", ""),
            ));
        }
    }
    data.boxed()
}

fn parse_translation_value(value: &serde_json::Value) -> Result<String, ProviderError> {
    let mut output = String::new();
    if let Some(sentences) = value.get("sentences").and_then(|v| v.as_array()) {
        for sentence in sentences {
            if let Some(part) = sentence.get("trans").and_then(|v| v.as_str()) {
                output.push_str(part);
            }
        }
    }
    if output.is_empty() {
        return Err(ProviderError::Upstream(
            "Google returned no translated sentences".into(),
        ));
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

/// Converts WinUI language ids/names to gtx language codes.
pub fn google_language(language: &str) -> String {
    match language.trim().to_ascii_lowercase().as_str() {
        "" | "auto" => "auto",
        "zh" | "zh-cn" | "zh-chs" | "simplifiedchinese" | "simplified chinese" => "zh-CN",
        "zh-tw" | "zh-hk" | "zh-cht" | "traditionalchinese" | "traditional chinese" => "zh-TW",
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

/// Legacy Google gtx/web language set. `Auto` is accepted for source detection.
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
            | Language::Romanian
            | Language::Thai
            | Language::Dutch
            | Language::Hungarian
            | Language::Greek
            | Language::Danish
            | Language::Finnish
            | Language::Polish
            | Language::Czech
            | Language::Turkish
            | Language::Ukrainian
            | Language::Bulgarian
            | Language::Indonesian
            | Language::Malay
            | Language::Vietnamese
            | Language::Persian
            | Language::Hindi
            | Language::Telugu
            | Language::Tamil
            | Language::Urdu
            | Language::Filipino
            | Language::Bengali
            | Language::Norwegian
            | Language::Hebrew
    )
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn dictionary_keeps_readings_separate_from_the_translation() {
        let json = serde_json::json!({
            "sentences":[{"trans":"世界"},{"src_translit":"wɜːld","translit":"shìjiè"}],
            "dict":[{"pos":"名词","terms":["世界","全球"],"entry":[{"word":"世界"}]},{"pos":"形容词","entry":[{"word":"全世界的"}]},{}],
            "alternative_translations":[{"alternative":[{"word_postproc":"全球"},{"word":"地球"}]}],
            "examples":{"example":[{"text":"hello <b>world</b> &amp; friends"}]}
        });
        let d = dictionary(&json).unwrap();
        assert_eq!(parse_translation_value(&json).unwrap(), "世界");
        assert_eq!(d.phonetics(2), "原 /wɜːld/  译 /shìjiè/");
        assert_eq!(d.definitions[0].meanings, ["世界", "全球"]);
        assert_eq!(d.definitions[1].meanings, ["全世界的"]);
        assert_eq!(d.alternatives, ["全球", "地球"]);
        assert_eq!(d.examples, ["hello world & friends"]);
        assert!(dictionary(&serde_json::json!({"sentences":[{"trans":"句子"}]})).is_none());
    }
    #[test]
    fn maps_ui_names_to_google_codes() {
        assert_eq!(google_language("SimplifiedChinese"), "zh-CN");
        assert_eq!(google_language("zh-CHT"), "zh-TW");
        assert_eq!(google_language("auto"), "auto");
    }

    #[test]
    fn language_support_matches_legacy_google_web_set() {
        assert!(supports_language(Language::Auto));
        assert!(supports_language(Language::Romanian));
        assert!(supports_language(Language::Filipino));
        assert!(!supports_language(Language::Slovak));
        assert!(!supports_language(Language::ClassicalChinese));
    }

    #[test]
    fn joins_google_sentence_translations() {
        let value = serde_json::json!({"src":"en","sentences":[{"trans":"你好"},{"trans":"世界"}]});
        assert_eq!(parse_translation_value(&value).unwrap(), "你好世界");
        assert!(parse_translation_value(&serde_json::json!({"sentences":[]})).is_err());
    }

    #[test]
    fn web_fallback_html_round_trip_escapes_markup_and_keeps_lines() {
        let original = "a < b && c > d\nline 2";
        let encoded = encode_for_translate_html(original);
        assert_eq!(encoded, "a &lt; b &amp;&amp; c &gt; d<br>line 2");
        assert_eq!(decode_from_translate_html(&encoded), original);
        assert_eq!(
            decode_from_translate_html("一<br/>二<BR />三"),
            "一\n二\n三"
        );
    }

    #[test]
    #[ignore = "requires live Google network access"]
    fn live_dictionary() {
        let result = GoogleProvider::new()
            .translate(&TranslationRequest::new("world", "en", "zh"))
            .unwrap();
        let dict = result
            .dictionary
            .expect("Google returned plain translation only");
        assert!(!dict.definitions.is_empty());
        assert!(!dict.phonetics(2).is_empty());
    }
    #[test]
    #[ignore = "requires live Google network access"]
    fn live_translates_hello_to_chinese() {
        let result = GoogleProvider::new()
            .translate_text("hello", "auto", "SimplifiedChinese")
            .expect("Google live translation");
        assert!(!result.text.trim().is_empty());
        assert_ne!(result.text, "hello");
        println!("Google live result: {}", result.text);
    }
}
