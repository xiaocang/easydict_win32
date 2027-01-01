//! Fixed-endpoint JSON translation APIs from the WinUI translation services.
pub mod bing;
mod volcano;
use easydict_core::{Language, ProviderError as Error, TranslationRequest, TranslationResult};
use easydict_http::timing::TimedSend;
use reqwest::{blocking::Client, header::HeaderValue, redirect::Policy};
use serde_json::{Value, json};
use std::{io::Read, sync::OnceLock, time::Duration};

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum Service {
    Caiyun,
    NiuTrans,
    Volcano,
}

impl Service {
    pub fn name(self) -> &'static str {
        match self {
            Self::Caiyun => "Caiyun",
            Self::NiuTrans => "NiuTrans",
            Self::Volcano => "Volcano",
        }
    }

    pub fn supports(self, lang: Language) -> bool {
        use Language::*;
        match self {
            Self::Caiyun => matches!(
                lang,
                Auto | SimplifiedChinese
                    | TraditionalChinese
                    | English
                    | Japanese
                    | Korean
                    | Spanish
                    | French
                    | Russian
                    | German
                    | Italian
                    | Portuguese
                    | Arabic
                    | Hindi
                    | Indonesian
                    | Malay
                    | Thai
                    | Vietnamese
            ),
            Self::NiuTrans => lang != ClassicalChinese,
            Self::Volcano => !matches!(lang, Greek | Filipino),
        }
    }

    fn code(self, input: &str, target: bool) -> Result<&'static str, Error> {
        let lang = Language::from_code(input);
        if !self.supports(lang)
            || (lang == Language::Auto && (target || !input.trim().eq_ignore_ascii_case("auto")))
        {
            return Err(Error::UnsupportedLanguage);
        }
        Ok(match (self, lang) {
            (Self::Volcano, Language::ClassicalChinese) => "lzh",
            (Self::Caiyun | Self::Volcano, Language::TraditionalChinese) => "zh-Hant",
            (Self::NiuTrans, Language::TraditionalChinese) => "cht",
            (Self::NiuTrans, Language::Filipino) => "fil",
            _ => lang.code(),
        })
    }

    fn error(self, reason: &str) -> Error {
        Error::Upstream(format!("{} · {reason}", self.name()))
    }

    pub fn translate(
        self,
        key: &str,
        request: &TranslationRequest,
    ) -> Result<TranslationResult, Error> {
        self.translate_with_id("", key, request)
    }

    pub fn translate_with_id(
        self,
        access_id: &str,
        key: &str,
        request: &TranslationRequest,
    ) -> Result<TranslationResult, Error> {
        static HTTP: OnceLock<Result<Client, reqwest::Error>> = OnceLock::new();
        let client = HTTP
            .get_or_init(|| {
                easydict_http::blocking()
                    .timeout(Duration::from_secs(30))
                    .redirect(Policy::none())
                    .build()
            })
            .as_ref()
            .map_err(|_| self.error("无法初始化 HTTP 客户端"))?;
        let endpoint = match self {
            Self::Volcano => "https://translate.volcengineapi.com/",
            Self::Caiyun => "https://api.interpreter.caiyunai.com/v1/translator",
            Self::NiuTrans => "https://api.niutrans.com/NiuTransServer/translation",
        };
        self.send(client, endpoint, access_id, key, request)
    }

    fn send(
        self,
        client: &Client,
        url: &str,
        access_id: &str,
        key: &str,
        request: &TranslationRequest,
    ) -> Result<TranslationResult, Error> {
        if request.grammar.is_some() {
            return Err(self.error("不支持语法纠错"));
        }
        if request.text.trim().is_empty() {
            return Err(self.error("原文为空"));
        }
        let key = key.trim();
        if key.is_empty() {
            return Err(self.error("请先配置 API 密钥"));
        }
        let from = self.code(&request.from, false)?;
        let to = self.code(&request.to, true)?;
        if matches!(self, Self::NiuTrans | Self::Volcano)
            && request.text.encode_utf16().nth(5000).is_some()
        {
            return Err(self.error("单次翻译不能超过 5000 个 UTF-16 代码单元"));
        }
        let post = client.post(url);
        let post = match self {
            Self::Volcano=>volcano::signed(post,access_id,key,from,to,&request.text)?,
            Self::Caiyun => {
                let mut token = HeaderValue::from_str(&format!("token {key}"))
                    .map_err(|_| self.error("密钥格式无效"))?;
                token.set_sensitive(true);
                post.header("X-Authorization", token).json(&json!({
                    "source":[&request.text], "trans_type":format!("{from}2{to}"),
                    "request_id":uuid::Uuid::new_v4().to_string(), "media":"text"
                }))
            }
            Self::NiuTrans => {

                post.json(&json!({"apikey":key,"src_text":&request.text,"from":from,"to":to,"source":"Easydict"}))
            }
        };
        let response = post.send_timed().map_err(|e| {
            Error::Network(format!(
                "{} · {}",
                self.name(),
                if e.is_timeout() {
                    "请求超时"
                } else {
                    "连接失败"
                }
            ))
        })?;
        let status = response.status();
        if !status.is_success() {
            return Err(match status.as_u16() {
                401 | 403 => self.error("密钥无效或无权限"),
                429 => self.error("请求过于频繁"),
                code => self.error(&format!("服务不可用 (HTTP {code})")),
            });
        }
        const MAX: u64 = 4 * 1024 * 1024;
        let mut bytes = Vec::new();
        response
            .take(MAX + 1)
            .read_to_end(&mut bytes)
            .map_err(|_| self.error("读取响应失败"))?;
        if bytes.len() as u64 > MAX {
            return Err(self.error("响应过大"));
        }
        let data =
            serde_json::from_slice(&bytes).map_err(|_| self.error("服务返回的 JSON 无效"))?;
        let text = self.parse(&data)?;
        Ok(TranslationResult {
            service: self.name().into(),
            text,
            from: if self == Self::Volcano && from == "auto" {
                match data["TranslationList"][0]["DetectedSourceLanguage"].as_str() {
                    Some("lzh") => "zh-classical".into(),
                    Some(code) => Language::from_code(code).code().into(),
                    None => request.from.clone(),
                }
            } else {
                request.from.clone()
            },
            to: request.to.clone(),
            dictionary: None,
            explanation: None,
        })
    }

    fn parse(self, data: &Value) -> Result<String, Error> {
        // Do not forward arbitrary service errors: they can echo source or API keys.
        let text = match self {
            Self::Volcano => {
                if !data["ResponseMetadata"]["Error"].is_null() {
                    return Err(self.error("服务返回错误，请检查凭据和服务状态"));
                }
                data["TranslationList"][0]["Translation"]
                    .as_str()
                    .unwrap_or_default()
                    .to_owned()
            }
            Self::Caiyun => {
                let lines = data["target"]
                    .as_array()
                    .ok_or_else(|| self.error("响应缺少译文"))?;
                let mut text = String::new();
                for line in lines {
                    if !line.is_null() {
                        text.push_str(line.as_str().ok_or_else(|| self.error("译文格式错误"))?);
                    }
                }
                text
            }
            Self::NiuTrans => {
                if let Some(code) = data.get("error_code") {
                    let code = code.as_u64().or_else(|| code.as_str()?.parse().ok());
                    return Err(self.error(match code {
                        Some(13002 | 13003) => "密钥缺失或无效",
                        Some(13004) => "账户余额不足",
                        Some(13005) => "原文超过长度限制",
                        _ => "服务返回错误",
                    }));
                }
                data["tgt_text"].as_str().unwrap_or_default().to_owned()
            }
        };
        if text.trim().is_empty() {
            return Err(self.error("服务没有返回译文"));
        }
        Ok(text)
    }
}

#[cfg(test)]
mod tests;
