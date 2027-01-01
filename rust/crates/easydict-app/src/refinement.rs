//! Transient context and wording revisions on a completed provider row.
use super::*;
use easydict_core::refinement::{Edit, Reply, Revision};
use slint::{ComponentHandle, Model, ModelRc, SharedString, VecModel};
use std::{cell::RefCell, collections::BTreeMap, rc::Rc};

pub(super) fn supported(engine: u8) -> bool {
    let base = accounts::get(engine).map_or(engine, |a| a.base);
    matches!(base,2..=7|10..=13|MAGPIE)
}
pub(super) fn attach(ui: &AppWindow, row: i32, scope: String) {
    let model = ui.get_results();
    let Some(mut item) = model.row_data(row as usize) else {
        return;
    };
    item.revision.scope = scope.into();
    model.set_row_data(row as usize, item);
    if ui.get_ai_words() {
        ui.invoke_refine(row, RevisionAction::Words, Default::default(), -1)
    }
}
fn list<T: Clone + 'static>(items: Vec<T>) -> ModelRc<T> {
    ModelRc::new(VecModel::from(items))
}

fn prefix(text: &str, c: &Alternative) -> Option<String> {
    let start = usize::try_from(c.offset).ok()?;
    if c.original.is_empty()
        || c.replacement.trim().is_empty()
        || !text.get(start..)?.starts_with(c.original.as_str())
    {
        return None;
    }
    Some(format!("{}{}", &text[..start], c.replacement))
}

