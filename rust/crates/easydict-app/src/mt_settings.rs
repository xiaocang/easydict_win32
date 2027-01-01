//! WinUI service tests use a fixed English sample and never touch query history.
use super::*;
use slint::{ComponentHandle, Model, ModelRc, VecModel};

const APP_KEY: &str = "YoudaoAppKey";
const APP_SECRET: &str = "YoudaoAppSecret";

pub(super) fn youdao(file: &SettingsFile) -> easydict_youdao::Official {
    let read = |field| {
        file.raw_string(field)
            .and_then(|v| credentials::unprotect_or_plaintext(v).ok())
            .unwrap_or_default()
    };
    easydict_youdao::Official {
        enabled: file.settings().youdao_use_official_api,
        app_key: read(APP_KEY),
        secret: read(APP_SECRET),
    }
}

const ACCESS_ID: &str = "VolcanoAccessKeyId";
const SECRET: &str = "VolcanoSecretAccessKey";

#[derive(Default, Clone)]
pub(super) struct AccessPair {
    pub id: String,
    pub secret: String,
}

impl AccessPair {
    fn environment() -> Option<Self> {
        Some(Self {
            id: environment_api_key("VOLCANO_ACCESS_KEY_ID")?,
            secret: environment_api_key("VOLCANO_SECRET_ACCESS_KEY")?,
        })
    }

    pub fn load(file: &SettingsFile) -> Self {
        Self::environment().unwrap_or_else(|| {
            let read = |field| {
                file.raw_string(field)
                    .and_then(|s| credentials::unprotect_or_plaintext(s).ok())
                    .unwrap_or_default()
            };
            Self {
                id: read(ACCESS_ID),
                secret: read(SECRET),
            }
        })
    }

    fn draft(row: &MtKey) -> Result<Option<Self>, &'static str> {
        let id = row.access_id.trim();
        let secret = row.input.trim();
        if id.is_empty() && secret.is_empty() {
            return Ok(None);
        }
        if id.is_empty() || secret.is_empty() {
            return Err(if row.youdao {
                "请同时输入有道的 App Key 和 App Secret"
            } else {
                "请同时输入火山翻译的 Access Key ID 和 Secret Access Key"
            });
        }
        Ok(Some(Self {
            id: id.into(),
            secret: secret.into(),
        }))
    }
}

const SERVICES: [(u8, Option<MachineTranslation>, &str); 4] = [
    (CAIYUN, Some(MachineTranslation::Caiyun), "彩云小译"),
    (NIUTRANS, Some(MachineTranslation::NiuTrans), "小牛翻译"),
    (VOLCANO, Some(MachineTranslation::Volcano), "火山翻译"),
    (0, None, "有道翻译"),
];

