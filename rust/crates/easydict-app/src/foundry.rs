//! Windows Local AI settings and discovery of an already-running Foundry service.
use super::*;
use easydict_openai::foundry::{self, DEFAULT_MODEL};
use std::{
    io::Read,
    os::windows::process::CommandExt,
    process::{Command, Stdio},
    time::{Duration, Instant},
};

#[derive(Clone, Default)]
pub(super) struct Config {
    pub mode: String,
    pub endpoint: String,
    pub model: String,
    resolved: Arc<Mutex<Option<String>>>,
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
        if !self.endpoint.is_empty() {
            return foundry::translate(&self.endpoint, &self.model, req, paint);
        }
        let mut sent = false;
        for attempt in 0..=1 {
            let (address, cached) = {
                let mut resolved = self
                    .resolved
                    .lock()
                    .map_err(|_| Upstream("读取 Foundry 服务状态失败".into()))?;
                let cached = resolved.is_some();
                if !cached {
                    *resolved = Some(discover().map_err(|e| Upstream(e.into()))?)
                }
                (resolved.clone().unwrap(), cached)
            };
            let result = foundry::translate(&address, &self.model, req, |delta| {
                sent = true;
                paint(delta)
            });
            if matches!(result, Err(easydict_core::ProviderError::Network(_)))
                && !sent
                && cached
                && attempt == 0
            {
                if let Ok(mut current) = self.resolved.lock() {
                    if current.as_ref() == Some(&address) {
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

fn discover() -> Result<String, &'static str> {
    let path = std::env::split_paths(&std::env::var_os("PATH").unwrap_or_default())
        .filter(|p| p.is_absolute())
        .map(|p| p.join("foundry.exe"))
        .find(|p| p.is_file())
        .ok_or("未找到 Foundry Local CLI，请安装或手动填写本机服务地址")?;
    let mut child = Command::new(path)
        .args(["service", "status"])
        .creation_flags(0x08000000)
        .stdin(Stdio::null())
        .stdout(Stdio::piped())
        .stderr(Stdio::null())
        .spawn()
        .map_err(|_| "无法启动 Foundry Local CLI")?;
    let pipe = child.stdout.take().unwrap();
    let (tx, rx) = std::sync::mpsc::channel();
    std::thread::spawn(move || {
        let mut bytes = Vec::new();
        if pipe.take(65536).read_to_end(&mut bytes).is_ok() {
            let _ = tx.send(bytes);
        }
    });
    let start = Instant::now();
    loop {
        match child.try_wait() {
            Ok(Some(status)) if status.success() => break,
            Ok(Some(_)) => return Err("请先启动 Foundry Local 服务并加载模型"),
            Ok(None) if start.elapsed() < Duration::from_secs(5) => {
                std::thread::sleep(Duration::from_millis(50))
            }
            _ => {
                let _ = child.kill();
                let _ = child.wait();
                return Err("查询 Foundry Local 服务超时");
            }
        }
    }
    let bytes = rx
        .recv_timeout(Duration::from_secs(1))
        .map_err(|_| "无法读取 Foundry Local 服务状态")?;
    status_endpoint(&String::from_utf8_lossy(&bytes))
        .ok_or("未检测到本机 Foundry 服务，请启动服务或填写地址")
}

pub(super) fn populate(ui: &SettingsWindow, file: &SettingsFile) {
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
