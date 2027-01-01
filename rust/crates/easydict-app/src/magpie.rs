use super::*;
use easydict_openai::magpie::{DEFAULT, Gateway};
use slint::{ComponentHandle, VecModel};
use std::rc::Rc;

const URL: &str = "RustMagpieEndpoint";
const MODEL: &str = "RustMagpieModel";
const REMOTE: &str = "RustMagpieAllowRemote";
const KEY: &str = "RustMagpieApiKey";

pub(super) fn load(file: &SettingsFile) -> Gateway {
    Gateway {
        endpoint: file.raw_string(URL).unwrap_or(DEFAULT).into(),
        model: file.raw_string(MODEL).unwrap_or_default().into(),
        remote: file.raw_string(REMOTE) == Some("true"),
        key: file
            .raw_string(KEY)
            .and_then(|v| credentials::unprotect_or_plaintext(v).ok())
            .unwrap_or_default(),
    }
}
pub(super) fn populate(ui: &SettingsWindow, file: &SettingsFile) {
    ui.invoke_cancel_magpie();
    let config = load(file);
    ui.set_magpie_ticket(ui.get_magpie_ticket().wrapping_add(1));
    ui.set_magpie_url(config.endpoint.into());
    ui.set_magpie_model(config.model.into());
    ui.set_magpie_remote(config.remote);
    ui.set_magpie_key(Default::default());
    ui.set_magpie_clear(false);
    ui.set_magpie_models(Default::default());
    ui.set_magpie_status(
        if config.key.is_empty() {
            ""
        } else {
            "已保存密钥，留空保留"
        }
        .into(),
    );
}

fn draft(ui: &SettingsWindow, prior: &Gateway) -> Gateway {
    let endpoint = ui.get_magpie_url().trim().to_owned();
    let key = ui.get_magpie_key().trim().to_owned();
    let key = if ui.get_magpie_clear() {
        String::new()
    } else if key.is_empty() && endpoint == prior.endpoint {
        prior.key.clone()
    } else {
        key
    };
    Gateway {
        endpoint,
        model: ui.get_magpie_model().trim().to_owned(),
        remote: ui.get_magpie_remote(),
        key,
    }
}
pub(super) fn apply(ui: &SettingsWindow, file: &mut SettingsFile) -> Result<(), &'static str> {
    let prior = load(file);
    let config = draft(ui, &prior);
    if !ui.get_magpie_clear()
        && ui.get_magpie_key().trim().is_empty()
        && prior.endpoint == config.endpoint
        && prior.model == config.model
        && prior.remote == config.remote
    {
        return Ok(());
    }
    if config.endpoint.is_empty() && config.model.is_empty() && config.key.is_empty() {
        file.set_raw_string(URL, DEFAULT);
        file.set_raw_string(MODEL, "");
        file.set_raw_string(REMOTE, "false");
        file.set_raw_string(KEY, "");
        return Ok(());
    }
    // A user must always be able to revoke remote access and clear credentials.
    let revoking = prior.endpoint == config.endpoint
        && (ui.get_magpie_clear()
            || (prior.remote && !config.remote && ui.get_magpie_key().is_empty()));
    if !revoking {
        config.validate()?;
    }
    if ui.get_magpie_clear()
        || config.endpoint != prior.endpoint
        || !ui.get_magpie_key().trim().is_empty()
    {
        let protected = if config.key.is_empty() {
            String::new()
        } else {
            credentials::protect(&config.key).map_err(|_| "无法保护 Magpie 密钥")?
        };
        file.set_raw_string(KEY, protected);
    }
    file.set_raw_string(URL, config.endpoint);
    file.set_raw_string(MODEL, config.model);
    file.set_raw_string(REMOTE, config.remote.to_string());
    Ok(())
}
pub(super) fn install(ui: &SettingsWindow, keys: Arc<Mutex<ProviderKeys>>) {
    let active = Rc::new(std::cell::RefCell::new(None::<Arc<AtomicBool>>));
    let current = active.clone();
    let weak = ui.as_weak();
    ui.on_cancel_magpie(move || {
        if let Some(flag) = current.borrow_mut().take() {
            flag.store(true, Ordering::Release);
        }
        if let Some(ui) = weak.upgrade().filter(|ui| ui.get_magpie_busy()) {
            ui.set_magpie_ticket(ui.get_magpie_ticket().wrapping_add(1));
            ui.set_magpie_busy(false);
            ui.set_magpie_status("连接已取消".into());
        }
    });
    let weak = ui.as_weak();
    ui.on_discover_magpie(move || {
        let Some(ui) = weak.upgrade() else { return };
        ui.invoke_cancel_magpie();
        let flag = Arc::new(AtomicBool::new(false));
        active.replace(Some(flag.clone()));
        ui.set_magpie_busy(true);
        let config = draft(&ui, &keys.lock().unwrap_or_else(|e| e.into_inner()).magpie);
        let ticket = ui.get_magpie_ticket().wrapping_add(1);
        ui.set_magpie_ticket(ticket);
        ui.set_magpie_models(Default::default());
        ui.set_magpie_status("连接中…".into());
        let weak = weak.clone();
        let keys = keys.clone();
        std::thread::spawn(move || {
            let result = config.discover(&flag);
            let _ = weak.upgrade_in_event_loop(move |ui| {
                if ticket != ui.get_magpie_ticket() {
                    return;
                }
                ui.set_magpie_busy(false);
                let now = draft(&ui, &keys.lock().unwrap_or_else(|e| e.into_inner()).magpie);
                if now.remote != config.remote
                    || now.key != config.key
                    || now.endpoint != config.endpoint
                {
                    ui.set_magpie_status("设置已更改，请重新连接".into());
                    return;
                }
                match result {
                    Err(e) => ui.set_magpie_status(e.into()),
                    Ok(models) => {
                        if models.len() == 1 && now.model.is_empty() {
                            ui.set_magpie_model(models[0].clone().into());
                        }
                        ui.set_magpie_status(
                            format!("已连接，共 {} 个模型。确认模型后保存设置。", models.len())
                                .into(),
                        );
                        ui.set_magpie_models(
                            Rc::new(VecModel::from(
                                models
                                    .into_iter()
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

#[cfg(test)]
pub fn verify(ui: &SettingsWindow) {
    let mut file = SettingsFile::defaults(std::path::Path::new("test"));
    install(ui, Default::default());
    populate(ui, &file);
    ui.set_magpie_url("https://example.invalid".into());
    // No opt-in, so discovery must stop before attempting a connection.
    ui.invoke_discover_magpie();
    let ticket = ui.get_magpie_ticket();
    assert!(ui.get_magpie_busy());
    ui.invoke_cancel_magpie();
    assert!(!ui.get_magpie_busy());
    assert_ne!(ticket, ui.get_magpie_ticket());
    assert_eq!(ui.get_magpie_status(), "连接已取消");
    ui.set_magpie_model("test-model".into());
    ui.set_magpie_key("fixture".into());
    assert!(apply(ui, &mut file).is_err());
    ui.set_magpie_remote(true);
    apply(ui, &mut file).unwrap();
    assert_ne!(file.raw_string(KEY), Some("fixture"));
    populate(ui, &file);
    assert!(ui.get_magpie_key().is_empty());
    assert_eq!(load(&file).key, "fixture");
    ui.set_magpie_url("https://other.invalid".into());
    assert!(apply(ui, &mut file).is_err());
    ui.set_magpie_url(DEFAULT.into());
    apply(ui, &mut file).unwrap();
    assert!(load(&file).key.is_empty());
    assert_eq!(load(&file).model, "test-model");
}
