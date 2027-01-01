//! OpenAI-compatible chat-completions provider for DeepSeek, Groq, Zhipu, Kimi,
//! OpenRouter and GitHub Models. Supports complete responses and SSE streaming.

use easydict_core::{
    Language, ProviderError, TranslationProvider, TranslationRequest, TranslationResult,
};
use serde::{Deserialize, Serialize};
use std::io::BufRead;
use std::time::Duration;

pub const DEEPSEEK_DEFAULT_ENDPOINT: &str = "https://api.deepseek.com/v1/chat/completions";
pub const DEEPSEEK_DEFAULT_MODEL: &str = "deepseek-chat";

/// Common OpenAI-compatible language set from WinUI `BaseOpenAIService`.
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

pub struct OpenAiCompatibleProvider {
    client: reqwest::blocking::Client,
    service_id: String,
    display_name: String,
    endpoint: String,
    api_key: String,
    model: String,
    temperature: f32,
    extra_headers: Vec<(String, String)>,
}

impl OpenAiCompatibleProvider {
    pub fn new(
        service_id: impl Into<String>,
        display_name: impl Into<String>,
        endpoint: impl Into<String>,
        api_key: impl Into<String>,
        model: impl Into<String>,
    ) -> Self {
        let client = reqwest::blocking::Client::builder()
            .timeout(Duration::from_secs(60))
            .connect_timeout(Duration::from_secs(10))
            .build()
            .expect("static HTTP client configuration");
        Self {
            client,
            service_id: service_id.into(),
            display_name: display_name.into(),
            endpoint: endpoint.into(),
            api_key: api_key.into(),
            model: model.into(),
            temperature: 0.3,
            extra_headers: Vec::new(),
        }
    }

    pub fn deepseek(api_key: impl Into<String>) -> Self {
        Self::new(
            "deepseek",
            "DeepSeek",
            DEEPSEEK_DEFAULT_ENDPOINT,
            api_key,
            DEEPSEEK_DEFAULT_MODEL,
        )
    }

    pub fn groq(api_key: impl Into<String>) -> Self {
        Self::new(
            "groq",
            "Groq",
            "https://api.groq.com/openai/v1/chat/completions",
            api_key,
            "llama-3.3-70b-versatile",
        )
    }

    pub fn zhipu(api_key: impl Into<String>) -> Self {
        Self::new(
            "zhipu",
            "Zhipu (智谱)",
            "https://open.bigmodel.cn/api/paas/v4/chat/completions",
            api_key,
            "glm-4.5-flash",
        )
    }

    pub fn kimi(api_key: impl Into<String>) -> Self {
        Self::new(
            "kimi",
            "Kimi (Moonshot AI)",
            "https://api.moonshot.cn/v1/chat/completions",
            api_key,
            "kimi-k2-turbo-preview",
        )
    }

    pub fn openrouter(api_key: impl Into<String>) -> Self {
        Self::new(
            "openrouter",
            "OpenRouter",
            "https://openrouter.ai/api/v1/chat/completions",
            api_key,
            "openrouter/free",
        )
        .with_extra_header("HTTP-Referer", "https://github.com/xiaocang/easydict_win32")
        .with_extra_header("X-Title", "Easydict for Windows")
    }

    pub fn github_models(token: impl Into<String>) -> Self {
        Self::new(
            "github",
            "GitHub Models",
            "https://models.github.ai/inference/chat/completions",
            token,
            "gpt-4.1",
        )
    }

    pub fn with_model(mut self, model: impl Into<String>) -> Self {
        self.model = model.into();
        self
    }

    pub fn with_temperature(mut self, temperature: f32) -> Self {
        self.temperature = temperature.clamp(0.0, 2.0);
        self
    }

    fn with_extra_header(mut self, name: impl Into<String>, value: impl Into<String>) -> Self {
        self.extra_headers.push((name.into(), value.into()));
        self
    }

    fn chat_request(&self) -> reqwest::blocking::RequestBuilder {
        let mut request = self.client.post(&self.endpoint).bearer_auth(&self.api_key);
        for (name, value) in &self.extra_headers {
            request = request.header(name.as_str(), value.as_str());
        }
        request
    }

    pub fn translate_text(
        &self,
        text: &str,
        from: &str,
        to: &str,
    ) -> Result<TranslationResult, ProviderError> {
        self.translate(&TranslationRequest::new(text, from, to))
    }

