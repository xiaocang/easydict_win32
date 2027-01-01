//! OpenAI-compatible chat-completions provider for DeepSeek, Groq, Zhipu, Kimi,
//! OpenRouter and GitHub Models. Supports complete responses and SSE streaming.

pub mod catalog;
pub mod foundry;
pub mod magpie;
use easydict_core::{
    Language, ProviderError, TranslationProvider, TranslationRequest, TranslationResult,
};
use easydict_http::timing::TimedSend;
use serde::{Deserialize, Serialize};
use std::io::BufRead;
use std::time::Duration;

pub const DEEPSEEK_DEFAULT_ENDPOINT: &str = "https://api.deepseek.com/v1/chat/completions";
pub const DEEPSEEK_DEFAULT_MODEL: &str = "deepseek-chat";
pub const DOUBAO_DEFAULT_ENDPOINT: &str = "https://ark.cn-beijing.volces.com/api/v3/responses";
pub const DOUBAO_DEFAULT_MODEL: &str = "doubao-seed-translation-250915";
pub const OPENAI_DEFAULT_ENDPOINT: &str = "https://api.openai.com/v1/responses";
pub const OPENAI_DEFAULT_MODEL: &str = "gpt-6-luna";
pub const OLLAMA_DEFAULT_ENDPOINT: &str = "http://localhost:11434/v1/chat/completions";
pub const OLLAMA_DEFAULT_MODEL: &str = "llama3.2";
pub const CUSTOM_OPENAI_DEFAULT_MODEL: &str = "gpt-3.5-turbo";
pub const OLLAMA_MIN_OUTPUT_TOKENS: u32 = 2048;
pub const OLLAMA_MAX_OUTPUT_TOKENS: u32 = 16384;

const TRANSLATION_SYSTEM_PROMPT: &str = "You are a translation expert proficient in various languages, focusing solely on translating text without interpretation. You accurately understand the meanings of proper nouns, idioms, metaphors, allusions, and other obscure words in sentences, translating them appropriately based on the context and language environment. The translation should be natural and fluent. Only return the translated text, without including redundant quotes or additional notes.";
const OLLAMA_CONCISE_SYSTEM_PROMPT: &str = "You are a translation engine. Output only the translation of the given text: no explanations, notes, quotation marks or original text. Write entirely in the target language and never keep words from the source language. Translate idioms by meaning, not word for word.";

#[derive(Debug, Clone, PartialEq, Eq)]
pub enum PromptStyle {
    Standard,
    Concise,
    Custom(String),
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum ApiFormat {
    ChatCompletions,
    Responses,
}

impl ApiFormat {
    /// Accept WinUI enum names and their numeric representation in account options.
    pub fn pinned(setting: &str) -> Option<Self> {
        match setting.trim().to_ascii_lowercase().as_str() {
            "chatcompletions" | "1" => Some(Self::ChatCompletions),
            "responses" | "2" => Some(Self::Responses),
            _ => None,
        }
    }

    pub fn resolve(setting: &str, endpoint: &str) -> Self {
        Self::pinned(setting).unwrap_or_else(|| Self::detect_from_endpoint(endpoint))
    }

    pub fn name(self) -> &'static str {
        match self {
            Self::ChatCompletions => "ChatCompletions",
            Self::Responses => "Responses",
        }
    }

    pub fn detect_from_endpoint(endpoint: &str) -> Self {
        let path = endpoint
            .trim()
            .split(['?', '#'])
            .next()
            .unwrap_or_default()
            .trim_end_matches('/')
            .to_ascii_lowercase();
        if path.ends_with("/responses") {
            Self::Responses
        } else {
            Self::ChatCompletions
        }
    }
}

/// Seed Translation supports a narrower set than chat models.
pub fn doubao_supports_language(language: Language) -> bool {
    use Language::*;
    matches!(
        language,
        Auto | SimplifiedChinese
            | TraditionalChinese
            | English
            | Japanese
            | Korean
            | French
            | Spanish
            | Portuguese
            | Italian
            | German
            | Russian
            | Arabic
            | Dutch
            | Polish
            | Turkish
            | Swedish
            | Indonesian
            | Vietnamese
            | Thai
            | Hindi
    )
}

fn doubao_code(code: &str, source: bool) -> Result<&'static str, ProviderError> {
    let language = Language::from_code(code);
    if !doubao_supports_language(language)
        || (language.is_auto()
            && (!source
                || !matches!(
                    code.trim().to_ascii_lowercase().as_str(),
                    "" | "auto" | "automatic"
                )))
    {
        return Err(ProviderError::Upstream(
            "Doubao does not support this language".into(),
        ));
    }
    Ok(if language == Language::TraditionalChinese {
        "zh-Hant"
    } else {
        language.code()
    })
}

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

/// Legacy Ollama's smaller local-LLM language set. Auto is accepted for source detection.
pub fn ollama_supports_language(language: Language) -> bool {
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
            | Language::German
            | Language::Russian
            | Language::Italian
            | Language::Portuguese
            | Language::Dutch
            | Language::Polish
            | Language::Vietnamese
            | Language::Thai
            | Language::Arabic
            | Language::Turkish
            | Language::Indonesian
    )
}

pub struct OpenAiCompatibleProvider {
    client: reqwest::blocking::Client,
    service_id: String,
    display_name: String,
    endpoint: String,
    api_key: String,
    model: String,
    temperature: f64,
    extra_headers: Vec<(String, String)>,
    requires_api_key: bool,
    prompt_style: PromptStyle,
    ollama_output_limit: bool,
    api_format: ApiFormat,
    official_openai: bool,
}

