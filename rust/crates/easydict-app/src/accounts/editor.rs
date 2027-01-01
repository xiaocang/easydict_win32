use super::*;
use serde_json::{Value, json};
use slint::{ComponentHandle, Model, VecModel};
use std::rc::Rc;

const TYPES: &[u8] = &[
    13, 10, 2, 3, 4, 5, 6, 11, 9, 12, MAGPIE, DOUBAO, CLAUDE, CODEX, COPILOT,
];

fn defaults(base: u8) -> (&'static str, &'static str) {
    match base {
        CLAUDE => ("", "haiku"),
        CODEX => ("", agent_cli::DEFAULT_CODEX),
        COPILOT => ("", agent_cli::DEFAULT_COPILOT),
        13 => (OPENAI_DEFAULT_ENDPOINT, OPENAI_DEFAULT_MODEL),
        10 => (OLLAMA_DEFAULT_ENDPOINT, OLLAMA_DEFAULT_MODEL),
        9 => ("", easydict_gemini::DEFAULT_MODEL),
        12 => ("", CUSTOM_OPENAI_DEFAULT_MODEL),
        MAGPIE => (easydict_openai::magpie::DEFAULT, ""),
        DOUBAO => (
            easydict_openai::DOUBAO_DEFAULT_ENDPOINT,
            easydict_openai::DOUBAO_DEFAULT_MODEL,
        ),
        _ => ("", presets::default_model(base)),
    }
}
fn draft(p: &Profile, base: u8, file: Option<&SettingsFile>) -> AccountDraft {
    let value = |name: &str, default: &str| {
        slint::SharedString::from(
            p.configuration
                .get(name)
                .map(String::as_str)
                .unwrap_or(default),
        )
    };
    let (endpoint, model) = defaults(base);
    let cli = matches!(base, CLAUDE | CODEX | COPILOT);
    let config = if cli { p.cli(base) } else { Default::default() };
    AccountDraft {
        id: p.profile_id.as_str().into(),
        provider: p.provider_type.as_str().into(),
        label: p.name.as_str().into(),
        active: p.is_enabled,
        cli,
        consent: config.enabled,
        executable: config.path.into(),
        effort: config.effort.into(),
        model: if cli {
            config.model.into()
        } else {
            value("model", model)
        },
        endpoint: value("endpoint", endpoint),
        remote: value("allowRemote", "false").eq_ignore_ascii_case("true"),
        style: match value("promptStyle", "").to_ascii_lowercase().as_str() {
            "concise" => 1,
            "custom" => 2,
            _ => 0,
        },
        prompt: value("customPrompt", ""),
        temperature: value("temperature", "0.3"),
        format: match value("apiFormat", "").to_ascii_lowercase().as_str() {
            "1" | "chatcompletions" => 1,
            "2" | "responses" => 2,
            _ => 0,
        },
        saved: file
            .and_then(|f| f.raw_string(&format!("AiProfileSecret:{}:apiKey", p.profile_id)))
            .is_some_and(|s| !s.is_empty()),
        fresh: file.is_none(),
        ..Default::default()
    }
}

fn set_rows(ui: &SettingsWindow, rows: Vec<AccountDraft>, selected: usize) {
    ui.invoke_reset_account_action();
    let labels = rows
        .iter()
        .enumerate()
        .map(|(i, row)| {
            slint::SharedString::from(format!("{}  ·  {}  ·  {}", i + 1, row.label, row.provider))
        })
        .collect::<Vec<_>>();
    ui.set_accounts(Rc::new(VecModel::from(rows)).into());
    ui.set_account_labels(Rc::new(VecModel::from(labels)).into());
    ui.set_account_index(selected as i32);
}

