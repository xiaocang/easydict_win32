use super::*;
use easydict_core::AppSettings;

// None reads Windows without modifying it. On Save, request only explicit
// changes so an unrelated preference cannot take over another installation.
fn sync_integration(window: &SettingsWindow, save: Option<Arc<Mutex<SettingsFile>>>) {
    use easydict_windows::integration::{Feature, update};
    if window.get_integration_busy() {
        return;
    }
    let request = |editable: bool, old: bool, new: bool| {
        (save.is_some() && editable && old != new).then_some(new)
    };
    let startup = request(
        window.get_startup_editable(),
        window.get_startup_original(),
        window.get_startup_enabled(),
    );
    let protocol = request(
        window.get_protocol_editable(),
        window.get_protocol_original(),
        window.get_protocol_enabled(),
    );
    let menu = request(
        window.get_shell_menu_editable(),
        window.get_shell_menu_original(),
        window.get_shell_menu_enabled(),
    );
    if save.is_some() && startup.is_none() && protocol.is_none() && menu.is_none() {
        return;
    }
    window.set_integration_busy(true);
    window.set_integration_note("正在检查 Windows 设置…".into());
    let weak = window.as_weak();
    std::thread::spawn(move || {
        let mut notes = Vec::new();
        let mut apply = |feature, requested, label: &str| {
            let result = match update(feature, requested) {
                Ok(state) => Some(state),
                Err(e) => {
                    notes.push(format!("{label}失败 · {e}"));
                    requested.and_then(|_| update(feature, None).ok())
                }
            };
            if let Some(state) = &result {
                if let Some(reason) = state.restriction {
                    notes.push(reason.into());
                } else if requested.is_some_and(|wanted| wanted != state.enabled) {
                    notes.push(format!("Windows 未应用{label}，请检查系统设置"));
                }
            }
            result
        };
        let start = apply(Feature::Startup, startup, "登录启动");
        let links = apply(Feature::Protocol, protocol, "链接关联");
        let shell = apply(Feature::ShellMenu, menu, "截图右键菜单");
        let start_value = startup.and(start.as_ref());
        let menu_value = menu.and(shell.as_ref());
        if let Some(file) = save.filter(|_| start_value.is_some() || menu_value.is_some()) {
            let saved = file.lock().ok().is_some_and(|mut guard| {
                let mut copy = guard.clone();
                if let Some(state) = start_value {
                    copy.settings_mut().launch_at_startup = Some(state.enabled);
                }
                if let Some(state) = menu_value {
                    copy.settings_mut().shell_context_menu = Some(state.enabled);
                }
                if copy.save().is_err() {
                    return false;
                }
                *guard = copy;
                true
            });
            if !saved {
                notes.push("无法将 Windows 集成状态写入配置文件".into());
            }
        }
        let _ = weak.upgrade_in_event_loop(move |ui| {
            ui.set_startup_editable(start.as_ref().is_some_and(|s| s.restriction.is_none()));
            ui.set_startup_enabled(start.is_some_and(|s| s.enabled));
            ui.set_startup_original(ui.get_startup_enabled());
            ui.set_protocol_editable(links.as_ref().is_some_and(|s| s.restriction.is_none()));
            ui.set_protocol_enabled(links.is_some_and(|s| s.enabled));
            ui.set_protocol_original(ui.get_protocol_enabled());
            ui.set_shell_menu_editable(shell.as_ref().is_some_and(|s| s.restriction.is_none()));
            ui.set_shell_menu_enabled(shell.is_some_and(|s| s.enabled));
            ui.set_shell_menu_original(ui.get_shell_menu_enabled());
            ui.set_integration_note(notes.join(" · ").into());
            ui.set_integration_busy(false);
        });
    });
}

pub(super) fn apply_appearance(ui: &AppWindow, s: &AppSettings) {
    ui.set_suggestions_enabled(s.enable_local_dictionary_suggestions);
    ui.invoke_dismiss_suggestions();
    let keys = shortcuts(s);
    ui.set_app_icon_style(tray::icon_index(&s.app_icon_id) as i32);
    tray::configure(&s.tray_icon_id, [keys[2], keys[4], keys[5]]);
    ui.global::<Saved>().set_disabled(!s.history_enabled);
    ui.global::<Saved>()
        .set_retention_days(s.history_retention_days.clamp(1, 3650) as i32);
    ui.set_close_to_background(s.close_to_background);
    ui.set_minimize_to_tray(s.minimize_to_tray);
    ui.set_hide_empty(s.hide_empty_service_results);
    profiles::reorder(ui);
    ui.set_ai_context(s.ai_context_lab_enabled);
    ui.set_ai_words(s.ai_word_refinement_lab_enabled);
    ui.set_compact(s.compact_mode);
    ui.set_show_ocr(!s.compact_mode && s.show_ocr_button);
    ui.set_show_pin(!s.compact_mode && s.show_pin_button);
    ui.set_show_play(!s.compact_mode && s.show_source_play_button);
    ui.set_show_swap(!s.compact_mode && s.show_swap_button);
    ui.set_markdown_enabled(s.markdown_result_rendering_enabled);
    ui.set_result_scale(s.result_font_scale.clamp(0.85, 1.4) as f32);
    ui.set_phonetic_scale(s.phonetic_font_scale.clamp(1., 2.4) as f32);
}
fn icon_preview(style: i32, dark: bool) -> slint::Image {
    tray::preview(style as usize, dark)
        .and_then(|bytes| slint::Image::load_from_data(bytes, Some("png")).ok())
        .unwrap_or_default()
}

