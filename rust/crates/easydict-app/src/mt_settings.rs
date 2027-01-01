//! WinUI service tests use a fixed English sample and never touch query history.
use super::*;
use slint::{ComponentHandle, Model, ModelRc, VecModel};

const SERVICES: [(u8, MachineTranslation, &str); 2] = [
    (CAIYUN, MachineTranslation::Caiyun, "彩云小译"),
    (NIUTRANS, MachineTranslation::NiuTrans, "小牛翻译"),
];

pub(super) fn populate(window: &SettingsWindow, file: &SettingsFile) {
    let rows = SERVICES
        .iter()
        .map(|&(engine, _, label)| {
            let cred = engine_credential(engine).unwrap();
            let hint = if environment_api_key(cred.environment_key).is_some() {
                "已配置环境变量，运行时优先"
            } else if file
                .raw_string(cred.setting_key)
                .is_some_and(|v| !v.is_empty())
            {
                "已保存，留空保留原密钥"
            } else {
                "API 密钥"
            };
            MtKey {
                label: label.into(),
                hint: hint.into(),
                ..Default::default()
            }
        })
        .collect::<Vec<_>>();
    window.set_mt_keys(ModelRc::new(VecModel::from(rows)));
}

pub(super) fn apply(window: &SettingsWindow, file: &mut SettingsFile) -> Result<(), &'static str> {
    for ((engine, _, _), row) in SERVICES.into_iter().zip(window.get_mt_keys().iter()) {
        let setting = engine_credential(engine).unwrap().setting_key;
        if row.clear_key {
            file.set_raw_string(setting, "");
        } else if !row.input.trim().is_empty() {
            let protected =
                credentials::protect(row.input.trim()).map_err(|_| "无法保护翻译服务密钥")?;
            file.set_raw_string(setting, protected);
        }
    }
    Ok(())
}

pub(super) fn refresh(window: &SettingsWindow, file: &SettingsFile, keys: &Mutex<ProviderKeys>) {
    let mut keys = keys.lock().unwrap_or_else(|e| e.into_inner());
    for (engine, _, _) in SERVICES {
        let cred = engine_credential(engine).unwrap();
        keys.set(
            engine,
            configured_api_key(file, cred.setting_key, cred.environment_key),
        );
    }
    drop(keys);
    populate(window, file);
}

pub(super) fn install(window: &SettingsWindow, keys: Arc<Mutex<ProviderKeys>>) {
    let weak = window.as_weak();
    let counter = std::cell::Cell::new(0i32);
    window.on_test_mt(move |index| {
        let Some(window) = weak.upgrade() else { return };
        let index = index as usize;
        let Some(&(engine, service, _)) = SERVICES.get(index) else {
            return;
        };
        let model = window.get_mt_keys();
        let Some(mut row) = model.row_data(index) else {
            return;
        };
        if row.ticket != 0 || row.clear_key {
            return;
        }
        let key = if row.input.trim().is_empty() {
            keys.lock()
                .unwrap_or_else(|e| e.into_inner())
                .get(engine)
                .to_owned()
        } else {
            row.input.trim().to_owned()
        };
        if key.trim().is_empty() {
            row.status = "请先输入 API 密钥".into();
            model.set_row_data(index, row);
            return;
        }
        let ticket = counter.get().wrapping_add(1).max(1);
        counter.set(ticket);
        row.ticket = ticket;
        row.status = Default::default();
        model.set_row_data(index, row);
        let weak = weak.clone();
        std::thread::spawn(move || {
            let start = std::time::Instant::now();
            let result = service.translate(&key, &TranslationRequest::new("hello", "en", "zh"));
            let message = match result {
                Ok(_) => format!("测试成功 · {} ms", start.elapsed().as_millis()),
                Err(e) => format!("测试失败 · {e}"),
            };
            let _ = weak.upgrade_in_event_loop(move |ui| {
                let model = ui.get_mt_keys();
                let Some(mut row) = model.row_data(index) else {
                    return;
                };
                // Reopening or saving settings replaces the model.
                if row.ticket == ticket {
                    row.ticket = 0;
                    row.status = message.into();
                    model.set_row_data(index, row);
                }
            });
        });
    });
}

#[cfg(test)]
pub fn verify(window: &SettingsWindow) {
    let mut file = SettingsFile::defaults(std::path::Path::new("test"));
    populate(window, &file);
    install(window, Default::default());
    window.invoke_test_mt(0);
    let rows = window.get_mt_keys();
    assert!(rows.row_data(0).unwrap().status.contains("密钥"));
    for i in 0..2 {
        let mut row = rows.row_data(i).unwrap();
        row.input = format!(" dummy-{i} ").into();
        rows.set_row_data(i, row);
    }
    apply(window, &mut file).unwrap();
    let keys = Mutex::new(ProviderKeys::default());
    refresh(window, &file, &keys);
    let rows = window.get_mt_keys();
    for (i, (engine, _, _)) in SERVICES.into_iter().enumerate() {
        let cred = engine_credential(engine).unwrap();
        assert!(rows.row_data(i).unwrap().input.is_empty());
        let protected = file.raw_string(cred.setting_key).unwrap();
        assert!(protected.starts_with("edcred1:user:"));
        assert_eq!(
            credentials::unprotect_or_plaintext(protected).unwrap(),
            format!("dummy-{i}")
        );
        if environment_api_key(cred.environment_key).is_none() {
            assert_eq!(keys.lock().unwrap().get(engine), format!("dummy-{i}"));
        }
    }
    let previous = file.raw_string("NiuTransApiKey").unwrap().to_owned();
    let mut clear = rows.row_data(0).unwrap();
    clear.clear_key = true;
    rows.set_row_data(0, clear);
    apply(window, &mut file).unwrap();
    assert_eq!(file.raw_string("CaiyunApiKey"), Some(""));
    assert_eq!(file.raw_string("NiuTransApiKey"), Some(previous.as_str()));
}
