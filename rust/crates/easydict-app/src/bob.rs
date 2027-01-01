//! WinUI-installed Bob translation services. JavaScript only runs in a disposable worker.
use super::{
    Language, SettingsFile, TranslationRequest, credentials,
    worker_pipe::{self, Worker},
};
use easydict_core::{
    ProviderError, TranslationResult,
    dictionary::{Definition, Dictionary},
};
use serde::{Deserialize, Serialize};
use serde_json::{Value, json};
use std::{
    collections::BTreeMap,
    io::{self, Read, Write},
    path::{Path, PathBuf},
    time::{Duration, Instant},
};
mod crypto;
mod http;
pub(crate) mod manage;
mod package;
mod runtime;
mod storage;
#[cfg(test)]
mod tests;
pub use runtime::run;
pub const FLAG: &str = "--rust-bob";
const MAX: usize = 8 << 20;
type Options = BTreeMap<String, String>;

#[derive(Deserialize)]
#[serde(rename_all = "PascalCase")]
struct Installed {
    service_id: String,
    plugin_identifier: String,
    instance_id: String,
    version: String,
    display_name: String,
    install_directory: PathBuf,
    #[serde(default)]
    supported_language_codes: Vec<String>,
    #[serde(default)]
    option_values: Options,
    #[serde(default)]
    secure_option_ids: Vec<String>,
    #[serde(default)]
    allow_result_cache: bool,
    #[serde(default)]
    allow_host_retry: bool,
}
pub struct Plugin {
    pub id: String,
    pub label: String,
    pub scope: String,
    pub cache: bool,
    pub retry: bool,
    languages: Vec<String>,
    secure: Vec<String>,
    options: Options,
    directory: PathBuf,
    instance: String,
    identifier: String,
    version: String,
    proxy: Option<(String, bool, bool)>,
    network: bool,
}
fn code(l: Language) -> &'static str {
    match l {
        Language::SimplifiedChinese => "zh-Hans",
        Language::TraditionalChinese => "zh-Hant",
        Language::ClassicalChinese => "wyw",
        _ => l.code(),
    }
}
fn language(s: &str) -> Language {
    if s.eq_ignore_ascii_case("wyw") {
        Language::ClassicalChinese
    } else {
        Language::from_code(s)
    }
}
impl Plugin {
    pub fn supports(&self, l: Language) -> bool {
        l.is_auto() || self.languages.is_empty() || self.languages.iter().any(|s| language(s) == l)
    }
    pub fn load(file: &SettingsFile, item: &Value) -> Option<Self> {
        use sha2::{Digest, Sha256};
        let p: Installed = serde_json::from_value(item.clone()).ok()?;
        if p.instance_id.is_empty()
            || p.plugin_identifier.is_empty()
            || p.display_name.trim().is_empty()
            || p.service_id != format!("bob:{}:{}", p.plugin_identifier, p.instance_id)
        {
            return None;
        }
        let root = file.bob_root()?;
        let dir = &p.install_directory;
        let relative = dir.strip_prefix(&root).ok()?;
        if relative.components().count() != 2
            || relative
                .components()
                .any(|c| !matches!(c, std::path::Component::Normal(_)))
        {
            return None;
        }
        // Resolve and verify actual package files in the worker, never on the UI thread.
        let scope = base64::Engine::encode(
            &base64::engine::general_purpose::URL_SAFE_NO_PAD,
            Sha256::digest(serde_json::to_vec(&(item, file.settings().rust_bob_https)).ok()?),
        );
        Some(Self {
            id: p.service_id,
            label: p.display_name,
            scope,
            cache: p.allow_result_cache,
            retry: p.allow_host_retry,
            languages: p.supported_language_codes,
            secure: p.secure_option_ids,
            options: p.option_values,
            directory: p.install_directory,
            instance: p.instance_id,
            identifier: p.plugin_identifier,
            version: p.version,
            proxy: file.settings().proxy_enabled.then(|| {
                let s = file.settings();
                (
                    s.proxy_uri.clone(),
                    s.proxy_bypass_local,
                    s.proxy_bypass_china,
                )
            }),
            network: file.settings().rust_bob_https,
        })
    }
    pub fn options(&self, file: &SettingsFile) -> Option<Options> {
        let mut result = self.options.clone();
        for key in &self.secure {
            let value = file
                .raw_string(&format!("BobOption:{}:{key}", self.id))
                .unwrap_or_default();
            result.insert(
                key.clone(),
                credentials::unprotect_or_plaintext(value).ok()?,
            );
        }
        Some(result)
    }
    pub fn translate(
        &self,
        options: &Options,
        r: &TranslationRequest,
        mut stream: impl FnMut(&str),
        cancel: &dyn Fn() -> bool,
    ) -> Result<TranslationResult, ProviderError> {
        let error = |s: &str| ProviderError::Upstream(s.to_owned());
        if cancel() {
            return Err(error("翻译已取消"));
        }
        let (from, to) = (language(&r.from), language(&r.to));
        if !self.supports(from) || !self.supports(to) {
            return Err(error("Bob 插件不支持该语言"));
        }
        let detected = if from.is_auto() {
            super::languages::direction(&r.text, Language::SimplifiedChinese, Language::English).0
        } else {
            from
        };
        let query = json!({"text":r.text,"originalText":r.text,"from":code(from),"to":code(to),"detectFrom":code(detected),"detectTo":code(to)});
        let job = Job {
            directory: self.directory.clone(),
            instance: self.instance.clone(),
            identifier: self.identifier.clone(),
            version: self.version.clone(),
            network: self.network,
            proxy: self.proxy.clone(),
            options: options.clone(),
            query,
        };
        let mut worker = Worker::spawn(FLAG).map_err(|_| error("无法启动 Bob 插件进程"))?;
        let _limit = runtime::limit(&worker.0).ok_or_else(|| error("无法限制 Bob 插件进程"))?;
        let mut input = worker.0.stdin.take().unwrap();
        let mut output = worker.0.stdout.take().unwrap();
        std::thread::scope(|scope| {
            let (tx, rx) = std::sync::mpsc::sync_channel(4);
            scope.spawn(move || {
                if worker_pipe::send(&mut input, &job, MAX)
                    .and_then(|_| input.flush())
                    .is_err()
                {
                    return;
                }
                drop(input);
                while let Ok(event) = worker_pipe::receive::<Event>(&mut output, MAX) {
                    let done = !matches!(event, Event::Stream(_));
                    if tx.send(event).is_err() || done {
                        break;
                    }
                }
            });
            let start = Instant::now();
            let result = loop {
                if cancel() {
                    break Err(error("翻译已取消"));
                }
                if start.elapsed() > Duration::from_secs(30) {
                    break Err(error("Bob 插件请求超时"));
                }
                match rx.recv_timeout(Duration::from_millis(25)) {
                    Ok(Event::Stream(v)) => {
                        if let Some(t) = paragraphs(&v) {
                            stream(&t)
                        }
                    }
                    Ok(Event::Done(v)) => {
                        break map(&self.label, r, &v)
                            .ok_or_else(|| error("Bob 插件未返回有效译文"));
                    }
                    Ok(Event::Failed) => {
                        break Err(error(
                            "Bob 插件加载或执行失败，请检查插件版本、选项和联网许可",
                        ));
                    }
                    Err(std::sync::mpsc::RecvTimeoutError::Timeout) => continue,
                    Err(_) => break Err(error("Bob 插件进程已停止")),
                }
            };
            drop(rx);
            drop(worker);
            result
        })
    }
}