fn populate_appearance(window: &SettingsWindow, s: &AppSettings) {
    window.set_app_icon_style(tray::icon_index(&s.app_icon_id) as i32);
    window.set_tray_style(tray::icon_index(&s.tray_icon_id) as i32);
    window.set_history_enabled(s.history_enabled);
    window.set_history_days(s.history_retention_days.clamp(1, 3650) as i32);
    window.set_close_to_background(s.close_to_background);
    window.set_minimize_to_tray(s.minimize_to_tray);
    window.set_tray_on_startup(s.minimize_to_tray_on_startup);
    window.set_hide_empty(s.hide_empty_service_results);
    window.set_ai_context(s.ai_context_lab_enabled);
    window.set_ai_words(s.ai_word_refinement_lab_enabled);
    window.set_compact_mode(s.compact_mode);
    window.set_show_pin(s.show_pin_button);
    window.set_show_play(s.show_source_play_button);
    window.set_show_swap(s.show_swap_button);
    window.set_show_ocr(s.show_ocr_button);
    window.set_markdown_enabled(s.markdown_result_rendering_enabled);
    window.set_result_percent((100. * s.result_font_scale.clamp(0.85, 1.4)).round() as i32);
    window.set_phonetic_percent((100. * s.phonetic_font_scale.clamp(1., 2.4)).round() as i32);
}
fn save_appearance(window: &SettingsWindow, s: &mut AppSettings) {
    s.app_icon_id = tray::ICON_IDS[window.get_app_icon_style().clamp(0, 3) as usize].to_owned();
    s.tray_icon_id = tray::ICON_IDS[window.get_tray_style().clamp(0, 3) as usize].to_owned();
    s.ai_context_lab_enabled = window.get_ai_context();
    s.ai_word_refinement_lab_enabled = window.get_ai_words();
    s.history_enabled = window.get_history_enabled();
    s.history_retention_days = window.get_history_days().clamp(1, 3650) as u32;
    s.close_to_background = window.get_close_to_background();
    s.minimize_to_tray = window.get_minimize_to_tray();
    s.minimize_to_tray_on_startup = window.get_tray_on_startup();
    s.hide_empty_service_results = window.get_hide_empty();
    s.compact_mode = window.get_compact_mode();
    s.show_pin_button = window.get_show_pin();
    s.show_ocr_button = window.get_show_ocr();
    s.show_source_play_button = window.get_show_play();
    s.show_swap_button = window.get_show_swap();
    s.markdown_result_rendering_enabled = window.get_markdown_enabled();
    s.result_font_scale = window.get_result_percent() as f64 / 100.;
    s.phonetic_font_scale = window.get_phonetic_percent() as f64 / 100.;
}

fn populate_openai_options(window: &SettingsWindow, setting: &str, temperature: f64) {
    window.set_openai_format(match ApiFormat::pinned(setting) {
        Some(ApiFormat::Responses) => 1,
        Some(ApiFormat::ChatCompletions) => 2,
        None => 0,
    });
    window.set_openai_temperature(temperature.clamp(0.0, 2.0).to_string().into());
}
fn openai_options(window: &SettingsWindow) -> Option<(&'static str, f64)> {
    let Some(temperature) = window
        .get_openai_temperature()
        .trim()
        .parse::<f64>()
        .ok()
        .filter(|v| (0.0..=2.0).contains(v))
    else {
        window.set_settings_status("OpenAI 温度请输入 0 到 2 之间的数字。".into());
        return None;
    };
    let format = match window.get_openai_format() {
        1 => ApiFormat::Responses.name(),
        2 => ApiFormat::ChatCompletions.name(),
        _ => "Auto",
    };

    Some((format, temperature))
}
#[cfg(test)]
pub(super) fn verify_openai_options(config: &SettingsWindow) {
    for (setting, index) in [("Auto", 0), ("Responses", 1), ("ChatCompletions", 2)] {
        populate_openai_options(config, setting, 0.75);
        assert_eq!(config.get_openai_format(), index);
        assert_eq!(openai_options(config), Some((setting, 0.75)));
    }
    config.set_openai_temperature("NaN".into());
    assert!(openai_options(config).is_none());
    config.set_openai_temperature("2.1".into());
    assert!(openai_options(config).is_none());
    config.set_openai_temperature("0".into());
    config.set_openai_format(1);
    assert_eq!(openai_options(config), Some(("Responses", 0.0)));
    config.set_settings_status("".into());
    populate_openai_options(config, "Auto", 0.3);
}

