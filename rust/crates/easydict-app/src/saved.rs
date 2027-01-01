//! Browser for the shared history ledger. Browse without changing the active query.
use super::*;
use easydict_history::{Edit, EditError, Filter};
use slint::{Model, ModelRc, SharedString, VecModel};
use std::{collections::BTreeSet, time::Duration};

const PAGE: usize = 25;
fn model<T: 'static + Clone>(items: Vec<T>) -> ModelRc<T> {
    ModelRc::new(VecModel::from(items))
}

fn detail(e: &HistoryEntry) -> SharedString {
    if e.kind == HistoryKind::Grammar {
        profiles::correction_body(&e.source, &e.translation, e.explanation.as_deref()).into()
    } else if let Some(dict) = &e.dictionary {
        dict.body(&e.translation, false).into()
    } else {
        Default::default()
    }
}

fn row(e: &HistoryEntry, preview: bool) -> SavedRow {
    let text = |s: &str| -> SharedString {
        if preview {
            s.chars()
                .take(256)
                .map(|c| if c.is_whitespace() { ' ' } else { c })
                .collect::<String>()
                .into()
        } else {
            s.into()
        }
    };
    let kind = match e.kind {
        HistoryKind::Translation => "文本翻译",
        HistoryKind::Grammar => "语法纠错",
        HistoryKind::ScreenshotTranslation => "截图翻译",
        HistoryKind::Ocr => "文字识别",
    };
    let label = if let Some(group) = &e.query {
        format!("整次查询（{} 项） · {}", group.others.len() + 1, e.service)
    } else {
        e.service.clone()
    };
    let (readings, body) = if preview {
        Default::default()
    } else {
        let readings = e
            .dictionary
            .as_ref()
            .filter(|_| e.kind != HistoryKind::Grammar)
            .map(|d| SharedString::from(d.phonetics(4)))
            .unwrap_or_default();
        (readings, detail(e))
    };
    SavedRow {
        provider: icons::saved(&e.service_id, &e.service),
        readings,
        grouped: e.query.is_some(),
        source: text(&e.source),
        answer: if body.is_empty() {
            text(&e.translation)
        } else {
            body
        },
        info: format!("{}  ·  {kind}  ·  {} → {}", label, e.from, e.to).into(),
        date: e.local_label().into(),
        favorite: e.favorite,
        pinned: e.pinned,
        tags: if preview {
            Default::default()
        } else {
            e.tags.join(", ").into()
        },
        note: if preview {
            Default::default()
        } else {
            e.note.as_str().into()
        },
    }
}

fn options<'a>(
    title: &str,
    items: impl Iterator<Item = &'a str>,
    selected: Option<SharedString>,
) -> (ModelRc<SharedString>, i32) {
    let mut names = vec![title.into()];
    names.extend(
        items
            .filter(|s| !s.is_empty())
            .collect::<BTreeSet<_>>()
            .into_iter()
            .map(SharedString::from),
    );
    let index = selected
        .and_then(|v| names.iter().position(|s| s == &v))
        .unwrap_or_default();
    (model(names), index as i32)
}

fn choices(ui: &AppWindow, store: &HistoryStore) {
    let view = ui.global::<Saved>();
    let rows = store.entries();
    let (services, i) = options(
        "全部服务",
        rows.iter()
            .filter(|e| !e.hidden)
            .map(|e| e.service.as_str()),
        view.get_services().row_data(view.get_service() as usize),
    );
    view.set_services(services);
    view.set_service(i);
    let (tags, i) = options(
        "全部标签",
        rows.iter()
            .filter(|e| e.favorite)
            .flat_map(|e| e.tags.iter().map(String::as_str)),
        view.get_tags().row_data(view.get_tag() as usize),
    );
    view.set_tags(tags);
    view.set_tag(i);
}

fn indices(ui: &AppWindow, store: &HistoryStore) -> Vec<usize> {
    let v = ui.global::<Saved>();
    let provider = v.get_services().row_data(v.get_service() as usize);
    let tag = v.get_tags().row_data(v.get_tag() as usize);
    let query = v.get_query();
    let favorites = v.get_favorites();
    store.search(&Filter {
        query: query.as_str(),
        favorites,
        provider: provider
            .as_ref()
            .filter(|_| !favorites && v.get_service() > 0)
            .map(|s| s.as_str()),
        tag: tag
            .as_ref()
            .filter(|_| favorites && v.get_tag() > 0)
            .map(|s| s.as_str()),
        pinned_only: favorites && v.get_pins(),
        days: if favorites {
            0
        } else {
            match v.get_time() {
                1 => 1,
                2 => 7,
                3 => 30,
                _ => 0,
            }
        },
        kind: match v.get_kind() {
            1 => Some(HistoryKind::Translation),
            2 => Some(HistoryKind::ScreenshotTranslation),
            3 => Some(HistoryKind::Grammar),
            4 => Some(HistoryKind::Ocr),
            _ => None,
        },
    })
}

fn reset(ui: &AppWindow) {
    let v = ui.global::<Saved>();
    v.set_kind(0);
    v.set_time(0);
    v.set_service(0);
    v.set_tag(0);
    v.set_pins(false);
}

