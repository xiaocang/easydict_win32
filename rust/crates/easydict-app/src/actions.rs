//! WinUI TextActions. Keep the original records so plugin metadata survives edits.
use super::*;
use serde_json::{Value, json};
use slint::{Model, ModelRc, SharedString, VecModel};
use std::{collections::HashSet, rc::Rc};

fn defaults() -> Vec<Value> {
    [
        ("google","Google","https://www.google.com/search?q={encodedText}","\u{e721}"),
        ("bing","Bing","https://www.bing.com/search?q={encodedText}","\u{e721}"),
        ("github","GitHub","https://github.com/search?q={encodedText}&type=repositories","\u{e943}"),
        ("wikipedia","Wikipedia","https://en.wikipedia.org/wiki/Special:Search?search={encodedText}","\u{e8a5}"),
        ("baidu","百度","https://www.baidu.com/s?wd={encodedText}","\u{e721}"),
    ].into_iter().map(|(id,title,url,glyph)|json!({"Id":id,"Title":title,"UrlTemplate":url,"Type":"OpenUrl","IsBuiltIn":true,"IconGlyph":glyph})).collect()
}
fn rows(values: &[Value]) -> Vec<ActionDraft> {
    let mut seen = HashSet::new();
    values
        .iter()
        .filter_map(|v| {
            let key = v["Id"].as_str()?;
            if key.trim().is_empty() || !seen.insert(key) {
                return None;
            }
            let service = match v["Type"].as_str() {
                Some("OpenUrl") => false,
                Some("RunService") => true,
                _ => return None,
            };
            let target = v[if service { "ServiceId" } else { "UrlTemplate" }]
                .as_str()
                .unwrap_or_default();
            Some(ActionDraft {
                glyph: v["IconGlyph"].as_str().unwrap_or_default().into(),
                key: key.into(),
                label: v["Title"].as_str().unwrap_or(key).into(),
                service,
                target: target.into(),
                active: v["IsEnabled"].as_bool().unwrap_or(true),
                strip: v["ShowOnPopButton"] == true,
                choice: if service {
                    engine_index_for_service(target)
                        .map(i32::from)
                        .unwrap_or(-1)
                } else {
                    -1
                },
            })
        })
        .collect()
}
fn load(file: &SettingsFile) -> Vec<ActionDraft> {
    file.text_actions()
        .map(rows)
        .unwrap_or_else(|| rows(&defaults()))
}
pub fn enabled(file: &SettingsFile, strip: bool) -> Vec<ActionDraft> {
    load(file)
        .into_iter()
        .filter(|a| a.active && (!strip || a.strip))
        .take(if strip { 4 } else { usize::MAX })
        .collect()
}
fn model<T: Clone + 'static>(v: Vec<T>) -> ModelRc<T> {
    Rc::new(VecModel::from(v)).into()
}
pub fn populate(ui: &SettingsWindow, file: &SettingsFile) {
    ui.set_action_services(model(
        (0..accounts::count())
            .map(|i| SharedString::from(engine_name(i)))
            .collect(),
    ));
    ui.set_action_rows(model(load(file)));
    ui.set_actions_dirty(false);
}
pub fn editor(ui: &SettingsWindow) {
    let weak = ui.as_weak();
    ui.on_edit_action(move |index, op| {
        let Some(ui) = weak.upgrade() else { return };
        let mut list: Vec<_> = ui.get_action_rows().iter().collect();
        if index < 0 {
            if op == 2 {
                list = rows(&defaults());
            } else {
                list.push(ActionDraft {
                    key: uuid::Uuid::new_v4().to_string().into(),
                    active: true,
                    service: op == 1,
                    choice: 0,
                    label: if op == 1 {
                        engine_name(0).into()
                    } else {
                        Default::default()
                    },
                    ..Default::default()
                });
            }
        } else if (index as usize) < list.len() {
            if op == 0 {
                list.remove(index as usize);
            } else if (0..list.len() as i32).contains(&(index + op)) {
                list.swap(index as usize, (index + op) as usize);
            }
        }
        ui.set_actions_dirty(true);
        ui.set_action_rows(model(list));
    });
}