pub(crate) fn populate(ui: &SettingsWindow, file: &SettingsFile) {
    let selected = ui
        .get_accounts()
        .row_data(ui.get_account_index() as usize)
        .map(|r| r.id);
    let mut rows = Vec::new();
    ui.set_account_error(Default::default());
    match file
        .ai_profiles()
        .and_then(|values| Registry::parse(values).map(|_| values))
    {
        Ok(values) => {
            for value in values {
                let p: Profile = serde_json::from_value(value.clone()).unwrap();
                if let Some(&base) = TYPES
                    .iter()
                    .find(|&&base| ENGINE_IDS[base as usize] == p.provider_type)
                {
                    rows.push(draft(&p, base, Some(file)));
                }
            }
        }
        Err(e) => ui.set_account_error(format!("{e}，原始账户数据已保留。").into()),
    }
    let index = rows
        .iter()
        .position(|r| Some(&r.id) == selected.as_ref())
        .unwrap_or_default();
    set_rows(ui, rows, index);
}

pub(crate) fn install(ui: &SettingsWindow) {
    ui.set_account_providers(
        Rc::new(VecModel::from(
            TYPES
                .iter()
                .map(|&base| slint::SharedString::from(builtin_name(base)))
                .collect::<Vec<_>>(),
        ))
        .into(),
    );
    let weak = ui.as_weak();
    ui.on_add_account(move |index| {
        let Some(ui) = weak.upgrade() else { return };
        let Some(&base) = TYPES.get(index as usize) else {
            return;
        };
        let mut rows = ui.get_accounts().iter().collect::<Vec<_>>();
        let id = uuid::Uuid::new_v4().simple().to_string();
        let p = Profile {
            service_id: format!("ai-profile:{id}"),
            profile_id: id,
            provider_type: ENGINE_IDS[base as usize].into(),
            name: builtin_name(base).into(),
            is_enabled: true,
            configuration_revision: 0,
            configuration: Default::default(),
        };
        let i = rows.len();
        rows.push(draft(&p, base, None));
        set_rows(&ui, rows, i);
    });
}