impl OpenAiCompatibleProvider {
    pub fn new(
        service_id: impl Into<String>,
        display_name: impl Into<String>,
        endpoint: impl Into<String>,
        api_key: impl Into<String>,
        model: impl Into<String>,
    ) -> Self {
        // The desktop constructs providers per query. Share the transport and its
        // connection pool, keeping authorization and custom headers on each request.
        static CLIENT: std::sync::OnceLock<reqwest::blocking::Client> = std::sync::OnceLock::new();
        let client = CLIENT
            .get_or_init(|| {
                easydict_http::blocking()
                    .timeout(Duration::from_secs(60))
                    .connect_timeout(Duration::from_secs(10))
                    .build()
                    .expect("static HTTP client configuration")
            })
            .clone();
        Self {
            client,
            service_id: service_id.into(),
            display_name: display_name.into(),
            endpoint: endpoint.into(),
            api_key: api_key.into(),
            model: model.into(),
            temperature: 0.3,
            extra_headers: Vec::new(),
            requires_api_key: true,
            prompt_style: PromptStyle::Standard,
            ollama_output_limit: false,
            api_format: ApiFormat::ChatCompletions,
            official_openai: false,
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

    pub fn ollama() -> Self {
        let mut provider = Self::new(
            "ollama",
            "Ollama",
            OLLAMA_DEFAULT_ENDPOINT,
            "",
            OLLAMA_DEFAULT_MODEL,
        );
        provider.requires_api_key = false;
        provider.ollama_output_limit = true;
        provider
    }

    pub fn openai(api_key: impl Into<String>) -> Self {
        let mut provider = Self::new(
            "openai",
            "OpenAI",
            OPENAI_DEFAULT_ENDPOINT,
            api_key,
            OPENAI_DEFAULT_MODEL,
        );
        provider.api_format = ApiFormat::Responses;
        provider.official_openai = true;
        provider
    }

    pub fn doubao(api_key: impl Into<String>) -> Self {
        Self::new(
            "doubao",
            "Doubao",
            DOUBAO_DEFAULT_ENDPOINT,
            api_key,
            DOUBAO_DEFAULT_MODEL,
        )
        .with_api_format(ApiFormat::Responses)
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

    pub fn orcarouter(api_key: impl Into<String>) -> Self {
        Self::new(
            "orcarouter",
            "OrcaRouter",
            "https://api.orcarouter.ai/v1/chat/completions",
            api_key,
            "orcarouter/free",
        )
        .with_extra_header("HTTP-Referer", "https://github.com/xiaocang/easydict_win32")
        .with_extra_header("X-Title", "Easydict for Windows")
    }

    pub fn with_model(mut self, model: impl Into<String>) -> Self {
        self.model = model.into();
        self
    }

    pub fn with_endpoint(mut self, endpoint: impl Into<String>) -> Self {
        let endpoint = endpoint.into();
        let trimmed = endpoint.trim();
        if !trimmed.is_empty() {
            self.endpoint = trimmed.to_owned();
        }
        self
    }

    pub fn with_prompt_style(mut self, prompt_style: PromptStyle) -> Self {
        self.prompt_style = prompt_style;
        self
    }

    pub fn with_optional_api_key(mut self) -> Self {
        self.requires_api_key = false;
        self
    }

    pub fn with_api_format(mut self, api_format: ApiFormat) -> Self {
        self.api_format = api_format;
        self
    }

    pub fn with_temperature(mut self, temperature: f64) -> Self {
        self.temperature = temperature.clamp(0.0, 2.0);
        self
    }

    fn with_extra_header(mut self, name: impl Into<String>, value: impl Into<String>) -> Self {
        self.extra_headers.push((name.into(), value.into()));
        self
    }

    fn chat_request(&self) -> reqwest::blocking::RequestBuilder {
        let mut request = self.client.post(&self.endpoint);
        if !self.api_key.trim().is_empty() {
            request = request.bearer_auth(&self.api_key);
        }
        for (name, value) in &self.extra_headers {
            request = request.header(name.as_str(), value.as_str());
        }
        request
    }

    fn system_prompt(&self, request: &TranslationRequest) -> String {
        if let Some(p) = &request.document {
            return p.system.clone();
        }
        if let Some(revision) = &request.revision {
            return revision.system(&language_display_name(&request.to));
        }
        if let Some(explain) = request.grammar {
            return easydict_core::grammar::system(explain);
        }
        match &self.prompt_style {
            PromptStyle::Standard => TRANSLATION_SYSTEM_PROMPT.to_owned(),
            PromptStyle::Concise => OLLAMA_CONCISE_SYSTEM_PROMPT.to_owned(),
            PromptStyle::Custom(prompt) if !prompt.trim().is_empty() => {
                let source = if is_auto_language(&request.from) {
                    "the detected language".to_owned()
                } else {
                    language_display_name(&request.from)
                };
                let target = language_display_name(&request.to);
                prompt
                    .trim()
                    .replace("{from}", &source)
                    .replace("{to}", &target)
            }
            PromptStyle::Custom(_) => TRANSLATION_SYSTEM_PROMPT.to_owned(),
        }
    }

    fn user_prompt(&self, request: &TranslationRequest) -> String {
        if request.document.is_some() {
            return request.text.clone();
        }
        if let Some(revision) = &request.revision {
            return revision.user(request);
        }
        if request.grammar.is_some() {
            return easydict_core::grammar::user(request);
        }
        let source = if is_auto_language(&request.from) {
            "the detected language".to_owned()
        } else {
            language_display_name(&request.from)
        };
        let target = language_display_name(&request.to);
        format!(
            "Translate the following {source} text into {target} text: \"\"\"{}\"\"\"",
            request.text
        )
    }

    fn max_output_tokens(&self, request: &TranslationRequest) -> Option<u32> {
        if !self.ollama_output_limit {
            return None;
        }
        let input_length = request.text.encode_utf16().count()
            + request
                .revision
                .as_ref()
                .map_or(0, |r| r.translation.encode_utf16().count());
        Some(input_length.saturating_mul(4).clamp(
            OLLAMA_MIN_OUTPUT_TOKENS as usize,
            OLLAMA_MAX_OUTPUT_TOKENS as usize,
        ) as u32)
    }

    fn effective_temperature(&self) -> f64 {
        if self.official_openai && is_legacy_gpt5_reasoning_model(&self.model) {
            1.0
        } else {
            self.temperature
        }
    }

    fn translate_responses_stream(
        &self,
        request: &TranslationRequest,
        on_delta: impl FnMut(&str),
    ) -> Result<TranslationResult, ProviderError> {
        if self.requires_api_key && self.api_key.trim().is_empty() {
            return Err(ProviderError::Upstream(format!(
                "{} API key is not configured",
                self.display_name
            )));
        }
        if request.text.trim().is_empty() {
            return Err(ProviderError::Upstream("empty source text".into()));
        }
        // Seed Translation takes the unmodified source and language codes instead of prompts.
        if self.service_id == "doubao" {
            if request.grammar.is_some() {
                return Err(ProviderError::Upstream(
                    "Doubao translation does not support grammar correction".into(),
                ));
            }
            let from = doubao_code(&request.from, true)?;
            let to = doubao_code(&request.to, false)?;
            let body = serde_json::json!({
                "model":self.model, "stream":true,
                "input":[{"role":"user","content":[{"type":"input_text","text":request.text,
                "translation_options":{"source_language":from,"target_language":to}}]}]
            });
            return self.send_responses(request, &body, on_delta);
        }
        let system_prompt = self.system_prompt(request);
        let user_prompt = self.user_prompt(request);
        let reasoning = self
            .official_openai
            .then(|| responses_reasoning_effort(&self.model))
            .flatten()
            .map(|effort| ResponsesReasoning { effort });
        let body = ResponsesRequest {
            model: &self.model,
            instructions: &system_prompt,
            input: &user_prompt,
            temperature: self.effective_temperature(),
            stream: true,
            store: false,
            max_output_tokens: self.max_output_tokens(request),
            reasoning,
        };
        self.send_responses(request, &body, on_delta)
    }

    fn send_responses(
        &self,
        request: &TranslationRequest,
        body: &impl Serialize,
        mut on_delta: impl FnMut(&str),
    ) -> Result<TranslationResult, ProviderError> {
        let response = self
            .chat_request()
            .header("Accept", "text/event-stream")
            .header("Content-Type", "application/json")
            .json(&body)
            .send_timed()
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
        let mut current_event: Option<String> = None;
        let mut accumulated = String::new();
        for line in reader.lines() {
            let line = line.map_err(|error| ProviderError::Network(error.to_string()))?;
            let line = line.trim_end_matches('\r');
            if line.is_empty() {
                current_event = None;
                continue;
            }
            if let Some(event) = line.strip_prefix("event:") {
                current_event = Some(event.trim().to_owned());
                continue;
            }
            let Some(data) = line.strip_prefix("data:") else {
                continue;
            };
            let data = data.trim();
            if data == "[DONE]" {
                break;
            }
            let Ok(value) = serde_json::from_str::<serde_json::Value>(data) else {
                continue;
            };
            let event_type = value
                .get("type")
                .and_then(serde_json::Value::as_str)
                .or(current_event.as_deref());
            if event_type == Some("error") || event_type == Some("response.failed") {
                let message = value
                    .get("message")
                    .and_then(serde_json::Value::as_str)
                    .or_else(|| {
                        value
                            .pointer("/error/message")
                            .and_then(serde_json::Value::as_str)
                    })
                    .unwrap_or("Responses API stream error");
                return Err(ProviderError::Upstream(format!(
                    "{} stream error: {message}",
                    self.display_name
                )));
            }
            let is_delta = event_type == Some("response.output_text.delta");
            if !is_delta {
                continue;
            }
            if let Some(delta) = value.get("delta").and_then(serde_json::Value::as_str) {
                if !delta.is_empty() {
                    accumulated.push_str(delta);
                    on_delta(delta);
                }
            }
        }
        let mut text = accumulated.trim();
        if self.service_id == "doubao" {
            for quote in ['"', '\''] {
                if let Some(inner) = text.strip_prefix(quote).and_then(|s| s.strip_suffix(quote)) {
                    text = inner.trim();
                }
            }
        }
        let text = text.to_owned();
        if text.is_empty() {
            return Err(ProviderError::Upstream(format!(
                "{} Responses API returned no content",
                self.display_name
            )));
        }
        Ok(TranslationResult {
            explanation: None,
            dictionary: None,
            service: self.display_name.clone(),
            text,
            from: request.from.clone(),
            to: request.to.clone(),
        }
        .finish_query(request))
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
        if self.api_format == ApiFormat::Responses {
            return self.translate_responses_stream(request, on_delta);
        }
        if self.requires_api_key && self.api_key.trim().is_empty() {
            return Err(ProviderError::Upstream(format!(
                "{} API key is not configured",
                self.display_name
            )));
        }
        let body = self.chat_body(request, true)?;
        let response = self
            .chat_request()
            .header("Accept", "text/event-stream")
            .header("Content-Type", "application/json")
            .json(&body)
            .send_timed()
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
            if self.consume_chat_line(&line, &mut accumulated, &mut on_delta)? {
                break;
            }
        }
        self.finish_chat(request, accumulated)
    }

    fn chat_body<'a>(
        &'a self,
        request: &TranslationRequest,
        stream: bool,
    ) -> Result<ChatRequest<'a>, ProviderError> {
        let text = request.text.trim();
        if text.is_empty() {
            return Err(ProviderError::Upstream("empty source text".into()));
        }
        let max_tokens = self.max_output_tokens(request);
        Ok(ChatRequest {
            model: &self.model,
            messages: vec![
                Message {
                    role: "system",
                    content: self.system_prompt(request),
                },
                Message {
                    role: "user",
                    content: self.user_prompt(request),
                },
            ],
            temperature: self.effective_temperature(),
            stream,
            max_tokens,
        })
    }

