//! Bing Translate. Keep each regional site's short-lived form state in memory.
use super::{
    Client, Duration, Error, Language, OnceLock, Policy, Read, TranslationRequest,
    TranslationResult, Value,
};
use easydict_http::timing::TimedSend;
use reqwest::{StatusCode, Url, blocking::Response};
use std::{
    sync::{
        Arc, Mutex,
        atomic::{AtomicU64, Ordering},
    },
    time::Instant,
};

pub const NAME: &str = "Bing Translate";
const GLOBAL: &str = "https://www.bing.com";
const CHINA: &str = "https://cn.bing.com";

pub fn supports(language: Language) -> bool {
    use Language::*;
    !matches!(
        language,
        Slovak | Slovenian | Estonian | Latvian | Lithuanian | ClassicalChinese
    )
}
fn code(input: &str, target: bool) -> Result<&'static str, Error> {
    let lang = Language::from_code(input);
    if !supports(lang) {
        return Err(Error::UnsupportedLanguage);
    }
    Ok(match lang {
        Language::Auto if !target && input.trim().eq_ignore_ascii_case("auto") => "auto-detect",
        Language::Auto => return Err(Error::UnsupportedLanguage),
        Language::SimplifiedChinese => "zh-Hans",
        Language::TraditionalChinese => "zh-Hant",
        Language::Filipino => "fil",
        Language::Norwegian => "nb",
        _ => lang.code(),
    })
}
fn error(message: &str) -> Error {
    Error::Upstream(format!("{NAME} · {message}"))
}
fn network(_: reqwest::Error) -> Error {
    Error::Network(format!("{NAME} · 无法连接翻译服务"))
}
fn body(response: Response, limit: u64) -> Result<String, Error> {
    let mut data = String::new();
    response
        .take(limit + 1)
        .read_to_string(&mut data)
        .map_err(|_| error("读取响应失败"))?;
    if data.len() as u64 > limit {
        return Err(error("响应过大"));
    }
    Ok(data)
}
fn origin_allowed(url: &Url) -> bool {
    url.scheme() == "https"
        && url.port().is_none()
        && matches!(url.host_str(), Some("www.bing.com" | "cn.bing.com"))
}