pub(super) fn install(
    ui: &AppWindow,
    settings_file: Arc<Mutex<SettingsFile>>,
    providers: Providers,
    auto_play_translation: Arc<AtomicBool>,
    speech: speech::Speech,
    history: Arc<Mutex<HistoryStore>>,
    hotkey_runtime: Arc<Mutex<HotkeyRuntime>>,
) {
    ui.on_open_settings({
        let main_weak = ui.as_weak();
        let slot = std::cell::OnceCell::new();
        let plugins: bob::manage::Shared = Default::default();
        move || {
            if let Some(ui) = main_weak.upgrade() {
                ui.set_hide_on_blur(false);
            }
            let make = || {
                create(
                    main_weak.clone(),
                    settings_file.clone(),
                    providers.clone(),
                    auto_play_translation.clone(),
                    speech.clone(),
                    history.clone(),
                    hotkey_runtime.clone(),
                    plugins.clone(),
                )
            };
            let window = match lazy_window(&slot, make, &main_weak) {
                Some(w) => w,
                None => return,
            };
            window.invoke_cancel_orca();
            let Ok(snapshot) = settings_file.lock().map(|file| {
                language_menu::populate(window, &file);
                bob::manage::reset(window, &plugins);
                window.set_bob_network(file.settings().rust_bob_https);
                accounts::populate(window, &file);
                profiles::populate(window, &file);
                super::mdx::manage::populate(window, &file);
                window.set_formula_font(file.settings().formula_font_pattern.as_str().into());
                window.set_formula_char(file.settings().formula_char_pattern.as_str().into());
                mt_settings::populate(window, &file);
                agent_cli::populate(window, &file);
                foundry::populate(window, &file);
                magpie::populate(window, &file);
                presets::populate(window, &file);
                orca::populate(window, &file);
                actions::populate(window, &file);
                file.settings().clone()
            }) else {
                return;
            };
            window.set_tray_available(
                main_weak
                    .upgrade()
                    .is_some_and(|ui| ui.get_tray_available()),
            );
            window.set_confirming_clear(false);
            window.set_history_status(Default::default());
            populate_appearance(window, &snapshot);
            sync_integration(window, None);
            speech::populate(window, &snapshot);
            vision::populate(window, &snapshot);
            hover::load(&window, &snapshot);
            window.set_gemini_model(snapshot.gemini_model.into());
            window.set_ollama_endpoint(snapshot.ollama_endpoint.into());
            window.set_ollama_model(snapshot.ollama_model.into());
            window.set_ollama_prompt_label(
                prompt_style_name(&resolve_ollama_prompt_style(
                    &snapshot.ollama_prompt_style,
                    &snapshot.ollama_custom_prompt,
                ))
                .into(),
            );
            window.set_ollama_custom_prompt(snapshot.ollama_custom_prompt.into());
            window.set_deep_l_use_free_api(snapshot.deep_l_use_free_api);
            window.set_deep_l_use_quality_optimized(snapshot.deep_l_use_quality_optimized);
            window.set_custom_openai_endpoint(snapshot.custom_openai_endpoint.into());
            window.set_custom_openai_model(snapshot.custom_openai_model.into());
            window.set_openai_endpoint(snapshot.open_ai_endpoint.into());
            window.set_openai_model(snapshot.open_ai_model.into());
            populate_openai_options(
                &window,
                &snapshot.open_ai_api_format_override,
                snapshot.open_ai_temperature,
            );
            window.set_grammar_explanations(snapshot.grammar_include_explanations);
            window.set_auto_play_translation(snapshot.auto_play_translation);
            window.set_show_hotkey_enabled(snapshot.enable_show_window_hotkey);
            window.set_show_hotkey(snapshot.show_window_hotkey.into());
            window.set_ocr_hotkey_enabled(snapshot.enable_ocr_translate_hotkey);
            window.set_silent_ocr_hotkey_enabled(snapshot.enable_silent_ocr_hotkey);
            window.set_ocr_hotkey(snapshot.ocr_translate_hotkey.clone().into());
            window.set_silent_ocr_hotkey(snapshot.silent_ocr_hotkey.clone().into());
            window.set_native_snip(snapshot.rust_use_windows_snipping);
            select_language(&window, &snapshot.ocr_language);
            window.set_selection_hotkey_enabled(snapshot.enable_translate_selection_hotkey);
            window.set_selection_hotkey(snapshot.translate_selection_hotkey.into());
            window.set_settings_status("修改后点击保存。代理设置在重启后生效。".into());
            let _ = window.show();
        }
    });
}

