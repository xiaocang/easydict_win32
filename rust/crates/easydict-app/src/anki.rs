//! Explicit single-note export from a completed result, independent of history retention.
mod client;
use super::*;
use client::Anki;
use easydict_core::AppSettings;
use slint::{ComponentHandle, Model, ModelRc, SharedString, VecModel};
use std::{cell::RefCell, collections::BTreeMap, rc::Rc};
type Fields = BTreeMap<String, String>;
type Templates = BTreeMap<String, Fields>;

slint::slint! {
    #[edition = "1.19"]
    import { VerticalBox, HorizontalBox, LineEdit, TextEdit, Button, ComboBox, CheckBox, ScrollView } from "std-widgets.slint";
    export struct Field { label:string, value:string }
    export component AnkiWindow inherits Window {
        title: root.setup?"Easydict · Anki 设置":"Easydict · 添加到 Anki";
        preferred-width:490px; preferred-height:540px;
        min-width:400px; min-height:400px;
        in property<bool> setup;
        in-out property<bool> use-anki;
        in-out property<bool> quick;
        in-out property<bool> remember;
        in-out property<bool> preferred;
        in-out property<string> endpoint;
        in property<[string]> decks;
        in property<[string]> models;
        in-out property<int> deck;
        in-out property<int> note-type;
        in-out property<[Field]> fields;
        in property<string> status;
        in property<bool> busy;
        in property<bool> sending;
        callback connect-now();
        callback changed();
        callback load-fields();
        callback confirm();
        callback dismiss();
        VerticalBox {
            padding:16px;spacing:10px;
            if root.setup: CheckBox {text:"启用 Anki 制卡";checked <=> root.use-anki;}
            if root.setup && root.use-anki: VerticalBox {
                HorizontalBox {
                    LineEdit {text <=> root.endpoint;placeholder-text:"http://127.0.0.1:8765/";horizontal-stretch:1;edited(v)=>{root.changed();}}
                    Button {text:"连接";enabled:!root.busy;clicked=>{root.connect-now();}}
                }
                HorizontalBox {
                    CheckBox {text:"快速添加";checked <=> root.quick;}
                    CheckBox {text:"记住上次选择";checked <=> root.remember;}
                    CheckBox {text:"优先显示 Anki";checked <=> root.preferred;}
                }
                Text {text:"快速添加会跳过预览。点击 Anki 时，卡片内容将直接发送到上述地址。";font-size:12px;wrap:word-wrap;}
            }
            if !root.setup: Text {text:"发送至 "+root.endpoint;wrap:word-wrap;font-size:12px;}
            if root.use-anki && root.decks.length>0: VerticalBox {
                HorizontalBox {
                    Text {text:"牌组";width:72px;vertical-alignment:center;}
                    ComboBox {model:root.decks;current-index <=> root.deck;enabled:!root.busy;horizontal-stretch:1;}
                }
                HorizontalBox {
                    Text {text:"笔记类型";width:72px;vertical-alignment:center;}
                    ComboBox {model:root.models;current-index <=> root.note-type;enabled:!root.busy;horizontal-stretch:1;selected(v)=>{root.load-fields();}}
                }
            }
            if root.setup && root.use-anki: Text {text:"字段模板支持 {Word} 原文、{Translation} 译文、{Phonetic} 音标和 {Definition} 释义。";wrap:word-wrap;font-size:13px;}
            ScrollView {
                vertical-stretch:1;
                VerticalLayout {
                    alignment:start;spacing:6px;
                    for field in root.fields: VerticalLayout {
                        visible:root.use-anki;
                        Text {text:field.label;font-weight:600;}
                        if root.setup: TextEdit {text:field.value;height:68px;edited(t)=>{field.value=t;}}
                        if !root.setup: Text {text:field.value;wrap:word-wrap;}
                    }
                }
            }
            Text {text:root.status;wrap:word-wrap;font-size:13px;}
            HorizontalBox {
                Button {text:"关闭";enabled:!root.sending;clicked=>{root.dismiss();}}
                Button {text:root.setup?"保存设置":"添加笔记";primary:true;
                    enabled:!root.busy && ((root.setup && !root.use-anki) || (root.fields.length>0 && root.deck>=0 && root.note-type>=0));
                    clicked=>{root.confirm();}}
            }
        }
    }
}

