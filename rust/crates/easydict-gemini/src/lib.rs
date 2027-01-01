//! Google Gemini translation provider using the native Generative Language API.
//!
//! The WinUI service consumes `streamGenerateContent?alt=sse` even for its
//! non-streaming API. This port keeps the same protocol, system prompt and
//! final-result quote cleanup while exposing streamed text to the Rust UI.

use easydict_core::{
    Language, ProviderError, TranslationProvider, TranslationRequest, TranslationResult,
};
use easydict_http::timing::TimedSend;
use serde_json::{Value, json};
use std::io::BufRead;
use std::time::Duration;

pub const DEFAULT_MODEL: &str = "gemini-2.5-flash";
const BASE_URL: &str = "https://generativelanguage.googleapis.com/v1beta";
const TRANSLATION_SYSTEM_PROMPT: &str = "You are a translation expert proficient in various languages, focusing solely on translating text without interpretation. You accurately understand the meanings of proper nouns, idioms, metaphors, allusions, and other obscure words in sentences, translating them appropriately based on the context and language environment. The translation should be natural and fluent. Only return the translated text, without including redundant quotes or additional notes.";

/// Gemini follows the same WinUI `OpenAILanguages` set as other LLM services.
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
            | Language::Dutch
            | Language::Polish
            | Language::Vietnamese
            | Language::Thai
            | Language::Indonesian
            | Language::Turkish
            | Language::Swedish
            | Language::Danish
            | Language::Norwegian
            | Language::Finnish
            | Language::Greek
            | Language::Czech
            | Language::Romanian
            | Language::Hungarian
            | Language::Ukrainian
            | Language::Hebrew
            | Language::Hindi
            | Language::Bengali
            | Language::Tamil
            | Language::Persian
    )
}

pub struct GeminiProvider {
    client: reqwest::blocking::Client,
    api_key: String,
    model: String,
    temperature: f64,
    base_url: String,
}

impl GeminiProvider {
    pub fn new(api_key: impl Into<String>) -> Self {
        let client = easydict_http::blocking()
            .timeout(Duration::from_secs(60))
            .connect_timeout(Duration::from_secs(10))
            .build()
            .expect("static HTTP client configuration");
        Self {
            client,
            api_key: api_key.into().trim().to_owned(),
            model: DEFAULT_MODEL.to_owned(),
            temperature: 0.3,
            base_url: BASE_URL.to_owned(),
        }
    }

    pub fn with_model(mut self, model: impl Into<String>) -> Self {
        let model = model.into();
        let trimmed = model.trim();
        if !trimmed.is_empty() {
            self.model = trimmed.to_owned();
        }
        self
    }

    pub fn with_temperature(mut self, temperature: f64) -> Self {
        self.temperature = temperature.clamp(0.0, 2.0);
        self
    }

