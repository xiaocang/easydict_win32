//! Main, Mini and Fixed share one surface, with independent ordered service lists.
use super::*;
use easydict_core::AppSettings;
use slint::{ComponentHandle, Model, VecModel};
use std::{collections::BTreeMap, rc::Rc};

type Modes = BTreeMap<String, bool>;
fn services(s: &AppSettings, profile: i32) -> (&[String], &Modes) {
    match profile {
        1 => (
            &s.mini_window_enabled_services,
            &s.mini_window_service_enabled_query,
        ),
        2 => (
            &s.fixed_window_enabled_services,
            &s.fixed_window_service_enabled_query,
        ),
        _ => (
            &s.main_window_enabled_services,
            &s.main_window_service_enabled_query,
        ),
    }
}
pub(super) fn rows(s: &AppSettings, profile: i32) -> Vec<(u8, bool)> {
    let (list, flags) = services(s, profile);
    let mut out = Vec::new();
    for id in list {
        let Some(engine) = engine_index_for_service(id) else {
            continue;
        };
        if out.iter().any(|&(i, _)| i == engine) {
            continue;
        }
        let auto = flags
            .get(id)
            .copied()
            .or_else(|| {
                flags
                    .iter()
                    .find_map(|(k, &v)| (engine_index_for_service(k) == Some(engine)).then_some(v))
            })
            .unwrap_or(true);
        out.push((engine, auto));
    }
    out
}
fn active_plan(file: &SettingsFile, profile: i32, selected: u8) -> Vec<(u8, bool)> {
    let mut plan = if profile == 0 && single_override(file).is_some() {
        vec![(selected, true)]
    } else {
        rows(file.settings(), profile)
    };
    if !file.settings().enable_international_services {
        plan.retain(|&(id, _)| !international_only(id));
    }
    plan
}
// Merge local dictionaries without assigning them numeric network engine IDs.
fn merged(
    file: &SettingsFile,
    profile: i32,
    plan: &[(u8, bool)],
    grammar: bool,
) -> Vec<(ServiceRow, bool)> {
    let mut rows = plan
        .iter()
        .map(|&(id, auto)| {
            (
                ServiceRow {
                    engine: id.into(),
                    name: engine_name(id).into(),
                    provider: icons::provider(id),
                    ..Default::default()
                },
                auto,
            )
        })
        .collect::<Vec<_>>();
    if grammar {
        return rows;
    }
    let (ids, modes) = services(file.settings(), profile);
    for id in ids.iter().filter(|s| s.starts_with("mdx::")) {
        let Some((_, name, _)) = file.dictionary_sources().find(|(key, _, _)| key == id) else {
            continue;
        };
        rows.push((
            ServiceRow {
                engine: -2,
                dictionary_id: id.as_str().into(),
                name: name.into(),
                ..Default::default()
            },
            modes.get(id).copied().unwrap_or(true),
        ));
    }
    if rows.len() > plan.len() {
        rows.sort_by_key(|(row, _)| {
            ids.iter()
                .position(|id| {
                    if row.engine < 0 {
                        id == row.dictionary_id.as_str()
                    } else {
                        engine_index_for_service(id) == Some(row.engine as u8)
                    }
                })
                .unwrap_or(usize::MAX)
        });
    }
    rows
}
fn options(s: &AppSettings, p: i32, single: Option<u8>) -> slint::ModelRc<ServiceOption> {
    let enabled = match single {
        Some(id) => vec![(id, true)],
        None => rows(s, p),
    };
    let count = accounts::count();
    let mut modes = vec![(false, true); usize::from(count)];
    for (key, auto) in services(s, p).1 {
        if let Some(id) = engine_index_for_service(key) {
            modes[id as usize].1 = *auto;
        }
    }
    let mut order = Vec::with_capacity(count as usize);
    for (id, auto) in enabled {
        modes[id as usize] = (true, auto);
        order.push(id);
    }
    order.extend((0..count).filter(|&id| !modes[id as usize].0));
    let choices = order
        .into_iter()
        .map(|id| {
            let (chosen, automatic) = modes[id as usize];
            ServiceOption {
                provider: icons::provider(id),
                engine: id.into(),
                name: engine_name(id).into(),
                available: accounts::available(id),
                international: international_only(id),
                chosen,
                automatic,
            }
        })
        .collect::<Vec<_>>();
    Rc::new(VecModel::from(choices)).into()
}
fn set_mode(list: &mut Vec<String>, flags: &mut Modes, engine: u8, value: i32) {
    let matches = |id: &String| engine_index_for_service(id) == Some(engine);
    flags.retain(|k, _| !matches(k));
    if value == 0 {
        list.retain(|id| !matches(id));
    } else {
        let id = list
            .iter()
            .find(|id| matches(id))
            .cloned()
            .unwrap_or_else(|| {
                let id = engine_id(engine).to_owned();
                list.push(id.clone());
                id
            });
        flags.insert(id, value == 2);
    }
}

fn single_override(file: &SettingsFile) -> Option<u8> {
    file.raw_string("RustSelectedService")
        .and_then(engine_index_for_service)
}

