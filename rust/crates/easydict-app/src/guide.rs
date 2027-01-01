//! First-run state and practice requests are independent from ongoing document,
//! clipboard and main-window translations.
use super::*;
use easydict_core::AppSettings;
use std::time::Duration;

pub fn should_show(s: &AppSettings, fresh: bool, ordinary: bool) -> bool {
    ordinary
        && s.quick_start_auto_show_pending.unwrap_or(fresh)
        && !s.quick_start_has_been_shown
        && !s.quick_start_was_skipped
}

#[derive(Clone, Copy)]
enum Progress {
    Shown,
    Skipped,
    Success,
    Dismiss,
}
fn update(s: &mut AppSettings, action: Progress) -> bool {
    s.quick_start_auto_show_pending = Some(false);
    s.quick_start_has_been_shown = true;
    match action {
        Progress::Shown => {}
        Progress::Skipped => s.quick_start_was_skipped = true,
        Progress::Success => {
            s.quick_start_practice_succeeded = true;
            if !s.support_invitation_was_shown && !s.support_invitation_was_dismissed {
                s.support_invitation_was_shown = true;
                return true;
            }
        }
        Progress::Dismiss => s.support_invitation_was_dismissed = true,
    }
    false
}
fn record(file: &Mutex<SettingsFile>, action: Progress) -> bool {
    let Ok(mut file) = file.lock() else {
        return false;
    };
    let invite = update(file.settings_mut(), action);
    if file.save().is_err() {
        eprintln!("[quick-start] could not save progress");
    }
    invite
}

fn selection(text: &str, a: i32, b: i32) -> Option<&str> {
    text.get(a.min(b) as usize..a.max(b) as usize)
        .map(str::trim)
        .filter(|s| !s.is_empty())
}

