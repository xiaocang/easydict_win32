//! Windows Local AI settings, discovery and model preparation.
mod runtime;
use super::*;
use easydict_openai::foundry::{self, DEFAULT_MODEL};
use runtime::Runtime;
use std::rc::Rc;
use std::time::{Duration, Instant};
#[derive(Clone, PartialEq)]
struct Target {
    address: String,
    model: String,
}

#[derive(Clone, Default)]
pub(super) struct Config {
    pub mode: String,
    pub endpoint: String,
    pub model: String,
    resolved: Arc<Mutex<Option<Target>>>,
}
impl Config {
    pub fn load(file: &SettingsFile) -> Self {
        Self {
            mode: file
                .raw_string("LocalAIProvider")
                .unwrap_or("Auto")
                .trim()
                .to_owned(),
            endpoint: file
                .raw_string("FoundryLocalEndpoint")
                .unwrap_or_default()
                .trim()
                .to_owned(),
            model: nonempty_or(
                file.raw_string("FoundryLocalModel").unwrap_or_default(),
                DEFAULT_MODEL,
            ),
            ..Default::default()
        }
    }
    pub fn configured(&self) -> bool {
        (self.mode.eq_ignore_ascii_case("FoundryLocal") || self.mode.eq_ignore_ascii_case("Auto"))
            && (self.endpoint.is_empty() || foundry::normalize(&self.endpoint).is_ok())
    }
    pub fn translate(
        &self,
        req: &TranslationRequest,
        mut paint: impl FnMut(&str),
    ) -> Result<easydict_core::TranslationResult, easydict_core::ProviderError> {
        use easydict_core::ProviderError::Upstream;
        if !self.configured() {
            return Err(Upstream(
                "请在 Windows 本地 AI 设置中选择 Foundry Local 并检查本机地址".into(),
            ));
        }
        let mut sent = false;
        for attempt in 0..=1 {
            let (target, cached) = {
                let mut resolved = self
                    .resolved
                    .lock()
                    .map_err(|_| Upstream("读取 Foundry 服务状态失败".into()))?;
                let cached = resolved.is_some();
                if !cached {
                    let flag = AtomicBool::new(false);
                    let address = if self.endpoint.is_empty() {
                        Runtime::find()
                            .and_then(|r| r.discover(&flag))
                            .map_err(|e| Upstream(e.into()))?
                    } else {
                        self.endpoint.clone()
                    };
                    // A manually configured chat server may not implement /models.
                    let models = foundry::models(&address, &flag).unwrap_or_default();
                    let model = foundry::resolve(&models, &self.model)
                        .unwrap_or(&self.model)
                        .to_owned();
                    *resolved = Some(Target { address, model });
                }
                (resolved.clone().unwrap(), cached)
            };
            let result = foundry::translate(&target.address, &target.model, req, |delta| {
                sent = true;
                paint(delta)
            });
            if matches!(result, Err(easydict_core::ProviderError::Network(_)))
                && !sent
                && self.endpoint.is_empty()
                && cached
                && attempt == 0
            {
                if let Ok(mut current) = self.resolved.lock() {
                    if current.as_ref() == Some(&target) {
                        *current = None;
                    }
                }
                continue;
            }
            return result;
        }
        unreachable!()
    }
}

fn status_endpoint(output: &str) -> Option<String> {
    output
        .split(|c: char| {
            c.is_whitespace() || matches!(c, '"' | '\'' | '(' | ')' | ',' | '<' | '>' | ';')
        })
        .filter_map(|raw| foundry::normalize(raw).ok())
        .find(|url| url.port().is_some())
        .map(Into::into)
}

fn connect(
    endpoint: &str,
    model: &str,
    load: bool,
    cancel: &AtomicBool,
    progress: impl Fn(&'static str),
) -> Result<Vec<String>, &'static str> {
    let address = if !endpoint.is_empty() {
        if load {
            return Err("手动地址仅支持连接，请清空地址后使用 CLI 加载模型");
        }
        endpoint.to_owned()
    } else {
        let runtime = Runtime::find()?;
        if load {
            runtime.prepare(model, cancel, &progress)?
        } else {
            runtime.discover(cancel)?
        }
    };
    progress("正在读取模型列表…");
    let start = Instant::now();
    loop {
        if cancel.load(Ordering::Acquire) {
            return Err("已取消");
        }
        let result = foundry::models(&address, cancel);
        if !load
            || start.elapsed() >= Duration::from_secs(12)
            || result
                .as_ref()
                .is_ok_and(|ids| foundry::resolve(ids, model).is_some())
        {
            return result;
        }
        std::thread::sleep(Duration::from_millis(300));
    }
}

