//! Windows Local AI settings, discovery and model preparation.
pub(super) mod recovery;
mod runtime;
use super::*;
use easydict_openai::foundry::{self, DEFAULT_MODEL};
use easydict_windows::phi;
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
    pub device: String,
    pub endpoint: String,
    pub model: String,
    resolved: Arc<Mutex<Option<Target>>>,
}
impl Config {
    pub fn load(file: &SettingsFile) -> Self {
        Self {
            device: file
                .raw_string("OpenVinoDevice")
                .unwrap_or("Auto")
                .to_owned(),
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
        self.mode.eq_ignore_ascii_case("WindowsAI")
            || (self.mode.eq_ignore_ascii_case("FoundryLocal")
                || self.mode.eq_ignore_ascii_case("Auto"))
                && (self.endpoint.is_empty() || foundry::normalize(&self.endpoint).is_ok())
    }
    pub fn translate(
        &self,
        req: &TranslationRequest,
        mut paint: impl FnMut(&str),
        cancelled: &dyn Fn() -> bool,
    ) -> Result<easydict_core::TranslationResult, easydict_core::ProviderError> {
        if self.mode.eq_ignore_ascii_case("WindowsAI")
            || (self.mode.eq_ignore_ascii_case("Auto") && phi::packaged() && phi::ready())
        {
            let prompt =
                phi_prompt(req).map_err(|e| easydict_core::ProviderError::Upstream(e.into()))?;
            let text = phi::generate(&prompt, cancelled, paint)
                .map_err(easydict_core::ProviderError::Upstream)?;
            return Ok(easydict_core::TranslationResult {
                service: "Phi Silica".into(),
                text: text.trim().into(),
                from: req.from.clone(),
                to: req.to.clone(),
                dictionary: None,
                explanation: None,
            }
            .finish_query(req));
        }
        if !self.mode.eq_ignore_ascii_case("OpenVINO") {
            let mut started = false;
            let result = self.foundry_translate(
                req,
                |part| {
                    started |= !part.is_empty();
                    paint(part)
                },
                cancelled,
            );
            if result.is_ok()
                || cancelled()
                || started
                || req.grammar.is_some()
                || req.document.is_some()
                || !self.mode.eq_ignore_ascii_case("Auto")
                || !easydict_nllb::models::installed()
            {
                return result;
            }
        }
        let mut input = req.clone();
        if Language::from_code(&req.from) == Language::Auto {
            input.from =
                languages::direction(&req.text, Language::Auto, Language::from_code(&req.to))
                    .0
                    .code()
                    .into();
        }
        easydict_nllb::translate(&self.device, &input, cancelled, paint)
            .map_err(easydict_core::ProviderError::Upstream)
    }
    fn foundry_translate(
        &self,
        req: &TranslationRequest,
        mut paint: impl FnMut(&str),
        cancelled: &dyn Fn() -> bool,
    ) -> Result<easydict_core::TranslationResult, easydict_core::ProviderError> {
        use easydict_core::ProviderError::{FoundryMissing, FoundryUnavailable, Upstream};
        if !self.configured() {
            return Err(Upstream(
                "请在 Windows 本地 AI 设置中选择 Foundry Local 并检查本机地址".into(),
            ));
        }
        let mut sent = false;
        for attempt in 0..=1 {
            let (target, cached) = {
                let mut resolved = loop {
                    if cancelled() {
                        return Err(Upstream("翻译已取消".into()));
                    }
                    match self.resolved.try_lock() {
                        Ok(guard) => break guard,
                        Err(std::sync::TryLockError::WouldBlock) => {
                            std::thread::sleep(Duration::from_millis(15))
                        }
                        Err(_) => return Err(Upstream("读取 Foundry 服务状态失败".into())),
                    }
                };
                let cached = resolved.is_some();
                if !cached {
                    let address = if self.endpoint.is_empty() {
                        Runtime::find()
                            .map_err(|e| FoundryMissing(e.into()))?
                            .discover(cancelled)
                            .map_err(|e| FoundryUnavailable(e.into()))?
                    } else {
                        self.endpoint.clone()
                    };
                    // A manually configured chat server may not implement /models.
                    let models = foundry::models(&address, cancelled).unwrap_or_default();
                    if cancelled() {
                        return Err(Upstream("翻译已取消".into()));
                    }
                    let model = foundry::resolve(&models, &self.model)
                        .unwrap_or(&self.model)
                        .to_owned();
                    *resolved = Some(Target { address, model });
                }
                (resolved.clone().unwrap(), cached)
            };
            let result = foundry::translate(
                &target.address,
                &target.model,
                req,
                |delta| {
                    sent = true;
                    paint(delta)
                },
                cancelled,
            );
            if matches!(result, Err(easydict_core::ProviderError::Network(_)))
                && !cancelled()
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
            if !sent
                && !cancelled()
                && self.endpoint.is_empty()
                && matches!(&result, Err(easydict_core::ProviderError::Network(_)))
            {
                return Err(FoundryUnavailable("无法连接本机 Foundry 服务".into()));
            }
            return result;
        }
        unreachable!()
    }
}

fn phi_prompt(req: &TranslationRequest) -> Result<String, &'static str> {
    if req.text.trim().is_empty() {
        return Err("请输入原文");
    }
    if let Some(p) = &req.document {
        return Ok(format!("{}\n\n{}", p.system, req.text));
    }
    if let Some(explain) = req.grammar {
        return Ok(format!(
            "{}\n\n{}",
            easydict_core::grammar::system(explain),
            easydict_core::grammar::user(req)
        ));
    }
    let source = Language::from_code(&req.from);
    let target = Language::from_code(&req.to);
    if target == Language::Auto {
        return Err("请选择目标语言");
    }
    let from = if source == Language::Auto {
        "the source language, auto-detected"
    } else {
        source.display_name()
    };
    let to = target.display_name();
    Ok(format!(
        "You are a professional translation engine used inside a desktop dictionary app.

Task:
Translate the text from {from} to {to}.

Rules:
- Output only the translated text.
- Do not explain.
- Do not add greetings, notes, markdown fences, or alternatives.
- Preserve original line breaks.
- Preserve URLs, emails, file paths, code, variables, placeholders, formulas, and numbers.
- Preserve markdown structure when the input is markdown.

Text to translate:
<<<EASYDICT_SOURCE_TEXT
{}
EASYDICT_SOURCE_TEXT",
        req.text
    ))
}

