use easydict_cache::{DEFAULT_CAPACITY, DEFAULT_TTL_SECONDS, TranslationCache};
use easydict_core::{SettingsFile, TranslationProvider, TranslationRequest};
use easydict_deepl::DeepLProvider;
use easydict_gemini::GeminiProvider;
use easydict_glossary;
use easydict_google::GoogleProvider;
use easydict_history::{HistoryEntry, HistoryStore, import_legacy_history};
use easydict_openai::OpenAiCompatibleProvider;
use easydict_windows::{clipboard, credentials, hotkey, tray};
use easydict_youdao::YoudaoProvider;
use raw_window_handle::{HasWindowHandle, RawWindowHandle};
use std::sync::atomic::{AtomicBool, AtomicU8, AtomicU32, AtomicUsize, Ordering};
use std::sync::{Arc, Mutex};

slint::slint! {
    #[edition = "1.19"]
    import { HorizontalBox, VerticalBox, LineEdit, Button, GroupBox, Palette } from "std-widgets.slint";
    export { Palette }

    export component AppWindow inherits Window {
        title: "Easydict · Rust rewrite";
        width: 720px;
        height: 560px;
        in-out property <string> source-text;
        in-out property <string> result-text: "翻译结果";
        in-out property <string> status-text: "Rust bootstrap · Youdao provider ready";
        in-out property <string> service-name: "Youdao";
        in-out property <string> target-language: "中文";
        in-out property <string> source-language: "自动";
        in-out property <bool> pin-window;
        in-out property <string> theme-label: "System";
        in-out property <string> history-label: "历史";
        in-out property <string> history-text;
        in-out property <bool> clipboard-monitoring;
        in-out property <bool> auto-translate;
        always-on-top: root.pin-window;
        callback translate();
        callback switch-service();
        callback switch-target();
        callback paste-source();
        callback copy-result();
        callback toggle-pin();
        callback cycle-theme();
        callback show-history();
        callback cycle-source();
        callback toggle-clipboard();
        callback toggle-auto-translate();

        VerticalBox {
            padding: 24px;
            spacing: 14px;

            Text {
                text: "Easydict";
                font-size: 28px;
                font-weight: 700;
                color: #155e75;
                horizontal-alignment: left;
            }
            Text {
                text: "Rust 原生窗口 — 核心模型与有道翻译已接入";
                font-size: 14px;
                color: #64748b;
                horizontal-alignment: left;
            }
            HorizontalBox {
                spacing: 10px;
                Button {
                    text: "翻译引擎 · " + root.service-name;
                    clicked => { root.switch-service(); }
                }
                Button {
                    text: "目标语言 · " + root.target-language;
                    clicked => { root.switch-target(); }
                }
                Button {
                    text: "粘贴原文";
                    clicked => { root.paste-source(); }
                }
                Button {
                    text: "复制结果";
                    clicked => { root.copy-result(); }
                }
                Button {
                    text: root.pin-window ? "取消置顶" : "窗口置顶";
                    clicked => { root.toggle-pin(); }
                }
                Button {
                    text: "主题 · " + root.theme-label;
                    clicked => { root.cycle-theme(); }
                }
            }
            HorizontalBox {
                spacing: 10px;
                Button {
                    text: root.history-label;
                    clicked => { root.show-history(); }
                }
                Button {
                    text: "源语言 · " + root.source-language;
                    clicked => { root.cycle-source(); }
                }
                Button {
                    text: "剪贴板监听 · " + (root.clipboard-monitoring ? "开" : "关");
                    clicked => { root.toggle-clipboard(); }
                }
                Button {
                    text: "自动翻译 · " + (root.auto-translate ? "开" : "关");
                    clicked => { root.toggle-auto-translate(); }
                }
                Text {
                    text: root.history-text;
                    font-size: 12px;
                    horizontal-stretch: 1;
                    wrap: word-wrap;
                    horizontal-alignment: left;
                    vertical-alignment: center;
                }
            }
            GroupBox {
                title: "原文";
                HorizontalBox {
                    spacing: 10px;
                    LineEdit {
                        placeholder-text: "输入或粘贴要翻译的文本…";
                        text <=> root.source-text;
                        horizontal-stretch: 1;
                    }
                    Button {
                        text: "翻译";
                        primary: true;
                        clicked => { root.translate(); }
                    }
                }
            }
            GroupBox {
                title: "翻译结果";
                Text {
                    text: root.result-text;
                    wrap: word-wrap;
                    vertical-stretch: 1;
                    horizontal-alignment: left;
                    vertical-alignment: top;
                }
            }
            Text {
                text: root.status-text;
                font-size: 12px;
                color: #64748b;
                wrap: word-wrap;
                horizontal-alignment: left;
            }
        }
    }
}