    /// Streams `data: {...delta.content...}` SSE chunks and returns the final
    /// combined translation. The callback receives deltas on the calling
    /// worker thread; a UI must marshal them back to its event loop.
    pub fn translate_stream(
        &self,
        request: &TranslationRequest,
        mut on_delta: impl FnMut(&str),
    ) -> Result<TranslationResult, ProviderError> {
        if self.api_key.trim().is_empty() {
            return Err(ProviderError::Upstream(format!(
                "{} API key is not configured",
                self.display_name
            )));
        }
        let text = request.text.trim();
        if text.is_empty() {
            return Err(ProviderError::Upstream("empty source text".into()));
        }
        let system_prompt = format!(
            "You are a professional translation engine. Translate the user's text from {} to {}. Output only the translation, without explanations or quotes.",
            request.from, request.to
        );
        let body = ChatRequest {
            model: &self.model,
            messages: vec![
                Message {
                    role: "system",
                    content: &system_prompt,
                },
                Message {
                    role: "user",
                    content: text,
                },
            ],
            temperature: self.temperature,
            stream: true,
        };
        let response = self
            .chat_request()
            .header("Accept", "text/event-stream")
            .header("Content-Type", "application/json")
            .json(&body)
            .send()
            .map_err(network_error)?;
        let status = response.status();
        if !status.is_success() {
            let payload = response.text().map_err(network_error)?;
            return Err(ProviderError::Upstream(format!(
                "{} streaming HTTP {status}: {}",
                self.display_name,
                api_error_message(&payload)
            )));
        }
        let reader = std::io::BufReader::new(response);
        let mut accumulated = String::new();
        for line in reader.lines() {
            let line = line.map_err(|e| ProviderError::Network(e.to_string()))?;
            let Some(data) = line.strip_prefix("data:") else {
                continue;
            };
            let data = data.trim();
            if data.is_empty() {
                continue;
            }
            if data == "[DONE]" {
                break;
            }
            let value: serde_json::Value = serde_json::from_str(data).map_err(|e| {
                ProviderError::Upstream(format!("invalid streaming JSON chunk: {e}"))
            })?;
            if let Some(message) = value
                .get("error")
                .and_then(|error| error.get("message"))
                .and_then(|message| message.as_str())
            {
                return Err(ProviderError::Upstream(format!(
                    "{} stream error: {message}",
                    self.display_name
                )));
            }
            if let Some(delta) = value
                .get("choices")
                .and_then(|choices| choices.get(0))
                .and_then(|choice| choice.get("delta"))
                .and_then(|delta| delta.get("content"))
                .and_then(|content| content.as_str())
            {
                accumulated.push_str(delta);
                on_delta(delta);
            }
        }
        let text = accumulated.trim().to_owned();
        if text.is_empty() {
            return Err(ProviderError::Upstream(format!(
                "{} streaming returned no content",
                self.display_name
            )));
        }
        Ok(TranslationResult {
            service: self.display_name.clone(),
            text,
            from: request.from.clone(),
            to: request.to.clone(),
        })
    }
}

#[derive(Serialize)]
struct ChatRequest<'a> {
    model: &'a str,
    messages: Vec<Message<'a>>,
    temperature: f32,
    stream: bool,
}

#[derive(Serialize)]
struct Message<'a> {
    role: &'a str,
    content: &'a str,
}

#[derive(Deserialize)]
struct ChatResponse {
    choices: Option<Vec<Choice>>,
    error: Option<ApiError>,
}

#[derive(Deserialize)]
struct Choice {
    message: Option<ResponseMessage>,
}

#[derive(Deserialize)]
struct ResponseMessage {
    content: Option<String>,
}

#[derive(Deserialize)]
struct ApiError {
    message: Option<String>,
}

impl TranslationProvider for OpenAiCompatibleProvider {
    fn id(&self) -> &str {
        &self.service_id
    }