fn select(ui: &AppWindow, store: &HistoryStore, index: Option<usize>, slot: i32) {
    let view = ui.global::<Saved>();
    view.set_confirming(false);
    view.set_selected(slot);
    let Some(index) = index else {
        view.set_item(Default::default());
        view.set_related(Default::default());
        return;
    };
    let e = &store.entries()[index];
    view.set_item(row(e, false));
    if e.query.is_some() {
        view.set_related(model(
            e.snapshot_results()
                .skip(1)
                .map(|r| row(&r, false))
                .collect(),
        ));
        return;
    }
    let mut providers = BTreeSet::new();
    fn provider(e: &HistoryEntry) -> &str {
        if e.service_id.is_empty() {
            &e.service
        } else {
            &e.service_id
        }
    }
    providers.insert(provider(e));
    let related = store
        .entries()
        .iter()
        .filter(|other| {
            other.query.is_none()
                && (!other.hidden || view.get_favorites() && other.favorite)
                && other.kind == e.kind
                && other.from == e.from
                && other.to == e.to
                && other.source == e.source
                && providers.insert(provider(other))
        })
        .map(|e| row(e, false))
        .collect();
    view.set_related(model(related));
}

#[derive(Default)]
struct Browser {
    matches: Vec<usize>,
    current: Option<HistoryEntry>,
}
impl Browser {
    fn display(
        &mut self,
        ui: &AppWindow,
        store: &HistoryStore,
        page: usize,
        selected: Option<usize>,
    ) {
        let view = ui.global::<Saved>();
        let pages = self.matches.len().div_ceil(PAGE);
        let position = selected.and_then(|index| self.matches.iter().position(|i| *i == index));
        let page = position
            .map_or(page, |p| p / PAGE)
            .min(pages.saturating_sub(1));
        view.set_count(self.matches.len() as i32);
        view.set_pages(pages as i32);
        view.set_page(page as i32);
        view.set_rows(model(
            self.matches
                .iter()
                .skip(page * PAGE)
                .take(PAGE)
                .map(|&i| row(&store.entries()[i], true))
                .collect(),
        ));
        let slot = position.map_or(-1, |i| (i % PAGE) as i32);
        self.pick(ui, store, slot);
    }
    fn pick(&mut self, ui: &AppWindow, store: &HistoryStore, slot: i32) {
        let view = ui.global::<Saved>();
        let index = usize::try_from(slot)
            .ok()
            .filter(|&s| s < PAGE)
            .and_then(|s| self.matches.get(view.get_page() as usize * PAGE + s))
            .copied();
        self.current = index.map(|i| store.entries()[i].clone());
        select(ui, store, index, if index.is_some() { slot } else { -1 });
    }
    fn selected(&self, store: &HistoryStore) -> Option<usize> {
        store.index_of(self.current.as_ref()?)
    }
}

// -1 is the compact single answer. Other keys are stable row positions for
// one query, independent of completion order and changes to ledger indices.
type Answers = std::collections::BTreeMap<i32, HistoryEntry>;
pub(super) type Current = Mutex<Answers>;

pub(super) fn visible(ui: &AppWindow, row: i32, entry: &HistoryEntry) -> bool {
    if row == -1 {
        return ui.get_results().row_count() == 0
            && !ui.get_working()
            && ui.get_answer_service() == entry.service.as_str()
            && ui.get_result_text() == entry.translation.as_str();
    }
    row >= 0
        && ui.get_results().row_data(row as usize).is_some_and(|item| {
            item.success
                && (item.dictionary_id.is_empty()
                    || item.dictionary_id == entry.service_id.as_str())
                && !item.busy
                && item.name == entry.service.as_str()
                && item.answer == entry.translation.as_str()
        })
}

fn show_star(ui: &AppWindow, row: i32, entry: &HistoryEntry) {
    if !visible(ui, row, entry) {
        return;
    }
    if row == -1 {
        show_history_detail(ui, entry);
    } else {
        let model = ui.get_results();
        if let Some(mut item) = model.row_data(row as usize) {
            item.favorite = entry.favorite;
            model.set_row_data(row as usize, item);
        }
    }
}

fn sync_stars(ui: &AppWindow, active: &mut Answers, updated: &HistoryEntry) {
    for (&row, entry) in active.iter_mut() {
        if entry.same_result(updated) {
            entry.favorite = updated.favorite;
            if !updated.favorite {
                entry.pinned = false;
                entry.tags.clear();
                entry.note.clear();
            }
            show_star(ui, row, entry);
        }
    }
}

pub(super) fn reset_query(ui: &AppWindow) {
    ui.set_query_key(Default::default());
    ui.set_query_starred(false);
}

fn toggle_query(ui: &AppWindow, store: &mut HistoryStore, current: &Current) {
    let id = ui.get_query_key();
    if id.is_empty() {
        return;
    }
    let Ok(active) = current.lock() else { return };
    let Some(snapshot) = HistoryEntry::snapshot(&id, active.values()) else {
        return;
    };
    let result = if let Some(index) = store.index_of(&snapshot) {
        store.edit(index, Edit::ToggleFavorite).map(|_| false)
    } else {
        store.favorite_only(&snapshot).map(|_| true)
    };
    match result {
        Ok(starred) => {
            ui.set_query_starred(starred);
            ui.set_status_text(
                if starred {
                    "已收藏本次查询"
                } else {
                    "已取消整次查询收藏"
                }
                .into(),
            );
        }
        Err(_) => ui.set_status_text("保存失败，未更改收藏".into()),
    }
}