fn escape(s: &str) -> String {
    s.replace('&', "&amp;")
        .replace('<', "&lt;")
        .replace('>', "&gt;")
        .replace('"', "&quot;")
        .replace('\'', "&#39;")
        .replace("\r\n", "\n")
        .replace('\n', "<br>")
}
struct Values([String; 4]);
impl Values {
    fn new(entry: &HistoryEntry) -> Self {
        let mut readings = vec![];
        let mut defs = vec![];
        if let Some(d) = &entry.dictionary {
            for v in [&d.uk, &d.us, &d.source_reading, &d.target_reading] {
                if !v.trim().is_empty() {
                    readings.push(v.as_str());
                }
            }
            for def in &d.definitions {
                defs.push(
                    format!("{} {}", def.pos, def.meanings.join("; "))
                        .trim()
                        .to_string(),
                );
            }
        }
        // MDX stores the complete plain definition once, as the translation.
        if defs.is_empty() && entry.service_id.starts_with("mdx::") {
            defs.push(entry.translation.clone());
        }
        Self([
            escape(&entry.source),
            escape(&entry.translation),
            escape(&readings.join(" ")),
            escape(&defs.join("\n")),
        ])
    }
    fn expand(&self, mut template: &str) -> String {
        let mut out = String::new();
        while let Some((before, rest)) = template.split_once('{') {
            out.push_str(before);
            if let Some((i, key)) = ["Word}", "Translation}", "Phonetic}", "Definition}"]
                .iter()
                .enumerate()
                .find(|(_, key)| {
                    rest.get(..key.len())
                        .is_some_and(|s| s.eq_ignore_ascii_case(key))
                })
            {
                out.push_str(&self.0[i]);
                template = &rest[key.len()..];
            } else {
                out.push('{');
                template = rest;
            }
        }
        out.push_str(template);
        out
    }
}
fn target(s: &AppSettings, t: &Templates) -> (String, String) {
    if s.anki_remember_last
        && !s.anki_last_deck.trim().is_empty()
        && !s.anki_last_model.trim().is_empty()
        && t.get(&s.anki_last_model)
            .is_some_and(|fields| !fields.is_empty())
    {
        (s.anki_last_deck.clone(), s.anki_last_model.clone())
    } else {
        (s.anki_deck.clone(), s.anki_model.clone())
    }
}
fn model<T: Clone + 'static>(v: Vec<T>) -> ModelRc<T> {
    Rc::new(VecModel::from(v)).into()
}
fn items(v: Vec<String>) -> ModelRc<SharedString> {
    model(v.into_iter().map(SharedString::from).collect())
}
fn selected(list: ModelRc<SharedString>, i: i32) -> Option<String> {
    list.row_data(i as usize).map(|s| s.to_string())
}