    fn consume_chat_line(
        &self,
        line: &str,
        accumulated: &mut String,
        on_delta: &mut impl FnMut(&str),
    ) -> Result<bool, ProviderError> {
        let Some(data) = line.strip_prefix("data:") else {
            return Ok(false);
        };
        let data = data.trim();
        if data.is_empty() {
            return Ok(false);
        }
        if data == "[DONE]" {
            return Ok(true);
        }
        let value: serde_json::Value = serde_json::from_str(data)
            .map_err(|e| ProviderError::Upstream(format!("invalid streaming JSON chunk: {e}")))?;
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
        Ok(false)
    }

    fn finish_chat(
        &self,
        request: &TranslationRequest,
        accumulated: String,
    ) -> Result<TranslationResult, ProviderError> {
        let text = accumulated.trim().to_owned();
        if text.is_empty() {
            return Err(ProviderError::Upstream(format!(
                "{} streaming returned no content",
                self.display_name
            )));
        }
        Ok(TranslationResult {
            explanation: None,
            dictionary: None,
            service: self.display_name.clone(),
            text,
            from: request.from.clone(),
            to: request.to.clone(),
        }
        .finish_query(request))
    }
}

#[derive(Serialize)]
struct ChatRequest<'a> {
    model: &'a str,
    messages: Vec<Message<'a>>,
    temperature: f64,
    stream: bool,
    #[serde(skip_serializing_if = "Option::is_none")]
    max_tokens: Option<u32>,
}