pub fn record(
    ui: &AppWindow,
    ledger: &Mutex<HistoryStore>,
    current: &Current,
    row: i32,
    mut entry: HistoryEntry,
) -> bool {
    let v = ui.global::<Saved>();
    let Ok(mut store) = ledger.lock() else {
        return false;
    };
    let enabled = !v.get_disabled();
    if enabled {
        store.add(entry.clone(), v.get_retention_days().max(1) as u32);
    }
    let mut snapshot = None;
    if visible(ui, row, &entry) {
        if let Some(index) = store.index_of(&entry) {
            entry.favorite = store.entries()[index].favorite;
        }
        if let Ok(mut active) = current.lock() {
            show_star(ui, row, &entry);
            if ui.get_query_key().is_empty() {
                active.clear();
                ui.set_query_key(uuid::Uuid::new_v4().to_string().into());
            }
            active.insert(row, entry);
            if ui.get_query_starred() {
                snapshot = HistoryEntry::snapshot(&ui.get_query_key(), active.values());
            }
        }
    }
    let refresh = enabled || snapshot.is_some();
    let saved = if let Some(group) = snapshot {
        store.refresh_query(group).is_ok()
    } else {
        !enabled || store.save().is_ok()
    };
    drop(store);
    if refresh && v.get_opened() {
        v.invoke_dispatch(SavedAction::Refresh, 0);
    }
    saved
}

fn restore(
    ui: &AppWindow,
    entry: &HistoryEntry,
    current: &Current,
    rerun: bool,
    restored: Vec<HistoryEntry>,
) {
    ui.set_can_insert(false);
    ui.invoke_invalidate_translation();
    ui.set_profile_index(0);
    ui.set_next_profile(0);
    ui.set_source_text(entry.source.as_str().into());
    if rerun {
        ui.invoke_submit_profile(0, false, entry.kind == HistoryKind::Grammar);
        return;
    }
    ui.set_answer_provider(icons::saved(&entry.service_id, &entry.service));
    ui.set_answer_service(entry.service.as_str().into());
    ui.set_result_text(entry.translation.as_str().into());
    ui.set_query_language(entry.to.as_str().into());
    if let Some(group) = &entry.query {
        ui.set_query_key(group.id.as_str().into());
        ui.set_query_starred(true);
        ui.set_grammar_mode(entry.kind == HistoryKind::Grammar);
        ui.set_screenshot_query(entry.kind == HistoryKind::ScreenshotTranslation);
        let results = restored
            .iter()
            .map(|item| {
                let details = detail(item);
                ServiceRow {
                    provider: icons::saved(&item.service_id, &item.service),
                    name: item.service.as_str().into(),
                    answer: item.translation.as_str().into(),
                    engine: -1,
                    success: true,
                    favorite: item.favorite,
                    readings: phonetics::saved(item),
                    details,
                    ..Default::default()
                }
            })
            .collect();
        ui.set_results(model(results));
        if let Ok(mut active) = current.lock() {
            *active = restored
                .into_iter()
                .enumerate()
                .map(|(i, e)| (i as i32, e))
                .collect();
        }
        ui.set_status_text("已恢复整次查询".into());
        return;
    }
    ui.set_grammar_mode(entry.kind == HistoryKind::Grammar);
    let details = detail(entry);
    ui.set_readings(phonetics::saved(entry));
    ui.set_details(details);
    if let Ok(mut item) = current.lock() {
        item.clear();
        item.insert(-1, entry.clone());
    }
    show_history_detail(ui, entry);
    ui.set_status_text(
        format!("已恢复 · {} · {} → {}", entry.service, entry.from, entry.to).into(),
    );
}

fn close(ui: &AppWindow, state: &mut Browser) {
    let v = ui.global::<Saved>();
    v.set_opened(false);
    v.set_editing(false);
    v.set_confirming(false);
    v.set_rows(Default::default());
    v.set_related(Default::default());
    v.set_item(Default::default());
    *state = Browser::default();
}

pub(super) fn dirty(ui: &AppWindow) -> bool {
    let v = ui.global::<Saved>();
    if !v.get_opened() || !v.get_editing() {
        return false;
    }
    let item = v.get_item();
    v.get_edit_note() != item.note
        || v.get_edit_tags() != item.tags
        || v.get_edit_pin() != item.pinned
}

/// Hold navigation until the editor has explicitly accepted it.
/// Consume the continuation at most once, including on validation errors.
pub(super) fn after_edit(ui: &AppWindow, next: impl FnOnce(&AppWindow) + 'static) {
    let v = ui.global::<Saved>();
    if v.get_leaving() {
        return;
    }
    if !dirty(ui) {
        next(ui);
        return;
    }
    if ui.get_guide_open() {
        ui.invoke_leave_guide();
    }
    let _ = ui.window().show();
    if let Some(hwnd) = main_handle(ui) {
        tray::activate_window(hwnd);
    }
    v.set_leaving(true);
    let weak = ui.as_weak();
    let pending = std::cell::Cell::new(Some(next));
    v.on_resolve_draft(move |choice| {
        let Some(ui) = weak.upgrade() else { return };
        let v = ui.global::<Saved>();
        let Some(next) = pending.take() else { return };
        v.set_leaving(false);
        match choice {
            DraftChoice::Cancel => return,
            DraftChoice::Discard => v.set_editing(false),
            DraftChoice::Save => {
                v.invoke_dispatch(SavedAction::Save, 0);
                if v.get_editing() {
                    return;
                }
            }
        }
        next(&ui);
    });
}

pub(super) fn request_exit(ui: &AppWindow) {
    after_edit(ui, |_| {
        let _ = slint::quit_event_loop();
    });
}

pub(super) fn external_text(ui: &AppWindow, text: String, source: &'static str, screenshot: bool) {
    after_edit(ui, move |ui| {
        dismiss(ui);
        let count = text.chars().count();
        ui.set_source_text(text.into());
        if !source.is_empty() {
            ui.set_status_text(format!("{source} · {count} 个字符").into());
        }
        ui.invoke_translate(screenshot);
    });
}