pub(super) fn populate(window: &SettingsWindow, file: &SettingsFile) {
    window.set_youdao_official(file.settings().youdao_use_official_api);
    let rows = SERVICES
        .iter()
        .map(|&(engine, _, label)| {
            if matches!(engine, 0 | VOLCANO) {
                let fields = if engine == 0 {
                    [APP_KEY, APP_SECRET]
                } else {
                    [ACCESS_ID, SECRET]
                };
                let hint = if engine == VOLCANO && AccessPair::environment().is_some() {
                    "环境变量优先，留空沿用"
                } else if fields
                    .iter()
                    .all(|k| file.raw_string(k).is_some_and(|v| !v.is_empty()))
                {
                    "已保存，两项留空保留原值"
                } else {
                    if engine == 0 {
                        "App Secret"
                    } else {
                        "Secret Access Key"
                    }
                };
                return MtKey {
                    pair: true,
                    youdao: engine == 0,
                    label: label.into(),
                    hint: hint.into(),
                    ..Default::default()
                };
            }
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
        if matches!(engine, 0 | VOLCANO) {
            let (first, second) = if engine == 0 {
                (APP_KEY, APP_SECRET)
            } else {
                (ACCESS_ID, SECRET)
            };
            if row.clear_key {
                file.set_raw_string(first, "");
                file.set_raw_string(second, "");
            } else if let Some(pair) = AccessPair::draft(&row)? {
                let protect = |v: &str| credentials::protect(v).map_err(|_| "无法保护翻译服务密钥");
                let (id, secret) = (protect(&pair.id)?, protect(&pair.secret)?);
                file.set_raw_string(first, id);
                file.set_raw_string(second, secret);
            }
            if engine == 0 {
                file.settings_mut().youdao_use_official_api =
                    window.get_youdao_official() && !row.clear_key;
            }
            continue;
        }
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
        if engine == 0 {
            keys.youdao = youdao(file);
            continue;
        }
        if engine == VOLCANO {
            keys.volcano = AccessPair::load(file);
            continue;
        }
        let cred = engine_credential(engine).unwrap();
        keys.set(
            engine,
            configured_api_key(file, cred.setting_key, cred.environment_key),
        );
    }
    keys.international = file.settings().enable_international_services;
    keys.magpie = magpie::load(file);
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
        let (id, key) = if matches!(engine, 0 | VOLCANO) {
            let pair = match AccessPair::draft(&row) {
                Ok(Some(pair)) => pair,
                Ok(None) if engine == 0 => {
                    let keys = keys.lock().unwrap_or_else(|e| e.into_inner());
                    AccessPair {
                        id: keys.youdao.app_key.clone(),
                        secret: keys.youdao.secret.clone(),
                    }
                }
                Ok(None) => keys
                    .lock()
                    .unwrap_or_else(|e| e.into_inner())
                    .volcano
                    .clone(),
                Err(e) => {
                    row.status = e.into();
                    model.set_row_data(index, row);
                    return;
                }
            };
            (pair.id, pair.secret)
        } else {
            let key = if row.input.trim().is_empty() {
                keys.lock()
                    .unwrap_or_else(|e| e.into_inner())
                    .get(engine)
                    .to_owned()
            } else {
                row.input.trim().to_owned()
            };
            (String::new(), key)
        };
        if key.trim().is_empty() || (matches!(engine, 0 | VOLCANO) && id.trim().is_empty()) {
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
            let result = match service {
                Some(service) => service.translate_with_id(
                    &id,
                    &key,
                    &TranslationRequest::new("hello", "en", "zh"),
                ),
                None => easydict_youdao::Official {
                    enabled: true,
                    app_key: id,
                    secret: key,
                }
                .test(),
            };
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
    for (i, (engine, _, _)) in SERVICES.into_iter().take(2).enumerate() {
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
    let mut pair = rows.row_data(2).unwrap();
    assert!(pair.pair);
    pair.access_id = "testId".into();
    rows.set_row_data(2, pair.clone());
    assert!(apply(window, &mut file).is_err());
    window.invoke_test_mt(2);
    assert!(rows.row_data(2).unwrap().status.contains("同时输入"));
    assert!(file.raw_string(ACCESS_ID).is_none());
    pair.input = "testSecret".into();
    rows.set_row_data(2, pair);
    apply(window, &mut file).unwrap();
    refresh(window, &file, &keys);
    let rows = window.get_mt_keys();
    let mut pair = rows.row_data(2).unwrap();
    assert!(pair.input.is_empty() && pair.access_id.is_empty());
    apply(window, &mut file).unwrap();
    for (key, expected) in [(ACCESS_ID, "testId"), (SECRET, "testSecret")] {
        let p = file.raw_string(key).unwrap();
        assert!(p.starts_with("edcred1:user:"));
        assert_eq!(credentials::unprotect_or_plaintext(p).unwrap(), expected);
    }
    if AccessPair::environment().is_none() {
        let loaded = ProviderKeys::load(&file);
        assert_eq!(loaded.volcano.id, "testId");
        assert_eq!(loaded.volcano.secret, "testSecret");
    }
    pair.clear_key = true;
    rows.set_row_data(2, pair);
    apply(window, &mut file).unwrap();
    assert_eq!(file.raw_string(ACCESS_ID), Some(""));
    assert_eq!(file.raw_string(SECRET), Some(""));
    let mut pair = rows.row_data(3).unwrap();
    assert!(pair.pair && pair.youdao);
    pair.access_id = "app-example".into();
    rows.set_row_data(3, pair.clone());
    window.invoke_test_mt(3);
    assert!(rows.row_data(3).unwrap().status.contains("同时输入有道"));
    assert!(apply(window, &mut file).is_err());
    pair.input = "secret-example".into();
    rows.set_row_data(3, pair);
    window.set_youdao_official(true);
    apply(window, &mut file).unwrap();
    for name in [APP_KEY, APP_SECRET] {
        assert!(file.raw_string(name).unwrap().starts_with("edcred1:user:"))
    }
    refresh(window, &file, &keys);
    assert!(window.get_youdao_official());
    let loaded = ProviderKeys::load(&file);
    assert!(loaded.youdao.active());
    assert_eq!(loaded.youdao.app_key, "app-example");
    assert_eq!(loaded.youdao.secret, "secret-example");
    let rows = window.get_mt_keys();
    let mut clear = rows.row_data(3).unwrap();
    assert!(clear.input.is_empty() && clear.access_id.is_empty());
    clear.clear_key = true;
    rows.set_row_data(3, clear);
    apply(window, &mut file).unwrap();
    assert!(!file.settings().youdao_use_official_api);
    assert_eq!(file.raw_string(APP_KEY), Some(""));
    assert_eq!(file.raw_string(APP_SECRET), Some(""));
    let previous = file.raw_string("NiuTransApiKey").unwrap().to_owned();
    let mut clear = rows.row_data(0).unwrap();
    clear.clear_key = true;
    rows.set_row_data(0, clear);
    apply(window, &mut file).unwrap();
    assert_eq!(file.raw_string("CaiyunApiKey"), Some(""));
    assert_eq!(file.raw_string("NiuTransApiKey"), Some(previous.as_str()));
}