fn main() -> Result<(), slint::PlatformError> {
    let ui = AppWindow::new()?;
    let local_app_data = std::env::var_os("LOCALAPPDATA")
        .map(std::path::PathBuf::from)
        .unwrap_or_else(std::env::temp_dir);
    let settings_path = local_app_data.join("Easydict").join("settings.json");
    let settings_file = SettingsFile::load_or_default(&settings_path)
        .unwrap_or_else(|_| SettingsFile::defaults(&settings_path));
    let settings = settings_file.settings().clone();
    let initial_theme = theme_code(&settings.app_theme);
    let theme_index = Arc::new(AtomicU8::new(initial_theme));
    ui.set_theme_label(theme_name(initial_theme).into());
    apply_theme(&ui, initial_theme);
    ui.set_pin_window(settings.always_on_top);
    let close_to_background = settings.close_to_background;
    ui.window().on_close_requested(move || {
        if close_to_background {
            slint::CloseRequestResponse::HideWindow
        } else {
            let _ = slint::quit_event_loop();
            slint::CloseRequestResponse::KeepWindowShown
        }
    });
    let mut glossary_text = settings.custom_glossary_terms.clone();
    if settings.domain_glossary_enabled {
        if let Ok(file) =
            std::fs::read_to_string(local_app_data.join("Easydict").join("glossary.txt"))
        {
            glossary_text.push('\n');
            glossary_text.push_str(&file);
        }
    }
    let glossary_terms = Arc::new(easydict_glossary::parse_terms(&glossary_text));
    let history_enabled = settings.history_enabled;
    let history_retention_days = settings.history_retention_days.max(1);
    let history_path = local_app_data.join("Easydict").join("rust-history.json");
    let history_existed = history_path.exists();
    let mut history = HistoryStore::load(&history_path, 1000);
    if !history_existed {
        match import_legacy_history(
            &local_app_data.join("Easydict").join("saved_items.db"),
            1000,
        ) {
            Ok(imported) => {
                for entry in imported.into_iter().rev() {
                    history.add(entry, history_retention_days);
                }
                // An empty result still creates the ledger marker so a one-time
                // migration is not retried after the user clears Rust history.
                let _ = history.save();
            }
            Err(error) => eprintln!("[rust-history] legacy import skipped: {error}"),
        }
    }
    let history_store = Arc::new(Mutex::new(history));
    let history_count = history_store.lock().map(|store| store.len()).unwrap_or(0);
    ui.set_history_label(format!("历史 · {history_count}").into());
    let history_cursor = Arc::new(AtomicUsize::new(0));
    let api_keys = Arc::new([
        configured_api_key(&settings_file, "DeepSeekApiKey", "DEEPSEEK_API_KEY"),
        configured_api_key(&settings_file, "GroqApiKey", "GROQ_API_KEY"),
        configured_api_key(&settings_file, "ZhipuApiKey", "ZHIPU_API_KEY"),
        configured_api_key(&settings_file, "KimiApiKey", "KIMI_API_KEY"),
        configured_api_key(&settings_file, "OpenRouterApiKey", "OPENROUTER_API_KEY"),
        configured_api_key(&settings_file, "GitHubModelsToken", "GITHUB_MODELS_TOKEN"),
    ]);
    let deepl_api_key = Arc::new(configured_api_key(
        &settings_file,
        "DeepLApiKey",
        "DEEPL_API_KEY",
    ));
    let deepl_use_free_api = settings.deep_l_use_free_api;
    let deepl_use_quality_optimized = settings.deep_l_use_quality_optimized;
    let gemini_api_key = Arc::new(configured_api_key(
        &settings_file,
        "GeminiApiKey",
        "GEMINI_API_KEY",
    ));
    let gemini_model = Arc::new(configured_gemini_model(&settings));
    let show_hotkey_registration = if settings.enable_show_window_hotkey {
        hotkey::HotkeyRegistration::register(1, &settings.show_window_hotkey).ok()
    } else {
        None
    };
    let hotkey_state = if show_hotkey_registration.is_some() {
        format!(" · 热键 {}", settings.show_window_hotkey)
    } else {
        String::new()
    };
    let initial_engine = settings
        .main_window_enabled_services
        .iter()
        .find_map(|service| engine_index(service))
        .unwrap_or(0);
    let engine_index = Arc::new(AtomicU8::new(initial_engine));
    let target_index = Arc::new(AtomicU8::new(language_index(&settings.second_language)));
    ui.set_target_language(language_label(target_index.load(Ordering::Relaxed)).into());
    let source_index = Arc::new(AtomicU8::new(source_language_index(
        &settings.first_language,
    )));
    ui.set_source_language(source_language_label(source_index.load(Ordering::Relaxed)).into());
    ui.set_service_name(engine_name(engine_index.load(Ordering::Relaxed)).into());
    ui.set_status_text(
        format!(
            "Rust bootstrap · 默认服务: {}{}",
            settings.main_window_enabled_services.join(", "),
            hotkey_state
        )
        .into(),
    );
    let settings_file = Arc::new(Mutex::new(settings_file));
    let cache_path = std::env::var_os("LOCALAPPDATA")
        .map(std::path::PathBuf::from)
        .unwrap_or_else(std::env::temp_dir)
        .join("Easydict")
        .join("rust-translation-cache.json");
    let cache = Arc::new(TranslationCache::load_or_create(
        &cache_path,
        DEFAULT_CAPACITY,
        DEFAULT_TTL_SECONDS,
    ));
    let weak = ui.as_weak();
    let hwnd = {
        let handle = ui.window().window_handle();
        match HasWindowHandle::window_handle(&handle) {
            Ok(raw) => match raw.as_raw() {
                RawWindowHandle::Win32(win32) => Some(win32.hwnd.get() as isize),
                _ => None,
            },
            Err(_) => None,
        }
    };
    let _tray = hwnd.and_then(|hwnd| tray::TrayIcon::new(hwnd, "Easydict · Rust").ok());
    let clipboard_monitoring = Arc::new(AtomicBool::new(settings.clipboard_monitoring));
    let auto_translate = Arc::new(AtomicBool::new(settings.auto_translate));
    ui.set_clipboard_monitoring(settings.clipboard_monitoring);
    ui.set_auto_translate(settings.auto_translate);
    let clipboard_sequence = Arc::new(AtomicU32::new(clipboard::sequence_number()));
    let _event_timer = if show_hotkey_registration.is_some()
        || _tray.is_some()
        || clipboard_monitoring.load(Ordering::Relaxed)
    {
        let timer = slint::Timer::default();
        let weak = weak.clone();
        let clipboard_sequence = Arc::clone(&clipboard_sequence);
        let clipboard_monitoring = Arc::clone(&clipboard_monitoring);
        let auto_translate = Arc::clone(&auto_translate);
        timer.start(
            slint::TimerMode::Repeated,
            std::time::Duration::from_millis(60),
            move || {
                let Some(ui) = weak.upgrade() else { return };
                let hotkey_pressed = hotkey::poll_pressed() == Some(1);
                let tray_clicks = tray::take_clicks();
                if hotkey_pressed || tray::left_clicked(tray_clicks) {
                    let window = ui.window();
                    if window.is_visible() {
                        let _ = window.hide();
                    } else {
                        let _ = window.show();
                    }
                    return;
                }
                if !clipboard_monitoring.load(Ordering::Relaxed) {
                    return;
                }
                let sequence = clipboard::sequence_number();
                let previous = clipboard_sequence.swap(sequence, Ordering::Relaxed);
                if sequence != 0 && sequence != previous {
                    if let Ok(Some(text)) = clipboard::read_text() {
                        if !text.trim().is_empty() && text.as_str() != ui.get_source_text().as_str()
                        {
                            ui.set_source_text(text.clone().into());
                            ui.set_status_text(
                                format!("剪贴板已监听 · {} 个字符", text.chars().count()).into(),
                            );
                            if auto_translate.load(Ordering::Relaxed) {
                                ui.invoke_translate();
                            }
                        }
                    }
                }
            },
        );
        Some(timer)
    } else {
        None
    };
    ui.on_switch_service({
        let weak = weak.clone();
        let engine_index = Arc::clone(&engine_index);
        move || {
            let Some(ui) = weak.upgrade() else { return };
            let previous = engine_index
                .try_update(Ordering::Relaxed, Ordering::Relaxed, |index| {
                    Some((index + 1) % ENGINE_COUNT)
                })
                .unwrap_or(0);
            let name = engine_name((previous + 1) % ENGINE_COUNT);
            ui.set_service_name(name.into());
            ui.set_status_text(format!("当前 Rust 翻译引擎：{name}").into());
        }
    });
    ui.on_toggle_clipboard({
        let weak = weak.clone();
        let settings_file = Arc::clone(&settings_file);
        let clipboard_monitoring = Arc::clone(&clipboard_monitoring);
        move || {
            let Some(ui) = weak.upgrade() else { return };
            let next = !clipboard_monitoring.load(Ordering::Relaxed);
            clipboard_monitoring.store(next, Ordering::Relaxed);
            ui.set_clipboard_monitoring(next);
            let saved = settings_file
                .lock()
                .map_err(|_| ())
                .and_then(|mut file| {
                    file.settings_mut().clipboard_monitoring = next;
                    file.save().map_err(|_| ())
                })
                .is_ok();
            ui.set_status_text(format!("剪贴板监听：{next} · saved={saved}").into());
        }
    });
    ui.on_toggle_auto_translate({
        let weak = weak.clone();
        let settings_file = Arc::clone(&settings_file);
        let auto_translate = Arc::clone(&auto_translate);
        move || {
            let Some(ui) = weak.upgrade() else { return };
            let next = !auto_translate.load(Ordering::Relaxed);
            auto_translate.store(next, Ordering::Relaxed);
            ui.set_auto_translate(next);
            let saved = settings_file
                .lock()
                .map_err(|_| ())
                .and_then(|mut file| {
                    file.settings_mut().auto_translate = next;
                    file.save().map_err(|_| ())
                })
                .is_ok();
            ui.set_status_text(format!("自动翻译：{next} · saved={saved}").into());
        }
    });
    ui.on_switch_target({
        let weak = weak.clone();
        let settings_file = Arc::clone(&settings_file);
        let target_index = Arc::clone(&target_index);
        move || {
            let Some(ui) = weak.upgrade() else { return };
            let previous = target_index
                .try_update(Ordering::Relaxed, Ordering::Relaxed, |index| {
                    Some((index + 1) % LANGUAGE_COUNT)
                })
                .unwrap_or(0);
            let index = (previous + 1) % LANGUAGE_COUNT;
            let next = language_label(index);
            ui.set_target_language(next.into());
            let saved = settings_file
                .lock()
                .map_err(|_| ())
                .and_then(|mut file| {
                    file.settings_mut().second_language = language_code(index).into();
                    file.save().map_err(|_| ())
                })
                .is_ok();
            ui.set_status_text(format!("目标语言已切换为：{next} · saved={saved}").into());
        }
    });
    ui.on_cycle_source({
        let weak = weak.clone();
        let settings_file = Arc::clone(&settings_file);
        let source_index = Arc::clone(&source_index);
        move || {
            let Some(ui) = weak.upgrade() else { return };
            let previous = source_index
                .try_update(Ordering::Relaxed, Ordering::Relaxed, |index| {
                    Some((index + 1) % SOURCE_LANGUAGE_COUNT)
                })
                .unwrap_or(0);
            let index = (previous + 1) % SOURCE_LANGUAGE_COUNT;
            let label = source_language_label(index);
            ui.set_source_language(label.into());
            let saved = settings_file
                .lock()
                .map_err(|_| ())
                .and_then(|mut file| {
                    file.settings_mut().first_language = source_language_code(index).into();
                    file.save().map_err(|_| ())
                })
                .is_ok();
            ui.set_status_text(format!("源语言已切换为：{label} · saved={saved}").into());
        }
    });
    ui.on_paste_source({
        let weak = weak.clone();
        move || {
            let Some(ui) = weak.upgrade() else { return };
            match clipboard::read_text() {
                Ok(Some(text)) => {
                    ui.set_source_text(text.clone().into());
                    ui.set_status_text(
                        format!("已粘贴 {} 个字符 · Win32 clipboard", text.chars().count()).into(),
                    );
                }
                Ok(None) => ui.set_status_text("剪贴板中没有文本".into()),
                Err(error) => ui.set_status_text(format!("粘贴失败：{error}").into()),
            };
        }
    });
    ui.on_copy_result({
        let weak = weak.clone();
        let clipboard_sequence = Arc::clone(&clipboard_sequence);
        move || {
            let Some(ui) = weak.upgrade() else { return };
            let text = ui.get_result_text();
            if text.trim().is_empty() || text.as_str() == "翻译结果" {
                ui.set_status_text("没有可复制的结果".into());
                return;
            }
            match clipboard::write_text(text.as_str()) {
                Ok(()) => {
                    clipboard_sequence.store(clipboard::sequence_number(), Ordering::Relaxed);
                    ui.set_status_text("结果已复制到剪贴板 · Win32 clipboard".into());
                }
                Err(error) => ui.set_status_text(format!("复制失败：{error}").into()),
            };
        }
    });
    ui.on_toggle_pin({
        let weak = weak.clone();
        let settings_file = Arc::clone(&settings_file);
        move || {
            let Some(ui) = weak.upgrade() else { return };
            let next = !ui.get_pin_window();
            ui.set_pin_window(next);
            let saved = settings_file
                .lock()
                .map_err(|_| ())
                .and_then(|mut file| {
                    file.settings_mut().always_on_top = next;
                    file.save().map_err(|_| ())
                })
                .is_ok();
            ui.set_status_text(format!("窗口置顶：{next} · saved={saved}").into());
        }
    });
    ui.on_cycle_theme({
        let weak = weak.clone();
        let settings_file = Arc::clone(&settings_file);
        let theme_index = Arc::clone(&theme_index);
        move || {
            let Some(ui) = weak.upgrade() else { return };
            let previous = theme_index
                .try_update(Ordering::Relaxed, Ordering::Relaxed, |index| {
                    Some((index + 1) % 3)
                })
                .unwrap_or(0);
            let next = (previous + 1) % 3;
            let label = theme_name(next);
            ui.set_theme_label(label.into());
            apply_theme(&ui, next);
            let saved = settings_file
                .lock()
                .map_err(|_| ())
                .and_then(|mut file| {
                    file.settings_mut().app_theme = label.into();
                    file.save().map_err(|_| ())
                })
                .is_ok();
            ui.set_status_text(format!("主题已切换为：{label} · saved={saved}").into());
        }
    });
    ui.on_show_history({
        let weak = weak.clone();
        let history_store = Arc::clone(&history_store);
        let history_cursor = Arc::clone(&history_cursor);
        move || {
            let Some(ui) = weak.upgrade() else { return };
            let Ok(store) = history_store.lock() else {
                return;
            };
            if store.is_empty() {
                ui.set_history_text("暂无历史记录".into());
                return;
            }
            let index = history_cursor.fetch_add(1, Ordering::Relaxed) % store.len();
            let entry = &store.entries()[index];
            ui.set_source_text(entry.source.clone().into());
            ui.set_result_text(entry.translation.clone().into());
            ui.set_history_text(
                format!(
                    "历史 {}/{} · {} · {} → {}",
                    index + 1,
                    store.len(),
                    entry.service,
                    entry.from,
                    entry.to
                )
                .into(),
            );
        }
    });
    ui.on_translate({
        let engine_index = Arc::clone(&engine_index);
        let cache = Arc::clone(&cache);
        let api_keys = Arc::clone(&api_keys);
        let deepl_api_key = Arc::clone(&deepl_api_key);
        let gemini_api_key = Arc::clone(&gemini_api_key);
        let gemini_model = Arc::clone(&gemini_model);
        let glossary_terms = Arc::clone(&glossary_terms);
        let history_store = Arc::clone(&history_store);
        let history_cursor = Arc::clone(&history_cursor);
        let target_index = Arc::clone(&target_index);
        let source_index = Arc::clone(&source_index);
        move || {
            let Some(ui) = weak.upgrade() else { return };
            let input = ui.get_source_text().to_string();
            if input.trim().is_empty() {
                ui.set_result_text("请先输入要翻译的文本".into());
                return;
            }
            let selected_engine = engine_index.load(Ordering::Relaxed);
            let source = source_language_code(source_index.load(Ordering::Relaxed));
            let target = language_code(target_index.load(Ordering::Relaxed));
            let engine = engine_name(selected_engine);
            let cache_key = TranslationCache::cache_key(engine, source, target, &input);
            if let Some(result) = cache.get(&cache_key) {
                record_history(
                    &history_store,
                    history_enabled,
                    history_retention_days,
                    &result.service,
                    &input,
                    &result.text,
                    &result.from,
                    target,
                );
                if let Ok(shared_history) = history_store.lock() {
                    ui.set_history_label(format!("历史 · {}", shared_history.len()).into());
                }
                history_cursor.store(0, Ordering::Relaxed);
                ui.set_result_text(result.text.into());
                ui.set_status_text(format!("{engine} · Rust cache hit").into());
                return;
            }
            ui.set_status_text(format!("正在通过 Rust {engine} 翻译…").into());
            let weak = weak.clone();
            let cache = Arc::clone(&cache);
            let api_keys_for_request = Arc::clone(&api_keys);
            let deepl_api_key_for_request = Arc::clone(&deepl_api_key);
            let gemini_api_key_for_request = Arc::clone(&gemini_api_key);
            let gemini_model_for_request = Arc::clone(&gemini_model);
            let glossary_terms_for_request = Arc::clone(&glossary_terms);
            let history_store_for_request = Arc::clone(&history_store);
            let history_cursor_for_request = Arc::clone(&history_cursor);
            let history_source = input.clone();
            let history_target = target.to_owned();
            // Network I/O never blocks the UI thread. Slint Weak is thread-safe and
            // upgrade_in_event_loop schedules the completion back on the UI queue.
            std::thread::spawn(move || {
                let request = TranslationRequest::new(input, source, target);
                let stream_weak = weak.clone();
                let mut streamed = String::new();
                let mut last_paint = std::time::Instant::now()
                    .checked_sub(std::time::Duration::from_secs(1))
                    .unwrap_or_else(std::time::Instant::now);
                let mut paint_stream = move |delta: &str| {
                    streamed.push_str(delta);
                    if last_paint.elapsed() >= std::time::Duration::from_millis(80) {
                        last_paint = std::time::Instant::now();
                        let snapshot = streamed.clone();
                        let _ = stream_weak.clone().upgrade_in_event_loop(move |ui| {
                            ui.set_result_text(snapshot.into());
                        });
                    }
                };
                let result = match selected_engine {
                    0 => YoudaoProvider::new().translate(&request),
                    1 => GoogleProvider::new().translate(&request),
                    8 => DeepLProvider::new(deepl_api_key_for_request.as_str())
                        .with_web_first(deepl_use_free_api)
                        .with_quality_optimized(deepl_use_quality_optimized)
                        .translate(&request),
                    9 => GeminiProvider::new(gemini_api_key_for_request.as_str())
                        .with_model(gemini_model_for_request.as_str())
                        .translate_stream(&request, |delta| paint_stream(delta)),
                    engine => {
                        let provider = openai_provider(engine, &api_keys_for_request);
                        provider.translate_stream(&request, |delta| paint_stream(delta))
                    }
                };
                let result = result.map(|mut result| {
                    result.text =
                        easydict_glossary::replace_terms(&result.text, &glossary_terms_for_request);
                    result
                });
                let _ = weak.upgrade_in_event_loop(move |ui| match result {
                    Ok(result) => {
                        let persisted = cache.put(cache_key, result.clone()).is_ok();
                        let history_saved = record_history(
                            &history_store_for_request,
                            history_enabled,
                            history_retention_days,
                            &result.service,
                            &history_source,
                            &result.text,
                            &result.from,
                            &history_target,
                        );
                        if let Ok(shared_history) = history_store_for_request.lock() {
                            ui.set_history_label(
                                format!("历史 · {}", shared_history.len()).into(),
                            );
                        }
                        history_cursor_for_request.store(0, Ordering::Relaxed);
                        ui.set_result_text(result.text.into());
                        ui.set_status_text(
                            format!("{engine} · Rust provider 翻译成功 · cache={persisted} · history={history_saved}").into(),
                        );
                    }
                    Err(error) => {
                        ui.set_result_text(format!("翻译失败：{error}").into());
                        ui.set_status_text(
                            "请检查 API 密钥或网络连接后重试 · Rust provider".into(),
                        );
                    }
                });
            });
        }
    });
    ui.run()
}