pub fn dismiss(ui: &AppWindow) {
    if ui.global::<Saved>().get_opened() {
        ui.global::<Saved>().invoke_dispatch(SavedAction::Leave, 0);
    }
}

fn finish_cleanup(
    main: &AppWindow,
    window: Option<&SettingsWindow>,
    days: i32,
    result: std::io::Result<usize>,
) {
    let v = main.global::<Saved>();
    v.set_cleaning((v.get_cleaning() - 1).max(0));
    v.set_message(Default::default());
    if v.get_opened() {
        v.invoke_dispatch(SavedAction::Refresh, 0);
    }
    let Some(window) = window else {
        if let Err(error) = result {
            eprintln!("[rust-history] periodic cleanup failed: {error}");
        }
        return;
    };
    window.set_cleaning_history(false);
    let message = match result {
        Ok(n) if days == 0 => format!("历史记录已清空，共移除 {n} 条。"),
        Ok(n) => format!("已移除 {n} 条过期记录。"),
        Err(error) => format!("清理失败，原记录已保留。{error}"),
    };
    window.set_history_status(message.into());
}

pub(super) fn bind_cleanup(
    window: &SettingsWindow,
    main: slint::Weak<AppWindow>,
    ledger: Arc<Mutex<HistoryStore>>,
) {
    let weak = window.as_weak();
    window.on_cleanup_history(move |days| {
        let (Some(ui), Some(window)) = (main.upgrade(), weak.upgrade()) else {
            return;
        };
        if window.get_cleaning_history()
            || days < 0
            || (days == 0 && !window.get_confirming_clear())
        {
            return;
        }
        window.set_confirming_clear(false);
        window.set_cleaning_history(true);
        window.set_history_status(Default::default());
        cleanup(&ui, Some(weak.clone()), ledger.clone(), days);
    });
}

fn cleanup(
    ui: &AppWindow,
    window: Option<slint::Weak<SettingsWindow>>,
    ledger: Arc<Mutex<HistoryStore>>,
    days: i32,
) {
    let view = ui.global::<Saved>();
    view.set_cleaning(view.get_cleaning() + 1);
    let main = ui.as_weak();
    std::thread::spawn(move || {
        let result = ledger
            .lock()
            .map_err(|_| std::io::Error::other("无法读取历史记录"))
            .and_then(|mut store| {
                if days == 0 {
                    store.clear_history(None)
                } else {
                    store.prune_expired(days as u32)
                }
            });
        let _ = main.upgrade_in_event_loop(move |ui| {
            let window = window.and_then(|weak| weak.upgrade());
            finish_cleanup(&ui, window.as_ref(), days, result);
        });
    });
}

pub(super) fn daily_cleanup(ui: &AppWindow, ledger: Arc<Mutex<HistoryStore>>) -> slint::Timer {
    let timer = slint::Timer::default();
    let main = ui.as_weak();
    timer.start(
        slint::TimerMode::Repeated,
        Duration::from_secs(24 * 3600),
        move || {
            if let Some(ui) = main.upgrade() {
                let view = ui.global::<Saved>();
                if view.get_cleaning() == 0 {
                    cleanup(&ui, None, ledger.clone(), view.get_retention_days().max(1));
                }
            }
        },
    );
    timer
}