pub fn populate(window: &SettingsWindow, file: &SettingsFile) {
    let s = file.settings();
    let single = single_override(file);
    window.set_international_enabled(s.enable_international_services);
    window.set_proxy_enabled(s.proxy_enabled);
    window.set_proxy_uri(s.proxy_uri.clone().into());
    window.set_proxy_bypass_local(s.proxy_bypass_local);
    window.set_proxy_bypass_china(s.proxy_bypass_china);
    window.set_mini_enabled(s.enable_show_mini_window_hotkey);
    window.set_fixed_enabled(s.enable_show_fixed_window_hotkey);
    window.set_mini_key(s.show_mini_window_hotkey.clone().into());
    window.set_fixed_key(s.show_fixed_window_hotkey.clone().into());
    window.set_main_options(options(s, 0, single));
    window.set_mini_options(options(s, 1, None));
    window.set_fixed_options(options(s, 2, None));
    let weak = window.as_weak();
    window.on_move_service(move |profile, index, step| {
        let Some(window) = weak.upgrade() else { return };
        let model = match profile {
            0 => window.get_main_options(),
            1 => window.get_mini_options(),
            2 => window.get_fixed_options(),
            _ => return,
        };
        let Some(next) = index.checked_add(step) else {
            return;
        };
        if !matches!(step, -1 | 1)
            || index < 0
            || next < 0
            || next as usize >= model.row_count()
            || index as usize >= model.row_count()
        {
            return;
        }
        let mut entries = model.iter().collect::<Vec<_>>();
        entries.swap(index as usize, next as usize);
        let updated = Rc::new(VecModel::from(entries)).into();
        match profile {
            0 => window.set_main_options(updated),
            1 => window.set_mini_options(updated),
            _ => window.set_fixed_options(updated),
        }
    });
}

fn save_profile(
    s: &mut AppSettings,
    profile: i32,
    choices: slint::ModelRc<ServiceOption>,
    single: Option<u8>,
) -> bool {
    let selected = choices
        .iter()
        .filter(|r| r.available && r.chosen)
        .map(|r| (r.engine as u8, r.automatic))
        .collect::<Vec<_>>();
    if single.is_some_and(|id| selected == [(id, true)]) {
        return false;
    }
    let before = rows(s, profile);
    if before == selected {
        return single.is_some();
    }
    let (list, flags) = match profile {
        1 => (
            &mut s.mini_window_enabled_services,
            &mut s.mini_window_service_enabled_query,
        ),
        2 => (
            &mut s.fixed_window_enabled_services,
            &mut s.fixed_window_service_enabled_query,
        ),
        _ => (
            &mut s.main_window_enabled_services,
            &mut s.main_window_service_enabled_query,
        ),
    };
    for &(id, _) in &before {
        if !selected.iter().any(|&(i, _)| i == id) {
            set_mode(list, flags, id, 0)
        }
    }
    for &(id, automatic) in &selected {
        if !before.contains(&(id, automatic)) {
            set_mode(list, flags, id, if automatic { 2 } else { 1 })
        }
    }
    // Reorder only recognized slots. Preserve spelling, unknown plug-ins and
    // disabled accounts so the original app can still use the same settings.
    let mut rank = [usize::MAX; 256];
    for (i, &(id, _)) in selected.iter().enumerate() {
        rank[id as usize] = i;
    }
    let mut slots = Vec::new();
    let mut ids = Vec::new();
    for (index, key) in list.iter().enumerate() {
        if let Some(id) = engine_index_for_service(key) {
            slots.push(index);
            ids.push((id, key.clone()));
        }
    }
    ids.sort_by_key(|(id, _)| rank[*id as usize]);
    for (index, (_, key)) in slots.into_iter().zip(ids) {
        list[index] = key
    }
    true
}

pub fn save(window: &SettingsWindow, file: &mut SettingsFile) {
    let single = single_override(file);
    let s = file.settings_mut();
    s.has_user_configured_services = true;
    s.enable_international_services = window.get_international_enabled();
    s.proxy_enabled = window.get_proxy_enabled();
    s.proxy_uri = window.get_proxy_uri().trim().to_owned();
    s.proxy_bypass_local = window.get_proxy_bypass_local();
    s.proxy_bypass_china = window.get_proxy_bypass_china();
    s.enable_show_mini_window_hotkey = window.get_mini_enabled();
    s.enable_show_fixed_window_hotkey = window.get_fixed_enabled();
    s.show_mini_window_hotkey = nonempty_or(&window.get_mini_key(), "Ctrl+Alt+M");
    s.show_fixed_window_hotkey = nonempty_or(&window.get_fixed_key(), "Ctrl+Alt+F");
    let main_changed = save_profile(s, 0, window.get_main_options(), single);
    save_profile(s, 1, window.get_mini_options(), None);
    save_profile(s, 2, window.get_fixed_options(), None);
    if main_changed {
        file.set_raw_string("RustSelectedService", "");
    }
}

pub fn correction_body(original: &str, corrected: &str, explanation: Option<&str>) -> String {
    let mut body = corrected.to_owned();
    if original.trim() == corrected.trim() {
        body.push_str("\n\n未发现需要修改的地方");
    }
    if let Some(why) = explanation.filter(|s| !s.trim().is_empty()) {
        body.push_str("\n\n修改说明\n");
        body.push_str(why);
    }
    body
}