pub(super) fn update(
    file: &mut SettingsFile,
    value: &mut Value,
    row: &AccountDraft,
    base: u8,
) -> Result<bool, &'static str> {
    let p: Profile = serde_json::from_value(value.clone()).map_err(|_| "账户格式无效")?;
    let old = draft(&p, base, Some(file));
    let key = row.secret.trim();
    let edit_secret = row.clear_key && old.saved || !row.clear_key && !key.is_empty();
    let details = row.label.as_str() != p.name || row.active != p.is_enabled;
    let config = row.fresh
        || old.executable != row.executable
        || old.effort != row.effort
        || old.consent != row.consent
        || (old.cli && old.active != row.active)
        || old.model != row.model
        || old.endpoint != row.endpoint
        || old.style != row.style
        || old.prompt != row.prompt
        || old.remote != row.remote
        || old.temperature != row.temperature
        || old.format != row.format;
    if !details && !config && !edit_secret {
        return Ok(false);
    }
    if row.label.trim().is_empty() {
        return Err("请填写 AI 账户名称");
    }
    if old.saved && old.endpoint.trim() != row.endpoint.trim() && !edit_secret {
        return Err("更换端点时请重新输入或清除账户密钥");
    }
    let mut revision = p.configuration_revision;
    if details {
        value["Name"] = row.label.trim().into();
        value["IsEnabled"] = row.active.into();
        revision = revision.saturating_add(1);
    }
    if config {
        if row.model.trim().is_empty() && row.active {
            return Err("请填写 AI 账户模型 ID");
        }
        if value.get("Configuration").is_none() {
            value["Configuration"] = json!({});
        }
        let cfg = &mut value["Configuration"];
        cfg["model"] = row.model.trim().into();
        if matches!(base, 10 | 12 | 13 | DOUBAO | MAGPIE) {
            let url =
                reqwest::Url::parse(row.endpoint.trim()).map_err(|_| "请填写完整的 AI 账户端点")?;
            if !matches!(url.scheme(), "http" | "https")
                || !url.username().is_empty()
                || url.password().is_some()
                || url.fragment().is_some()
                || url.query().is_some()
            {
                return Err("端点应为不含密钥、参数和片段的 HTTP 或 HTTPS 地址");
            }
            cfg["endpoint"] = row.endpoint.trim().into();
        }
        match base {
            CLAUDE | CODEX | COPILOT => {
                let path = row.executable.trim();
                if row.active && row.consent {
                    if !agent_cli::valid(row.model.trim()) {
                        return Err("请填写有效的 CLI 模型名");
                    }
                    if !path.is_empty() && !agent_cli::executable(std::path::Path::new(path)) {
                        return Err("请指定已有的 .exe 文件的完整路径");
                    }
                }
                cfg[Profile::cli_path_key(base)] = path.into();
                cfg["rustCliConsent"] = if row.active && row.consent {
                    p.consent(path)
                } else {
                    String::new()
                }
                .into();
                if base == CODEX {
                    if !agent_cli::EFFORTS.contains(&row.effort.as_str()) {
                        return Err("推理强度无效");
                    }
                    cfg["reasoningEffort"] = row.effort.as_str().into();
                }
            }
            13 => {
                let temp = row
                    .temperature
                    .trim()
                    .parse::<f64>()
                    .map_err(|_| "温度应为 0 到 2 之间的数字")?;
                if !(0.0..=2.0).contains(&temp) {
                    return Err("温度应为 0 到 2 之间的数字");
                }
                cfg["temperature"] = temp.to_string().into();
                cfg["apiFormat"] =
                    ["Auto", "ChatCompletions", "Responses"][row.format as usize].into();
            }
            10 => {
                cfg["promptStyle"] = ["Standard", "Concise", "Custom"][row.style as usize].into();
                cfg["customPrompt"] = row.prompt.as_str().into();
            }
            MAGPIE => cfg["allowRemote"] = row.remote.to_string().into(),
            _ => {}
        }
        revision = revision.saturating_add(1);
    }
    let slot = format!("AiProfileSecret:{}:apiKey", p.profile_id);
    if edit_secret && !matches!(base, 10 | CLAUDE | CODEX | COPILOT) {
        if row.clear_key {
            file.remove_ai_secret(&p.profile_id)
        } else {
            let protected = credentials::protect(key).map_err(|_| "无法加密账户密钥")?;
            file.set_raw_string(&slot, protected);
        }
        revision = revision.saturating_add(1);
    }
    if base == MAGPIE && row.active && !row.clear_key {
        let key = file
            .raw_string(&slot)
            .and_then(|v| credentials::unprotect_or_plaintext(v).ok())
            .unwrap_or_default();
        easydict_openai::magpie::Gateway {
            endpoint: row.endpoint.trim().into(),
            model: row.model.trim().into(),
            remote: row.remote,
            key,
        }
        .validate()?;
    }
    if revision > i32::MAX as u32 {
        return Err("账户配置版本超出上限");
    }
    value["ConfigurationRevision"] = revision.into();
    Ok(true)
}

// Called on the same staged SettingsFile as the other sections. Publish only after save().
pub(crate) fn apply(ui: &SettingsWindow, file: &mut SettingsFile) -> Result<bool, &'static str> {
    if !ui.get_account_error().is_empty() {
        return Ok(false);
    }
    let mut values = file.ai_profiles()?.to_vec();
    let mut initial = values
        .iter()
        .filter_map(|v| v["ProviderType"].as_str().map(String::from))
        .collect::<HashSet<_>>();
    let mut removed = vec![];
    let mut changed = false;
    for row in ui.get_accounts().iter() {
        let Some(&base) = TYPES
            .iter()
            .find(|&&base| ENGINE_IDS[base as usize] == row.provider.as_str())
        else {
            return Err("未知账户类型");
        };
        if row.fresh {
            if row.deleted {
                continue;
            }
            let service = format!("ai-profile:{}", row.id);
            if initial.insert(row.provider.to_string()) && base != MAGPIE {
                file.redirect_ai_service(&row.provider, Some(&service));
            }
            values.push(json!({
                "ProfileId":row.id.as_str(), "ServiceId":service,
                "ProviderType":row.provider.as_str(), "Name":row.label.trim(),
                "IsEnabled":row.active, "IsAutoConnected":false,
                "ConfigurationRevision":0, "Configuration":{}
            }));
        }
        let index = values
            .iter()
            .position(|v| v["ProfileId"] == row.id.as_str())
            .ok_or("账户已变化，请重新打开设置")?;
        if row.deleted {
            removed.push(values.remove(index));
            file.remove_ai_secret(&row.id);
            changed = true;
        } else {
            changed |= update(file, &mut values[index], &row, base)?;
        }
    }
    for v in removed {
        let replacement = values
            .iter()
            .find(|a| a["ProviderType"] == v["ProviderType"])
            .and_then(|a| a["ServiceId"].as_str());
        file.redirect_ai_service(v["ServiceId"].as_str().ok_or("缺少服务标识")?, replacement);
    }
    if changed {
        Registry::parse(&values)?;
        file.set_ai_profiles(values);
    }
    Ok(changed)
}