#[allow(clippy::too_many_arguments)]
fn record_history(
    store: &Mutex<HistoryStore>,
    enabled: bool,
    retention_days: u32,
    service: &str,
    source: &str,
    translation: &str,
    from: &str,
    to: &str,
) -> bool {
    if !enabled {
        return false;
    }
    let Ok(mut store) = store.lock() else {
        return false;
    };
    store.add(
        HistoryEntry {
            created_at: 0,
            service: service.to_owned(),
            source: source.to_owned(),
            translation: translation.to_owned(),
            from: from.to_owned(),
            to: to.to_owned(),
        },
        retention_days,
    );
    store.save().is_ok()
}

fn engine_name(index: u8) -> &'static str {
    match index {
        0 => "Youdao",
        1 => "Google Translate",
        2 => "DeepSeek",
        3 => "Groq",
        4 => "Zhipu (智谱)",
        5 => "Kimi (Moonshot AI)",
        6 => "OpenRouter",
        7 => "GitHub Models",
        8 => "DeepL",
        9 => "Gemini",
        _ => "DeepSeek",
    }
}

const ENGINE_COUNT: u8 = 10;

const OPENAI_API_KEY_COUNT: usize = 6;

fn openai_provider(
    engine: u8,
    api_keys: &Arc<[String; OPENAI_API_KEY_COUNT]>,
) -> OpenAiCompatibleProvider {
    match engine {
        3 => OpenAiCompatibleProvider::groq(api_keys[1].clone()),
        4 => OpenAiCompatibleProvider::zhipu(api_keys[2].clone()),
        5 => OpenAiCompatibleProvider::kimi(api_keys[3].clone()),
        6 => OpenAiCompatibleProvider::openrouter(api_keys[4].clone()),
        7 => OpenAiCompatibleProvider::github_models(api_keys[5].clone()),
        _ => OpenAiCompatibleProvider::deepseek(api_keys[0].clone()),
    }
}