fn grammar_capable(engine: u8, language: Language, keys: &ProviderKeys, s: &AppSettings) -> bool {
    if let Some(a) = accounts::get(engine) {
        return engine_supports_language(engine, language) && a.grammar(keys.get(engine));
    }
    engine_supports_language(engine, language)
        && match engine {
            CLAUDE | CODEX | COPILOT => keys.cli[(engine - CLAUDE) as usize].enabled,
            LOCAL_AI => keys.foundry.configured(),
            MAGPIE => keys.magpie.configured(),
            10 => true,
            12 => !configured_custom_openai_config(s)
                .endpoint
                .trim()
                .is_empty(),
            2..=7 | 9 | 11 | 13 => !keys.get(engine).trim().is_empty(),
            _ => false,
        }
}

pub fn display_translation(ui: &AppWindow, row: i32, result: &easydict_core::TranslationResult) {
    let detail = if ui.get_grammar_mode() {
        Some((
            Default::default(),
            correction_body(
                &ui.get_source_text(),
                &result.text,
                result.explanation.as_deref(),
            ),
        ))
    } else {
        result.dictionary.as_deref().map(|entry| {
            (
                phonetics::readings(
                    entry,
                    &ui.get_source_text(),
                    &result.text,
                    &result.from,
                    &result.to,
                ),
                entry.body(&result.text, false),
            )
        })
    };
    if row < 0 {
        ui.set_answer_service(result.service.as_str().into());
    } else {
        let model = ui.get_results();
        if let Some(mut item) = model.row_data(row as usize) {
            item.name = result.service.as_str().into();
            model.set_row_data(row as usize, item);
        }
    }
    display(ui, row, result.text.as_str().into(), false, true);
    if let Some((readings, body)) = detail {
        if row < 0 {
            ui.set_readings(readings);
            ui.set_details(body.into());
        } else {
            let model = ui.get_results();
            if let Some(mut item) = model.row_data(row as usize) {
                item.readings = readings;
                item.details = body.into();
                model.set_row_data(row as usize, item);
            }
        }
    }
}

pub fn set_elapsed(ui: &AppWindow, row: i32, elapsed: &str) {
    if row < 0 {
        ui.set_duration(elapsed.into());
        return;
    }
    let model = ui.get_results();
    if let Some(mut item) = model.row_data(row as usize) {
        item.duration = elapsed.into();
        model.set_row_data(row as usize, item);
    }
}

pub(super) fn same_routes(before: &SettingsFile, after: &SettingsFile) -> bool {
    before.settings().enable_international_services
        == after.settings().enable_international_services
        && single_override(before) == single_override(after)
        && (0..3).all(|p| services(before.settings(), p) == services(after.settings(), p))
        && before.dictionary_sources().eq(after.dictionary_sources())
        && before
            .dictionary_sources()
            .all(|(id, _, _)| before.dictionary_resources(id) == after.dictionary_resources(id))
}

// Keep the underlying row indices stable for outstanding requests, history,
// pronunciation and Anki. Only change the order in which Slint renders them.
pub(super) fn reorder(ui: &AppWindow) {
    let rows = ui.get_results();
    let mut kept = Vec::new();
    let mut empty = Vec::new();
    if ui.get_hide_empty() {
        for (idx, row) in rows.iter().enumerate() {
            if row.no_result {
                empty.push(idx as i32)
            } else {
                kept.push(idx as i32)
            }
        }
    }
    if empty.is_empty() {
        ui.set_result_order(Default::default());
    } else {
        kept.extend(empty);
        ui.set_result_order(Rc::new(VecModel::from(kept)).into());
    }
}

pub(super) fn no_result(ui: &AppWindow, row: i32, message: &str) {
    update(ui, row, message.into(), false, false, true);
}

pub fn display(ui: &AppWindow, row: i32, text: slint::SharedString, busy: bool, success: bool) {
    update(ui, row, text, busy, success, false);
}
fn update(
    ui: &AppWindow,
    row: i32,
    text: slint::SharedString,
    busy: bool,
    success: bool,
    empty: bool,
) {
    if row < 0 {
        ui.set_working(busy);
        if !success {
            clear_history_detail(ui);
        }
        if busy {
            ui.set_duration(Default::default());
        }
        ui.set_details(Default::default());
        ui.set_readings(Default::default());
        ui.set_result_text(text);
        return;
    }
    let model = ui.get_results();
    let Some(mut item) = model.row_data(row as usize) else {
        return;
    };
    // Streaming snapshots only change the pending row. Recompute the primary
    // result and busy state when a request starts or finishes.
    if busy && item.busy && !success {
        item.answer = text;
        model.set_row_data(row as usize, item);
        return;
    }
    item.revision = Default::default();
    item.readings = Default::default();
    item.details = Default::default();
    let moved = item.no_result != empty;
    item.no_result = empty;
    if busy {
        item.collapsed = false;
    }
    item.answer = text;
    if busy {
        item.duration = Default::default();
    }
    item.busy = busy;
    item.success = success;
    item.favorite = false;
    model.set_row_data(row as usize, item);
    if moved {
        reorder(ui);
    }
    ui.set_working(model.iter().any(|r| r.busy));
    // Copy and speech in the main toolbar follow the first successful
    // service in configured order, independent of completion order.
    let primary = model.iter().find(|r| r.success).unwrap_or_default();
    ui.set_answer_provider(primary.provider);
    ui.set_answer_service(primary.name);
    ui.set_result_text(primary.answer);
}