struct Form {
    origin: String,
    ig: String,
    iid: String,
    key: String,
    token: String,
    expires: Instant,
}
impl Form {
    fn parse(origin: String, page: &str) -> Result<Self, Error> {
        let invalid = || error("无法读取翻译页面，请稍后重试");
        let field = |name: &str| {
            page.split_once(name)?
                .1
                .split_once('"')
                .map(|(v, _)| v)
                .filter(|v| !v.is_empty() && v.len() <= 256)
        };
        let params = page
            .split("params_AbusePreventionHelper")
            .skip(1)
            .find_map(|part| part.trim_start().strip_prefix('=').map(str::trim_start))
            .ok_or_else(invalid)?;
        let (key, token, ttl) = serde_json::Deserializer::from_str(params)
            .into_iter::<(u64, String, u64)>()
            .next()
            .and_then(Result::ok)
            .filter(|(_, token, _)| !token.is_empty())
            .ok_or_else(invalid)?;
        Ok(Self {
            origin,
            ig: field("IG:\"").ok_or_else(invalid)?.into(),
            iid: field("data-iid=\"").unwrap_or("translator.5023.1").into(),
            key: key.to_string(),
            token,
            expires: Instant::now() + Duration::from_millis(ttl.min(3600000).saturating_sub(30000)),
        })
    }
}
#[derive(Default)]
struct Site {
    form: Mutex<Option<Arc<Form>>>,
    sequence: AtomicU64,
}
impl Site {
    fn load(&self, client: &Client, origin: &str) -> Result<Arc<Form>, Error> {
        let mut slot = self.form.lock().map_err(|_| error("会话不可用"))?;
        if let Some(form) = slot.as_ref().filter(|f| f.expires > Instant::now()) {
            return Ok(form.clone());
        }
        let response = client
            .get(format!("{origin}/translator"))
            .send_timed()
            .map_err(network)?;
        if !response.status().is_success() {
            return Err(error(&format!(
                "翻译页面 HTTP {}",
                response.status().as_u16()
            )));
        }
        let resolved = response.url().origin().ascii_serialization();
        let form = Arc::new(Form::parse(resolved, &body(response, 4 * 1024 * 1024)?)?);
        *slot = Some(form.clone());
        Ok(form)
    }
    fn invalidate(&self, form: &Arc<Form>) {
        if let Ok(mut slot) = self.form.lock() {
            if slot.as_ref().is_some_and(|v| Arc::ptr_eq(v, form)) {
                *slot = None
            }
        }
    }
    fn send(
        &self,
        client: &Client,
        origin: &str,
        r: &TranslationRequest,
        cancel: &dyn Fn() -> bool,
    ) -> Result<TranslationResult, Error> {
        let from = code(&r.from, false)?;
        let to = code(&r.to, true)?;
        if r.grammar.is_some() {
            return Err(error("不支持语法纠错"));
        }
        if r.text.trim().is_empty() {
            return Err(error("原文为空"));
        }
        if r.text.encode_utf16().nth(3000).is_some() {
            return Err(error("单次翻译不能超过 3000 个 UTF-16 代码单元"));
        }
        for attempt in 0..2 {
            if cancel() {
                return Err(error("翻译已取消"));
            }
            let form = self.load(client, origin)?;
            if cancel() {
                return Err(error("翻译已取消"));
            }
            let seq = self.sequence.fetch_add(1, Ordering::Relaxed);
            let response = client
                .post(format!("{}/ttranslatev3", form.origin))
                .query(&[
                    ("isVertical", "1"),
                    ("IG", &form.ig),
                    ("IID", &form.iid),
                    ("ref", "TThis"),
                    ("edgepdftranslator", "1"),
                    ("SFX", &seq.to_string()),
                ])
                .header("Origin", &form.origin)
                .header("Referer", format!("{}/translator", form.origin))
                .form(&[
                    ("fromLang", from),
                    ("to", to),
                    ("text", &r.text),
                    ("token", &form.token),
                    ("key", &form.key),
                    ("tryFetchingGenderDebiasedTranslations", "true"),
                ])
                .send_timed()
                .map_err(network)?;
            let status = response.status();
            if status == StatusCode::UNAUTHORIZED {
                self.invalidate(&form);
                if attempt == 0 {
                    continue;
                }
            }
            if status == StatusCode::TOO_MANY_REQUESTS {
                return Err(error("请求过于频繁，请稍后重试"));
            }
            if !status.is_success() {
                return Err(error(&format!("HTTP {}", status.as_u16())));
            }
            let data = body(response, 1024 * 1024)?;
            let Ok(json) = serde_json::from_str::<Value>(&data) else {
                self.invalidate(&form);
                if attempt == 0 {
                    continue;
                }
                return Err(error("响应格式无效"));
            };
            if let Some(code) = json["statusCode"].as_u64() {
                return Err(error(&format!("服务错误 {code}")));
            }
            let text = json[0]["translations"][0]["text"]
                .as_str()
                .filter(|s| !s.trim().is_empty())
                .ok_or_else(|| error("未返回译文"))?;
            let detected = json[0]["detectedLanguage"]["language"]
                .as_str()
                .map(Language::from_code)
                .filter(|lang| *lang != Language::Auto);
            return Ok(TranslationResult {
                service: NAME.into(),
                text: text.into(),
                from: detected
                    .map(|lang| lang.code().into())
                    .unwrap_or_else(|| r.from.clone()),
                to: r.to.clone(),
                dictionary: None,
                explanation: None,
            });
        }
        Err(error("会话已失效"))
    }
}

pub fn translate(
    international: bool,
    request: &TranslationRequest,
    cancel: &dyn Fn() -> bool,
) -> Result<TranslationResult, Error> {
    static CLIENT: OnceLock<Result<Client, reqwest::Error>> = OnceLock::new();
    static CN: OnceLock<Site> = OnceLock::new();
    static WWW: OnceLock<Site> = OnceLock::new();
    let (site, origin) = if international {
        (&WWW, GLOBAL)
    } else {
        (&CN, CHINA)
    };
    let client = CLIENT
        .get_or_init(|| {
            easydict_http::blocking()
                .timeout(Duration::from_secs(15))
                .user_agent("Easydict/1.0")
                .redirect(Policy::custom(|attempt| {
                    if attempt.previous().len() < 4
                        && attempt.url().path() == "/translator"
                        && origin_allowed(attempt.url())
                        && attempt.previous().iter().all(|u| u.path() == "/translator")
                    {
                        attempt.follow()
                    } else {
                        attempt.stop()
                    }
                }))
                .build()
        })
        .as_ref()
        .map_err(|_| error("无法初始化 HTTP 客户端"))?;
    site.get_or_init(Site::default)
        .send(client, origin, request, cancel)
}

#[cfg(test)]
mod tests;