#[derive(Serialize)]
struct ResponsesRequest<'a> {
    model: &'a str,
    instructions: &'a str,
    input: &'a str,
    temperature: f64,
    stream: bool,
    store: bool,
    #[serde(skip_serializing_if = "Option::is_none")]
    max_output_tokens: Option<u32>,
    #[serde(skip_serializing_if = "Option::is_none")]
    reasoning: Option<ResponsesReasoning<'a>>,
}

#[derive(Serialize)]
struct ResponsesReasoning<'a> {
    effort: &'a str,
}

#[derive(Serialize)]
struct Message<'a> {
    role: &'a str,
    content: String,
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
        if self.api_format == ApiFormat::Responses {
            return self.translate_responses_stream(request, |_| {});
        }
        if self.requires_api_key && self.api_key.trim().is_empty() {
            return Err(ProviderError::Upstream(format!(
                "{} API key is not configured",
                self.display_name
            )));
        }
        let body = self.chat_body(request, false)?;
        let response = self
            .chat_request()
            .header("Content-Type", "application/json")
            .json(&body)
            .send_timed()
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
            explanation: None,
            dictionary: None,
            service: self.display_name.clone(),
            text,
            from: request.from.clone(),
            to: request.to.clone(),
        }
        .finish_query(request))
    }
}

fn network_error(error: reqwest::Error) -> ProviderError {
    if error.is_timeout() || error.is_connect() || error.is_request() {
        ProviderError::Network(error.to_string())
    } else {
        ProviderError::Upstream(error.to_string())
    }
}

fn is_auto_language(code: &str) -> bool {
    matches!(
        code.trim().to_ascii_lowercase().as_str(),
        "" | "auto" | "automatic"
    )
}

fn language_display_name(code: &str) -> String {
    let language = Language::from_code(code);
    if language.is_auto() {
        code.trim().to_owned()
    } else {
        language.display_name().to_owned()
    }
}

pub fn responses_reasoning_effort(model: &str) -> Option<&'static str> {
    if supports_none_reasoning_effort(model) {
        Some("none")
    } else if is_legacy_gpt5_reasoning_model(model) {
        Some("minimal")
    } else {
        None
    }
}

fn supports_none_reasoning_effort(model: &str) -> bool {
    let normalized = model.trim().to_ascii_lowercase();
    let Some(suffix) = normalized.strip_prefix("gpt-") else {
        return false;
    };
    let major_length = suffix
        .bytes()
        .take_while(|byte| byte.is_ascii_digit())
        .count();
    if major_length == 0 {
        return false;
    }
    let Ok(major) = suffix[..major_length].parse::<u32>() else {
        return false;
    };
    let rest = &suffix[major_length..];
    if rest.starts_with("-pro") {
        return false;
    }
    if major > 5 {
        return true;
    }
    if major != 5 || !rest.starts_with('.') {
        return false;
    }
    let minor_suffix = &rest[1..];
    let minor_length = minor_suffix
        .bytes()
        .take_while(|byte| byte.is_ascii_digit())
        .count();
    if minor_length == 0 {
        return false;
    }
    let Ok(minor) = minor_suffix[..minor_length].parse::<u32>() else {
        return false;
    };
    minor >= 1 && !minor_suffix[minor_length..].starts_with("-pro")
}

