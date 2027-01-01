//! Bob package changes and option edits are staged until Settings is saved.
use super::{
    package::{Pending, Result},
    *,
};
use crate::{BobDraft, BobField, SettingsWindow};
use raw_window_handle::{HasWindowHandle, RawWindowHandle};
use slint::{ComponentHandle, Model, ModelRc, SharedString, VecModel};
use std::sync::{Arc, Mutex};
#[derive(Default)]
pub struct Session {
    epoch: u64,
    pending: BTreeMap<String, Pending>,
}
pub type Shared = Arc<Mutex<Session>>;
fn list<T: Clone + 'static>(rows: Vec<T>) -> ModelRc<T> {
    ModelRc::new(VecModel::from(rows))
}
fn text<'a>(v: &'a Value, key: &str) -> &'a str {
    v[key].as_str().unwrap_or("").trim()
}

fn draft(file: &SettingsFile, old: &Value, info: Option<&Value>) -> BobDraft {
    let id = text(old, "ServiceId");
    let mut row = BobDraft {
        id: id.into(),
        label: text(old, "DisplayName").into(),
        version: text(old, "Version").into(),
        cache: old["AllowResultCache"].as_bool().unwrap_or(false),
        retry: old["AllowHostRetry"].as_bool().unwrap_or(false),
        ..Default::default()
    };
    let Some(info) = info else { return row };
    row.valid = true;
    row.version = text(info, "version").into();
    if row.label.is_empty() {
        row.label = text(info, "name").into();
    }
    row.summary = text(info, "summary").into();
    row.fields = list(
        items(info, "options")
            .map(|o| {
                let key = text(o, "identifier");
                let secret = text(&o["textConfig"], "type").eq_ignore_ascii_case("secure")
                    || items(old, "SecureOptionIds").any(|v| v == key);
                let current = old["OptionValues"][key]
                    .as_str()
                    .unwrap_or_else(|| text(o, "defaultValue"));
                let mut choices = vec![];
                let mut values = vec![];
                if !secret && text(o, "type").eq_ignore_ascii_case("menu") {
                    for item in items(o, "menuValues") {
                        if let Some(v) = item["value"].as_str() {
                            values.push(SharedString::from(v));
                            choices.push(SharedString::from(item["title"].as_str().unwrap_or(v)));
                        }
                    }
                }
                // A saved value may have disappeared from a newer plugin's menu.
                if !values.is_empty()
                    && !current.is_empty()
                    && !values.iter().any(|v| v.as_str() == current)
                {
                    choices.push(current.into());
                    values.push(current.into());
                }
                let index = values
                    .iter()
                    .position(|v| v.as_str() == current)
                    .unwrap_or_default();
                let title = text(o, "title");
                let saved = file
                    .raw_string(&format!("BobOption:{id}:{key}"))
                    .is_some_and(|s| !s.is_empty());
                BobField {
                    key: key.into(),
                    label: if title.is_empty() { key } else { title }.into(),
                    secret,
                    hint: if secret && saved {
                        "已保存，留空不更改"
                    } else {
                        text(&o["textConfig"], "placeholderText")
                    }
                    .into(),
                    value: if secret { "" } else { current }.into(),
                    choices: list(choices),
                    values: list(values),
                    choice: index as i32,
                    ..Default::default()
                }
            })
            .collect(),
    );
    row
}
pub fn reset(ui: &SettingsWindow, session: &Shared) {
    let mut state = session.lock().unwrap();
    state.epoch += 1;
    state.pending.clear();
    ui.set_bob_ready(false);
    ui.set_bob_busy(false);
    ui.set_bob_open(false);
    ui.set_bob_status("".into());
    ui.set_bob_rows(Default::default());
}
fn stage(ui: &SettingsWindow, state: &mut Session, file: &SettingsFile, pending: Pending) {
    let info = &pending.info;
    let identifier = text(info, "identifier");
    let instance = package::instance(identifier);
    let id = format!("bob:{identifier}:{instance}");
    let mut rows = ui.get_bob_rows().iter().collect::<Vec<_>>();
    let prior = file.bob_plugins().iter().find(|v| v["ServiceId"] == id);
    let mut row = draft(file, prior.unwrap_or(&Value::Null), Some(info));
    row.id = id.clone().into();
    row.label = text(info, "name").into();
    row.pending = true;
    row.expanded = true;
    if let Some(old) = rows.iter_mut().find(|r| r.id == row.id) {
        row.cache = old.cache;
        row.retry = old.retry;
        *old = row;
    } else {
        rows.push(row)
    }
    state.pending.insert(id, pending);
    ui.set_bob_rows(list(rows));
    ui.set_bob_status("请核对来源。更新将沿用已有的插件密钥，保存设置后生效。".into());
}
pub fn install(ui: &SettingsWindow, session: Shared, file: Arc<Mutex<SettingsFile>>) {
    let weak = ui.as_weak();
    ui.on_bob_action(move |add| {
        let Some(ui) = weak.upgrade() else { return };
        if ui.get_bob_busy() || (!add && ui.get_bob_ready()) {
            return;
        }
        let archive = if add {
            let h = ui.window().window_handle();
            let Some(RawWindowHandle::Win32(win)) = h.window_handle().ok().map(|h| h.as_raw())
            else {
                return;
            };
            match easydict_windows::files::choose_bob_plugin(win.hwnd.get()) {
                Ok(Some(p)) => Some(p),
                Ok(None) => return,
                Err(e) => {
                    ui.set_bob_status(e.into());
                    return;
                }
            }
        } else {
            None
        };
        let file = file.lock().unwrap().clone();
        let Some(root) = file.bob_root() else { return };
        let session = session.clone();
        let epoch = session.lock().unwrap().epoch;
        ui.set_bob_busy(true);
        ui.set_bob_status("正在检查插件…".into());
        let weak = ui.as_weak();
        std::thread::spawn(move || {
            let result = archive.map(|p| package::extract(&p, &root));
            let mut loaded = vec![];
            if result.is_none() {
                for item in file.bob_plugins() {
                    if let Some(p) = Plugin::load(&file, item) {
                        let info = package::read_info(&p.directory).filter(|v| {
                            v["identifier"] == p.identifier && v["version"] == p.version
                        });
                        loaded.push((item.clone(), info));
                    }
                }
            }
            let _ = weak.upgrade_in_event_loop(move |ui| {
                let mut state = session.lock().unwrap();
                if state.epoch != epoch {
                    return;
                }
                ui.set_bob_busy(false);
                match result {
                    Some(Ok(p)) => stage(&ui, &mut state, &file, p),
                    Some(Err(e)) => ui.set_bob_status(e.into()),
                    None => {
                        ui.set_bob_rows(list(
                            loaded
                                .iter()
                                .map(|(v, info)| draft(&file, v, info.as_ref()))
                                .collect(),
                        ));
                        ui.set_bob_ready(true);
                        ui.set_bob_status("".into());
                    }
                }
            });
        });
    });
}
pub fn apply(ui: &SettingsWindow, file: &mut SettingsFile, session: &Shared) -> Result<bool> {
    if ui.get_bob_busy() {
        return Err("请等待插件检查完成");
    }
    if !ui.get_bob_ready() {
        return Ok(false);
    }
    let state = session.lock().unwrap();
    let mut entries = file.bob_plugins().to_vec();
    let mut changed = false;
    for row in ui.get_bob_rows().iter() {
        let id = row.id.as_str();
        let index = entries.iter().position(|v| v["ServiceId"] == id);
        if row.removed {
            if let Some(i) = index {
                let item = entries.remove(i);
                for key in strings(&item, "SecureOptionIds") {
                    file.remove_bob_option(id, &key)
                }
                file.redirect_ai_service(id, None);
                changed = true;
            }
            continue;
        }
        if !row.valid {
            continue;
        }
        let mut item = index
            .map(|i| entries[i].clone())
            .unwrap_or_else(|| json!({}));
        if row.pending {
            if !row.trusted {
                return Err("请先确认信任待安装的 Bob 插件");
            }
            let staged = state.pending.get(id).ok_or("请重新选择插件包")?;
            let identifier = text(&staged.info, "identifier");
            if !staged.path.join("main.js").is_file() || !staged.path.join("info.json").is_file() {
                return Err("插件文件缺失，请重新安装");
            }
            item["PluginIdentifier"] = json!(identifier);
            item["InstanceId"] = json!(package::instance(identifier));
            item["Version"] = json!(row.version.as_str());
            item["DisplayName"] = json!(row.label.as_str());
            item["InstallDirectory"] = json!(staged.path);
            item["ServiceId"] = json!(id);
            item["IconPath"] = Value::Null;
            if index.is_none() {
                item["SupportedLanguageCodes"] = json!([]);
                item["AllowPhoneticEnrichment"] = json!(false);
                file.set_raw_string("RustSelectedService", "");
                let settings = file.settings_mut();
                if !settings
                    .main_window_enabled_services
                    .iter()
                    .any(|v| v == id)
                {
                    settings.main_window_enabled_services.push(id.to_owned());
                    settings
                        .main_window_service_enabled_query
                        .insert(id.to_owned(), false);
                }
            }
        }
        item["AllowHostRetry"] = json!(row.retry);
        item["AllowResultCache"] = json!(row.cache);
        let mut values = if row.pending || !item["OptionValues"].is_object() {
            json!({})
        } else {
            item["OptionValues"].clone()
        };
        let mut secrets = vec![];
        let mut updated = false;
        for f in row.fields.iter() {
            let key = f.key.as_str();
            if f.secret {
                secrets.push(key.to_owned());
                if let Some(map) = values.as_object_mut() {
                    map.remove(key);
                }
                if f.clear {
                    file.remove_bob_option(id, key);
                    updated = true;
                } else if !f.value.is_empty() {
                    let protected =
                        credentials::protect(&f.value).map_err(|_| "Bob 插件密钥加密失败")?;
                    file.set_raw_string(&format!("BobOption:{id}:{key}"), protected);
                    updated = true;
                }
            } else {
                let value = f.values.row_data(f.choice as usize).unwrap_or(f.value);
                values[key] = json!(value.as_str());
            }
        }
        for key in strings(&item, "SecureOptionIds") {
            if !secrets.contains(&key) {
                if row.pending {
                    file.remove_bob_option(id, &key)
                } else {
                    secrets.push(key)
                }
            }
        }
        item["OptionValues"] = values;
        item["SecureOptionIds"] = json!(secrets);
        if updated {
            item["RustOptionRevision"] = json!(uuid::Uuid::new_v4().to_string());
        }
        if Plugin::load(file, &item).is_none() {
            return Err("Bob 插件配置无效");
        }
        if let Some(i) = index {
            entries[i] = item
        } else {
            entries.push(item)
        }
    }
    changed |= entries != file.bob_plugins();
    if changed {
        file.set_bob_plugins(entries)?
    }
    Ok(changed)
}
pub fn commit(session: &Shared, before: &SettingsFile, after: &SettingsFile) {
    let mut state = session.lock().unwrap();
    for p in state.pending.values_mut() {
        p.saved = after
            .bob_plugins()
            .iter()
            .any(|v| v["InstallDirectory"] == json!(p.path));
    }
    let Some(root) = before.bob_root() else {
        return;
    };
    let mut retired = vec![];
    for old in before.bob_plugins() {
        if !after
            .bob_plugins()
            .iter()
            .any(|v| v["InstallDirectory"] == old["InstallDirectory"])
            && let Some(p) = Plugin::load(before, old)
        {
            let removed = !after
                .bob_plugins()
                .iter()
                .any(|v| v["ServiceId"] == old["ServiceId"]);
            retired.push((p.directory, p.identifier, p.instance, removed))
        }
    }
    if !retired.is_empty() {
        std::thread::spawn(move || {
            for (path, id, instance, removed) in retired {
                if package::retire(&root, &path, &id).is_some()
                    && removed
                    && instance == package::instance(&id)
                    && let Some(storage) = storage::Storage::new(root.clone(), &id, &instance)
                {
                    storage.retire()
                }
            }
        });
    }
}

#[cfg(test)]
#[path = "manage_tests.rs"]
mod tests;
#[cfg(test)]
pub fn verify(ui: &SettingsWindow) {
    tests::verify(ui)
}