    /// Streams text chunks on the calling worker thread. `on_delta` receives
    /// raw Gemini chunks; the returned result has legacy quote cleanup applied.
    pub fn translate_stream(
        &self,
        request: &TranslationRequest,
        mut on_delta: impl FnMut(&str),
    ) -> Result<TranslationResult, ProviderError> {
        if self.api_key.is_empty() {
            return Err(ProviderError::Upstream(
                "Gemini API key is not configured".into(),
            ));
        }
        if request.text.trim().is_empty() {
            return Err(ProviderError::Upstream("empty source text".into()));
        }
        let source_language = if matches!(
            request.from.trim().to_ascii_lowercase().as_str(),
            "" | "auto" | "automatic"
        ) {
            "the detected language"
        } else {
            request.from.as_str()
        };
        let system = request
            .document
            .as_ref()
            .map(|p| p.system.clone())
            .or_else(|| request.grammar.map(easydict_core::grammar::system));
        let user_prompt = if request.document.is_some() {
            request.text.clone()
        } else if system.is_some() {
            easydict_core::grammar::user(request)
        } else {
            format!(
                "Translate the following {source_language} text into {} text: \"\"\"{}\"\"\"",
                request.to, request.text
            )
        };
        let body = json!({
            "contents": [{
                "role": "user",
                "parts": [{ "text": user_prompt }]
            }],
            "systemInstruction": {
                "parts": [{ "text": system.as_deref().unwrap_or(TRANSLATION_SYSTEM_PROMPT) }]
            },
            "generationConfig": {
                "temperature": self.temperature
            }
        });
        let response = self
            .client
            .post(format!(
                "{}/models/{}:streamGenerateContent",
                self.base_url, self.model
            ))
            .query(&[("alt", "sse"), ("key", self.api_key.as_str())])
            .header("Content-Type", "application/json")
            .json(&body)
            .send_timed()
            .map_err(network_error)?;
        let status = response.status();
        if !status.is_success() {
            let payload = response.text().map_err(network_error)?;
            return Err(ProviderError::Upstream(format!(
                "Gemini HTTP {}: {}",
                status.as_u16(),
                api_error_message(&payload)
            )));
        }
        let reader = std::io::BufReader::new(response);
        let mut accumulated = String::new();
        for line in reader.lines() {
            let line = line.map_err(|error| ProviderError::Network(error.to_string()))?;
            let line = line.trim();
            if line.is_empty() {
                continue;
            }
            let data = line
                .strip_prefix("data:")
                .map(str::trim_start)
                .unwrap_or(line)
                .trim();
            if data == "[DONE]" {
                break;
            }
            if data.is_empty() {
                continue;
            }
            let value: Value = match serde_json::from_str(data) {
                Ok(value) => value,
                Err(_) => continue,
            };
            if let Some(message) = value.pointer("/error/message").and_then(Value::as_str) {
                return Err(ProviderError::Upstream(format!(
                    "Gemini stream error: {message}"
                )));
            }
            if let Some(delta) = gemini_text(&value) {
                accumulated.push_str(&delta);
                on_delta(&delta);
            }
        }
        let text = if request.grammar.is_some() {
            accumulated.trim().to_owned()
        } else {
            cleanup_result(&accumulated)
        };
        if text.is_empty() {
            return Err(ProviderError::Upstream("Gemini returned no content".into()));
        }
        Ok(TranslationResult {
            explanation: None,
            dictionary: None,
            service: "Gemini".to_owned(),
            text,
            from: request.from.clone(),
            to: request.to.clone(),
        }
        .finish_query(request))
    }
}

impl TranslationProvider for GeminiProvider {
    fn id(&self) -> &str {
        "gemini"
    }

    fn translate(&self, request: &TranslationRequest) -> Result<TranslationResult, ProviderError> {
        self.translate_stream(request, |_| {})
    }
}

fn gemini_text(root: &Value) -> Option<String> {
    let parts = root.pointer("/candidates/0/content/parts")?.as_array()?;
    let mut text = String::new();
    for part in parts {
        if let Some(value) = part.get("text").and_then(Value::as_str) {
            text.push_str(value);
        }
    }
    if text.is_empty() { None } else { Some(text) }
}

fn cleanup_result(text: &str) -> String {
    let result = text.trim();
    if result.len() >= 2 && result.starts_with('"') && result.ends_with('"') {
        result[1..result.len() - 1].trim().to_owned()
    } else {
        result.to_owned()
    }
}

fn api_error_message(payload: &str) -> String {
    serde_json::from_str::<Value>(payload)
        .ok()
        .and_then(|root| {
            root.pointer("/error/message")
                .and_then(Value::as_str)
                .map(str::to_owned)
        })
        .unwrap_or_else(|| "no API error message".into())
}