#[derive(Serialize, Deserialize)]
struct Job {
    directory: PathBuf,
    instance: String,
    identifier: String,
    version: String,
    proxy: Option<(String, bool, bool)>,
    network: bool,
    options: Options,
    query: Value,
}
#[derive(Serialize, Deserialize)]
enum Event {
    Stream(Value),
    Done(Value),
    Failed,
}
fn items<'a>(v: &'a Value, key: &str) -> impl Iterator<Item = &'a Value> {
    v[key].as_array().into_iter().flatten()
}
fn strings(v: &Value, key: &str) -> Vec<String> {
    items(v, key)
        .filter_map(Value::as_str)
        .map(str::trim)
        .filter(|s| !s.is_empty())
        .map(str::to_owned)
        .collect()
}
fn paragraphs(v: &Value) -> Option<String> {
    let text = strings(v.get("result").unwrap_or(v), "toParagraphs").join("\n");
    (!text.is_empty()).then_some(text)
}
fn map(label: &str, r: &TranslationRequest, envelope: &Value) -> Option<TranslationResult> {
    if !envelope["error"].is_null() {
        return None;
    }
    let v = envelope.get("result").unwrap_or(envelope);
    let d = &v["toDict"];
    let mut dict = Dictionary::default();
    for part in items(d, "parts") {
        let meanings = strings(part, "means");
        if !meanings.is_empty() {
            dict.definitions.push(Definition {
                pos: part["part"].as_str().unwrap_or_default().into(),
                meanings,
            })
        }
    }
    for p in items(d, "phonetics") {
        let value = p["value"].as_str().unwrap_or_default().to_owned();
        match p["type"]
            .as_str()
            .unwrap_or_default()
            .to_ascii_lowercase()
            .as_str()
        {
            "us" | "american" => dict.us = value,
            "uk" | "british" => dict.uk = value,
            _ => dict.source_reading = value,
        }
    }
    for part in items(d, "exchanges") {
        let forms = strings(part, "words");
        if !forms.is_empty() {
            dict.forms.push((
                part["name"].as_str().unwrap_or_default().into(),
                forms.join(", "),
            ))
        }
    }
    let text = paragraphs(v).unwrap_or_else(|| {
        dict.definitions
            .iter()
            .map(|d| d.line(20))
            .collect::<Vec<_>>()
            .join("\n")
    });
    let lang = |key: &str, fallback: &str| {
        v[key]
            .as_str()
            .map(language)
            .filter(|l| !l.is_auto())
            .map(Language::code)
            .unwrap_or(fallback)
            .to_owned()
    };
    (!text.is_empty()).then(|| TranslationResult {
        service: label.into(),
        from: lang("from", &r.from),
        to: lang("to", &r.to),
        text,
        dictionary: d.is_object().then(|| Box::new(dict)),
        explanation: None,
    })
}