pub(super) fn bind_win_space(window: &SettingsWindow) {
    window.on_is_win_space(|text| {
        hotkey::HotkeySpec::parse(&text).is_ok_and(|spec| spec.is_win_space())
    });
}

fn create(
    main_weak: slint::Weak<AppWindow>,
    settings_file: Arc<Mutex<SettingsFile>>,
    providers: Providers,
    auto_play_translation: Arc<AtomicBool>,
    speech: speech::Speech,
    history: Arc<Mutex<HistoryStore>>,
    hotkey_runtime: Arc<Mutex<HotkeyRuntime>>,
    plugins: bob::manage::Shared,
) -> Result<SettingsWindow, slint::PlatformError> {
    let Providers {
        provider_keys,
        presets,
        gemini_model,
        ollama_config,
        custom_openai_config,
        openai_config,
        deepl_use_free_api,
        deepl_use_quality_optimized,
        ..
    } = providers;
    let settings_ui = SettingsWindow::new()?;
    settings_ui.on_icon_preview(icon_preview);
    settings_ui.on_detected_openai(|url| {
        match ApiFormat::detect_from_endpoint(&openai_endpoint(&url)) {
            ApiFormat::Responses => "Responses API".into(),
            ApiFormat::ChatCompletions => "Chat Completions API".into(),
        }
    });
    bind_win_space(&settings_ui);
    super::mdx::manage::install(&settings_ui);
    settings_ui.global::<ProviderIcons>().on_load(icons::load);
    let _ = settings_ui.window().hide();
    settings_ui.on_browser_support(easydict_windows::activation::browser_support);
    speech.install(&settings_ui);
    language_menu::install_settings(&settings_ui);
    agent_cli::install_access(&settings_ui);
    actions::editor(&settings_ui);
    settings_ui.on_configure_anki({
        let main = main_weak.clone();
        move || {
            if let Some(main) = main.upgrade() {
                main.invoke_anki(-2);
            }
        }
    });
    saved::bind_cleanup(&settings_ui, main_weak.clone(), history);
    let weak = settings_ui.as_weak();
    settings_ui.window().on_close_requested(move || {
        if let Some(ui) = weak.upgrade() {
            ui.set_confirming_clear(false);
            ui.invoke_stop_preview();
            ui.invoke_cancel_foundry();
            ui.invoke_cancel_orca();
            ui.invoke_reset_account_action();
            super::mdx::manage::cancel(&ui);
        }
        slint::CloseRequestResponse::HideWindow
    });

    let settings_weak = settings_ui.as_weak();
    settings_ui.on_refresh_ocr_languages(move || {
        let Some(window) = settings_weak.upgrade() else {
            return;
        };
        if window.get_loading_ocr_languages() {
            return;
        }
        window.set_loading_ocr_languages(true);
        let weak = window.as_weak();
        std::thread::spawn(move || {
            let languages = ocr::installed_languages();
            let _ = weak.upgrade_in_event_loop(move |ui| {
                ui.set_loading_ocr_languages(false);
                match languages {
                    Ok(list) => populate_languages(&ui, list),
                    Err(_) => {
                        ui.set_settings_status("无法读取 Windows OCR 语言，请稍后刷新".into())
                    }
                }
            });
        });
    });
    settings_ui.invoke_refresh_ocr_languages();

    settings_ui.on_cycle_ollama_prompt({
        let settings_weak = settings_ui.as_weak();
        move || {
            let Some(settings) = settings_weak.upgrade() else {
                return;
            };
            let next = match settings.get_ollama_prompt_label().as_str() {
                "Standard" => "Concise",
                "Concise" => "Custom",
                _ => "Standard",
            };
            settings.set_ollama_prompt_label(next.into());
        }
    });
    vision::install(&settings_ui);
    accounts::install(&settings_ui);
    orca::install(
        &settings_ui,
        main_weak.clone(),
        settings_file.clone(),
        provider_keys.clone(),
    );
    bob::manage::install(&settings_ui, plugins.clone(), settings_file.clone());
    accounts::install_actions(&settings_ui, settings_file.clone());
    mt_settings::install(&settings_ui, provider_keys.clone());
    foundry::install(&settings_ui);
    magpie::install(&settings_ui, provider_keys.clone());
    settings_ui.on_save_settings({
        let settings_weak = settings_ui.as_weak();

        move || {
            let Some(window) = settings_weak.upgrade() else {
                return;
            };
            let gemini_input = window.get_gemini_model().to_string();
            let ollama_endpoint = window.get_ollama_endpoint().to_string();
            let ollama_model = window.get_ollama_model().to_string();
            let custom_openai_endpoint = window.get_custom_openai_endpoint().to_string();
            let custom_openai_model = window.get_custom_openai_model().to_string();
            let openai_endpoint = window.get_openai_endpoint().to_string();
            let openai_model = window.get_openai_model().to_string();
            let Some((format, temperature)) = openai_options(&window) else {
                return;
            };
            let auto_play = window.get_auto_play_translation();
            let show_hotkey_enabled = window.get_show_hotkey_enabled();
            let show_hotkey = window.get_show_hotkey().to_string();
            let selection_hotkey_enabled = window.get_selection_hotkey_enabled();
            let selection_hotkey = window.get_selection_hotkey().to_string();
            let custom_prompt = window.get_ollama_custom_prompt().to_string();
            let custom_prompt = custom_prompt.trim().to_owned();
            let prompt_style = match window.get_ollama_prompt_label().as_str() {
                "Concise" => "Concise",
                "Custom" if !custom_prompt.is_empty() => "Custom",
                _ => "Standard",
            };
            let quality_optimized = window.get_deep_l_use_quality_optimized();
            let use_web_first = !quality_optimized && window.get_deep_l_use_free_api();

            let mut keep_results = false;
            let mut proxy_changed = false;
            let mut accounts_changed = false;
            let saved = settings_file
                .lock()
                .map_err(|_| ())
                .and_then(|mut guard| {
                    let mut file = guard.clone();
                    let font = window.get_formula_font().trim().to_owned();
                    let chars = window.get_formula_char().trim().to_owned();
                    if let Err(e) = easydict_document::FormulaRules::new(&font, &chars) {
                        window.set_settings_status(e.into());
                        return Err(());
                    }
                    file.settings_mut().formula_font_pattern = font;
                    file.settings_mut().formula_char_pattern = chars;
                    if let Err(e) = vision::apply(&window, &mut file) {
                        window.set_settings_status(e.into());
                        return Err(());
                    }
                    if let Err(error) = mt_settings::apply(&window, &mut file)
                        .and_then(|_| agent_cli::apply(&window, &mut file))
                        .and_then(|_| foundry::apply(&window, &mut file))
                        .and_then(|_| magpie::apply(&window, &mut file))
                    {
                        window.set_settings_status(error.into());
                        return Err(());
                    }
                    profiles::save(&window, &mut file);
                    if let Err(error) = easydict_http::validate(file.settings()) {
                        window.set_settings_status(error.into());
                        return Err(());
                    }
                    let (old, new) = (guard.settings(), file.settings());
                    proxy_changed = old.proxy_enabled != new.proxy_enabled
                        || old.proxy_uri != new.proxy_uri
                        || old.proxy_bypass_local != new.proxy_bypass_local
                        || old.proxy_bypass_china != new.proxy_bypass_china;
                    presets::save(&window, &mut file);
                    let settings = file.settings_mut();
                    settings.gemini_model =
                        nonempty_or(&gemini_input, easydict_gemini::DEFAULT_MODEL);
                    settings.ollama_endpoint =
                        nonempty_or(&ollama_endpoint, OLLAMA_DEFAULT_ENDPOINT);
                    settings.ollama_model = nonempty_or(&ollama_model, OLLAMA_DEFAULT_MODEL);
                    settings.ollama_prompt_style = prompt_style.to_owned();
                    settings.ollama_custom_prompt = custom_prompt;
                    settings.deep_l_use_free_api = use_web_first;
                    settings.deep_l_use_quality_optimized = quality_optimized;
                    settings.custom_openai_endpoint = custom_openai_endpoint.trim().to_owned();
                    settings.custom_openai_model =
                        nonempty_or(&custom_openai_model, CUSTOM_OPENAI_DEFAULT_MODEL);
                    settings.open_ai_endpoint =
                        nonempty_or(&openai_endpoint, OPENAI_DEFAULT_ENDPOINT);
                    settings.open_ai_model = nonempty_or(&openai_model, OPENAI_DEFAULT_MODEL);
                    settings.open_ai_temperature = temperature;
                    settings.open_ai_api_format_override = format.into();
                    settings.rust_bob_https = window.get_bob_network();
                    settings.auto_play_translation = auto_play;
                    speech::save(&window, settings);
                    save_appearance(&window, settings);
                    settings.grammar_include_explanations = window.get_grammar_explanations();
                    settings.enable_ocr_translate_hotkey = window.get_ocr_hotkey_enabled();
                    settings.enable_silent_ocr_hotkey = window.get_silent_ocr_hotkey_enabled();
                    settings.ocr_translate_hotkey =
                        nonempty_or(&window.get_ocr_hotkey(), "Ctrl+Alt+S");
                    settings.silent_ocr_hotkey =
                        nonempty_or(&window.get_silent_ocr_hotkey(), "Ctrl+Alt+Shift+S");
                    hover::save(&window, settings);
                    settings.rust_use_windows_snipping = window.get_native_snip();
                    settings.ocr_language = selected_language(&window);
                    settings.enable_show_window_hotkey = show_hotkey_enabled;
                    settings.show_window_hotkey = nonempty_or(&show_hotkey, "Ctrl+Alt+T");
                    settings.enable_translate_selection_hotkey = selection_hotkey_enabled;
                    settings.translate_selection_hotkey =
                        nonempty_or(&selection_hotkey, "Ctrl+Alt+D");
                    actions::save(&window, &mut file)
                        .map_err(|e| window.set_settings_status(e.into()))?;
                    accounts_changed = accounts::apply(&window, &mut file).map_err(|error| {
                        window.set_settings_status(error.into());
                    })?;
                    accounts_changed |= bob::manage::apply(&window, &mut file, &plugins)
                        .map_err(|e| window.set_settings_status(e.into()))?;
                    accounts_changed |=
                        guard.settings().rust_bob_https != file.settings().rust_bob_https;
                    super::mdx::manage::save(&window, &mut file)
                        .map_err(|e| window.set_settings_status(e.into()))?;
                    let languages_changed = language_menu::save(&window, &mut file);
                    keep_results = !languages_changed
                        && guard.settings().hide_empty_service_results
                            != file.settings().hide_empty_service_results
                        && !accounts_changed
                        && profiles::same_routes(&guard, &file);
                    file.save().map_err(|_| {
                        window.set_settings_status("设置保存失败 · 未修改正在使用的配置".into());
                    })?;
                    bob::manage::commit(&plugins, &guard, &file);
                    *guard = file;
                    Ok(())
                })
                .is_ok();
            if !saved {
                return;
            }
            let Some(snapshot) = settings_file.lock().ok().map(|file| {
                *presets.lock().unwrap_or_else(|e| e.into_inner()) = presets::load(&file);
                bob::manage::reset(&window, &plugins);
                if accounts_changed {
                    accounts::init(&file);
                    *provider_keys.lock().unwrap_or_else(|e| e.into_inner()) =
                        ProviderKeys::load(&file);
                    profiles::populate(&window, &file);
                }
                super::mdx::manage::populate(&window, &file);
                hover::load(&window, file.settings());
                language_menu::populate(&window, &file);
                accounts::populate(&window, &file);
                presets::populate(&window, &file);
                orca::populate(&window, &file);
                actions::populate(&window, &file);
                mt_settings::refresh(&window, &file, &provider_keys);
                agent_cli::populate(&window, &file);
                foundry::populate(&window, &file);
                magpie::populate(&window, &file);
                file.settings().clone()
            }) else {
                window.set_settings_status("设置已写入，但无法刷新运行时配置".into());
                return;
            };
            let mut enabled_win_space = false;
            let hotkey_update = hotkey_runtime.lock().ok().map(|mut runtime| {
                let was_active = runtime.win_space_active();
                runtime.pending_notice = None;
                let failures = runtime.reload(shortcuts(&snapshot));
                enabled_win_space = !was_active && runtime.win_space_active();
                (failures, runtime.registered())
            });
            if let Some((failures, _)) = &hotkey_update {
                if let Some(main) = main_weak.upgrade() {
                    main.set_hotkey_notice("".into())
                }
                let message = if failures.is_empty() || !cfg!(debug_assertions) {
                    hotkey_notice::Notice::new(shortcuts(&snapshot), failures).apply(&settings_file)
                } else {
                    String::new()
                };
                window.set_win_space_enabled(enabled_win_space);
                window.set_hotkey_notice(
                    hotkey_notice::settings_message(message, enabled_win_space).into(),
                );
                for failure in failures {
                    eprintln!(
                        "[rust-hotkey] {} shortcut not registered: {}",
                        failure.slot.log_name(),
                        failure.error
                    );
                }
            }
            refresh_runtime_engine_config(
                &snapshot,
                &gemini_model,
                &ollama_config,
                &custom_openai_config,
                &openai_config,
                &deepl_use_free_api,
                &deepl_use_quality_optimized,
            );
            speech.configure(&snapshot);
            auto_play_translation.store(snapshot.auto_play_translation, Ordering::Relaxed);
            vision::populate(&window, &snapshot);
            window.set_gemini_model(snapshot.gemini_model.clone().into());
            window.set_ollama_endpoint(snapshot.ollama_endpoint.clone().into());
            window.set_ollama_model(snapshot.ollama_model.clone().into());
            window.set_ollama_prompt_label(snapshot.ollama_prompt_style.clone().into());
            window.set_ollama_custom_prompt(snapshot.ollama_custom_prompt.clone().into());
            window.set_deep_l_use_free_api(snapshot.deep_l_use_free_api);
            window.set_deep_l_use_quality_optimized(snapshot.deep_l_use_quality_optimized);
            window.set_custom_openai_endpoint(snapshot.custom_openai_endpoint.clone().into());
            window.set_custom_openai_model(snapshot.custom_openai_model.clone().into());
            window.set_openai_endpoint(snapshot.open_ai_endpoint.clone().into());
            window.set_openai_model(snapshot.open_ai_model.clone().into());
            window.set_auto_play_translation(snapshot.auto_play_translation);
            window.set_show_hotkey_enabled(snapshot.enable_show_window_hotkey);
            window.set_show_hotkey(snapshot.show_window_hotkey.clone().into());
            window.set_ocr_hotkey_enabled(snapshot.enable_ocr_translate_hotkey);
            window.set_silent_ocr_hotkey_enabled(snapshot.enable_silent_ocr_hotkey);
            window.set_ocr_hotkey(snapshot.ocr_translate_hotkey.clone().into());
            window.set_silent_ocr_hotkey(snapshot.silent_ocr_hotkey.clone().into());
            window.set_native_snip(snapshot.rust_use_windows_snipping);
            select_language(&window, &snapshot.ocr_language);
            window.set_selection_hotkey_enabled(snapshot.enable_translate_selection_hotkey);
            window.set_selection_hotkey(snapshot.translate_selection_hotkey.clone().into());
            let hotkey_suffix = hotkey_update
                .as_ref()
                .map(|(_, registered)| hotkey_status_suffix(shortcuts(&snapshot), *registered));
            let settings_status = match &hotkey_update {
                None => "设置已保存；热键状态不可用；环境变量覆盖仍优先".to_owned(),
                Some((failures, _)) if !failures.is_empty() => format!(
                    "设置已保存；{}；环境变量覆盖仍优先",
                    hotkey_failure_summary(failures)
                ),
                Some(_) => "设置已保存；热键已即时更新；环境变量覆盖仍优先".to_owned(),
            };
            let settings_status = if proxy_changed {
                format!("重启后应用代理设置。{settings_status}")
            } else {
                settings_status
            };
            window.set_settings_status(settings_status.into());
            sync_integration(&window, Some(settings_file.clone()));
            if let Some(main) = main_weak.upgrade() {
                let previous = main.global::<Saved>().get_retention_days();
                if let Ok(file) = settings_file.lock() {
                    apply_appearance(&main, file.settings());
                }
                window.set_confirming_clear(false);
                let days = main.global::<Saved>().get_retention_days();
                if days < previous {
                    window.invoke_cleanup_history(days);
                }
                if accounts_changed {
                    main.set_engines(slint::ModelRc::new(slint::VecModel::from(
                        (0..accounts::count())
                            .map(|i| slint::SharedString::from(engine_name(i)))
                            .collect::<Vec<_>>(),
                    )));
                }
                main.invoke_refresh_services();
                let engine = main.get_engine_index() as u8;
                if accounts_changed {
                    main.set_service_name(engine_name(engine).into());
                }
                if accounts_changed
                    || matches!(engine, CAIYUN | NIUTRANS | VOLCANO)
                        && main.get_api_key_input().is_empty()
                {
                    sync_credential_ui(&main, engine, &provider_keys);
                }
                main.invoke_reload_languages();
                main.invoke_reload_hover();
                main.invoke_refresh_actions();
                if !keep_results || main.get_working() {
                    main.invoke_invalidate_translation();
                }
                let main_status = match &hotkey_suffix {
                    Some(suffix) => format!("设置已保存{suffix}"),
                    None => "设置已保存；热键状态不可用".to_owned(),
                };
                main.set_status_text(main_status.into());
            }
        }
    });

    Ok(settings_ui)
}