pub fn install(
    ui: &AppWindow,
    ledger: Arc<Mutex<HistoryStore>>,
    current: Arc<Current>,
    clipboard_seq: Arc<AtomicU32>,
    enabled: bool,
) {
    use SavedAction::*;
    let weak = ui.as_weak();
    let browser = std::cell::RefCell::new(Browser::default());
    let timer = slint::Timer::default();
    ui.global::<Saved>().set_disabled(!enabled);
    ui.global::<Saved>().on_dispatch(move |action, value| {
        let Some(ui) = weak.upgrade() else { return };
        let v = ui.global::<Saved>();
        if matches!(action, History | Favorites | Leave) && dirty(&ui) {
            after_edit(&ui, move |ui| {
                ui.global::<Saved>().invoke_dispatch(action, value)
            });
            return;
        }
        // Page slots refer to the old ledger until the worker publishes a fresh view.
        if v.get_cleaning() > 0 && !matches!(action, Leave | Refresh | History | Favorites) {
            v.set_message("正在清理历史记录，请稍候".into());
            return;
        }
        if action == Search {
            let weak = ui.as_weak();
            timer.start(
                slint::TimerMode::SingleShot,
                Duration::from_millis(160),
                move || {
                    if let Some(ui) = weak.upgrade() {
                        let view = ui.global::<Saved>();
                        if view.get_opened() && !view.get_editing() {
                            view.invoke_dispatch(Filter, 0);
                        }
                    }
                },
            );
            return;
        }
        if action != Refresh {
            timer.stop();
            v.set_message(Default::default());
        }
        let mut state = browser.borrow_mut();
        if action == Leave {
            close(&ui, &mut state);
            return;
        }
        let Ok(mut store) = ledger.lock() else {
            v.set_message("无法读取历史记录".into());
            return;
        };
        match action {
            QueryFavorite => {
                if !v.get_opened() {
                    toggle_query(&ui, &mut store, &current)
                }
            }
            History | Favorites | Reset | Filter | Refresh => {
                if matches!(action, History | Favorites) {
                    v.set_opened(true);
                    v.set_favorites(action == Favorites);
                    v.set_query(Default::default());
                }
                if matches!(action, History | Favorites | Reset) {
                    reset(&ui);
                }
                if action != Filter {
                    choices(&ui, &store);
                }
                let selected = if action == Refresh {
                    state.selected(&store)
                } else {
                    None
                };
                let page = if action == Refresh {
                    v.get_page() as usize
                } else {
                    0
                };
                state.matches = indices(&ui, &store);
                // Cleanup can hide the edited favorite from History. Keep its
                // draft attached to that record in Favorites.
                if action == Refresh
                    && v.get_editing()
                    && selected.is_some_and(|i| !state.matches.contains(&i))
                {
                    v.set_favorites(true);
                    v.set_query(Default::default());
                    reset(&ui);
                    choices(&ui, &store);
                    state.matches = indices(&ui, &store);
                }
                state.display(&ui, &store, page, selected);
                if v.get_selected() < 0 {
                    v.set_editing(false);
                }
            }
            Page => state.display(&ui, &store, (v.get_page() + value).max(0) as usize, None),
            Select => state.pick(&ui, &store, value),
            Restore | Rerun => {
                let Some(index) = state.selected(&store) else {
                    return;
                };
                let entry = store.entries()[index].clone();
                let restored = if entry.query.is_some() && action == Restore {
                    entry
                        .snapshot_results()
                        .map(|mut e| {
                            e.favorite = store
                                .index_of(&e)
                                .is_some_and(|idx| store.entries()[idx].favorite);
                            e
                        })
                        .collect()
                } else {
                    vec![]
                };
                drop(store);
                close(&ui, &mut state);
                drop(state);
                restore(&ui, &entry, &current, action == Rerun, restored);
            }
            CopySource | CopyResult => {
                let Some(entry) = &state.current else { return };
                let text = if action == CopySource {
                    &entry.source
                } else {
                    &entry.translation
                };
                let message = if clipboard::write_text(text).is_ok() {
                    clipboard_seq.store(clipboard::sequence_number(), Ordering::Relaxed);
                    "已复制"
                } else {
                    "无法写入剪贴板"
                };
                v.set_message(message.into());
            }
            Save | Favorite | Remove => {
                let Ok(mut active) = current.lock() else {
                    return;
                };
                let index = if v.get_opened() {
                    let Some(i) = state.selected(&store) else {
                        return;
                    };
                    i
                } else {
                    if action != Favorite {
                        return;
                    }
                    let Some(entry) = active
                        .get(&value)
                        .filter(|entry| visible(&ui, value, entry))
                    else {
                        return;
                    };
                    let Some(i) = store.index_of(entry) else {
                        match store.favorite_only(entry) {
                            Ok(index) => {
                                sync_stars(&ui, &mut active, &store.entries()[index]);
                                ui.set_status_text("已收藏".into());
                            }
                            Err(_) => ui.set_status_text("收藏保存失败".into()),
                        }
                        return;
                    };
                    i
                };
                let tags = parse_tag_list(v.get_edit_tags().as_str());
                let note = v.get_edit_note();
                let edit = match action {
                    Save => Edit::Metadata {
                        note: note.as_str(),
                        tags: &tags,
                        pinned: v.get_edit_pin(),
                    },
                    Remove => Edit::RemoveHistory,
                    _ => Edit::ToggleFavorite,
                };
                // Unstarring a private favorite removes the row entirely.
                let mut updated = store.entries()[index].clone();
                let removed = match store.edit(index, edit) {
                    Err(error) => {
                        let msg = match error {
                            EditError::Metadata(e) => history_metadata_error_message(e),
                            EditError::Write(_) => "保存失败，未更改原记录".into(),
                        };
                        if v.get_opened() {
                            v.set_message(msg.into());
                        } else {
                            ui.set_status_text(msg.into());
                        }
                        return;
                    }
                    Ok(removed) => removed,
                };
                updated.favorite = !removed && store.entries()[index].favorite;
                if updated
                    .query
                    .as_ref()
                    .is_some_and(|q| ui.get_query_key() == q.id.as_str())
                {
                    ui.set_query_starred(updated.favorite);
                }
                sync_stars(&ui, &mut active, &updated);
                let msg = match action {
                    Save => "已保存收藏",
                    Remove => "已从历史记录移除",
                    _ if removed || !store.entries()[index].favorite => "已取消收藏",
                    _ => "已收藏",
                };
                if !v.get_opened() {
                    ui.set_status_text(msg.into());
                    return;
                }
                v.set_message(msg.into());
                v.set_editing(false);
                choices(&ui, &store);
                state.matches = indices(&ui, &store);
                state.display(
                    &ui,
                    &store,
                    v.get_page() as usize,
                    (!removed).then_some(index),
                );
            }
            Search | Leave => unreachable!(),
        }
    });
    let weak = ui.as_weak();
    ui.on_toggle_history_favorite(move |row| {
        if let Some(ui) = weak.upgrade() {
            let view = ui.global::<Saved>();
            if view.get_opened() {
                return;
            }
            if view.get_cleaning() > 0 {
                ui.set_status_text("正在清理历史记录，请稍候".into());
                return;
            }
            view.invoke_dispatch(Favorite, row);
        }
    });
}