fn configured_api_key(
    settings_file: &SettingsFile,
    setting_name: &str,
    environment_name: &str,
) -> String {
    if let Ok(value) = std::env::var(environment_name) {
        if !value.trim().is_empty() {
            return value;
        }
    }
    settings_file
        .raw_string(setting_name)
        .and_then(|stored| credentials::unprotect_or_plaintext(stored).ok())
        .unwrap_or_default()
}

fn configured_gemini_model(settings: &easydict_core::AppSettings) -> String {
    resolve_gemini_model(
        std::env::var("GEMINI_MODEL").ok().as_deref(),
        &settings.gemini_model,
    )
}

fn resolve_gemini_model(environment: Option<&str>, persisted: &str) -> String {
    if let Some(value) = environment {
        let value = value.trim();
        if !value.is_empty() {
            return value.to_owned();
        }
    }
    let persisted = persisted.trim();
    if persisted.is_empty() {
        easydict_gemini::DEFAULT_MODEL.to_owned()
    } else {
        persisted.to_owned()
    }
}

fn engine_index(service: &str) -> Option<u8> {
    match service.to_ascii_lowercase().as_str() {
        "youdao" => Some(0),
        "google" | "google_web" => Some(1),
        "deepseek" => Some(2),
        "groq" => Some(3),
        "zhipu" => Some(4),
        "kimi" => Some(5),
        "openrouter" => Some(6),
        "github" | "github_models" => Some(7),
        "deepl" => Some(8),
        "gemini" => Some(9),
        _ => None,
    }
}