    fn translate(&self, request: &TranslationRequest) -> Result<TranslationResult, ProviderError> {
        if self.api_key.trim().is_empty() {
            return Err(ProviderError::Upstream(format!(
                "{} API key is not configured",
                self.display_name
            )));
        }
        let text = request.text.trim();
        if text.is_empty() {
            return Err(ProviderError::Upstream("empty source text".into()));
        }
        let system_prompt = format!(
            "You are a professional translation engine. Translate the user's text from {} to {}. Output only the translation, without explanations or quotes.",
            request.from, request.to
        );
        let body = ChatRequest {
            model: &self.model,
            messages: vec![
                Message {
                    role: "system",
                    content: &system_prompt,
                },
                Message {
                    role: "user",
                    content: text,
                },
            ],
            temperature: self.temperature,
            stream: false,
        };
        let response = self
            .chat_request()
            .header("Content-Type", "application/json")
            .json(&body)
            .send()
            .map_err(network_error)?;
        let status = response.status();
        let payload = response.text().map_err(network_error)?;
        let parsed: ChatResponse = serde_json::from_str(&payload).unwrap_or(ChatResponse {
            choices: None,
            error: Some(ApiError {
                message: Some(format!("HTTP {status}; response was not a chat completion")),
            }),
        });
        if !status.is_success() {
            let detail = parsed
                .error
                .and_then(|e| e.message)
                .unwrap_or_else(|| "no API error message".into());
            return Err(ProviderError::Upstream(format!(
                "{} HTTP {status}: {detail}",
                self.display_name
            )));
        }
        let text = parsed
            .choices
            .and_then(|choices| choices.into_iter().next())
            .and_then(|choice| choice.message)
            .and_then(|message| message.content)
            .map(|content| content.trim().to_owned())
            .filter(|content| !content.is_empty())
            .ok_or_else(|| {
                ProviderError::Upstream(format!(
                    "{} returned no message content",
                    self.display_name
                ))
            })?;
        Ok(TranslationResult {
            service: self.display_name.clone(),
            text,
            from: request.from.clone(),
            to: request.to.clone(),
        })
    }
}

fn network_error(error: reqwest::Error) -> ProviderError {
    if error.is_timeout() || error.is_connect() || error.is_request() {
        ProviderError::Network(error.to_string())
    } else {
        ProviderError::Upstream(error.to_string())
    }
}