pub fn install(
    ui: &AppWindow,
    file: Arc<Mutex<SettingsFile>>,
    providers: Providers,
    cache: Arc<TranslationCache>,
) {
    let generation = Arc::new(AtomicUsize::new(0));
    ui.on_open_guide({
        let weak = ui.as_weak();
        let file = file.clone();
        move || {
            let Some(ui) = weak.upgrade() else { return };
            let _ = ui.window().show();
            if let Some(hwnd) = main_handle(&ui) {
                tray::activate_window(hwnd);
            }
            if ui.get_guide_open() {
                return;
            }
            ui.set_guide_open(true);
            ui.set_guide_answer(Default::default());
            ui.set_guide_service(Default::default());
            ui.set_guide_status(Default::default());
            ui.set_guide_done(false);
            ui.set_guide_invite(false);
            record(&file, Progress::Shown);
        }
    });
    ui.on_leave_guide({
        let weak = ui.as_weak();
        let file = file.clone();
        let generation = generation.clone();
        move || {
            let Some(ui) = weak.upgrade() else { return };
            if !ui.get_guide_open() {
                return;
            }
            generation.fetch_add(1, Ordering::SeqCst);
            ui.set_guide_busy(false);
            ui.set_guide_open(false);
            if !ui.get_guide_done() {
                record(&file, Progress::Skipped);
            }
        }
    });
    ui.on_dismiss_support({
        let weak = ui.as_weak();
        let file = file.clone();
        move || {
            if let Some(ui) = weak.upgrade() {
                ui.set_guide_invite(false);
                record(&file, Progress::Dismiss);
            }
        }
    });
    ui.on_practice({
        let weak = ui.as_weak();
        move |sample, a, b| {
            let Some(ui) = weak.upgrade() else { return };
            if ui.get_guide_busy() || !ui.get_guide_open() {
                return;
            }
            let Some(text) = selection(&sample, a, b) else {
                ui.set_guide_status("请先选择一些文字。".into());
                return;
            };
            let Some(s) = file.lock().ok().map(|file| file.settings().clone()) else {
                return;
            };
            let target = languages::direction(
                text,
                Language::from_code(&s.first_language),
                Language::from_code(&s.second_language),
            )
            .1;
            let plan: Vec<_> = profiles::rows(&s, 1)
                .into_iter()
                .filter_map(|(idx, auto)| {
                    (auto
                        && (s.enable_international_services || !international_only(idx))
                        && engine_supports_language(idx, target))
                    .then_some(idx)
                })
                .collect();
            ui.set_guide_answer(Default::default());
            ui.set_guide_service(Default::default());
            if plan.is_empty() {
                ui.set_guide_status(
                    "请在翻译服务中启用至少一个支持目标语言的 Mini 自动查询服务。".into(),
                );
                return;
            }
            ui.set_guide_busy(true);
            ui.set_guide_status("翻译中…".into());
            let ticket = generation.fetch_add(1, Ordering::SeqCst) + 1;
            let current = generation.clone();
            let window = weak.clone();
            slint::Timer::single_shot(Duration::from_secs(60), move || {
                if current
                    .compare_exchange(ticket, ticket + 1, Ordering::SeqCst, Ordering::SeqCst)
                    .is_ok()
                {
                    if let Some(ui) = window.upgrade() {
                        ui.set_guide_busy(false);
                        ui.set_guide_status("翻译超时，请重试或检查服务设置。".into());
                    }
                }
            });
            // The first nonempty answer wins. Fail only after all Mini
            // auto-query services fail, never on unrelated translation events.
            let remaining = Arc::new(AtomicUsize::new(plan.len()));
            let size = plan.len().min(2);
            let tasks = Arc::new(Mutex::new(plan.into_iter()));
            for _ in 0..size {
                let tasks = tasks.clone();
                let remaining = remaining.clone();
                let generation = generation.clone();
                let providers = providers.clone();
                let cache = cache.clone();
                let weak = weak.clone();
                let file = file.clone();
                let text = text.to_owned();
                std::thread::spawn(move || {
                    while generation.load(Ordering::SeqCst) == ticket {
                        let Some(idx) = tasks.lock().ok().and_then(|mut t| t.next()) else {
                            return;
                        };
                        let translator = providers.snapshot(idx);
                        let key = translator.lookup_key("auto", target.code(), &text);
                        let answer = translator
                            .allow_cache()
                            .then(|| cache.get(&key))
                            .flatten()
                            .or_else(|| {
                                let request = TranslationRequest::new(&text, "auto", target.code());
                                let result = translator
                                    .run(request, |_| {}, &|| {
                                        generation.load(Ordering::SeqCst) != ticket
                                    })
                                    .ok()?;
                                if result.text.trim().is_empty() {
                                    return None;
                                }
                                if generation.load(Ordering::SeqCst) == ticket {
                                    if translator.allow_cache() {
                                        let _ = cache.put(key, result.clone());
                                    }
                                }
                                Some(result)
                            })
                            .filter(|r| !r.text.trim().is_empty());
                        if answer.is_none() && remaining.fetch_sub(1, Ordering::SeqCst) > 1 {
                            continue;
                        }
                        let _ = weak.upgrade_in_event_loop(move |ui| {
                            if generation
                                .compare_exchange(
                                    ticket,
                                    ticket + 1,
                                    Ordering::SeqCst,
                                    Ordering::SeqCst,
                                )
                                .is_err()
                            {
                                return;
                            }
                            ui.set_guide_busy(false);
                            if let Some(result) = answer {
                                ui.set_guide_answer(result.text.into());
                                ui.set_guide_service(result.service.into());
                                ui.set_guide_done(true);
                                ui.set_guide_status("翻译成功，可以开始使用 Easydict 了。".into());
                                if record(&file, Progress::Success) {
                                    ui.set_guide_invite(true);
                                }
                            } else {
                                ui.set_guide_status(
                                    "翻译失败。请检查网络连接或服务设置后重试。".into(),
                                );
                            }
                        });
                        return;
                    }
                });
            }
        }
    });
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn only_new_ordinary_launch_or_pending_opens() {
        let mut s = AppSettings::default();
        assert!(should_show(&s, true, true));
        assert!(!should_show(&s, false, true));
        assert!(!should_show(&s, true, false));
        s.quick_start_auto_show_pending = Some(true);
        assert!(should_show(&s, false, true));
        update(&mut s, Progress::Shown);
        assert!(!should_show(&s, true, true));
        update(&mut s, Progress::Skipped);
        s.quick_start_auto_show_pending = Some(true);
        assert!(!should_show(&s, true, true));
        assert!(update(&mut s, Progress::Success));
        assert!(!update(&mut s, Progress::Success));
        update(&mut s, Progress::Dismiss);
        assert!(!update(&mut s, Progress::Success));
    }
    #[test]
    fn selection_handles_reverse_drag_and_invalid_utf8_offsets() {
        assert_eq!(selection("a hello!", 7, 1), Some("hello"));
        assert_eq!(selection("你好", 1, 6), None);
        assert_eq!(selection("abc", 0, 0), None);
        assert_eq!(selection("abc", -1, 4), None);
    }
}