#[cfg(test)]
pub fn verify(mut store: HistoryStore, pump: impl Fn()) {
    let ui = AppWindow::new().unwrap();
    store.set_favorite(1, true);
    store
        .set_metadata(1, "work note", &["Tech".into(), "reading".into()])
        .unwrap();
    let ledger = Arc::new(Mutex::new(store));
    let current = Arc::new(Current::default());
    install(
        &ui,
        ledger.clone(),
        current.clone(),
        Default::default(),
        true,
    );
    let v = ui.global::<Saved>();
    ui.set_source_text("keep typing".into());
    v.invoke_dispatch(SavedAction::History, 0);
    assert_eq!(v.get_count(), 2);
    v.invoke_dispatch(SavedAction::Select, 1);
    assert_eq!(ui.get_source_text(), "keep typing");
    assert_eq!(v.get_item().source, "hello");
    v.invoke_dispatch(SavedAction::Favorites, 0);
    v.set_query("tech".into());
    v.invoke_dispatch(SavedAction::Filter, 0);
    assert_eq!(v.get_count(), 1);
    v.invoke_dispatch(SavedAction::Select, 0);
    v.invoke_dispatch(SavedAction::Restore, 0);
    assert_eq!(ui.get_source_text(), "hello");
    assert_eq!(ui.get_result_text(), "你好");
    assert!(!v.get_opened());
    assert!(ui.get_history_favorite());
    v.invoke_dispatch(SavedAction::History, 0);
    v.invoke_dispatch(SavedAction::Select, 1);
    v.set_editing(true);
    v.set_edit_note("revised note".into());
    v.set_edit_tags("Rust, UI".into());
    v.set_edit_pin(true);
    {
        let mut db = ledger.lock().unwrap();
        let mut extra = db.entries()[1].clone();
        extra.service = "Additional service".into();
        extra.favorite = false;
        extra.note.clear();
        extra.tags.clear();
        db.add(extra, 0);
    }
    v.invoke_dispatch(SavedAction::Refresh, 0);
    assert_eq!(v.get_selected(), 2);
    assert_eq!(v.get_related().row_count(), 1);
    assert!(v.get_editing());
    v.invoke_dispatch(SavedAction::Save, 0);
    assert_eq!(v.get_item().note, "revised note");
    assert!(v.get_item().pinned);
    assert_eq!(v.get_item().tags, "Rust, UI");
    assert_eq!(ledger.lock().unwrap().entries()[0].note, "");
    v.invoke_dispatch(SavedAction::Remove, 0);
    assert_eq!(v.get_count(), 2);
    v.invoke_dispatch(SavedAction::Favorites, 0);
    assert_eq!(v.get_count(), 1);
    v.invoke_dispatch(SavedAction::Select, 0);
    assert_eq!(v.get_item().note, "revised note");
    let queries = std::rc::Rc::new(std::cell::Cell::new(0));
    let seen = queries.clone();
    ui.on_translate(move |ocr| {
        assert!(ocr);
        seen.set(seen.get() + 1);
    });
    v.set_editing(true);
    v.set_edit_note("draft".into());
    v.set_edit_tags(v.get_item().tags);
    v.set_edit_pin(v.get_item().pinned);
    v.invoke_dispatch(SavedAction::Leave, 0);
    assert!(v.get_leaving());
    v.invoke_resolve_draft(DraftChoice::Cancel);
    assert!(v.get_editing() && !v.get_leaving());
    let original = ui.get_source_text();
    finish_ocr(&ui, Ok(Some("private".into())));
    assert!(v.get_leaving());
    assert_eq!(ui.get_source_text(), original);
    v.invoke_resolve_draft(DraftChoice::Cancel);
    assert_eq!(queries.get(), 0);
    assert_eq!(v.get_edit_note(), "draft");
    v.set_edit_note("x".repeat(2001).into());
    finish_ocr(&ui, Ok(Some("invalid".into())));
    v.invoke_resolve_draft(DraftChoice::Save);
    assert!(v.get_editing() && !v.get_message().is_empty());
    assert_eq!(queries.get(), 0);
    assert_eq!(ui.get_source_text(), original);
    v.set_edit_note("final note".into());
    finish_ocr(&ui, Ok(Some("approved".into())));
    v.invoke_resolve_draft(DraftChoice::Save);
    v.invoke_resolve_draft(DraftChoice::Save);
    assert_eq!(queries.get(), 1);
    assert_eq!(ui.get_source_text(), "approved");
    assert!(!v.get_opened());
    v.invoke_dispatch(SavedAction::Favorites, 0);
    v.invoke_dispatch(SavedAction::Select, 0);
    assert_eq!(v.get_item().note, "final note");
    v.set_editing(true);
    v.set_edit_pin(!v.get_item().pinned);
    v.invoke_dispatch(SavedAction::History, 0);
    assert!(v.get_leaving());
    v.invoke_resolve_draft(DraftChoice::Discard);
    assert!(!v.get_favorites() && !v.get_editing());
    v.invoke_dispatch(SavedAction::Favorites, 0);
    v.invoke_dispatch(SavedAction::Select, 0);
    assert!(v.get_item().pinned);
    v.invoke_dispatch(SavedAction::Favorite, 0);
    assert_eq!(v.get_count(), 0);
    v.invoke_dispatch(SavedAction::Leave, 0);
    v.set_disabled(true);
    let mut fresh = ledger.lock().unwrap().entries()[0].clone();
    fresh.source = "private".into();
    ui.set_answer_service(fresh.service.as_str().into());
    ui.set_result_text(fresh.translation.as_str().into());
    assert!(record(&ui, &ledger, &current, -1, fresh.clone()));
    assert_eq!(
        crate::insertion::answer(&ui, &current, -1).as_ref(),
        Some(&fresh.translation)
    );
    ui.set_working(true);
    assert!(crate::insertion::answer(&ui, &current, -1).is_none());
    ui.set_working(false);
    assert_eq!(ledger.lock().unwrap().len(), 2);
    ui.invoke_toggle_history_favorite(-1);
    assert!(ui.get_history_favorite());
    assert!(
        ledger
            .lock()
            .unwrap()
            .matching_indices("private")
            .is_empty()
    );
    assert_eq!(
        ledger
            .lock()
            .unwrap()
            .matching_indices_filtered("private", true),
        [0]
    );
    ui.invoke_toggle_history_favorite(-1);
    assert_eq!(ledger.lock().unwrap().len(), 2);
    verify_row_stars(&ui, &ledger, &current, fresh.clone());
    // Same labels and definitions are common across editions. A favorite
    // must stay on the correct row even with automatic history disabled.
    reset_query(&ui);
    let mut local = fresh.clone();
    local.service = "Local".into();
    local.translation = "fruit".into();
    local.source = "apple".into();
    local.favorite = false;
    ui.set_results(model(
        ["mdx::a", "mdx::b"]
            .into_iter()
            .map(|id| ServiceRow {
                name: "Local".into(),
                dictionary_id: id.into(),
                success: true,
                answer: "fruit".into(),
                engine: -2,
                ..Default::default()
            })
            .collect(),
    ));
    for (i, id) in ["mdx::a", "mdx::b"].into_iter().enumerate() {
        local.service_id = id.into();
        assert!(record(&ui, &ledger, &current, i as i32, local.clone()));
    }
    assert!(!visible(&ui, 0, &local));
    {
        let mut entries = current.lock().unwrap().clone();
        let entry = entries.get_mut(&1).unwrap();
        entry.from = "en".into();
        entry.to = "fr".into();
        let answers = Mutex::new(entries);
        assert_eq!(
            crate::speech::detected(&answers, " apple "),
            Some(Language::from_code("en"))
        );
        assert_eq!(crate::speech::detected(&answers, "edited"), None);
        assert_eq!(
            crate::speech::target(&ui, &answers, 1),
            Some(Language::from_code("fr"))
        );
        assert_eq!(
            crate::insertion::answer(&ui, &answers, 1).as_deref(),
            Some("fruit")
        );
        answers
            .lock()
            .unwrap()
            .get_mut(&1)
            .unwrap()
            .translation
            .clear();
        assert_eq!(crate::speech::target(&ui, &answers, 1), None);
        assert!(crate::insertion::answer(&ui, &answers, 1).is_none());
    }
    ui.invoke_toggle_history_favorite(1);
    assert!(ui.get_results().row_data(1).unwrap().favorite);
    assert!(!ui.get_results().row_data(0).unwrap().favorite);
    assert!(
        ledger
            .lock()
            .unwrap()
            .entries()
            .iter()
            .any(|e| e.service_id == "mdx::b" && e.hidden && e.favorite)
    );
    let mut db = ledger.lock().unwrap();
    db.clear();
    for i in 0..1000 {
        fresh.source = format!("record {i}");
        db.add(fresh.clone(), 0);
    }
    drop(db);
    v.invoke_dispatch(SavedAction::History, 0);
    assert_eq!(v.get_count(), 1000);
    assert_eq!(v.get_pages(), 40);
    assert_eq!(v.get_rows().row_count(), 25);
    v.invoke_dispatch(SavedAction::Page, 1);
    v.invoke_dispatch(SavedAction::Select, 0);
    assert_eq!(v.get_item().source, "record 974");
    let config = SettingsWindow::new().unwrap();
    bind_cleanup(&config, ui.as_weak(), ledger.clone());
    config.invoke_cleanup_history(0);
    assert!(!config.get_cleaning_history());
    assert_eq!(ledger.lock().unwrap().len(), 1000);
    config.set_confirming_clear(true);
    config.invoke_cleanup_history(0);
    assert!(config.get_cleaning_history());
    assert!(!config.get_confirming_clear());
    v.invoke_dispatch(SavedAction::Page, -1);
    assert_eq!(v.get_page(), 1);
    while config.get_cleaning_history() {
        pump();
    }
    assert!(v.get_message().is_empty());
    assert_eq!(v.get_count(), 0);
    assert_eq!(v.get_rows().row_count(), 0);
    assert_eq!(v.get_selected(), -1);
    assert!(!config.get_cleaning_history());
    assert!(config.get_history_status().contains("1000"));
    fresh.favorite = true;
    fresh.created_at = 1;
    ledger.lock().unwrap().add(fresh, 0);
    config.invoke_cleanup_history(7);
    while config.get_cleaning_history() {
        pump();
    }
    assert_eq!(v.get_count(), 0);
    v.invoke_dispatch(SavedAction::Favorites, 0);
    assert_eq!(v.get_count(), 1);

    // Clearing History while editing a starred row must keep its draft and
    // identity, even though its History slot no longer exists.
    let mut active = ledger.lock().unwrap().entries()[0].clone();
    active.source = "editing during cleanup".into();
    active.hidden = false;
    ledger.lock().unwrap().add(active, 0);
    v.invoke_dispatch(SavedAction::History, 0);
    v.invoke_dispatch(SavedAction::Select, 0);
    v.set_editing(true);
    v.set_edit_note(v.get_item().note);
    v.set_edit_pin(v.get_item().pinned);
    v.set_edit_tags(v.get_item().tags);
    assert!(!dirty(&ui));
    v.set_edit_tags("draft".into());
    assert!(dirty(&ui));
    config.set_confirming_clear(true);
    config.invoke_cleanup_history(0);
    while config.get_cleaning_history() {
        pump();
    }
    assert!(v.get_favorites() && v.get_editing());
    assert_eq!(v.get_item().source, "editing during cleanup");
    assert_eq!(v.get_edit_tags(), "draft");
    request_exit(&ui);
    assert!(v.get_leaving());
    v.invoke_resolve_draft(DraftChoice::Cancel);
    assert!(dirty(&ui));
    v.invoke_dispatch(SavedAction::Leave, 0);
    v.invoke_resolve_draft(DraftChoice::Save);
    assert!(!v.get_opened());
    let db = ledger.lock().unwrap();
    assert_eq!(db.entries()[0].tags, ["draft"]);
    assert!(db.entries()[0].hidden);
    assert!(db.entries()[1].tags.is_empty());
}