pub(super) fn install(ui: &SettingsWindow) {
    let active = Rc::new(std::cell::RefCell::new(None::<Arc<AtomicBool>>));
    let weak = ui.as_weak();
    let current = active.clone();
    ui.on_cancel_foundry(move || {
        if let Some(flag) = current.borrow_mut().take() {
            flag.store(true, Ordering::Release)
        }
        if let Some(ui) = weak.upgrade().filter(|ui| ui.get_foundry_busy()) {
            ui.set_foundry_busy(false);
            ui.set_foundry_status("操作已取消，已启动的服务可能继续运行".into());
        }
    });
    let weak = ui.as_weak();
    ui.on_connect_foundry(move |load| {
        let Some(ui) = weak.upgrade() else { return };
        ui.invoke_cancel_foundry();
        let cancel = Arc::new(AtomicBool::new(false));
        active.replace(Some(cancel.clone()));
        let endpoint = ui.get_foundry_url().trim().to_owned();
        let model = nonempty_or(&ui.get_foundry_model(), DEFAULT_MODEL);
        ui.set_foundry_busy(true);
        ui.set_foundry_models(Default::default());
        ui.set_foundry_status("正在检查本机服务…".into());
        let weak = weak.clone();
        std::thread::spawn(move || {
            let result = connect(&endpoint, &model, load, &cancel, |text| {
                let flag = cancel.clone();
                let _ = weak.upgrade_in_event_loop(move |ui| {
                    if !flag.load(Ordering::Acquire) {
                        ui.set_foundry_status(text.into())
                    }
                });
            });
            let _ = weak.upgrade_in_event_loop(move |ui| {
                if cancel.load(Ordering::Acquire) {
                    return;
                }
                ui.set_foundry_busy(false);
                match result {
                    Err(e) => ui.set_foundry_status(e.into()),
                    Ok(ids) => {
                        let text = match foundry::resolve(&ids, &model) {
                            Some(id) => format!("已连接 · 匹配模型 {id}"),
                            None if ids.is_empty() => "已连接，服务尚未列出模型".into(),
                            None => format!("已连接，未匹配到 {model}，请从列表中选择模型"),
                        };
                        ui.set_foundry_status(text.into());
                        ui.set_foundry_models(
                            Rc::new(slint::VecModel::from(
                                ids.into_iter()
                                    .map(slint::SharedString::from)
                                    .collect::<Vec<_>>(),
                            ))
                            .into(),
                        );
                    }
                }
            });
        });
    });
}

pub(super) fn populate(ui: &SettingsWindow, file: &SettingsFile) {
    ui.invoke_cancel_foundry();
    ui.set_foundry_status(Default::default());
    ui.set_foundry_models(Default::default());
    let config = Config::load(file);
    ui.set_foundry_url(config.endpoint.into());
    ui.set_foundry_model(config.model.into());
    ui.set_foundry_selected(config.mode.eq_ignore_ascii_case("FoundryLocal"));
    ui.set_local_mode(config.mode.into());
}

pub(super) fn apply(ui: &SettingsWindow, file: &mut SettingsFile) -> Result<(), &'static str> {
    let old = Config::load(file);
    let endpoint = ui.get_foundry_url();
    let endpoint = endpoint.trim();
    let model = nonempty_or(&ui.get_foundry_model(), DEFAULT_MODEL);
    let selected = ui.get_foundry_selected();
    if endpoint == old.endpoint
        && model == old.model
        && selected == old.mode.eq_ignore_ascii_case("FoundryLocal")
    {
        return Ok(());
    }
    if !endpoint.is_empty() {
        foundry::normalize(endpoint)?;
    }
    if selected {
        file.set_raw_string("LocalAIProvider", "FoundryLocal")
    } else if old.mode.eq_ignore_ascii_case("FoundryLocal") {
        file.set_raw_string("LocalAIProvider", "Auto")
    }
    file.set_raw_string("FoundryLocalEndpoint", endpoint);
    file.set_raw_string("FoundryLocalModel", model);
    Ok(())
}

#[cfg(test)]
pub fn verify(ui: &SettingsWindow) {
    install(ui);
    let mut file = SettingsFile::defaults(std::path::Path::new("test"));
    file.set_raw_string("LocalAIProvider", "OpenVINO");
    populate(ui, &file);
    assert!(!Config::load(&file).configured());
    assert_eq!(ui.get_foundry_model(), DEFAULT_MODEL);
    apply(ui, &mut file).unwrap();
    assert_eq!(file.raw_string("LocalAIProvider"), Some("OpenVINO"));
    ui.set_foundry_selected(true);
    ui.set_foundry_url("https://example.invalid".into());
    assert!(apply(ui, &mut file).is_err());
    ui.invoke_connect_foundry(false);
    assert!(ui.get_foundry_busy());
    ui.invoke_cancel_foundry();
    assert!(!ui.get_foundry_busy());
    assert_eq!(file.raw_string("LocalAIProvider"), Some("OpenVINO"));
    ui.set_foundry_url("http://localhost:4567".into());
    ui.set_foundry_model("test-model".into());
    apply(ui, &mut file).unwrap();
    assert_eq!(file.raw_string("LocalAIProvider"), Some("FoundryLocal"));
    let saved = Config::load(&file);
    assert!(saved.configured());
    assert_eq!(saved.model, "test-model");
    assert_eq!(saved.endpoint, "http://localhost:4567");
    ui.set_foundry_selected(false);
    apply(ui, &mut file).unwrap();
    assert_eq!(file.raw_string("LocalAIProvider"), Some("Auto"));
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn status_only_accepts_local_listeners() {
        assert_eq!(status_endpoint("Docs https://example.com\nService is running at http://localhost:12345/openai/status").as_deref(),Some("http://localhost:12345/v1/chat/completions"));
        assert_eq!(
            status_endpoint(r#"{"endpoint":"http://127.0.0.1:2544"}"#).as_deref(),
            Some("http://127.0.0.1:2544/v1/chat/completions")
        );
        assert_eq!(
            status_endpoint("http://example.com:3344 http://localhost"),
            None
        );
    }
}