pub fn save(ui: &SettingsWindow, file: &mut SettingsFile) -> Result<(), String> {
    if !ui.get_actions_dirty() {
        return Ok(());
    }
    let old = file
        .text_actions()
        .map(|s| s.to_vec())
        .unwrap_or_else(defaults);
    let builtins = defaults();
    let mut updated = vec![];
    for item in ui.get_action_rows().iter() {
        let title = item.label.trim();
        if title.is_empty() {
            return Err("请填写文本操作名称".into());
        }
        let key = item.key.as_str();
        let mut record = old
            .iter()
            .chain(&builtins)
            .find(|v| v["Id"] == key)
            .cloned()
            .unwrap_or_else(|| json!({"Id":key}));
        record["Title"] = title.into();
        record["IsEnabled"] = item.active.into();
        record["ShowOnPopButton"] = item.strip.into();
        if item.service {
            record["Type"] = "RunService".into();
            let target = if (0..accounts::count() as i32).contains(&item.choice) {
                engine_id(item.choice as u8)
            } else {
                item.target.to_string()
            };
            if target.is_empty() {
                return Err(format!("请为「{title}」选择服务"));
            }
            record["ServiceId"] = target.into();
        } else {
            record["Type"] = "OpenUrl".into();
            if build(&item.target, "probe", "", "en", "zh").is_none() {
                return Err(format!(
                    "「{title}」需要有效的 HTTP 或 HTTPS 地址和原文或译文占位符"
                ));
            }
            record["UrlTemplate"] = item.target.trim().into();
        }
        updated.push(record);
    }
    file.set_text_actions(updated);
    Ok(())
}

fn encode(text: &str) -> String {
    use std::fmt::Write;
    let mut out = String::new();
    for b in text.bytes() {
        if b.is_ascii_alphanumeric() || b"-_.~".contains(&b) {
            out.push(b as char);
        } else {
            let _ = write!(out, "%{b:02X}");
        }
    }
    out
}
fn build(
    template: &str,
    text: &str,
    translation: &str,
    from: &str,
    to: &str,
) -> Option<reqwest::Url> {
    let template = template.trim();
    let (scheme, rest) = template.split_once("://")?;
    if !matches!(scheme.to_ascii_lowercase().as_str(), "http" | "https")
        || rest
            .split(['/', '?', '#'])
            .next()?
            .contains(['{', '}', '@', '\\'])
        || template.chars().any(char::is_control)
        || !(template.contains("{encodedText}") || template.contains("{encodedTranslation}"))
    {
        return None;
    }
    let result = if translation.trim().is_empty() {
        text
    } else {
        translation
    };
    let expanded = template
        .replace("{encodedText}", &encode(text))
        .replace("{encodedTranslation}", &encode(result))
        .replace("{from}", &encode(from))
        .replace("{to}", &encode(to));
    if expanded.contains(['{', '}']) {
        return None;
    }
    let url = reqwest::Url::parse(&expanded).ok()?;
    (url.host().is_some() && url.username().is_empty() && url.password().is_none()).then_some(url)
}

pub fn execute(
    ui: &AppWindow,
    file: &Mutex<SettingsFile>,
    action: ActionDraft,
    text: String,
    selection: bool,
) {
    if !action.active || text.trim().is_empty() || ui.get_ocr_active() {
        return;
    }
    if action.service {
        let Some(engine) = engine_index_for_service(&action.target).filter(|&id| {
            accounts::available(id)
                && (!international_only(id)
                    || file
                        .lock()
                        .is_ok_and(|f| f.settings().enable_international_services))
        }) else {
            ui.set_status_text("当前文本操作的翻译服务不可用".into());
            return;
        };
        if selection {
            ui.invoke_capture_return();
        }
        saved::after_edit(ui, move |ui| {
            saved::dismiss(ui);
            if ui.get_guide_open() {
                ui.invoke_leave_guide();
            }
            ui.invoke_invalidate_translation();
            ui.set_source_text(text.into());
            ui.set_profile_index(1);
            ui.set_next_profile(0);
            ui.set_screenshot_query(false);
            ui.set_results(model(vec![ServiceRow {
                provider: icons::provider(engine),
                engine: engine.into(),
                name: engine_name(engine).into(),
                ..Default::default()
            }]));
            let _ = ui.window().show();
            if let Some(hwnd) = main_handle(ui) {
                tray::activate_window(hwnd);
            }
            ui.invoke_query_service(engine.into(), 0, false);
        });
    } else {
        let first = source_language(ui.get_source_index() as u8);
        let second = target_language(ui.get_target_index() as u8);
        let (from, to) = if selection || ui.get_auto_direction() {
            (Language::Auto, languages::direction(&text, first, second).1)
        } else {
            (first, second)
        };
        let result = if selection {
            SharedString::default()
        } else {
            ui.get_result_text()
        };
        if !build(&action.target, &text, &result, from.code(), to.code())
            .is_some_and(|url| easydict_windows::activation::open_web_url(url.as_str()))
        {
            ui.set_status_text("无法打开网页，请检查文本操作地址".into());
        }
    }
}
pub fn install(ui: &AppWindow, file: Arc<Mutex<SettingsFile>>) {
    let weak = ui.as_weak();
    let settings = file.clone();
    ui.on_refresh_actions(move || {
        if let Some(ui) = weak.upgrade()
            && let Ok(file) = settings.lock()
        {
            ui.set_action_names(model(
                enabled(&file, false).into_iter().map(|a| a.label).collect(),
            ));
        }
    });
    ui.invoke_refresh_actions();
    let weak = ui.as_weak();
    ui.on_execute_action(move |index| {
        let Some(ui) = weak.upgrade() else { return };
        let action = file
            .lock()
            .ok()
            .and_then(|f| enabled(&f, false).into_iter().nth(index as usize));
        if let Some(action) = action {
            execute(&ui, &file, action, ui.get_source_text().to_string(), false);
        }
    });
}