fn network_error(error: reqwest::Error) -> ProviderError {
    let network = error.is_timeout() || error.is_connect() || error.is_request();
    // The API key is a query parameter. Never include the request URL in an
    // error surfaced to the UI or logs.
    let message = error.without_url().to_string();
    if network {
        ProviderError::Network(message)
    } else {
        ProviderError::Upstream(message)
    }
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
            "HTTP/1.1 {status}\r\nContent-Type: text/event-stream\r\nContent-Length: {}\r\nConnection: close\r\n\r\n{body}",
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

    impl GeminiProvider {
        fn with_base_url(mut self, base: impl Into<String>) -> Self {
            self.base_url = base.into();
            self
        }
    }

    #[test]
    fn missing_key_fails_before_network() {
        let provider = GeminiProvider::new("");
        let error = provider
            .translate(&TranslationRequest::new("hello", "en", "zh-CHS"))
            .unwrap_err();
        assert!(error.to_string().contains("API key is not configured"));
    }

    #[test]
    fn language_support_matches_common_legacy_llm_set() {
        assert!(supports_language(Language::Auto));
        assert!(supports_language(Language::Persian));
        assert!(supports_language(Language::Bengali));
        assert!(!supports_language(Language::Malay));
        assert!(!supports_language(Language::Bulgarian));
        assert!(!supports_language(Language::ClassicalChinese));
    }

    #[test]
    fn grammar_stream_preserves_quotes_and_separates_explanation() {
        let (base, server) = one_shot_server(
            "200 OK",
            "data: {\"candidates\":[{\"content\":{\"parts\":[{\"text\":\"[CORRECTED]\\\"I am.\\\"[/CORRECTED][EXPLANATION]Verb[/EXPLANATION]\"}]}}]}\n\ndata: [DONE]\n\n",
        );
        let mut request = TranslationRequest::new("\"I is.\"", "en", "en");
        request.grammar = Some(true);
        let result = GeminiProvider::new("test")
            .with_base_url(base)
            .translate_stream(&request, |_| {})
            .unwrap();
        assert_eq!(result.text, "\"I am.\"");
        assert_eq!(result.explanation.as_deref(), Some("Verb"));
        let sent = server.join().unwrap();
        assert!(sent.contains("Never translate"));
        assert!(sent.contains("Correct the grammar"));
    }

    #[test]
    fn streams_sse_deltas_and_sends_legacy_request_shape() {
        let (base, server) = one_shot_server(
            "200 OK",
            "data: {\"candidates\":[{\"content\":{\"parts\":[{\"text\":\"你\"}]}}]}\n\n\
             data: {\"candidates\":[{\"content\":{\"parts\":[{\"text\":\"好\"}]}}]}\n\n\
             data: [DONE]\n\n",
        );
        let provider = GeminiProvider::new("test-key")
            .with_model("gemini-2.5-pro")
            .with_base_url(base);
        let mut deltas = Vec::new();
        let result = provider
            .translate_stream(&TranslationRequest::new("hello", "en", "zh-CHS"), |delta| {
                deltas.push(delta.to_owned())
            })
            .unwrap();
        assert_eq!(deltas, ["你", "好"]);
        assert_eq!(result.service, "Gemini");
        assert_eq!(result.text, "你好");
        let request = server.join().unwrap();
        let lower = request.to_ascii_lowercase();
        assert!(
            request.starts_with(
                "POST /models/gemini-2.5-pro:streamGenerateContent?alt=sse&key=test-key"
            )
        );
        assert!(!lower.contains("authorization:"));
        let body = request.split("\r\n\r\n").nth(1).unwrap();
        let payload: Value = serde_json::from_str(body).unwrap();
        assert_eq!(payload["contents"][0]["role"], "user");
        let prompt = payload["contents"][0]["parts"][0]["text"].as_str().unwrap();
        assert!(prompt.contains("hello"));
        assert!(prompt.contains("\"\"\"hello\"\"\""));
        assert_eq!(
            payload["systemInstruction"]["parts"][0]["text"],
            TRANSLATION_SYSTEM_PROMPT
        );
        assert_eq!(payload["generationConfig"]["temperature"], 0.3);
    }

    #[test]
    fn accepts_raw_json_lines_and_combines_all_parts() {
        let (base, server) = one_shot_server(
            "200 OK",
            "{\"candidates\":[{\"content\":{\"parts\":[{\"text\":\"Hello \"},{\"text\":\"world\"}]}}]}\n\
             not-json\n\
             {\"candidates\":[{\"content\":{\"parts\":[{\"text\":\"!\"}]}}]}\n",
        );
        let provider = GeminiProvider::new("key").with_base_url(base);
        let mut deltas = Vec::new();
        let result = provider
            .translate_stream(&TranslationRequest::new("你好", "auto", "en"), |delta| {
                deltas.push(delta.to_owned())
            })
            .unwrap();
        assert_eq!(deltas, ["Hello world", "!"]);
        assert_eq!(result.text, "Hello world!");
        let request = server.join().unwrap().to_ascii_lowercase();
        let body = request.split("\r\n\r\n").nth(1).unwrap();
        assert!(body.contains("the detected language"));
    }

    #[test]
    fn removes_surrounding_quotes_from_final_result() {
        let (base, server) = one_shot_server(
            "200 OK",
            r#"data: {"candidates":[{"content":{"parts":[{"text":"\"你好\""}]}}]}"#,
        );
        let provider = GeminiProvider::new("key").with_base_url(base);
        let result = provider
            .translate(&TranslationRequest::new("hello", "en", "zh-CHS"))
            .unwrap();
        assert_eq!(result.text, "你好");
        server.join().unwrap();
    }

    #[test]
    fn surfaces_api_error_without_leaking_key() {
        let (base, server) = one_shot_server(
            "400 Bad Request",
            r#"{"error":{"code":400,"message":"API key not valid. Please pass a valid API key.","status":"INVALID_ARGUMENT"}}"#,
        );
        let provider = GeminiProvider::new("super-secret-key").with_base_url(base);
        let error = provider
            .translate(&TranslationRequest::new("hello", "en", "zh-CHS"))
            .unwrap_err()
            .to_string();
        assert!(error.contains("Gemini HTTP 400"));
        assert!(error.contains("API key not valid"));
        assert!(!error.contains("super-secret-key"));
        server.join().unwrap();
    }

    #[test]
    fn empty_and_invalid_streams_are_errors() {
        let (base, server) = one_shot_server("200 OK", "not-json\ndata: [DONE]\n");
        let provider = GeminiProvider::new("key").with_base_url(base);
        let error = provider
            .translate(&TranslationRequest::new("hello", "en", "zh-CHS"))
            .unwrap_err();
        assert!(error.to_string().contains("returned no content"));
        server.join().unwrap();
    }

    #[test]
    fn clamps_temperature_and_ignores_blank_model_override() {
        let provider = GeminiProvider::new("key")
            .with_model("gemini-2.5-pro")
            .with_model("   ")
            .with_temperature(9.0);
        assert_eq!(provider.model, "gemini-2.5-pro");
        assert_eq!(provider.temperature, 2.0);
        let provider = GeminiProvider::new("key").with_temperature(-5.0);
        assert_eq!(provider.temperature, 0.0);
        let provider = GeminiProvider::new("key");
        assert_eq!(provider.model, DEFAULT_MODEL);
    }

    #[test]
    fn network_errors_do_not_leak_query_key() {
        let listener = TcpListener::bind("127.0.0.1:0").unwrap();
        let base = format!("http://{}", listener.local_addr().unwrap());
        drop(listener);
        let provider = GeminiProvider::new("very-secret-query-key").with_base_url(base);
        let error = provider
            .translate(&TranslationRequest::new("hello", "en", "zh-CHS"))
            .unwrap_err()
            .to_string();
        assert!(!error.contains("very-secret-query-key"));
    }
}