const SOURCE_LANGUAGE_COUNT: u8 = 8;
const SOURCE_LANGUAGE_LABELS: [&str; SOURCE_LANGUAGE_COUNT as usize] = [
    "自动",
    "中文",
    "English",
    "日本語",
    "한국어",
    "Français",
    "Deutsch",
    "Español",
];
const SOURCE_LANGUAGE_CODES: [&str; SOURCE_LANGUAGE_COUNT as usize] =
    ["auto", "zh-CHS", "en", "ja", "ko", "fr", "de", "es"];

fn source_language_label(index: u8) -> &'static str {
    SOURCE_LANGUAGE_LABELS[index as usize % SOURCE_LANGUAGE_COUNT as usize]
}

fn source_language_code(index: u8) -> &'static str {
    SOURCE_LANGUAGE_CODES[index as usize % SOURCE_LANGUAGE_COUNT as usize]
}

fn source_language_index(code: &str) -> u8 {
    if matches!(
        code.trim().to_ascii_lowercase().as_str(),
        "" | "auto" | "automatic"
    ) {
        0
    } else {
        language_index(code) + 1
    }
}

const LANGUAGE_COUNT: u8 = 7;
const LANGUAGE_LABELS: [&str; LANGUAGE_COUNT as usize] = [
    "中文",
    "English",
    "日本語",
    "한국어",
    "Français",
    "Deutsch",
    "Español",
];
const LANGUAGE_CODES: [&str; LANGUAGE_COUNT as usize] =
    ["zh-CHS", "en", "ja", "ko", "fr", "de", "es"];