#[cfg(test)]
pub(super) fn verify_appearance(config: &SettingsWindow) {
    let ui = AppWindow::new().unwrap();
    let mut settings:AppSettings=serde_json::from_str(r#"{"AppIconId":" E ","CompactMode":true,"ShowPinButton":false,"ResultFontScale":2.0,"PhoneticFontScale":0.5}"#).unwrap();
    populate_appearance(config, &settings);
    apply_appearance(&ui, &settings);
    assert_eq!(config.get_result_percent(), 140);
    assert_eq!(config.get_phonetic_percent(), 100);
    assert!(!ui.get_show_play() && !ui.get_show_pin() && !ui.get_show_ocr() && !ui.get_show_swap());
    assert!(!config.get_markdown_enabled() && !ui.get_markdown_enabled());
    assert!(ui.get_hide_empty() && config.get_hide_empty());
    config.set_hide_empty(false);
    config.set_markdown_enabled(true);
    assert_eq!(config.get_app_icon_style(), 1);
    assert_eq!(ui.get_app_icon_style(), 1);
    for style in 0..4 {
        for dark in [false, true] {
            assert_eq!(icon_preview(style, dark).size().width, 48);
        }
    }
    config.set_app_icon_style(2);
    config.set_tray_style(3);
    config.set_close_to_background(false);
    config.set_minimize_to_tray(true);
    config.set_tray_on_startup(true);
    config.set_compact_mode(false);
    config.set_phonetic_percent(240);
    save_appearance(config, &mut settings);
    apply_appearance(&ui, &settings);
    assert!(!ui.get_show_pin() && ui.get_show_play() && ui.get_show_ocr() && ui.get_show_swap());
    assert_eq!(settings.tray_icon_id, "wen");
    assert_eq!(ui.get_app_icon_style(), 2);
    assert_eq!(serde_json::to_value(&settings).unwrap()["AppIconId"], "ajp");
    assert!(ui.get_minimize_to_tray());
    assert!(settings.minimize_to_tray_on_startup && !ui.get_close_to_background());
    assert!(!ui.get_hide_empty());
    assert!(
        !serde_json::to_value(&settings).unwrap()["HideEmptyServiceResults"]
            .as_bool()
            .unwrap()
    );
    assert!(ui.get_markdown_enabled());
    assert_eq!(
        serde_json::to_value(&settings).unwrap()["MarkdownResultRenderingEnabled"],
        true
    );
    assert_eq!(ui.get_result_scale(), 1.4);
    assert_eq!(ui.get_phonetic_scale(), 2.4);
}

fn select_language(ui: &SettingsWindow, tag: &str) {
    use slint::Model;
    let tags = ui.get_ocr_tags();
    let tag = nonempty_or(tag, "auto");
    let index = tags
        .iter()
        .position(|v| v.eq_ignore_ascii_case(&tag))
        .unwrap_or(tags.row_count());
    ui.set_ocr_language(if index == 0 { "".into() } else { tag.into() });
    ui.set_ocr_index(index as i32);
}
fn selected_language(ui: &SettingsWindow) -> String {
    use slint::Model;
    ui.get_ocr_tags()
        .row_data(ui.get_ocr_index() as usize)
        .map(|s| s.to_string())
        .unwrap_or_else(|| nonempty_or(&ui.get_ocr_language(), "auto"))
}
fn populate_languages(ui: &SettingsWindow, list: Vec<(String, String)>) {
    use slint::{Model, SharedString, VecModel};
    let selected = selected_language(ui);
    let empty_custom = ui.get_ocr_index() as usize == ui.get_ocr_tags().row_count()
        && ui.get_ocr_language().trim().is_empty();
    let mut tags = vec![SharedString::from("auto")];
    let mut labels = vec![SharedString::from("跟随系统")];
    for (tag, name) in list {
        if tag.is_empty() || tags.iter().any(|t| t.eq_ignore_ascii_case(&tag)) {
            continue;
        }
        labels.push(if name.is_empty() || name == tag {
            tag.clone().into()
        } else {
            format!("{name} ({tag})").into()
        });
        tags.push(tag.into());
    }
    labels.push("自定义语言标签".into());
    ui.set_ocr_tags(std::rc::Rc::new(VecModel::from(tags)).into());
    ui.set_ocr_labels(std::rc::Rc::new(VecModel::from(labels)).into());
    if empty_custom {
        ui.set_ocr_index(ui.get_ocr_tags().row_count() as i32)
    } else {
        select_language(ui, &selected)
    }
}

#[cfg(test)]
pub(super) fn verify_ocr_languages(ui: &SettingsWindow) {
    use slint::Model;
    select_language(ui, "EN-us");
    assert_eq!(selected_language(ui), "EN-us");
    let langs = || {
        vec![
            ("zh-CN".into(), "中文".into()),
            ("en-US".into(), "英语".into()),
            ("en-us".into(), "duplicate".into()),
        ]
    };
    populate_languages(ui, langs());
    assert_eq!(ui.get_ocr_index(), 2);
    assert_eq!(ui.get_ocr_labels().row_count(), 4);
    assert_eq!(selected_language(ui), "en-US");
    ui.set_ocr_index(1);
    populate_languages(ui, vec![]);
    assert_eq!(selected_language(ui), "zh-CN");
    ui.set_ocr_language("fr-CA".into());
    populate_languages(ui, langs());
    assert_eq!(selected_language(ui), "fr-CA");
    ui.set_ocr_index(0);
    assert_eq!(selected_language(ui), "auto");
    ui.set_ocr_index(3);
    ui.set_ocr_language("".into());
    populate_languages(ui, langs());
    assert_eq!(ui.get_ocr_index(), 3);
    select_language(ui, "auto");
}