#[derive(Default)]
struct Draft {
    templates: Templates,
    active: String,
    entry: Option<Values>,
    preferred: (String, String),
    generation: u64,
}
type State = Rc<RefCell<Draft>>;
type File = Arc<Mutex<SettingsFile>>;
fn reset(ui: &AnkiWindow, state: &State) {
    let mut d = state.borrow_mut();
    d.generation += 1;
    d.active.clear();
    ui.set_fields(Default::default());
    ui.set_decks(Default::default());
    ui.set_models(Default::default());
    ui.set_deck(-1);
    ui.set_note_type(-1);
    ui.set_status(Default::default());
    ui.set_busy(false);
}
fn remember_fields(ui: &AnkiWindow, d: &mut Draft) {
    if ui.get_setup() && !d.active.is_empty() && ui.get_fields().row_count() > 0 {
        d.templates.insert(
            d.active.clone(),
            ui.get_fields()
                .iter()
                .map(|f| (f.label.to_string(), f.value.to_string()))
                .collect(),
        );
    }
}
fn run<T: Send + 'static>(
    ui: &AnkiWindow,
    state: &State,
    work: impl FnOnce(Anki) -> Result<T, &'static str> + Send + 'static,
    done: impl FnOnce(&AnkiWindow, T) + 'static,
) {
    let endpoint = ui.get_endpoint().to_string();
    let generation = {
        let mut d = state.borrow_mut();
        d.generation += 1;
        d.generation
    };
    ui.set_busy(true);
    ui.set_status(
        if ui.get_sending() {
            "正在添加笔记…"
        } else {
            "正在连接 Anki…"
        }
        .into(),
    );
    // Only plain data crosses the thread boundary. Keep Slint callbacks on the UI thread.
    let (tx, rx) = tokio::sync::oneshot::channel();
    let weak = ui.as_weak();
    let state = state.clone();
    if slint::spawn_local(async move {
        let result = rx.await.unwrap_or(Err("Anki 工作线程已退出"));
        let Some(ui) = weak.upgrade() else { return };
        if generation != state.borrow().generation {
            return;
        }
        ui.set_busy(false);
        let sending = ui.get_sending();
        ui.set_sending(false);
        ui.set_status(Default::default());
        match result {
            Ok(v) => done(&ui, v),
            Err(e) => {
                if sending {
                    ui.set_fields(Default::default());
                }
                ui.set_status(
                    if sending {
                        format!("{e}。请先检查 Anki 中是否已添加，再决定是否重试。")
                    } else {
                        e.to_owned()
                    }
                    .into(),
                );
            }
        }
    })
    .is_err()
    {
        ui.set_busy(false);
        ui.set_sending(false);
        ui.set_status("无法启动 Anki 任务".into());
        return;
    }
    let _ = std::thread::Builder::new()
        .name("easydict-anki".into())
        .spawn(move || {
            let _ = tx.send(Anki::new(&endpoint).and_then(work));
        });
}

fn load_fields(ui: &AnkiWindow, state: &State) {
    let Some(name) = selected(ui.get_models(), ui.get_note_type()) else {
        return;
    };
    let mut d = state.borrow_mut();
    remember_fields(ui, &mut d);
    d.active.clear();
    drop(d);
    ui.set_fields(Default::default());
    let saved = state.clone();
    let query = name.clone();
    run(
        ui,
        state,
        move |client| client.fields(&query),
        move |ui, names| {
            let mut d = saved.borrow_mut();
            let defaults = d.templates.get(&name);
            let mut mapping = Fields::new();
            let fields = names
                .into_iter()
                .enumerate()
                .map(|(i, label)| {
                    let template = defaults
                        .and_then(|m| m.get(&label))
                        .map(String::as_str)
                        .unwrap_or(match i {
                            0 => "{Word}",
                            1 if d.entry.as_ref().is_some_and(|v| v.0[1].trim().is_empty()) => {
                                "{Definition}"
                            }
                            1 => "{Translation}",
                            _ => "",
                        });
                    mapping.insert(label.clone(), template.to_owned());
                    Field {
                        label: label.into(),
                        value: d
                            .entry
                            .as_ref()
                            .map_or_else(|| template.to_owned(), |values| values.expand(template))
                            .into(),
                    }
                })
                .collect::<Vec<_>>();
            d.templates.insert(name.clone(), mapping);
            d.active = name;
            ui.set_fields(model(fields));
        },
    );
}

fn connect(ui: &AnkiWindow, state: &State) {
    reset(ui, state);
    let next = state.clone();
    run(
        ui,
        state,
        |c| c.catalog(),
        move |ui, (decks, models)| {
            let (deck, note) = next.borrow().preferred.clone();
            let pick = |names: &[String], value: &str| {
                names
                    .iter()
                    .position(|n| n == value)
                    .map(|n| n as i32)
                    .unwrap_or(if ui.get_setup() { 0 } else { -1 })
            };
            let (di, mi) = (pick(&decks, &deck), pick(&models, &note));
            ui.set_decks(items(decks));
            ui.set_models(items(models));
            ui.set_deck(di);
            ui.set_note_type(mi);
            if mi >= 0 {
                load_fields(ui, &next);
            }
            if di < 0 || mi < 0 {
                ui.set_status("上次的目标已不可用，请重新选择。".into());
            }
        },
    );
}