pub fn install(
    ui: &AppWindow,
    file: Arc<Mutex<SettingsFile>>,
    engine: Arc<AtomicU8>,
    keys: Arc<Mutex<ProviderKeys>>,
) {
    let weak = ui.as_weak();
    ui.on_toggle_result({
        let weak = weak.clone();
        move |index| {
            let Some(ui) = weak.upgrade() else { return };
            let model = ui.get_results();
            let Some(mut row) = model.row_data(index as usize) else {
                return;
            };
            if row.answer.is_empty() || (row.no_result && ui.get_hide_empty()) {
                return;
            }
            row.collapsed = !row.collapsed;
            model.set_row_data(index as usize, row);
        }
    });
    ui.on_refresh_services({
        let keys = keys.clone();
        let weak = weak.clone();
        let file = file.clone();
        let engine = engine.clone();
        move || {
            let Some(ui) = weak.upgrade() else { return };
            let Ok(file) = file.lock() else { return };
            let index = initial_engine(
                file.raw_string("RustSelectedService"),
                &file.settings().main_window_enabled_services,
            );
            for profile in 0..3 {
                let plan = active_plan(&file, profile, index);
                let model = Rc::new(VecModel::from(
                    merged(&file, profile, &plan, false)
                        .into_iter()
                        .map(|(row, auto)| IdleService {
                            provider: row.provider,
                            name: row.name,
                            automatic: auto,
                        })
                        .collect::<Vec<_>>(),
                ))
                .into();
                match profile {
                    1 => ui.set_mini_services(model),
                    2 => ui.set_fixed_services(model),
                    _ => ui.set_main_services(model),
                }
            }
            drop(file);
            if engine.swap(index, Ordering::Relaxed) != index
                || ui.get_engine_index() != i32::from(index)
            {
                ui.set_engine_index(index.into());
                ui.set_service_name(engine_name(index).into());
                sync_credential_ui(&ui, index, keys.as_ref());
            }
        }
    });
    ui.on_open_profile({
        let weak = weak.clone();
        move |profile, text| {
            let Some(ui) = weak.upgrade() else { return };
            saved::after_edit(&ui, move |ui| {
                saved::dismiss(ui);
                if ui.get_guide_open() {
                    ui.invoke_leave_guide();
                }
                ui.invoke_invalidate_translation();
                ui.set_profile_index(profile);
                ui.set_next_profile(profile);
                ui.set_source_text(text.clone());
                ui.set_result_text("".into());
                let _ = ui.window().show();
                if let Some(hwnd) = main_handle(&ui) {
                    tray::activate_window(hwnd);
                }
                if text.trim().is_empty() {
                    ui.invoke_focus_input();
                    ui.set_status_text("请输入要翻译的文本".into());
                } else {
                    ui.invoke_submit_profile(profile, false, false);
                }
            });
        }
    });
    ui.on_use_answer({
        let weak = weak.clone();
        move |idx, speak| {
            let Some(ui) = weak.upgrade() else { return };
            let Some(row) = ui.get_results().row_data(idx as usize) else {
                return;
            };
            if !row.success {
                return;
            }
            if speak {
                ui.invoke_speak_result(idx);
            } else {
                let old = ui.get_result_text();
                ui.set_result_text(row.answer);
                ui.invoke_copy_result();
                ui.set_result_text(old);
            }
        }
    });
    ui.on_translate({
        let weak = weak.clone();
        move |screenshot| {
            if let Some(ui) = weak.upgrade() {
                if ui.get_guide_open() {
                    ui.invoke_leave_guide();
                }
                saved::after_edit(&ui, move |ui| {
                    saved::dismiss(ui);
                    ui.invoke_submit_profile(i32::from(screenshot), screenshot, false);
                });
            }
        }
    });
    let last_group = std::cell::RefCell::new(slint::SharedString::default());
    ui.on_submit_profile(move |profile, screenshot, explicit| {
        let Some(ui) = weak.upgrade() else { return };
        let Ok(file) = file.lock() else { return };
        ui.invoke_dismiss_suggestions();
        let mut plan = active_plan(&file, profile, engine.load(Ordering::Relaxed));
        let settings = file.settings();
        let explain = settings.grammar_include_explanations;
        let (from, to) = settings.active_languages();
        let first = Language::from_code(from);
        let second = Language::from_code(to);
        let infer = ui.get_auto_direction() || first.is_auto();
        let source = if explicit && infer {
            languages::direction(&ui.get_source_text(), first, second).0
        } else {
            first
        };
        let requested =
            explicit || (!ui.get_auto_direction() && first == second && !first.is_auto());
        let mut correct = false;
        if requested {
            let Ok(credentials) = keys.lock() else { return };
            let available: Vec<_> = plan
                .iter()
                .copied()
                .filter(|&(idx, _)| grammar_capable(idx, source, &credentials, settings))
                .collect();
            if !available.is_empty() {
                plan = available;
                correct = true;
            } else if explicit {
                drop(credentials);
                drop(file);
                ui.invoke_invalidate_translation();
                ui.set_result_text("".into());
                ui.set_status_text("请在翻译服务中启用并配置支持纠错的 AI 引擎。".into());
                return;
            }
        }
        let fallback = requested && !correct;
        let services = merged(&file, profile, &plan, correct);
        drop(file);
        let refine = !correct
            && (ui.get_ai_context() || ui.get_ai_words())
            && plan
                .first()
                .is_some_and(|&(engine, _)| refinement::supported(engine));
        let compact = !refine
            && services.len() == 1
            && profile == 0
            && matches!(plan.as_slice(), [(_, true)]);
        if !compact
            && correct == ui.get_grammar_mode()
            && fallback == ui.get_grammar_fallback()
            && profile == ui.get_profile_index()
            && screenshot == ui.get_screenshot_query()
            && *last_group.borrow() == ui.get_source_text()
            && ui.get_results().iter().any(|row| row.busy)
        {
            return;
        }
        if correct != ui.get_grammar_mode()
            || fallback != ui.get_grammar_fallback()
            || !compact
            || ui.get_profile_index() != profile
            || ui.get_results().row_count() > 0
        {
            ui.invoke_invalidate_translation();
        }
        ui.set_profile_index(profile);
        ui.set_screenshot_query(screenshot);
        ui.set_grammar_mode(correct);
        ui.set_grammar_fallback(fallback);
        ui.set_include_explanations(explain);
        if correct {
            ui.set_query_language(source.code().into());
        } else if fallback {
            let target = if source == Language::English {
                Language::SimplifiedChinese
            } else {
                Language::English
            };
            ui.set_query_language(target.code().into());
        } else {
            ui.set_query_language(Default::default());
        }
        if ui.get_source_text().trim().is_empty() {
            ui.invoke_invalidate_translation();
            ui.set_result_text("请先输入要翻译的文本".into());
            return;
        }
        ui.set_next_profile(0);
        if compact {
            ui.invoke_query_service(plan[0].0.into(), -1, screenshot);
            return;
        }
        ui.set_result_text("".into());
        if services.is_empty() {
            ui.set_status_text("当前窗口没有可用的翻译服务，请在设置中选择。".into());
            return;
        }
        last_group.replace(ui.get_source_text());
        let results = services
            .iter()
            .map(|(row, _)| row.clone())
            .collect::<Vec<_>>();
        ui.set_result_order(Default::default());
        ui.set_results(Rc::new(VecModel::from(results)).into());
        ui.set_status_text("点击查询可单独使用一项服务".into());
        for (idx, (row, auto)) in services.into_iter().enumerate() {
            if !auto {
                continue;
            }
            if row.engine < 0 {
                ui.invoke_query_dictionary(idx as i32)
            } else {
                ui.invoke_query_service(row.engine, idx as i32, screenshot)
            }
        }
    });
}