fn api_error_message(payload: &str) -> String {
    serde_json::from_str::<ChatResponse>(payload)
        .ok()
        .and_then(|response| response.error)
        .and_then(|error| error.message)
        .unwrap_or_else(|| "no API error message".into())
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::io::{Read, Write};
    use std::net::TcpListener;

    fn one_shot_server(status: &str, body: &str) -> (String, std::thread::JoinHandle<String>) {
        let listener = TcpListener::bind("127.0.0.1:0").unwrap();
        let endpoint = format!(
            "http://{}/v1/chat/completions",
            listener.local_addr().unwrap()
        );
        let response = format!(
            "HTTP/1.1 {status}\r\nContent-Type: application/json\r\nContent-Length: {}\r\nConnection: close\r\n\r\n{body}",
            body.len()
        );
        let handle = std::thread::spawn(move || {
            let (mut stream, _) = listener.accept().unwrap();
            let mut bytes = vec![0u8; 16384];
            let read = stream.read(&mut bytes).unwrap();
            let request = String::from_utf8_lossy(&bytes[..read]).to_string();
            stream.write_all(response.as_bytes()).unwrap();
            stream.flush().unwrap();
            request
        });
        (endpoint, handle)
    }

    #[test]
    fn sends_bearer_auth_model_and_translation_messages() {
        let (endpoint, server) = one_shot_server(
            "200 OK",
            r#"{"choices":[{"message":{"role":"assistant","content":"你好"}}]}"#,
        );
        let provider = OpenAiCompatibleProvider::new(
            "deepseek",
            "DeepSeek",
            endpoint,
            "sk-test-secret",
            "deepseek-chat",
        );
        let result = provider.translate_text("hello", "en", "zh-CHS").unwrap();
        assert_eq!(result.text, "你好");
        assert_eq!(result.service, "DeepSeek");
        let request = server.join().unwrap();
        let lower = request.to_ascii_lowercase();
        assert!(lower.contains("authorization: bearer sk-test-secret"));
        assert!(lower.contains("\"model\":\"deepseek-chat\""));
        assert!(lower.contains("\"role\":\"system\""));
        assert!(lower.contains("\"role\":\"user\""));
        assert!(lower.contains("\"content\":\"hello\""));
        assert!(lower.contains("\"stream\":false"));
    }

    #[test]
    fn surfaces_api_error_without_leaking_the_key() {
        let (endpoint, server) = one_shot_server(
            "401 Unauthorized",
            r#"{"error":{"message":"invalid api key"}}"#,
        );
        let provider =
            OpenAiCompatibleProvider::new("deepseek", "DeepSeek", endpoint, "sk-private", "m");
        let error = provider.translate_text("hello", "en", "zh").unwrap_err();
        let message = error.to_string();
        assert!(message.contains("401"));
        assert!(message.contains("invalid api key"));
        assert!(!message.contains("sk-private"));
        server.join().unwrap();
    }

    #[test]
    fn missing_key_fails_before_network() {
        let provider = OpenAiCompatibleProvider::deepseek("");
        let error = provider.translate_text("hello", "en", "zh").unwrap_err();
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
    fn presets_match_legacy_service_metadata() {
        let presets = [
            (
                OpenAiCompatibleProvider::groq(""),
                "groq",
                "Groq",
                "https://api.groq.com/openai/v1/chat/completions",
                "llama-3.3-70b-versatile",
            ),
            (
                OpenAiCompatibleProvider::zhipu(""),
                "zhipu",
                "Zhipu (智谱)",
                "https://open.bigmodel.cn/api/paas/v4/chat/completions",
                "glm-4.5-flash",
            ),
            (
                OpenAiCompatibleProvider::kimi(""),
                "kimi",
                "Kimi (Moonshot AI)",
                "https://api.moonshot.cn/v1/chat/completions",
                "kimi-k2-turbo-preview",
            ),
            (
                OpenAiCompatibleProvider::openrouter(""),
                "openrouter",
                "OpenRouter",
                "https://openrouter.ai/api/v1/chat/completions",
                "openrouter/free",
            ),
            (
                OpenAiCompatibleProvider::github_models(""),
                "github",
                "GitHub Models",
                "https://models.github.ai/inference/chat/completions",
                "gpt-4.1",
            ),
        ];
        for (provider, id, name, endpoint, model) in presets {
            assert_eq!(provider.service_id, id);
            assert_eq!(provider.display_name, name);
            assert_eq!(provider.endpoint, endpoint);
            assert_eq!(provider.model, model);
            if id == "openrouter" {
                assert_eq!(
                    provider.extra_headers,
                    [
                        (
                            "HTTP-Referer".to_owned(),
                            "https://github.com/xiaocang/easydict_win32".to_owned()
                        ),
                        ("X-Title".to_owned(), "Easydict for Windows".to_owned()),
                    ]
                );
            } else {
                assert!(provider.extra_headers.is_empty());
            }
            assert!(
                provider
                    .translate_text("hello", "en", "zh")
                    .unwrap_err()
                    .to_string()
                    .contains("API key is not configured")
            );
        }
    }

    #[test]
    fn malformed_or_empty_success_response_is_rejected() {
        let (endpoint, server) = one_shot_server("200 OK", r#"{"choices":[]}"#);
        let provider = OpenAiCompatibleProvider::new("x", "X", endpoint, "k", "m");
        assert!(provider.translate_text("hello", "en", "zh").is_err());
        server.join().unwrap();
    }

    #[test]
    fn streams_deltas_in_order_and_combines_final_text() {
        let (endpoint, server) = one_shot_server(
            "200 OK",
            "data: {\"choices\":[{\"delta\":{\"role\":\"assistant\"}}]}\n\n\
             data: {\"choices\":[{\"delta\":{\"content\":\"你\"}}]}\n\n\
             data: {\"choices\":[{\"delta\":{\"content\":\"好\"}}]}\n\n\
             data: [DONE]\n\n",
        );
        let provider = OpenAiCompatibleProvider::new(
            "deepseek",
            "DeepSeek",
            endpoint,
            "sk-test",
            "deepseek-chat",
        );
        let mut deltas = Vec::new();
        let result = provider
            .translate_stream(&TranslationRequest::new("hello", "en", "zh-CHS"), |delta| {
                deltas.push(delta.to_owned())
            })
            .unwrap();
        assert_eq!(deltas, ["你", "好"]);
        assert_eq!(result.text, "你好");
        let request = server.join().unwrap().to_ascii_lowercase();
        assert!(request.contains("\"stream\":true"));
        assert!(request.contains("accept: text/event-stream"));
    }

    #[test]
    fn stream_api_error_and_empty_stream_are_errors() {
        let (endpoint, server) =
            one_shot_server("401 Unauthorized", r#"{"error":{"message":"bad key"}}"#);
        let provider =
            OpenAiCompatibleProvider::new("deepseek", "DeepSeek", endpoint, "secret", "m");
        let error = provider
            .translate_stream(&TranslationRequest::new("hello", "en", "zh"), |_| {})
            .unwrap_err();
        assert!(error.to_string().contains("401"));
        assert!(error.to_string().contains("bad key"));
        assert!(!error.to_string().contains("secret"));
        server.join().unwrap();
        let (endpoint, server) = one_shot_server("200 OK", "data: [DONE]\n\n");
        let provider = OpenAiCompatibleProvider::new("deepseek", "DeepSeek", endpoint, "k", "m");
        assert!(
            provider
                .translate_stream(&TranslationRequest::new("hello", "en", "zh"), |_| {})
                .is_err()
        );
        server.join().unwrap();
    }
}