#[cfg(test)]
pub fn verify(ui: &SettingsWindow) {
    let mut file = SettingsFile::defaults(std::path::Path::new("actions-test"));
    editor(ui);
    populate(ui, &file);
    assert_eq!(ui.get_action_rows().row_count(), 5);
    assert!(enabled(&file, true).is_empty());
    ui.invoke_edit_action(-1, 0);
    assert!(save(ui, &mut file).is_err());
    assert!(file.text_actions().is_none());
    ui.invoke_edit_action(-1, 2);
    ui.invoke_edit_action(0, 1);
    save(ui, &mut file).unwrap();
    assert_eq!(file.text_actions().unwrap()[0]["Id"], "bing");
    file.set_text_actions(vec![json!({"Id":"service:x","Title":"External","Type":"RunService","ServiceId":"unknown","Source":"bob","ShowOnPopButton":true})]);
    populate(ui, &file);
    ui.invoke_edit_action(-1, 1);
    save(ui, &mut file).unwrap();
    assert_eq!(file.text_actions().unwrap()[0]["Source"], "bob");
    assert_eq!(file.text_actions().unwrap()[0]["ServiceId"], "unknown");
    assert_eq!(enabled(&file, true).len(), 1);
    ui.invoke_edit_action(1, 0);
    ui.invoke_edit_action(0, 0);
    save(ui, &mut file).unwrap();
    assert!(load(&file).is_empty());
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn substitutions_are_encoded_once_and_missing_translation_uses_source() {
        let tpl = "https://example.org/{from}/{to}?q={encodedText}&t={encodedTranslation}";
        assert_eq!(
            build(tpl, "你 &?#%{to}", "ok+1", "auto", "en")
                .unwrap()
                .as_str(),
            "https://example.org/auto/en?q=%E4%BD%A0%20%26%3F%23%25%7Bto%7D&t=ok%2B1"
        );
        assert_eq!(
            build(tpl, "x", "  ", "en", "zh").unwrap().as_str(),
            "https://example.org/en/zh?q=x&t=x"
        );
        for invalid in [
            "file:///c:/{encodedText}",
            "javascript:{encodedText}",
            "https://site/{unknown}?q={encodedText}",
            "https://site/{from}",
            "https://{encodedText}.org/",
            "https://user@host/{encodedText}",
        ] {
            assert!(build(invalid, "x", "", "en", "zh").is_none());
        }
    }
    #[test]
    fn actions_keep_order_and_apply_popup_limit_after_filtering() {
        let mut file = SettingsFile::defaults(std::path::Path::new("actions"));
        let mut v = defaults();
        for a in &mut v {
            a["ShowOnPopButton"] = true.into();
        }
        v.insert(0, v[0].clone());
        v.insert(0, Value::Null);
        file.set_text_actions(v.clone());
        assert_eq!(enabled(&file, false).len(), 5);
        assert_eq!(enabled(&file, true).len(), 4);
        v[1]["IsEnabled"] = false.into();
        file.set_text_actions(v);
        assert_eq!(enabled(&file, true)[0].key, "bing");
    }
}