#[cfg(test)]
pub(super) mod tests {
    use super::*;
    mod controls {
        use slint::{
            ComponentHandle, Model,
            platform::{PointerEventButton, WindowEvent},
        };
        slint::slint! {
            #[edition = "1.19"]
            import { WindowServices,ServiceOption } from "profiles.slint";
            export component Fixture inherits Window {
                in-out property <[ServiceOption]> entries;
                callback moved(int,int);
                WindowServices {
                    heading: "Mini";
                    options <=> root.entries;
                    international-enabled: true;
                    move-row(i,d)=>{ root.moved(i,d); }
                }
            }
        }
        pub(super) fn exercise() {
            let ui = Fixture::new().unwrap();
            ui.set_entries(
                std::rc::Rc::new(slint::VecModel::from(vec![
                    ServiceOption {
                        name: "A".into(),
                        available: true,
                        automatic: true,
                        ..Default::default()
                    },
                    ServiceOption {
                        name: "B".into(),
                        available: true,
                        automatic: true,
                        ..Default::default()
                    },
                ]))
                .into(),
            );
            let window = ui.window();
            window.dispatch_event(WindowEvent::Resized {
                size: slint::LogicalSize::new(500., 108.),
            });
            let click = |x, y| {
                let position = slint::LogicalPosition::new(x, y);
                let button = PointerEventButton::Left;
                window.dispatch_event(WindowEvent::PointerPressed { position, button });
                window.dispatch_event(WindowEvent::PointerReleased { position, button });
            };
            click(10., 54.);
            assert!(ui.get_entries().row_data(0).unwrap().chosen);
            click(480., 54.);
            assert!(!ui.get_entries().row_data(0).unwrap().automatic);
            let moved = std::rc::Rc::new(std::cell::Cell::new(None));
            ui.on_moved({
                let moved = moved.clone();
                move |i, d| moved.set(Some((i, d)))
            });
            click(472., 15.);
            click(482., 54.);
            assert_eq!(moved.get(), Some((0, 1)));
            // The next click must apply to the new occupant of this row.
            let swapped = ui.get_entries().iter().collect::<Vec<_>>();
            ui.set_entries(
                std::rc::Rc::new(slint::VecModel::from(vec![
                    swapped[1].clone(),
                    swapped[0].clone(),
                ]))
                .into(),
            );
            click(10., 54.);
            assert!(ui.get_entries().row_data(0).unwrap().chosen);
            assert!(!ui.get_entries().row_data(1).unwrap().automatic);
            click(482., 90.);
            assert_eq!(moved.get(), Some((0, 1)));
            click(440., 90.);
            assert_eq!(moved.get(), Some((1, -1)));
        }
    }
    fn manual(model: slint::ModelRc<ServiceOption>, engine: u8) {
        let idx = model
            .iter()
            .position(|r| r.engine == i32::from(engine))
            .unwrap();
        let mut option = model.row_data(idx).unwrap();
        option.chosen = true;
        option.automatic = false;
        model.set_row_data(idx, option);
    }
    fn order_roundtrip(config: &SettingsWindow) {
        let path = std::env::temp_dir().join(format!("easydict-order-{}.json", std::process::id()));
        let mut file = SettingsFile::defaults(&path);
        let s = file.settings_mut();
        s.main_window_enabled_services = vec!["youdao".into(), "google".into()];
        s.mini_window_enabled_services = vec![
            "Ollama".into(),
            "mdx::local".into(),
            "GOOGLE_WEB".into(),
            "youdao".into(),
        ];
        s.fixed_window_enabled_services = vec!["google".into(), "youdao".into()];
        s.mini_window_service_enabled_query
            .insert("mdx::local".into(), false);
        populate(config, &file);
        config.invoke_move_service(1, 0, -1);
        config.invoke_move_service(1, 1, 2);
        config.invoke_move_service(1, 0, 1);
        config.invoke_move_service(2, 1, -1);
        manual(config.get_mini_options(), GOOGLE_DICT);
        save(config, &mut file);
        file.save().unwrap();
        let copy = SettingsFile::load_or_default(&path).unwrap();
        std::fs::remove_file(path).unwrap();
        assert_eq!(
            copy.settings().mini_window_enabled_services,
            ["GOOGLE_WEB", "mdx::local", "Ollama", "youdao"]
        );
        assert!(!copy.settings().mini_window_service_enabled_query["mdx::local"]);
        assert_eq!(rows(copy.settings(), 0), [(0, true), (1, true)]);
        assert_eq!(
            rows(copy.settings(), 1),
            [(GOOGLE_DICT, false), (10, true), (0, true)]
        );
        assert_eq!(rows(copy.settings(), 2), [(0, true), (1, true)]);
        populate(config, &copy);
        let first = config.get_mini_options().row_data(0).unwrap();
        assert!(first.chosen && !first.automatic && first.engine == i32::from(GOOGLE_DICT));
        config.invoke_move_service(1, 1, -1);
        populate(config, &copy);
        assert_eq!(config.get_mini_options().row_data(0).unwrap(), first);
    }
    // Runs in the existing Slint test platform, which has one event loop per thread.
    pub(crate) fn routing_and_controls(config: &SettingsWindow) {
        controls::exercise();
        order_roundtrip(config);
        let mut file = SettingsFile::defaults(std::path::Path::new("test"));
        file.set_raw_string("RustSelectedService", "ollama");
        file.settings_mut().fixed_window_enabled_services =
            vec!["ollama".into(), "google".into(), "custom-openai".into()];
        populate(config, &file);
        assert_eq!(config.get_main_options().row_data(0).unwrap().engine, 10);
        config.set_mini_enabled(true);
        config.set_fixed_enabled(true);
        manual(config.get_fixed_options(), 1);
        save(config, &mut file);
        assert_eq!(file.raw_string("RustSelectedService"), Some("ollama"));
        assert_eq!(
            &shortcuts(file.settings())[4..],
            &[Some("Ctrl+Alt+M"), Some("Ctrl+Alt+F")]
        );
        manual(config.get_main_options(), 1);
        config.invoke_move_service(0, 2, -1);
        config.invoke_move_service(0, 1, -1);
        save(config, &mut file);
        assert_eq!(file.raw_string("RustSelectedService"), Some(""));
        assert_eq!(rows(file.settings(), 0), [(1, false), (10, true)]);
        let ui = AppWindow::new().unwrap();
        let file = Arc::new(Mutex::new(file));
        install(&ui, file.clone(), Default::default(), Default::default());
        ui.set_source_text("original".into());
        ui.on_invalidate_translation({
            let weak = ui.as_weak();
            move || weak.unwrap().set_results(Default::default())
        });
        let seen = Rc::new(std::cell::RefCell::new(Vec::new()));
        ui.on_query_service({
            let seen = seen.clone();
            move |engine, row, ocr| seen.borrow_mut().push((engine, row, ocr))
        });
        ui.invoke_refresh_services();
        assert_eq!(ui.get_main_services().row_count(), 2);
        assert!(!ui.get_main_services().row_data(0).unwrap().automatic);
        assert_eq!(ui.get_fixed_services().row_count(), 3);
        assert!(seen.borrow().is_empty());
        ui.set_next_profile(2);
        ui.invoke_submit_profile(ui.get_next_profile(), false, false);
        assert_eq!(ui.get_next_profile(), 0);
        assert_eq!(seen.take(), [(10, 0, false), (12, 2, false)]);
        assert_eq!(ui.get_results().row_count(), 3);
        assert_eq!(ui.get_results().row_data(1).unwrap().engine, 1);
        display(&ui, 0, "".into(), true, false);
        ui.invoke_submit_profile(2, false, false);
        assert!(seen.borrow().is_empty());
        assert!(ui.get_working());
        display(&ui, 0, "partial".into(), true, false);
        assert_eq!(ui.get_results().row_data(0).unwrap().answer, "partial");
        assert!(ui.get_working());
        display(&ui, 2, "last".into(), false, true);
        assert!(ui.get_working());
        display(&ui, 0, "first".into(), false, true);
        assert!(!ui.get_working());
        set_elapsed(&ui, 0, "48 ms");
        assert_eq!(ui.get_results().row_data(0).unwrap().duration, "48 ms");
        assert_eq!(ui.get_result_text(), "first");
        assert_eq!(ui.get_results().row_data(2).unwrap().answer, "last");
        // Out-of-order empty completions do not move the slots used by callbacks.
        let order = || ui.get_result_order().iter().collect::<Vec<_>>();
        no_result(&ui, 1, "no match");
        assert_eq!(order(), [0, 2, 1]);
        ui.invoke_toggle_result(1);
        assert!(!ui.get_results().row_data(1).unwrap().collapsed);
        ui.invoke_toggle_result(2);
        assert!(ui.get_results().row_data(2).unwrap().collapsed);
        no_result(&ui, 0, "no match");
        assert_eq!(order(), [2, 0, 1]);
        assert_eq!(ui.get_result_text(), "last");
        ui.set_hide_empty(false);
        reorder(&ui);
        assert!(order().is_empty());
        ui.invoke_toggle_result(1);
        assert!(ui.get_results().row_data(1).unwrap().collapsed);
        ui.set_hide_empty(true);
        reorder(&ui);
        display(&ui, 1, "".into(), true, false);
        assert_eq!(order(), [1, 2, 0]);
        assert!(!ui.get_results().row_data(1).unwrap().collapsed);
        display(&ui, 1, "read error".into(), false, false);
        assert_eq!(order(), [1, 2, 0]);
        display(&ui, 0, "first".into(), false, true);
        assert!(order().is_empty());
        assert_eq!(ui.get_result_text(), "first");
        ui.invoke_translate(true);
        assert_eq!(seen.take(), [(0, 0, true)]);
        assert_eq!(ui.get_profile_index(), 1);
        ui.invoke_translate(false);
        assert_eq!(seen.take(), [(10, 1, false)]);
        assert_eq!(ui.get_profile_index(), 0);
        assert_eq!(ui.get_results().row_count(), 2);
        let rich = easydict_core::TranslationResult {
            explanation: None,
            service: "Google Translate".into(),
            text: "世界".into(),
            from: "en".into(),
            to: "zh".into(),
            dictionary: easydict_core::dictionary::Dictionary {
                uk: "wɜːld".into(),
                us: "wɜːld".into(),
                definitions: vec![easydict_core::dictionary::Definition {
                    pos: "n.".into(),
                    meanings: vec!["全球".into()],
                }],
                examples: vec!["Hello world".into()],
                ..Default::default()
            }
            .boxed(),
        };
        display_translation(&ui, 1, &rich);
        let item = ui.get_results().row_data(1).unwrap();
        assert_eq!(item.answer, "世界");
        assert_eq!(item.readings.row_count(), 2);
        assert_eq!(item.readings.row_data(0).unwrap().label, "英 /wɜːld/");
        assert!(item.details.contains("n. 全球"));
        assert!(item.details.contains("Hello world"));
        let weak = ui.as_weak();
        ui.on_speak_result(move |row| {
            assert_eq!(crate::speech::answer(&weak.unwrap(), row).unwrap(), "世界")
        });
        let weak = ui.as_weak();
        ui.on_copy_result(move || assert_eq!(weak.unwrap().get_result_text(), "世界"));
        ui.invoke_use_answer(1, true);
        ui.invoke_use_answer(1, false);
        display(&ui, 1, "stream".into(), true, false);
        assert!(ui.get_results().row_data(1).unwrap().readings.row_count() == 0);
        ui.set_results(Default::default());
        display_translation(&ui, -1, &rich);
        assert!(ui.get_details().contains("Hello world"));
        assert_eq!(ui.get_result_text(), "世界");
        display(&ui, -1, "other".into(), true, false);
        assert!(ui.get_readings().row_count() == 0 && ui.get_details().is_empty());
        {
            let mut config = file.lock().unwrap();
            let settings = config.settings_mut();
            settings.first_language = "en".into();
            settings.second_language = "en".into();
            settings.grammar_include_explanations = false;
        }
        ui.set_auto_direction(false);
        ui.invoke_submit_profile(0, false, false);
        assert_eq!(seen.take(), [(10, -1, false)]);
        assert!(ui.get_grammar_mode() && !ui.get_include_explanations());
        assert_eq!(ui.get_query_language(), "en");
        ui.invoke_submit_profile(1, false, false);
        assert_eq!(seen.take(), [(0, 0, false)]);
        assert!(!ui.get_grammar_mode() && ui.get_grammar_fallback());
        assert_eq!(ui.get_query_language(), "zh");
        ui.invoke_submit_profile(1, false, true);
        assert!(seen.take().is_empty());
        assert!(ui.get_status_text().contains("AI"));
        {
            let mut data = file.lock().unwrap();
            let s = data.settings_mut();
            s.first_language = "auto".into();
            s.second_language = "zh".into();
            s.main_window_enabled_services = vec!["caiyun".into(), "niutrans".into()];
            s.mini_window_enabled_services =
                vec!["NiuTrans".into(), "Caiyun".into(), "Volcano".into()];
            s.fixed_window_enabled_services = vec!["caiyun".into()];
            populate(config, &data);
            manual(config.get_mini_options(), CAIYUN);
            config.invoke_move_service(1, 2, -1);
            config.invoke_move_service(1, 1, -1);
            config.invoke_move_service(1, 2, -1);
            save(config, &mut data);
            assert_eq!(
                rows(data.settings(), 1),
                [(VOLCANO, true), (CAIYUN, false), (NIUTRANS, true)]
            );
        }
        ui.invoke_refresh_services();
        ui.invoke_translate(true);
        assert_eq!(
            seen.take(),
            [(VOLCANO as i32, 0, true), (NIUTRANS as i32, 2, true)]
        );
        assert_eq!(ui.get_results().row_data(1).unwrap().name, "Caiyun");
        ui.invoke_translate(false);
        assert_eq!(
            seen.take(),
            [(CAIYUN as i32, 0, false), (NIUTRANS as i32, 1, false)]
        );
        ui.invoke_submit_profile(2, false, false);
        assert_eq!(seen.take(), [(CAIYUN as i32, 0, false)]);
        ui.invoke_submit_profile(2, false, true);
        assert!(seen.take().is_empty());
        {
            let mut file = file.lock().unwrap();
            let settings = file.settings_mut();
            settings.mini_window_enabled_services = vec!["google".into(), "google_web".into()];
            settings.mini_window_service_enabled_query.clear();
            settings
                .mini_window_service_enabled_query
                .insert("google".into(), false);
        }
        ui.invoke_refresh_services();
        ui.invoke_translate(true);
        assert_eq!(seen.take(), [(GOOGLE_DICT as i32, 1, true)]);
        assert_eq!(ui.get_results().row_data(0).unwrap().engine, 1);
        {
            let mut file = file.lock().unwrap();
            file.settings_mut()
                .mini_window_enabled_services
                .push("ollama".into());
            populate(config, &file);
            assert!(config.get_international_enabled());
            config.set_international_enabled(false);
            assert!(!config.get_proxy_enabled());
            assert!(config.get_proxy_bypass_local());
            config.set_proxy_enabled(true);
            config.set_proxy_uri(" http://localhost:9000 ".into());
            config.set_proxy_bypass_local(false);
            config.set_proxy_bypass_china(true);
            save(config, &mut file);
            assert!(!file.settings().enable_international_services);
            assert!(file.settings().proxy_enabled && file.settings().proxy_bypass_china);
            assert!(!file.settings().proxy_bypass_local);
            assert_eq!(file.settings().proxy_uri, "http://localhost:9000");
            assert_eq!(
                file.settings().mini_window_enabled_services,
                ["google", "google_web", "ollama"]
            );
        }
        ui.invoke_invalidate_translation();
        ui.invoke_refresh_services();
        ui.invoke_translate(true);
        assert_eq!(seen.take(), [(10, 0, true)]);
        assert_eq!(ui.get_results().row_count(), 1);
        assert_eq!(ui.get_results().row_data(0).unwrap().name, "Ollama");
        assert!(correction_body("abc", "abc", None).contains("未发现"));
        assert!(correction_body("abc", "ABC", Some("case")).ends_with("case"));
    }
    #[test]
    fn imported_dictionary_order_and_manual_mode() {
        let path = std::env::temp_dir().join(format!("mdx-{}.json", uuid::Uuid::new_v4()));
        let mut file = SettingsFile::load_or_default(&path).unwrap();
        file.import_dictionary("mdx::x", "Local", "local.mdx", &["配图.mdd".into()]);
        file.save().unwrap();
        let mut file = SettingsFile::load_or_default(&path).unwrap();
        std::fs::remove_file(&path).unwrap();
        assert_eq!(
            file.dictionary_resources("mdx::x").unwrap(),
            [std::path::PathBuf::from("配图.mdd")]
        );
        let s = file.settings_mut();
        s.main_window_enabled_services = vec!["mdx::x".into(), "google".into()];
        s.main_window_service_enabled_query
            .insert("mdx::x".into(), false);
        let plan = rows(s, 0);
        let items = merged(&file, 0, &plan, false);
        assert_eq!(items.len(), 2);
        assert_eq!(items[0].0.dictionary_id, "mdx::x");
        assert!(!items[0].1);
        assert_eq!(merged(&file, 0, &plan, true).len(), 1);
    }
    #[test]
    fn separate_google_modes_preserve_order_and_unavailable_providers() {
        let mut s = AppSettings::default();
        s.mini_window_enabled_services = vec![
            "ollama".into(),
            "google".into(),
            "google_web".into(),
            "mdx::local".into(),
        ];
        s.mini_window_service_enabled_query
            .insert("GOOGLE_WEB".into(), false);
        assert_eq!(rows(&s, 1), [(10, true), (1, true), (GOOGLE_DICT, false)]);
        assert_eq!(rows(&s, 2), [(0, true)]);
        set_mode(
            &mut s.mini_window_enabled_services,
            &mut s.mini_window_service_enabled_query,
            1,
            0,
        );
        assert_eq!(
            s.mini_window_enabled_services,
            ["ollama", "google_web", "mdx::local"]
        );
        set_mode(
            &mut s.mini_window_enabled_services,
            &mut s.mini_window_service_enabled_query,
            10,
            1,
        );
        assert_eq!(rows(&s, 1), [(10, false), (GOOGLE_DICT, false)]);
    }
}