pub(super) fn install(
    ui: &AppWindow,
    providers: Providers,
    requests: Rc<RefCell<BTreeMap<u8, requests::Requests>>>,
    queue: requests::Requests,
    ledger: Arc<Mutex<HistoryStore>>,
    current: Arc<saved::Current>,
) {
    let weak = ui.as_weak();
    ui.on_refine(move |row, action, draft, idx| {
        let Some(ui) = weak.upgrade() else { return };
        let slot = row as usize;
        let model = ui.get_results();
        let Some(mut item) = model.row_data(slot) else {
            return;
        };
        let Ok(engine) = u8::try_from(item.engine) else {
            return;
        };
        let state = requests.borrow_mut().entry(engine).or_default().clone();
        let rev = &mut item.revision;
        if action == RevisionAction::Cancel && rev.busy {
            state.invalidate();
            rev.busy = false;
            rev.message = "已取消，保留当前译文".into();
            model.set_row_data(slot, item);
            return;
        }
        if !item.success || item.busy || rev.busy || rev.scope.is_empty() || !supported(engine) {
            return;
        }
        let Some(mut entry) = current
            .lock()
            .ok()
            .and_then(|entries| entries.get(&row).cloned())
        else {
            return;
        };
        let translator = providers.snapshot(engine);
        if entry.service_id != engine_id(engine)
            || !saved::visible(&ui, row, &entry)
            || translator.cache_scope() != rev.scope.as_str()
            || entry.source != ui.get_source_text().as_str()
        {
            ui.set_status_text("配置或原文已改变，请重新翻译".into());
            return;
        }
        let mut chosen = None;
        let mut context = rev.context.to_string();
        let (edit, message) = match action {
            RevisionAction::Context if ui.get_ai_context() => {
                context = draft.trim().into();
                (Edit::Context, "正在应用语境…")
            }
            RevisionAction::Words if ui.get_ai_words() => (Edit::Alternatives, "正在获取候选词…"),
            RevisionAction::Replace if ui.get_ai_words() => {
                let Some(candidate) = rev.alternatives.row_data(idx as usize) else {
                    return;
                };
                let Some(prefix) = prefix(&entry.translation, &candidate) else {
                    return;
                };
                chosen = Some(candidate.replacement.to_string());
                (Edit::Replace { prefix }, "正在调整措辞…")
            }
            _ => return,
        };
        let mut instructions = context.clone();
        if action == RevisionAction::Context && rev.confirmed.row_count() > 0 {
            let choices = rev
                .confirmed
                .iter()
                .map(|s| s.to_string())
                .collect::<Vec<_>>();
            instructions.push_str(&format!(
                "\nPreserve these user-confirmed word choices where possible: {}",
                serde_json::json!(choices)
            ));
        }
        let mut request = TranslationRequest::new(&entry.source, &entry.from, &entry.to);
        let validation = Arc::new(Revision {
            translation: entry.translation.clone(),
            context: instructions,
            edit,
        });
        request.revision = Some(validation.clone());
        let Some(ticket) = state.begin("revision", entry.kind) else {
            return;
        };
        rev.busy = true;
        rev.message = message.into();
        model.set_row_data(slot, item);
        let weak = weak.clone();
        let ledger = ledger.clone();
        let current = current.clone();
        queue.submit_row(move || {
            if !state.current(&ticket) {
                return;
            }
            let result = translator
                .execute(request, true, |_| {}, &|| !state.current(&ticket))
                .map_err(|_| "调整失败，请检查服务配置后重试")
                .and_then(|r| validation.validate(r.text));
            let _ = weak.upgrade_in_event_loop(move |ui| {
                if state.finish(&ticket).is_none() {
                    return;
                }
                let model = ui.get_results();
                let Some(mut item) = model.row_data(slot) else {
                    return;
                };
                if !item.revision.busy || !saved::visible(&ui, row, &entry) {
                    return;
                }
                let rev = &mut item.revision;
                rev.busy = false;
                rev.message = Default::default();
                let mut revised = false;
                if (action == RevisionAction::Context && !ui.get_ai_context())
                    || (action != RevisionAction::Context && !ui.get_ai_words())
                {
                    model.set_row_data(slot, item);
                    return;
                }
                match result {
                    Err(error) => rev.message = error.into(),
                    Ok(Reply::Choices(values)) => {
                        let mut labels = Vec::new();
                        let mut choices = Vec::new();
                        // A label can occur several times. Identify each occurrence
                        // by its character position but slice only at validated UTF-8 offsets.
                        let mut previous = 0;
                        let mut position = 1;
                        for c in values {
                            position += entry.translation[previous..c.start].chars().count();
                            previous = c.start;
                            labels.push(SharedString::from(format!(
                                "{position} · {} → {}",
                                c.original, c.replacement
                            )));
                            choices.push(Alternative {
                                offset: c.start as i32,
                                original: c.original.into(),
                                replacement: c.replacement.into(),
                            });
                        }
                        if labels.is_empty() {
                            rev.message = "没有可替换的措辞".into()
                        }
                        rev.labels = list(labels);
                        rev.alternatives = list(choices);
                    }
                    Ok(Reply::Text(text)) => {
                        revised = true;
                        rev.context = context.into();
                        rev.labels = Default::default();
                        rev.alternatives = Default::default();
                        if let Some(word) = chosen {
                            let mut confirmed = rev.confirmed.iter().collect::<Vec<_>>();
                            confirmed.push(word.into());
                            rev.confirmed = list(confirmed);
                        } else {
                            rev.confirmed = Default::default()
                        }
                        entry.translation = text;
                        entry.created_at = 0;
                        entry.favorite = false;
                        ui.invoke_stop_speech(slot as i32);
                        item.answer = entry.translation.as_str().into();
                        item.favorite = false;
                    }
                }
                model.set_row_data(slot, item);
                if revised {
                    if let Some(primary) = model.iter().find(|r| r.success) {
                        ui.set_result_text(primary.answer)
                    }
                    if !saved::record(&ui, &ledger, &current, row, entry) {
                        ui.set_status_text("译文已更新，历史记录保存失败".into())
                    }
                    if ui.get_ai_words() {
                        ui.invoke_refine(row, RevisionAction::Words, Default::default(), -1)
                    }
                }
            });
        });
    });
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn selection_uses_occurrence_not_first_match() {
        let mut c = Alternative {
            original: "好".into(),
            replacement: "棒".into(),
            offset: 6,
        };
        assert_eq!(prefix("好。好！", &c).unwrap(), "好。棒");
        c.offset = 1;
        assert!(prefix("好。好！", &c).is_none());
        c.offset = 6;
        assert!(prefix("好。坏！", &c).is_none());
    }
}