fn persist(file: &File, edit: impl FnOnce(&mut AppSettings)) -> bool {
    let Ok(mut guard) = file.lock() else {
        return false;
    };
    let mut next = guard.clone();
    edit(next.settings_mut());
    if next.save().is_err() {
        return false;
    }
    *guard = next;
    true
}
fn add(ui: &AnkiWindow, state: &State, file: File, deck: String, note: String) {
    let d = state.borrow();
    let Some(mapping) = d.templates.get(&note).filter(|m| !m.is_empty()).cloned() else {
        return;
    };
    let Some(values) = &d.entry else { return };
    let fields: Fields = mapping
        .iter()
        .map(|(k, v)| (k.clone(), values.expand(v)))
        .collect();
    drop(d);
    let destination = ui.get_endpoint();
    let pair = (deck.clone(), note.clone());
    ui.set_sending(true);
    run(
        ui,
        state,
        move |client| client.add(&deck, &note, &fields),
        move |ui, _| {
            let saved = persist(&file, |s| {
                if s.anki_endpoint != destination.as_str() {
                    return;
                }
                let mut templates: Templates =
                    serde_json::from_str(&s.anki_field_templates).unwrap_or_default();
                templates.insert(pair.1.clone(), mapping);
                s.anki_last_deck = pair.0;
                s.anki_last_model = pair.1;
                s.anki_field_templates = serde_json::to_string(&templates).unwrap();
            });
            ui.set_fields(Default::default());
            ui.set_models(Default::default());
            ui.set_decks(Default::default());
            ui.set_status(
                if saved {
                    "已添加到 Anki"
                } else {
                    "笔记已添加，但上次选择未保存"
                }
                .into(),
            );
        },
    );
}
fn flags(ui: &AppWindow, s: &AppSettings) {
    ui.set_anki_enabled(s.anki_enabled);
    ui.set_anki_first(s.anki_preferred_action.eq_ignore_ascii_case("Anki"));
}