fn language_label(index: u8) -> &'static str {
    LANGUAGE_LABELS[index as usize % LANGUAGE_COUNT as usize]
}

fn language_code(index: u8) -> &'static str {
    LANGUAGE_CODES[index as usize % LANGUAGE_COUNT as usize]
}

fn language_index(code: &str) -> u8 {
    match code.trim().to_ascii_lowercase().as_str() {
        "zh" | "zh-cn" | "zh-chs" | "simplifiedchinese" | "chinese" => 0,
        "en" | "english" => 1,
        "ja" | "jp" | "japanese" => 2,
        "ko" | "kr" | "korean" => 3,
        "fr" | "french" => 4,
        "de" | "german" => 5,
        "es" | "spanish" => 6,
        _ => 0,
    }
}

fn theme_code(theme: &str) -> u8 {
    match theme.trim().to_ascii_lowercase().as_str() {
        "light" => 1,
        "dark" => 2,
        _ => 0,
    }
}

fn theme_name(code: u8) -> &'static str {
    match code {
        1 => "Light",
        2 => "Dark",
        _ => "System",
    }
}

fn apply_theme(ui: &AppWindow, code: u8) {
    ui.global::<Palette>().set_color_scheme(match code {
        1 => i_slint_core::items::ColorScheme::Light,
        2 => i_slint_core::items::ColorScheme::Dark,
        _ => i_slint_core::items::ColorScheme::Unknown,
    });
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn language_cycle_covers_every_supported_code() {
        for index in 0..LANGUAGE_COUNT {
            assert_eq!(language_index(language_code(index)), index);
            assert!(!language_label(index).is_empty());
        }
        assert_eq!(language_index("SimplifiedChinese"), 0);
        assert_eq!(language_index("jp"), 2);
        assert_eq!(language_index("unknown"), 0);
    }

    #[test]
    fn engine_aliases_select_expected_provider() {
        assert_eq!(engine_index("youdao"), Some(0));
        assert_eq!(engine_index("google_web"), Some(1));
        assert_eq!(engine_index("DeepSeek"), Some(2));
        assert_eq!(engine_index("groq"), Some(3));
        assert_eq!(engine_index("zhipu"), Some(4));
        assert_eq!(engine_index("kimi"), Some(5));
        assert_eq!(engine_index("openrouter"), Some(6));
        assert_eq!(engine_index("github_models"), Some(7));
        assert_eq!(engine_index("github"), Some(7));
        assert_eq!(engine_index("deepl"), Some(8));
        assert_eq!(engine_index("gemini"), Some(9));
        for index in 0..ENGINE_COUNT {
            assert!(!engine_name(index).is_empty());
        }
        assert_eq!(engine_index("openai"), None);
        assert_eq!(engine_index("custom_openai"), None);
        assert_eq!(engine_index("orcarouter"), None);
        assert_eq!(engine_index("doubao"), None);
        assert_eq!(engine_index("unknown"), None);
    }

    #[test]
    fn source_language_cycle_includes_auto_and_all_seven_codes() {
        for index in 0..SOURCE_LANGUAGE_COUNT {
            assert_eq!(source_language_index(source_language_code(index)), index);
        }
        assert_eq!(source_language_index("zh"), 1);
        assert_eq!(source_language_code(0), "auto");
        assert_eq!(source_language_code(1), "zh-CHS");
    }

    #[test]
    fn gemini_model_resolution_prefers_env_then_setting_with_default() {
        assert_eq!(
            resolve_gemini_model(Some(" gemini-2.5-pro "), "gemini-2.5-flash"),
            "gemini-2.5-pro"
        );
        assert_eq!(
            resolve_gemini_model(Some("  "), " gemini-2.5-flash-lite "),
            "gemini-2.5-flash-lite"
        );
        assert_eq!(
            resolve_gemini_model(None, "  "),
            easydict_gemini::DEFAULT_MODEL
        );
    }
}