#[cfg(test)]
pub(crate) fn verify(ui: &SettingsWindow) {
    let path = std::env::temp_dir().join(format!("editor-{}.json", uuid::Uuid::new_v4()));
    let original = json!({
    "MainWindowEnabledServices":["openai","youdao"],
    "FixedWindowEnabledServices":["openai"],
    "MiniWindowEnabledServices":["openai"],
    "MiniWindowServiceEnabledQuery":{"openai":false},
    "RustSelectedService":"openai",
    "HoverWordLookupServiceId":"openai",
    "VisionLayoutServiceId":"openai",
    "ServiceTestStatus":{"openai":true,"google":false},
    "TextActions":[{"ServiceId":"openai","Name":"retain"},{"ServiceId":"google"}],
    "AiServiceProfilesSchemaVersion":1,"AiServiceProfiles":[{"Name":"Copilot","ProfileId":"legacy-copilot","ServiceId":"copilot","ProviderType":"future-provider","Configuration":{"model":"other"}}]
    });
    std::fs::write(&path, original.to_string()).unwrap();
    let mut file = SettingsFile::load_or_default(&path).unwrap();
    install(ui);
    populate(ui, &file);
    assert_eq!(ui.get_accounts().row_count(), 0);
    ui.invoke_add_account(0);
    let mut first = ui.get_accounts().row_data(0).unwrap();
    first.label = "First".into();
    first.secret = "private-fixture-key".into();
    first.temperature = "0.6".into();
    let key = format!("AiProfileSecret:{}:apiKey", first.id);
    let one = format!("ai-profile:{}", first.id);
    ui.get_accounts().set_row_data(0, first);
    ui.invoke_add_account(0);
    assert_eq!(ui.get_account_index(), 1);
    let two = format!("ai-profile:{}", ui.get_accounts().row_data(1).unwrap().id);
    assert!(apply(ui, &mut file).unwrap());
    file.save().unwrap();
    let text = std::fs::read_to_string(&path).unwrap();
    assert!(!text.contains("private-fixture-key"));
    let saved: Value = serde_json::from_str(&text).unwrap();
    assert_eq!(
        saved["AiServiceProfiles"][0],
        original["AiServiceProfiles"][0]
    );
    assert_eq!(
        saved["AiServiceProfiles"][1]["Configuration"]["temperature"],
        "0.6"
    );
    assert_eq!(saved["TextActions"][0]["ServiceId"], one);
    assert!(saved["ServiceTestStatus"].get("openai").is_none());
    file = SettingsFile::load_or_default(&path).unwrap();
    assert_eq!(
        credentials::unprotect_or_plaintext(file.raw_string(&key).unwrap()).unwrap(),
        "private-fixture-key"
    );
    assert_eq!(file.settings().main_window_enabled_services[0], one);
    assert_eq!(file.settings().fixed_window_enabled_services[0], one);
    assert!(!file.settings().mini_window_service_enabled_query[&one]);
    populate(ui, &file);
    assert!(!apply(ui, &mut file).unwrap());
    let mut edit = ui.get_accounts().row_data(0).unwrap();
    assert!(edit.secret.is_empty() && edit.saved);
    edit.endpoint = "https://other.invalid".into();
    ui.get_accounts().set_row_data(0, edit.clone());
    assert!(apply(ui, &mut file.clone()).is_err());
    edit.secret = "replacement".into();
    edit.label = "Renamed".into();
    edit.active = false;
    ui.get_accounts().set_row_data(0, edit);
    let revision = file.ai_profiles().unwrap()[1]["ConfigurationRevision"]
        .as_u64()
        .unwrap();
    assert!(apply(ui, &mut file).unwrap());
    assert_eq!(
        file.ai_profiles().unwrap()[1]["ConfigurationRevision"],
        revision + 3
    );
    assert_eq!(file.ai_profiles().unwrap()[1]["IsEnabled"], false);
    populate(ui, &file);
    let mut row = ui.get_accounts().row_data(0).unwrap();
    row.deleted = true;
    ui.get_accounts().set_row_data(0, row);
    assert!(apply(ui, &mut file).unwrap());
    assert_eq!(file.raw_string(&key), None);
    assert_eq!(file.raw_string("RustSelectedService"), Some(two.as_str()));
    assert_eq!(file.raw_string("VisionLayoutServiceId"), Some(two.as_str()));
    assert_eq!(file.settings().hover_word_lookup_service_id, two);
    assert_eq!(file.settings().mini_window_enabled_services, [two.clone()]);
    assert!(!file.settings().mini_window_service_enabled_query[&two]);
    populate(ui, &file);
    let mut last = ui.get_accounts().row_data(0).unwrap();
    last.deleted = true;
    ui.get_accounts().set_row_data(0, last);
    apply(ui, &mut file).unwrap();
    file.save().unwrap();
    let after: Value = serde_json::from_slice(&std::fs::read(&path).unwrap()).unwrap();
    assert_eq!(after["TextActions"], json!([{"ServiceId":"google"}]));
    assert_eq!(after["AiServiceProfiles"], original["AiServiceProfiles"]);
    assert_eq!(after["MiniWindowEnabledServices"], json!([]));
    assert_eq!(after["MainWindowEnabledServices"], json!(["youdao"]));
    let mut values = file.ai_profiles().unwrap().to_vec();
    values.push(json!({"ProfileId":"legacy","ProviderType":"claude-code","ServiceId":"claude-code","Name":"Claude","Configuration":{"model":"opus","customField":"preserved"}}));
    file.set_ai_profiles(values);
    populate(ui, &file);
    let mut legacy = ui.get_accounts().row_data(0).unwrap();
    assert!(legacy.cli && !legacy.consent && legacy.model == "opus");
    assert!(!apply(ui, &mut file).unwrap());
    legacy.consent = true;
    ui.get_accounts().set_row_data(0, legacy);
    for (i, effort) in ["medium", "high"].iter().enumerate() {
        ui.invoke_add_account(TYPES.iter().position(|&v| v == CODEX).unwrap() as i32);
        let mut row = ui.get_accounts().row_data(i + 1).unwrap();
        assert!(row.cli && !row.consent);
        row.consent = true;
        row.effort = (*effort).into();
        row.model = format!("fixture-{i}").into();
        ui.get_accounts().set_row_data(i + 1, row);
    }
    assert!(apply(ui, &mut file).unwrap());
    file.save().unwrap();
    file = SettingsFile::load_or_default(&path).unwrap();
    let values = file.ai_profiles().unwrap();
    assert_eq!(values[1]["Configuration"]["customField"], "preserved");
    let registry = Registry::parse(values).unwrap();
    assert!(registry.get(CLAUDE).unwrap().grammar(""));
    let first = registry.get(ENGINE_COUNT).unwrap();
    let second = registry.get(ENGINE_COUNT + 1).unwrap();
    assert_ne!(first.scope(), second.scope());
    assert_eq!(first.cli().unwrap().effort, "medium");
    assert_eq!(second.cli().unwrap().model, "fixture-1");
    let mut changed = values.to_vec();
    changed[1]["Configuration"]["executablePath"] = "different.exe".into();
    let changed = Registry::parse(&changed).unwrap();
    assert!(!changed.get(CLAUDE).unwrap().grammar(""));
    populate(ui, &file);
    assert!(!apply(ui, &mut file).unwrap());
    std::fs::remove_file(path).unwrap();
    super::actions::verify(ui);
}