#[test]
fn phi_translation_and_grammar_prompts() {
    let mut req = TranslationRequest::new("One\nTwo", "auto", "zh");
    let prompt = phi_prompt(&req).unwrap();
    assert!(prompt.contains("auto-detected to Chinese (Simplified)"));
    assert!(prompt.contains("\nOne\nTwo\nEASYDICT_SOURCE_TEXT"));
    req.to = "auto".into();
    assert!(phi_prompt(&req).is_err());
    req.grammar = Some(true);
    assert!(phi_prompt(&req).unwrap().contains("---"));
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
            runtime.discover(&|| cancel.load(Ordering::Acquire))?
        }
    };
    catalog(&address, model, load, cancel, progress)
}

fn catalog(
    address: &str,
    model: &str,
    load: bool,
    cancel: &AtomicBool,
    progress: impl Fn(&'static str),
) -> Result<Vec<String>, &'static str> {
    progress("正在读取模型列表…");
    let start = Instant::now();
    loop {
        if cancel.load(Ordering::Acquire) {
            return Err("已取消");
        }
        let result = foundry::models(address, &|| cancel.load(Ordering::Acquire));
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
    install_download(ui);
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
        let windows_ai = ui.get_local_provider() == 3;
        let endpoint = ui.get_foundry_url().trim().to_owned();
        let model = nonempty_or(&ui.get_foundry_model(), DEFAULT_MODEL);
        ui.set_foundry_busy(true);
        ui.set_foundry_models(Default::default());
        ui.set_foundry_status(
            if windows_ai && load {
                "正在准备 Phi Silica…"
            } else {
                "正在检查本机服务…"
            }
            .into(),
        );
        let weak = weak.clone();
        std::thread::spawn(move || {
            if windows_ai {
                let status =
                    phi::check(load, &|| cancel.load(Ordering::Acquire)).unwrap_or_else(|e| e);
                let _ = weak.upgrade_in_event_loop(move |ui| {
                    if !cancel.load(Ordering::Acquire) {
                        ui.set_foundry_busy(false);
                        ui.set_foundry_status(status.into());
                    }
                });
                return;
            }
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

const MODES: [&str; 4] = ["Auto", "FoundryLocal", "OpenVINO", "WindowsAI"];
const DEVICES: [&str; 4] = ["Auto", "NPU", "GPU", "CPU"];

pub(super) fn migrate(file: &mut SettingsFile) {
    let s = file.settings();
    let has = |id: &str| {
        s.main_window_enabled_services
            .iter()
            .chain(&s.mini_window_enabled_services)
            .chain(&s.fixed_window_enabled_services)
            .any(|v| v == id)
    };
    if has("openvino-local-ai")
        && !has("windows-local-ai")
        && file.raw_string("LocalAIProvider").is_none()
    {
        file.set_raw_string("LocalAIProvider", "OpenVINO");
    }
    file.redirect_ai_service("openvino-local-ai", Some("windows-local-ai"));
}

fn install_download(ui: &SettingsWindow) {
    let active = std::cell::RefCell::new(None::<Arc<AtomicBool>>);
    let weak = ui.as_weak();
    ui.on_download_nllb(move || {
        let Some(ui) = weak.upgrade() else { return };
        if ui.get_nllb_busy() {
            if let Some(stop) = active.borrow().as_ref() {
                stop.store(true, Ordering::Release)
            }
            ui.set_nllb_status("正在取消…".into());
            return;
        }
        let stop = Arc::new(AtomicBool::new(false));
        active.replace(Some(stop.clone()));
        ui.set_nllb_busy(true);
        ui.set_nllb_status("正在校验本地模型…".into());
        let weak = weak.clone();
        std::thread::spawn(move || {
            let mut previous = None;
            let result = easydict_nllb::models::download(&stop, |done, total| {
                let pct = done * 100 / total;
                if previous == Some(pct) || stop.load(Ordering::Acquire) {
                    return;
                }
                previous = Some(pct);
                let _ = weak.upgrade_in_event_loop(move |ui| {
                    ui.set_nllb_status(format!("正在下载并校验模型 · {pct}%").into())
                });
            });
            let installed =
                easydict_nllb::models::installed() && easydict_nllb::runtime::installed();
            let _ = weak.upgrade_in_event_loop(move |ui| {
                ui.set_nllb_busy(false);
                ui.set_nllb_installed(installed);
                ui.set_nllb_status(match result {
                    Ok(()) => "模型校验通过，请保存设置".into(),
                    Err(e) => e.into(),
                });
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
    ui.set_local_provider(
        MODES
            .iter()
            .position(|m| m.eq_ignore_ascii_case(&config.mode))
            .unwrap_or(3) as i32,
    );
    ui.set_nllb_device(
        DEVICES
            .iter()
            .position(|d| d.eq_ignore_ascii_case(&config.device))
            .unwrap_or(0) as i32,
    );
    if !ui.get_nllb_busy() {
        let installed = easydict_nllb::models::installed() && easydict_nllb::runtime::installed();
        ui.set_nllb_installed(installed);
        ui.set_nllb_status(
            if installed {
                "已找到本地模型和运行库"
            } else {
                "可复用原版已安装的模型和运行库"
            }
            .into(),
        );
    }
}

pub(super) fn apply(ui: &SettingsWindow, file: &mut SettingsFile) -> Result<(), &'static str> {
    let old = Config::load(file);
    let endpoint = ui.get_foundry_url();
    let endpoint = endpoint.trim();
    let model = nonempty_or(&ui.get_foundry_model(), DEFAULT_MODEL);
    let selected = MODES
        .get(ui.get_local_provider() as usize)
        .ok_or("请选择本地引擎")?;
    let device = DEVICES
        .get(ui.get_nllb_device() as usize)
        .ok_or("请选择编码设备")?;
    let changed = !selected.eq_ignore_ascii_case(&old.mode);
    if !endpoint.is_empty()
        && (endpoint != old.endpoint || (changed && *selected == "FoundryLocal"))
    {
        foundry::normalize(endpoint)?;
    }
    if changed
        && (*selected != "WindowsAI" || MODES.iter().any(|m| m.eq_ignore_ascii_case(&old.mode)))
    {
        file.set_raw_string("LocalAIProvider", *selected);
    }
    if !device.eq_ignore_ascii_case(&old.device) {
        file.set_raw_string("OpenVinoDevice", *device)
    }
    if endpoint == old.endpoint && model == old.model {
        return Ok(());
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
    assert_eq!(ui.get_local_provider(), 2);
    ui.set_local_provider(3);
    apply(ui, &mut file).unwrap();
    assert!(Config::load(&file).configured());
    assert_eq!(file.raw_string("LocalAIProvider"), Some("WindowsAI"));
    ui.set_local_provider(2);
    ui.set_nllb_device(2);
    apply(ui, &mut file).unwrap();
    assert_eq!(file.raw_string("OpenVinoDevice"), Some("GPU"));
    ui.set_local_provider(1);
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
    ui.set_local_provider(0);
    apply(ui, &mut file).unwrap();
    assert_eq!(file.raw_string("LocalAIProvider"), Some("Auto"));
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn migrates_standalone_nllb_without_changing_an_explicit_provider() {
        for explicit in [false, true] {
            let mut file = SettingsFile::defaults(std::path::Path::new("test"));
            file.settings_mut().mini_window_enabled_services = vec!["openvino-local-ai".into()];
            file.settings_mut()
                .mini_window_service_enabled_query
                .insert("openvino-local-ai".into(), false);
            if explicit {
                file.set_raw_string("LocalAIProvider", "FoundryLocal")
            }
            migrate(&mut file);
            assert_eq!(
                file.settings().mini_window_enabled_services,
                ["windows-local-ai"]
            );
            assert!(!file.settings().mini_window_service_enabled_query["windows-local-ai"]);
            assert_eq!(
                Config::load(&file).mode,
                if explicit { "FoundryLocal" } else { "OpenVINO" }
            );
        }
    }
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