fn is_legacy_gpt5_reasoning_model(model: &str) -> bool {
    let normalized = model.trim().to_ascii_lowercase();
    normalized == "gpt-5"
        || normalized.starts_with("gpt-5-2025-")
        || normalized == "gpt-5-mini"
        || normalized.starts_with("gpt-5-mini-")
        || normalized == "gpt-5-nano"
        || normalized.starts_with("gpt-5-nano-")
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
    fn foundry_corrects_grammar_without_credentials() {
        let (url, server) = one_shot_server(
            "200 OK",
            "data: {\"choices\":[{\"delta\":{\"content\":\"I am.\\n---\\nUse am.\"}}]}\n\ndata: [DONE]\n\n",
        );
        let mut request = TranslationRequest::new("I is.", "en", "en");
        request.grammar = Some(true);
        let result = foundry::translate(&url, "fixture", &request, |_| {}, &|| false).unwrap();
        let sent = server.join().unwrap();
        assert!(!sent.to_lowercase().contains("authorization:"));
        assert!(sent.contains("Correct the grammar"));
        assert_eq!(result.text, "I am.");
        assert_eq!(result.explanation.as_deref(), Some("Use am."));
    }

    #[test]
    fn magpie_policy_and_discovery() {
        use magpie::Gateway;
        for address in ["http://localhost:3425", "http://127.3.2.1", "http://[::1]"] {
            assert!(
                Gateway {
                    endpoint: address.into(),
                    ..Default::default()
                }
                .validate()
                .is_ok()
            );
        }
        let mut gateway = Gateway {
            endpoint: "https://example.invalid".into(),
            key: "private".into(),
            ..Default::default()
        };
        assert!(gateway.validate().is_err());
        gateway.remote = true;
        assert!(gateway.validate().is_ok());
        for address in [
            "http://example.invalid",
            "https://name@example.invalid",
            "ftp://localhost",
            "https://localhost/?key=x",
        ] {
            gateway.endpoint = address.into();
            assert!(gateway.validate().is_err());
        }
        gateway.endpoint = "https://example.invalid".into();
        for key in ["", "magpie-easydict"] {
            gateway.key = key.into();
            assert!(gateway.validate().is_err());
        }
        let (endpoint, server) = one_shot_server("200 OK", r#"{"name":"other"}"#);
        gateway.endpoint = endpoint;
        gateway.key = "private".into();
        assert!(
            gateway
                .discover(&Default::default())
                .unwrap_err()
                .contains("标识")
        );
        let hello = server.join().unwrap().to_lowercase();
        assert!(hello.starts_with("get /api/hello "));
        assert!(!hello.contains("authorization"));
    }

    #[test]
    fn magpie_identifies_before_reading_models() {
        let listener = TcpListener::bind("127.0.0.1:0").unwrap();
        let gateway = magpie::Gateway {
            endpoint: format!("http://{}", listener.local_addr().unwrap()),
            ..Default::default()
        };
        let server = std::thread::spawn(move || {
            for (path, body) in [
                ("/api/hello", r#"{"name":"Magpie"}"#),
                (
                    "/v1/models",
                    r#"{"data":[{"id":"one"},{"id":" one "},{"id":""},{"id":"two"}]}"#,
                ),
            ] {
                let (mut stream, _) = listener.accept().unwrap();
                let mut lines = std::io::BufReader::new(&stream)
                    .lines()
                    .map(|s| s.unwrap().to_ascii_lowercase());
                assert_eq!(lines.next().unwrap(), format!("get {path} http/1.1"));
                let headers = lines.take_while(|s| !s.is_empty()).collect::<Vec<_>>();
                assert_eq!(
                    headers.contains(&"authorization: bearer magpie-easydict".to_string()),
                    path == "/v1/models"
                );
                write!(
                    stream,
                    "HTTP/1.1 200 OK\r\nContent-Length: {}\r\nConnection: close\r\n\r\n{body}",
                    body.len()
                )
                .unwrap();
            }
        });
        assert_eq!(
            gateway.discover(&Default::default()).unwrap(),
            ["one", "two"]
        );
        server.join().unwrap();
    }

    #[test]
    fn pool_reuses_connection_without_reusing_authorization() {
        let listener = TcpListener::bind("127.0.0.1:0").unwrap();
        let url = format!("http://{}/v1/responses", listener.local_addr().unwrap());
        let server = std::thread::spawn(move || {
            let (socket, _) = listener.accept().unwrap();
            socket
                .set_read_timeout(Some(Duration::from_secs(5)))
                .unwrap();
            let mut reader = std::io::BufReader::new(socket);
            for expected in ["first-key", "second-key"] {
                let mut length = 0;
                let mut keys = Vec::new();
                for line in reader.by_ref().lines() {
                    let line = line.unwrap().to_lowercase();
                    if line.is_empty() {
                        break;
                    }
                    if let Some(n) = line.strip_prefix("content-length: ") {
                        length = n.parse::<usize>().unwrap();
                    }
                    if let Some(value) = line.strip_prefix("authorization: bearer ") {
                        keys.push(value.to_owned());
                    }
                }
                assert_eq!(keys, [expected]);
                assert!(length > 0);
                reader.read_exact(&mut vec![0; length]).unwrap();
                let body = "data: {\"type\":\"response.output_text.delta\",\"delta\":\"ok\"}\n\n";
                write!(reader.get_mut(),"HTTP/1.1 200 OK\r\nContent-Length: {}\r\nContent-Type: text/event-stream\r\n\r\n{}",body.len(),body).unwrap();
            }
        });
        for key in ["first-key", "second-key"] {
            let p = OpenAiCompatibleProvider::doubao(key).with_endpoint(&url);
            assert_eq!(
                p.translate(&TranslationRequest::new("hello", "auto", "zh"))
                    .unwrap()
                    .text,
                "ok"
            );
        }
        server.join().unwrap();
    }

    #[test]
    fn doubao_sends_translation_options_and_combines_only_text_deltas() {
        let (url, server) = one_shot_server(
            "200 OK",
            "event: response.output_text.delta\ndata: {\"delta\":\"'測\"}\n\nevent: response.completed\ndata: {\"delta\":\"ignore\"}\n\ndata: {\"type\":\"response.output_text.delta\",\"delta\":\"試'\"}\n\n",
        );
        let provider = OpenAiCompatibleProvider::doubao("local-test")
            .with_model("seed-test")
            .with_endpoint(url);
        let mut partial = String::new();
        let result = provider
            .translate_stream(
                &TranslationRequest::new("first\nsecond", "auto", "zh-tw"),
                |s| partial.push_str(s),
            )
            .unwrap();
        assert_eq!(partial, "'測試'");
        assert_eq!(result.text, "測試");
        assert_eq!(result.to, "zh-tw");
        let raw = server.join().unwrap();
        assert!(
            raw.to_lowercase()
                .contains("authorization: bearer local-test")
        );
        let payload: serde_json::Value =
            serde_json::from_str(raw.split_once("\r\n\r\n").unwrap().1).unwrap();
        assert_eq!(
            payload,
            serde_json::json!({"model":"seed-test","stream":true,"input":[{"role":"user","content":[{"type":"input_text","text":"first\nsecond","translation_options":{"source_language":"auto","target_language":"zh-Hant"}}]}]})
        );
    }

    #[test]
    fn doubao_validates_language_and_query_before_connecting() {
        assert_eq!(
            Language::ALL
                .iter()
                .filter(|l| doubao_supports_language(**l))
                .count(),
            21
        );
        assert_eq!(doubao_code("zh-tw", true).unwrap(), "zh-Hant");
        assert_eq!(doubao_code("zh", false).unwrap(), "zh");
        let provider = OpenAiCompatibleProvider::doubao("test").with_endpoint("http://127.0.0.1:1");
        for (from, to, grammar) in [
            ("auto", "auto", None),
            ("fa", "en", None),
            ("en", "en", Some(false)),
        ] {
            let mut request = TranslationRequest::new("sample", from, to);
            request.grammar = grammar;
            assert!(matches!(
                provider.translate(&request),
                Err(ProviderError::Upstream(_))
            ));
        }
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
        assert!(lower.contains("\"stream\":false"));
        let body = request.split("\r\n\r\n").nth(1).unwrap();
        let payload: serde_json::Value = serde_json::from_str(body).unwrap();
        assert_eq!(payload["messages"][0]["content"], TRANSLATION_SYSTEM_PROMPT);
        assert_eq!(
            payload["messages"][1]["content"],
            "Translate the following English text into Chinese (Simplified) text: \"\"\"hello\"\"\""
        );
        assert!(payload.get("max_tokens").is_none());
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
    fn optional_key_provider_omits_auth_when_empty_and_sends_it_when_configured() {
        let (endpoint, server) = one_shot_server(
            "200 OK",
            r#"{"choices":[{"message":{"role":"assistant","content":"你好"}}]}"#,
        );
        let provider = OpenAiCompatibleProvider::new(
            "custom-openai",
            "Custom OpenAI",
            "http://placeholder.invalid",
            "",
            "gpt-3.5-turbo",
        )
        .with_endpoint(endpoint)
        .with_optional_api_key();
        assert_eq!(
            provider.translate_text("hello", "en", "zh").unwrap().text,
            "你好"
        );
        let request = server.join().unwrap();
        assert!(!request.to_ascii_lowercase().contains("authorization:"));

        let (endpoint, server) = one_shot_server(
            "200 OK",
            r#"{"choices":[{"message":{"role":"assistant","content":"你好"}}]}"#,
        );
        let provider = OpenAiCompatibleProvider::new(
            "custom-openai",
            "Custom OpenAI",
            "http://placeholder.invalid",
            "custom-secret",
            "gpt-3.5-turbo",
        )
        .with_endpoint(endpoint)
        .with_optional_api_key();
        provider.translate_text("hello", "en", "zh").unwrap();
        let request = server.join().unwrap().to_ascii_lowercase();
        assert!(request.contains("authorization: bearer custom-secret"));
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
    fn detects_responses_format_from_endpoint_suffix() {
        let endpoint = "https://test.invalid/v1/responses";
        for setting in ["Auto", "", "unknown", "0"] {
            assert_eq!(ApiFormat::resolve(setting, endpoint), ApiFormat::Responses);
        }
        for setting in [" ChatCompletions ", "chatcompletions", "1"] {
            assert_eq!(
                ApiFormat::resolve(setting, endpoint),
                ApiFormat::ChatCompletions
            );
        }
        for setting in ["RESPONSES", "2"] {
            assert_eq!(
                ApiFormat::resolve(setting, "https://test.invalid/proxy"),
                ApiFormat::Responses
            );
        }
        assert_eq!(
            ApiFormat::detect_from_endpoint("https://api.openai.com/v1/responses"),
            ApiFormat::Responses
        );
        assert_eq!(
            ApiFormat::detect_from_endpoint("https://gateway.example/v1/responses/?api-version=1"),
            ApiFormat::Responses
        );
        assert_eq!(
            ApiFormat::detect_from_endpoint("https://gateway.example/v1/chat/completions"),
            ApiFormat::ChatCompletions
        );
    }

    #[test]
    fn official_openai_model_compatibility_matches_legacy_rules() {
        assert_eq!(responses_reasoning_effort("gpt-6-luna"), Some("none"));
        assert_eq!(responses_reasoning_effort("gpt-5.1"), Some("none"));
        assert_eq!(responses_reasoning_effort("gpt-5-pro"), None);
        assert_eq!(responses_reasoning_effort("gpt-5"), Some("minimal"));
        assert_eq!(responses_reasoning_effort("gpt-5-mini"), Some("minimal"));
        assert_eq!(responses_reasoning_effort("other-model"), None);

        let official = OpenAiCompatibleProvider::openai("key");
        assert_eq!(official.api_format, ApiFormat::Responses);
        assert_eq!(official.effective_temperature(), 0.3);
        let legacy = official.with_model("gpt-5");
        assert_eq!(legacy.effective_temperature(), 1.0);
        let custom = OpenAiCompatibleProvider::new(
            "custom-openai",
            "Custom OpenAI",
            "http://placeholder.invalid",
            "",
            "gpt-5",
        )
        .with_optional_api_key()
        .with_api_format(ApiFormat::Responses);
        assert_eq!(custom.effective_temperature(), 0.3);
    }

    #[test]
    fn correction_overrides_translation_style_in_responses() {
        let (url, server) = one_shot_server(
            "200 OK",
            "data: {\"type\":\"response.output_text.delta\",\"delta\":\"I am.\\n---\\nunwanted\"}\n\ndata: [DONE]\n\n",
        );
        let mut request = TranslationRequest::new("I is.", "en", "en");
        request.grammar = Some(false);
        let result = OpenAiCompatibleProvider::openai("fake")
            .with_endpoint(url)
            .with_prompt_style(PromptStyle::Custom("translate-me".into()))
            .translate_stream(&request, |_| {})
            .unwrap();
        assert_eq!(result.text, "I am.");
        assert!(result.explanation.is_none());
        let sent = server.join().unwrap();
        assert!(sent.contains("Correct the grammar"));
        assert!(!sent.contains("translate-me"));
        assert!(sent.contains("Output only the corrected text"));
    }

    #[test]
    fn context_revision_uses_the_configured_stream_and_separates_user_data() {
        for responses in [false, true] {
            let msg = if responses {
                r#"{"type":"response.output_text.delta","delta":"河岸"}"#
            } else {
                r#"{"choices":[{"delta":{"content":"河岸"}}]}"#
            };
            let (endpoint, server) =
                one_shot_server("200 OK", &format!("data: {msg}\n\ndata: [DONE]\n\n"));
            let provider = OpenAiCompatibleProvider::openai("test")
                .with_endpoint(endpoint)
                .with_api_format(if responses {
                    ApiFormat::Responses
                } else {
                    ApiFormat::ChatCompletions
                });
            let mut req = TranslationRequest::new("bank", "auto", "zh");
            req.revision = Some(std::sync::Arc::new(easydict_core::refinement::Revision {
                translation: "银行".into(),
                context: "river".into(),
                edit: easydict_core::refinement::Edit::Context,
            }));
            let answer = provider.translate_stream(&req, |_| {}).unwrap();
            assert_eq!(answer.text, "河岸");
            let sent = server.join().unwrap();
            let payload: serde_json::Value =
                serde_json::from_str(sent.split_once("\r\n\r\n").unwrap().1).unwrap();
            let (system, user) = if responses {
                (&payload["instructions"], &payload["input"])
            } else {
                (
                    &payload["messages"][0]["content"],
                    &payload["messages"][1]["content"],
                )
            };
            assert!(system.as_str().unwrap().contains("Revise the translation"));
            assert!(!system.as_str().unwrap().contains("river"));
            let data: serde_json::Value = serde_json::from_str(user.as_str().unwrap()).unwrap();
            assert_eq!(data["SourceText"], "bank");
            assert_eq!(data["TranslatedText"], "银行");
            assert_eq!(data["Context"], "river");
        }
    }
    #[test]
    fn official_openai_streams_responses_sse_and_sends_responses_body() {
        let (endpoint, server) = one_shot_server(
            "200 OK",
            "event: response.output_text.delta\n\
             data: {\"type\":\"response.output_text.delta\",\"delta\":\"你\"}\n\n\
             data: {\"type\":\"response.output_text.delta\",\"delta\":\"好\"}\n\n\
             data: [DONE]\n\n",
        );
        let provider = OpenAiCompatibleProvider::openai("sk-openai-test").with_endpoint(endpoint);
        let mut deltas = Vec::new();
        let result = provider
            .translate_stream(&TranslationRequest::new("hello", "en", "zh"), |delta| {
                deltas.push(delta.to_owned())
            })
            .unwrap();
        assert_eq!(deltas, ["你", "好"]);
        assert_eq!(result.service, "OpenAI");
        assert_eq!(result.text, "你好");
        let request = server.join().unwrap();
        let lower = request.to_ascii_lowercase();
        assert!(lower.contains("authorization: bearer sk-openai-test"));
        assert!(lower.contains("accept: text/event-stream"));
        let body = request.split("\r\n\r\n").nth(1).unwrap();
        let payload: serde_json::Value = serde_json::from_str(body).unwrap();
        assert_eq!(payload["model"], "gpt-6-luna");
        assert_eq!(payload["instructions"], TRANSLATION_SYSTEM_PROMPT);
        assert_eq!(
            payload["input"],
            "Translate the following English text into Chinese (Simplified) text: \"\"\"hello\"\"\""
        );
        assert_eq!(payload["stream"], true);
        assert_eq!(payload["store"], false);
        assert_eq!(payload["reasoning"]["effort"], "none");
        assert!(payload.get("max_output_tokens").is_none());
    }

    #[test]
    fn custom_responses_endpoint_omits_reasoning_and_auth_when_unkeyed() {
        let (endpoint, server) = one_shot_server(
            "200 OK",
            "data: {\"type\":\"response.output_text.delta\",\"delta\":\"你好\"}\n\n\
             data: [DONE]\n\n",
        );
        let provider = OpenAiCompatibleProvider::new(
            "custom-openai",
            "Custom OpenAI",
            "http://placeholder.invalid",
            "",
            "custom-model",
        )
        .with_endpoint(endpoint)
        .with_optional_api_key()
        .with_api_format(ApiFormat::Responses);
        let result = provider
            .translate(&TranslationRequest::new("hello", "en", "zh"))
            .unwrap();
        assert_eq!(result.service, "Custom OpenAI");
        assert_eq!(result.text, "你好");
        let request = server.join().unwrap();
        assert!(!request.to_ascii_lowercase().contains("authorization:"));
        let body = request.split("\r\n\r\n").nth(1).unwrap();
        let payload: serde_json::Value = serde_json::from_str(body).unwrap();
        assert_eq!(payload["model"], "custom-model");
        assert_eq!(payload["stream"], true);
        assert!(payload.get("reasoning").is_none());
    }

    #[test]
    fn ollama_is_keyless_with_concise_prompt_and_legacy_token_limit() {
        let (endpoint, server) = one_shot_server(
            "200 OK",
            r#"{"choices":[{"message":{"role":"assistant","content":"你好"}}]}"#,
        );
        let provider = OpenAiCompatibleProvider::ollama()
            .with_endpoint(endpoint)
            .with_model("qwen3:8b")
            .with_prompt_style(PromptStyle::Concise);
        let result = provider.translate_text("hello", "en", "zh-CHS").unwrap();
        assert_eq!(result.service, "Ollama");
        assert_eq!(result.text, "你好");
        let request = server.join().unwrap();
        let lower = request.to_ascii_lowercase();
        assert!(!lower.contains("authorization:"));
        let body = request.split("\r\n\r\n").nth(1).unwrap();
        let payload: serde_json::Value = serde_json::from_str(body).unwrap();
        assert_eq!(payload["model"], "qwen3:8b");
        assert_eq!(
            payload["max_tokens"].as_u64(),
            Some(OLLAMA_MIN_OUTPUT_TOKENS as u64)
        );
        assert_eq!(
            payload["messages"][0]["content"],
            OLLAMA_CONCISE_SYSTEM_PROMPT
        );
        assert_eq!(
            payload["messages"][1]["content"],
            "Translate the following English text into Chinese (Simplified) text: \"\"\"hello\"\"\""
        );

        let provider = OpenAiCompatibleProvider::ollama();
        assert_eq!(
            provider.max_output_tokens(&TranslationRequest::new("a".repeat(5000), "en", "zh")),
            Some(OLLAMA_MAX_OUTPUT_TOKENS)
        );
        assert_eq!(
            provider.max_output_tokens(&TranslationRequest::new("hello", "en", "zh")),
            Some(OLLAMA_MIN_OUTPUT_TOKENS)
        );
    }

    #[test]
    fn ollama_custom_prompt_substitutes_language_names_and_blank_falls_back() {
        let request = TranslationRequest::new("hello", "en", "zh");
        let custom = OpenAiCompatibleProvider::ollama()
            .with_prompt_style(PromptStyle::Custom("Translate {from} into {to}".into()));
        assert_eq!(
            custom.system_prompt(&request),
            "Translate English into Chinese (Simplified)"
        );
        let auto = OpenAiCompatibleProvider::ollama().with_prompt_style(PromptStyle::Custom(
            "Source is {from}; target is {to}".into(),
        ));
        assert_eq!(
            auto.system_prompt(&TranslationRequest::new("hello", "auto", "zh")),
            "Source is the detected language; target is Chinese (Simplified)"
        );
        let blank =
            OpenAiCompatibleProvider::ollama().with_prompt_style(PromptStyle::Custom(" ".into()));
        assert_eq!(blank.system_prompt(&request), TRANSLATION_SYSTEM_PROMPT);
        assert!(ollama_supports_language(Language::English));
        assert!(ollama_supports_language(Language::Auto));
        assert!(!ollama_supports_language(Language::Hindi));
        assert!(!ollama_supports_language(Language::ClassicalChinese));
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
            (
                OpenAiCompatibleProvider::orcarouter(""),
                "orcarouter",
                "OrcaRouter",
                "https://api.orcarouter.ai/v1/chat/completions",
                "orcarouter/free",
            ),
        ];
        for (provider, id, name, endpoint, model) in presets {
            assert_eq!(provider.service_id, id);
            assert_eq!(provider.display_name, name);
            assert_eq!(provider.endpoint, endpoint);
            assert_eq!(provider.model, model);
            if id == "openrouter" || id == "orcarouter" {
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