fn dialog(
    main: slint::Weak<AppWindow>,
    file: File,
) -> Result<(AnkiWindow, State), slint::PlatformError> {
    let window = AnkiWindow::new()?;
    let state = State::default();
    let weak = window.as_weak();
    window.on_changed({
        let weak = weak.clone();
        let state = state.clone();
        move || {
            if let Some(ui) = weak.upgrade() {
                reset(&ui, &state);
            }
        }
    });
    window.on_dismiss({
        let weak = weak.clone();
        let state = state.clone();
        move || {
            if let Some(ui) = weak.upgrade()
                && !ui.get_sending()
            {
                reset(&ui, &state);
                state.borrow_mut().entry = None;
                let _ = ui.hide();
            }
        }
    });
    window.window().on_close_requested({
        let weak = weak.clone();
        move || {
            if let Some(ui) = weak.upgrade() {
                ui.invoke_dismiss();
            }
            slint::CloseRequestResponse::KeepWindowShown
        }
    });
    window.on_connect_now({
        let weak = weak.clone();
        let state = state.clone();
        move || {
            if let Some(ui) = weak.upgrade() {
                connect(&ui, &state);
            }
        }
    });
    window.on_load_fields({
        let weak = weak.clone();
        let state = state.clone();
        move || {
            if let Some(ui) = weak.upgrade() {
                load_fields(&ui, &state);
            }
        }
    });
    window.on_confirm({
        let state = state.clone();
        move || {
            let Some(ui) = weak.upgrade() else { return };
            if ui.get_busy() {
                return;
            }
            let deck = selected(ui.get_decks(), ui.get_deck()).unwrap_or_default();
            let note = selected(ui.get_models(), ui.get_note_type()).unwrap_or_default();
            let mut d = state.borrow_mut();
            if ui.get_use_anki()
                && (d.active != note || deck.is_empty() || ui.get_fields().row_count() == 0)
            {
                return;
            }
            if ui.get_setup() {
                remember_fields(&ui, &mut d);
                let saved = persist(&file, |s| {
                    s.anki_enabled = ui.get_use_anki();
                    if s.anki_enabled {
                        if s.anki_endpoint != ui.get_endpoint().trim() {
                            s.anki_last_deck.clear();
                            s.anki_last_model.clear();
                        }
                        s.anki_endpoint = ui.get_endpoint().trim().into();
                        s.anki_quick_add = ui.get_quick();
                        s.anki_remember_last = ui.get_remember();
                        s.anki_preferred_action = if ui.get_preferred() {
                            "Anki"
                        } else {
                            "Favorite"
                        }
                        .into();
                        s.anki_deck = deck;
                        s.anki_model = note;
                        s.anki_field_templates = serde_json::to_string(&d.templates).unwrap();
                    }
                });
                drop(d);
                if saved {
                    if let Some(main) = main.upgrade()
                        && let Ok(f) = file.lock()
                    {
                        flags(&main, f.settings());
                    }
                    ui.invoke_dismiss();
                } else {
                    ui.set_status("无法保存 Anki 设置".into());
                }
            } else {
                drop(d);
                add(&ui, &state, file.clone(), deck, note);
            }
        }
    });
    Ok((window, state))
}
pub fn install(ui: &AppWindow, file: File, current: Arc<saved::Current>) {
    if let Ok(f) = file.lock() {
        flags(ui, f.settings());
    }
    let slot = std::cell::OnceCell::new();
    let weak = ui.as_weak();
    ui.on_anki(move |row| {
        let Some(main) = weak.upgrade() else { return };
        let setup = row == -2;
        let Ok(f) = file.lock() else { return };
        let s = f.settings();
        if !setup && !s.anki_enabled {
            return;
        }
        let Some((ui, state)) = lazy_window(&slot, || dialog(weak.clone(), file.clone()), &weak)
        else {
            return;
        };
        if ui.get_sending() {
            return;
        }
        let entry = if setup {
            None
        } else {
            let Ok(active) = current.lock() else { return };
            let Some(e) = active.get(&row).filter(|e| saved::visible(&main, row, e)) else {
                main.set_status_text("当前结果已失效，请重新翻译。".into());
                return;
            };
            Some(Values::new(e))
        };
        reset(ui, state);
        ui.set_setup(setup);
        ui.set_use_anki(s.anki_enabled);
        ui.set_remember(s.anki_remember_last);
        ui.set_preferred(s.anki_preferred_action.eq_ignore_ascii_case("Anki"));
        ui.set_quick(s.anki_quick_add);
        ui.set_endpoint(s.anki_endpoint.clone().into());
        let templates: Templates =
            serde_json::from_str(&s.anki_field_templates).unwrap_or_default();
        let configured = client::endpoint(&s.anki_endpoint).is_ok()
            && !s.anki_deck.trim().is_empty()
            && !s.anki_model.trim().is_empty()
            && templates.get(&s.anki_model).is_some_and(|m| !m.is_empty());
        let (deck, note) = if setup {
            (s.anki_deck.clone(), s.anki_model.clone())
        } else {
            target(s, &templates)
        };
        {
            let mut d = state.borrow_mut();
            d.entry = entry;
            d.templates = templates;
            d.preferred = (deck.clone(), note.clone());
        }
        let _ = ui.show();
        if setup {
            ui.set_status("启用后点击连接，选择牌组和笔记类型。".into());
        } else if !configured {
            ui.set_status("请先在设置中配置 Anki 制卡与字段模板。".into());
        } else if s.anki_quick_add {
            add(ui, state, file.clone(), deck, note);
        } else {
            connect(ui, state);
        }
    });
}

#[cfg(test)]
pub(super) mod tests;