#[cfg(test)]
fn verify_row_stars(
    ui: &AppWindow,
    ledger: &Mutex<HistoryStore>,
    current: &Current,
    mut entry: HistoryEntry,
) {
    let view = ui.global::<Saved>();
    assert!(view.get_disabled());
    let initial = ledger.lock().unwrap().len();
    reset_query(ui);
    entry.kind = HistoryKind::ScreenshotTranslation;
    entry.service = "shared".into();
    entry.source = "screen".into();
    entry.from = "en".into();
    entry.to = "zh".into();
    entry.translation = "same answer".into();
    entry.service_id = "ai-profile:second".into();
    entry.dictionary = Some(Arc::new(easydict_core::dictionary::Dictionary {
        us: "test-us".into(),
        examples: vec!["hello there".into()],
        ..Default::default()
    }));
    let mut first = entry.clone();
    first.service_id = "custom-openai".into();
    ui.set_results(model(vec![
        ServiceRow {
            name: "shared".into(),
            ..Default::default()
        };
        2
    ]));
    let star = |i| ui.get_results().row_data(i).unwrap().favorite;
    profiles::display(ui, 0, "partial".into(), true, false);
    profiles::display(ui, 1, entry.translation.as_str().into(), false, true);
    assert!(record(ui, ledger, current, 1, entry.clone()));
    assert!(ui.get_working());
    view.invoke_dispatch(SavedAction::QueryFavorite, 0);
    assert!(ui.get_query_starred() && !star(1));
    assert_eq!(
        ledger.lock().unwrap().entries()[0]
            .snapshot_results()
            .count(),
        1
    );
    ui.invoke_toggle_history_favorite(1);
    assert!(star(1));
    ui.invoke_toggle_history_favorite(0);
    ui.invoke_toggle_history_favorite(-1);
    ui.invoke_toggle_history_favorite(9);
    profiles::display(ui, 0, first.translation.as_str().into(), false, true);
    assert!(record(ui, ledger, current, 0, first.clone()));
    assert!(star(1) && !star(0));
    {
        let db = ledger.lock().unwrap();
        assert_eq!(db.len(), initial + 2);
        let group = &db.entries()[1];
        assert!(group.hidden && group.favorite);
        assert_eq!(
            group
                .snapshot_results()
                .map(|r| r.service_id)
                .collect::<Vec<_>>(),
            ["custom-openai", "ai-profile:second"]
        );
        let saved = &db.entries()[0];
        assert!(saved.hidden && saved.favorite && saved.same_result(&entry));
        assert_eq!(saved.kind, HistoryKind::ScreenshotTranslation);
    }
    view.invoke_dispatch(SavedAction::Favorites, 0);
    view.invoke_dispatch(SavedAction::Select, 1);
    assert!(view.get_item().grouped);
    assert!(view.get_item().readings.contains("test-us"));
    assert!(
        view.get_related()
            .row_data(0)
            .unwrap()
            .answer
            .contains("hello there")
    );
    assert_eq!(view.get_related().row_count(), 1);
    view.invoke_dispatch(SavedAction::Restore, 0);
    assert!(ui.get_query_starred());
    assert_eq!(ui.get_results().row_count(), 2);
    let restored = ui.get_results().row_data(1).unwrap();
    assert!(
        restored
            .readings
            .row_data(0)
            .unwrap()
            .label
            .contains("test-us")
    );
    assert!(restored.details.contains("hello there"));
    assert_eq!(restored.answer, "same answer");
    assert_eq!(
        phonetics::subject(ui, current, 1, 0),
        Some(("screen".into(), "en-US".into()))
    );
    assert!(phonetics::subject(ui, current, 1, 1).is_none());
    assert!(!star(0) && star(1));
    view.invoke_dispatch(SavedAction::QueryFavorite, 0);
    assert!(!ui.get_query_starred() && star(1));
    ui.invoke_toggle_history_favorite(0);
    assert!(star(0) && star(1));
    view.invoke_dispatch(SavedAction::Favorites, 0);
    view.invoke_dispatch(SavedAction::Select, 0);
    view.invoke_dispatch(SavedAction::Favorite, 0);
    view.invoke_dispatch(SavedAction::Leave, 0);
    assert!(!star(0) && star(1));
    profiles::display(ui, 1, "".into(), true, false);
    ui.invoke_toggle_history_favorite(1);
    assert_eq!(ledger.lock().unwrap().len(), initial + 1);
    profiles::display(ui, 1, entry.translation.as_str().into(), false, true);
    assert!(record(ui, ledger, current, 1, entry));
    assert!(star(1));
    ui.invoke_toggle_history_favorite(1);
    assert!(!star(1));
    assert_eq!(ledger.lock().unwrap().len(), initial);
    view.set_disabled(false);
    assert!(record(ui, ledger, current, 0, first));
    ui.invoke_toggle_history_favorite(0);
    assert!(star(0));
    assert!(!ledger.lock().unwrap().entries()[0].hidden);
    ui.invoke_toggle_history_favorite(0);
    assert_eq!(ledger.lock().unwrap().len(), initial + 1);
    view.set_disabled(true);
    current.lock().unwrap().clear();
    ui.set_results(Default::default());
}
