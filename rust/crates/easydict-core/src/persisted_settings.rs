//! Typed settings and a lossless compatibility writer for WinUI's settings.json.
//!
//! Only fields already owned by the Rust rewrite are deserialized. Unknown
//! WinUI keys are kept in a JSON map when saving, so an early Rust build cannot
//! erase settings for features that have not been migrated yet.

use serde::{Deserialize, Serialize};
use serde_json::{Map, Value};
use std::path::{Path, PathBuf};

fn default_theme() -> String {
    "System".into()
}
fn default_source() -> String {
    "zh".into()
}
fn default_target() -> String {
    "en".into()
}
fn default_services() -> Vec<String> {
    vec!["youdao".into()]
}
fn default_true() -> bool {
    true
}
fn default_history_days() -> u32 {
    30
}
fn default_gemini_model() -> String {
    "gemini-2.5-flash".into()
}
fn default_ollama_endpoint() -> String {
    "http://localhost:11434/v1/chat/completions".into()
}
fn default_ollama_model() -> String {
    "llama3.2".into()
}
fn default_ollama_prompt_style() -> String {
    "Standard".into()
}
fn default_custom_openai_model() -> String {
    "gpt-3.5-turbo".into()
}
fn default_openai_endpoint() -> String {
    "https://api.openai.com/v1/responses".into()
}
fn default_openai_model() -> String {
    "gpt-6-luna".into()
}
fn default_hotkey_show() -> String {
    "Ctrl+Alt+T".into()
}
fn default_hotkey_selection() -> String {
    "Ctrl+Alt+D".into()
}
fn default_hotkey_ocr() -> String {
    "Ctrl+Alt+S".into()
}
fn default_hotkey_silent_ocr() -> String {
    "Ctrl+Alt+Shift+S".into()
}

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
#[serde(default, rename_all = "PascalCase")]
pub struct AppSettings {
    #[serde(rename = "UILanguage")]
    pub ui_language: String,
    #[serde(default = "default_theme")]
    pub app_theme: String,
    #[serde(default = "default_source")]
    pub first_language: String,
    #[serde(default = "default_target")]
    pub second_language: String,
    pub rust_auto_direction: bool,
    pub rust_manual_languages: Option<[String; 2]>,
    #[serde(default = "default_true")]
    pub grammar_include_explanations: bool,
    pub ai_context_lab_enabled: bool,
    pub ai_word_refinement_lab_enabled: bool,
    #[serde(default = "default_true")]
    pub orca_router_signed_in_via_sso: bool,
    pub enable_international_services: bool,
    pub claude_code_enabled: bool,
    pub copilot_enabled: bool,
    pub rust_copilot_consent: bool,
    pub codex_enabled: bool,
    pub rust_claude_code_consent: bool,
    pub rust_codex_consent: bool,
    pub has_user_configured_services: bool,
    #[serde(default = "default_true")]
    pub hide_empty_service_results: bool,
    pub proxy_enabled: bool,
    pub proxy_uri: String,
    pub proxy_bypass_local: bool,
    pub proxy_bypass_china: bool,
    #[serde(default = "default_services")]
    pub main_window_enabled_services: Vec<String>,
    #[serde(default = "default_services")]
    pub mini_window_enabled_services: Vec<String>,
    #[serde(default = "default_services")]
    pub fixed_window_enabled_services: Vec<String>,
    pub main_window_service_enabled_query: std::collections::BTreeMap<String, bool>,
    pub mini_window_service_enabled_query: std::collections::BTreeMap<String, bool>,
    pub fixed_window_service_enabled_query: std::collections::BTreeMap<String, bool>,
    pub show_mini_window_hotkey: String,
    pub show_fixed_window_hotkey: String,
    pub always_on_top: bool,
    pub compact_mode: bool,
    pub show_ocr_button: bool,
    pub show_pin_button: bool,
    pub show_source_play_button: bool,
    pub show_swap_button: bool,
    pub enable_local_dictionary_suggestions: bool,
    pub markdown_result_rendering_enabled: bool,
    pub result_font_scale: f64,
    pub phonetic_font_scale: f64,
    #[serde(default = "default_true")]
    pub close_to_background: bool,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub quick_start_auto_show_pending: Option<bool>,
    pub quick_start_has_been_shown: bool,
    pub quick_start_was_skipped: bool,
    pub quick_start_practice_succeeded: bool,
    pub support_invitation_was_shown: bool,
    pub support_invitation_was_dismissed: bool,
    pub app_icon_id: String,
    pub tray_icon_id: String,
    pub minimize_to_tray: bool,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub launch_at_startup: Option<bool>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub shell_context_menu: Option<bool>,
    pub minimize_to_tray_on_startup: bool,
    pub clipboard_monitoring: bool,
    pub auto_translate: bool,
    #[serde(default = "default_true")]
    pub anki_enabled: bool,
    pub anki_quick_add: bool,
    pub anki_remember_last: bool,
    pub anki_preferred_action: String,
    pub anki_last_deck: String,
    pub anki_last_model: String,
    pub anki_endpoint: String,
    pub anki_deck: String,
    pub anki_model: String,
    pub anki_field_templates: String,
    pub mouse_selection_translate: bool,
    pub mouse_selection_pop_delay_ms: i32,
    pub mouse_selection_excluded_apps: Vec<String>,
    pub mouse_selection_game_excluded_apps: Vec<String>,
    pub mouse_selection_copy_allowed_apps: Vec<String>,
    pub hover_word_lookup_enabled: bool,
    pub hover_word_lookup_modifier: String,
    pub hover_word_lookup_delay_ms: i32,
    pub hover_word_lookup_use_ocr_fallback: bool,
    pub hover_word_lookup_service_id: String,
    pub history_enabled: bool,
    #[serde(default = "default_history_days")]
    pub history_retention_days: u32,
    #[serde(default = "default_true")]
    pub enable_translation_cache: bool,
    pub long_doc_max_concurrency: i32,
    #[serde(default = "default_true")]
    pub enable_tatr_table_structure: bool,
    pub layout_detection_mode: String,
    pub formula_font_pattern: String,
    pub rust_bob_https: bool,
    pub formula_char_pattern: String,
    pub long_doc_enable_document_context_pass: bool,
    pub long_doc_custom_prompt: String,
    pub document_output_mode: String,
    pub auto_play_translation: bool,
    pub tts_speed: f64,
    pub selected_tts_voice_id: String,
    #[serde(default = "default_true")]
    pub deep_l_use_free_api: bool,
    pub deep_l_use_quality_optimized: bool,
    pub youdao_use_official_api: bool,
    #[serde(default = "default_gemini_model")]
    pub gemini_model: String,
    #[serde(default = "default_ollama_endpoint")]
    pub ollama_endpoint: String,
    #[serde(default = "default_ollama_model")]
    pub ollama_model: String,
    #[serde(default = "default_ollama_prompt_style")]
    pub ollama_prompt_style: String,
    pub ollama_custom_prompt: String,
    #[serde(rename = "CustomOpenAIEndpoint")]
    pub custom_openai_endpoint: String,
    #[serde(default = "default_custom_openai_model")]
    #[serde(rename = "CustomOpenAIModel")]
    pub custom_openai_model: String,
    #[serde(default = "default_openai_endpoint", rename = "OpenAIEndpoint")]
    pub open_ai_endpoint: String,
    #[serde(default = "default_openai_model", rename = "OpenAIModel")]
    pub open_ai_model: String,
    #[serde(rename = "OpenAITemperature")]
    pub open_ai_temperature: f64,
    #[serde(rename = "OpenAIApiFormatOverride")]
    pub open_ai_api_format_override: String,
    pub domain_glossary_enabled: bool,
    pub custom_glossary_terms: String,
    // New Rust profiles leave every global shortcut opt-in. Existing files that
    // explicitly saved true/false keep their value verbatim.
    pub enable_show_window_hotkey: bool,
    pub enable_translate_selection_hotkey: bool,
    pub enable_show_mini_window_hotkey: bool,
    pub enable_show_fixed_window_hotkey: bool,
    pub enable_ocr_translate_hotkey: bool,
    pub enable_silent_ocr_hotkey: bool,
    #[serde(default = "default_hotkey_show")]
    pub show_window_hotkey: String,
    #[serde(default = "default_hotkey_selection")]
    pub translate_selection_hotkey: String,
    #[serde(default = "default_hotkey_ocr")]
    pub ocr_translate_hotkey: String,
    pub rust_use_windows_snipping: bool,
    pub ocr_language: String,
    pub ocr_engine: i32,
    pub pp_ocr_v6_model_id: String,
    pub pp_ocr_v6_thread_count: i32,
    pub pp_ocr_v6_use_gpu: bool,
    pub pp_ocr_v6_allow_fallback: bool,
    pub ocr_endpoint: String,
    pub ocr_model: String,
    pub ocr_system_prompt: String,
    pub ocr_enable_thinking: bool,
    pub rust_ocr_allowed_endpoint: String,
    #[serde(default = "default_hotkey_silent_ocr")]
    pub silent_ocr_hotkey: String,
}

impl AppSettings {
    pub fn active_languages(&self) -> (&str, &str) {
        if !self.rust_auto_direction {
            if let Some([source, target]) = &self.rust_manual_languages {
                return (source, target);
            }
        }
        (&self.first_language, &self.second_language)
    }

    pub fn select_manual(&mut self, source: &str, target: &str) {
        self.rust_manual_languages = Some([source.into(), target.into()]);
        self.rust_auto_direction = false;
    }
}

impl Default for AppSettings {
    fn default() -> Self {
        Self {
            ui_language: String::new(),
            app_theme: default_theme(),
            first_language: default_source(),
            second_language: default_target(),
            grammar_include_explanations:true,
            ai_context_lab_enabled:false,
            ai_word_refinement_lab_enabled:false,
            orca_router_signed_in_via_sso:false,
            enable_international_services:true,
            claude_code_enabled:false,
            copilot_enabled:false,
            rust_copilot_consent:false,
            codex_enabled:false,
            rust_claude_code_consent:false,
            rust_codex_consent:false,
            has_user_configured_services:false,
            hide_empty_service_results:true,
            proxy_enabled:false,
            proxy_uri:String::new(),
            proxy_bypass_local:true,
            proxy_bypass_china:false,
            rust_auto_direction:true,
            rust_manual_languages:None,
            main_window_enabled_services: default_services(),
            mini_window_enabled_services: default_services(),
            fixed_window_enabled_services: default_services(),
            main_window_service_enabled_query:Default::default(),
            mini_window_service_enabled_query:Default::default(),
            fixed_window_service_enabled_query:Default::default(),
            show_mini_window_hotkey:"Ctrl+Alt+M".into(),
            show_fixed_window_hotkey:"Ctrl+Alt+F".into(),
            always_on_top: false,
            compact_mode:false,
            show_ocr_button:true,
            show_pin_button:true,
            show_source_play_button:true,
            show_swap_button:true,
            enable_local_dictionary_suggestions:false,
            markdown_result_rendering_enabled:false,
            result_font_scale:1.0,
            phonetic_font_scale:1.4,
            close_to_background: true,
            quick_start_auto_show_pending:None,
            quick_start_has_been_shown:false,
            quick_start_was_skipped:false,
            quick_start_practice_succeeded:false,
            support_invitation_was_shown:false,
            support_invitation_was_dismissed:false,
            app_icon_id:"default".into(),tray_icon_id:"default".into(),
            minimize_to_tray:true,
            launch_at_startup:None,
            shell_context_menu:None,
            minimize_to_tray_on_startup:false,
            clipboard_monitoring: false,
            auto_translate: false,
            anki_enabled:false,
            anki_quick_add:false,
            anki_remember_last:false,
            anki_preferred_action:"Favorite".into(),
            anki_last_deck:String::new(),
            anki_last_model:String::new(),
            anki_endpoint:"http://127.0.0.1:8765/".into(),
            anki_deck:String::new(),
            anki_model:String::new(),
            anki_field_templates:"{}".into(),
            mouse_selection_translate: true,
            mouse_selection_pop_delay_ms:220,
            mouse_selection_excluded_apps: vec!["code".into()],
            mouse_selection_game_excluded_apps:include_str!("game_exclusions.txt").lines().map(str::to_owned).collect(),
            mouse_selection_copy_allowed_apps:Vec::new(),
            hover_word_lookup_enabled:false,
            hover_word_lookup_modifier:"Ctrl".into(),
            hover_word_lookup_delay_ms:350,
            hover_word_lookup_use_ocr_fallback:true,
            hover_word_lookup_service_id:String::new(),
            history_enabled: false,
            history_retention_days: default_history_days(),
            enable_translation_cache:true,
            long_doc_max_concurrency: 4,
            enable_tatr_table_structure:true,
            layout_detection_mode:"Auto".into(),formula_font_pattern:String::new(),rust_bob_https:false,formula_char_pattern:String::new(),
            long_doc_enable_document_context_pass:true,
            long_doc_custom_prompt:String::new(),
            document_output_mode: "Monolingual".into(),
            auto_play_translation: false,
tts_speed:1.,
selected_tts_voice_id:String::new(),
            deep_l_use_free_api: true,
            deep_l_use_quality_optimized: false,
            youdao_use_official_api:false,
            gemini_model: default_gemini_model(),
            ollama_endpoint: default_ollama_endpoint(),
            ollama_model: default_ollama_model(),
            ollama_prompt_style: default_ollama_prompt_style(),
            ollama_custom_prompt: String::new(),
            custom_openai_endpoint: String::new(),
            custom_openai_model: default_custom_openai_model(),
            open_ai_endpoint: default_openai_endpoint(),
            open_ai_model: default_openai_model(),
            open_ai_temperature: 0.3,
            open_ai_api_format_override: "Auto".into(),
            domain_glossary_enabled: true,
            custom_glossary_terms: String::new(),
            enable_show_window_hotkey: false,
            enable_translate_selection_hotkey: false,
            enable_show_mini_window_hotkey: false,
            enable_show_fixed_window_hotkey: false,
            enable_ocr_translate_hotkey: false,
            enable_silent_ocr_hotkey: false,
            show_window_hotkey: default_hotkey_show(),
            translate_selection_hotkey: default_hotkey_selection(),
            ocr_translate_hotkey: default_hotkey_ocr(),
            rust_use_windows_snipping:false,
            ocr_language: "auto".into(),
            ocr_engine: 0,
            pp_ocr_v6_model_id:"PP-OCRv6_small".into(),
            pp_ocr_v6_thread_count:4,
            pp_ocr_v6_use_gpu:false,
            pp_ocr_v6_allow_fallback:true,
            ocr_endpoint:"http://localhost:11434/api/generate".into(),
            ocr_model:"glm-ocr".into(),
            ocr_system_prompt:"Extract all the text from this image perfectly. Output ONLY the extracted text, without any conversational filler, markdown formatting, or introductory words.".into(),
            ocr_enable_thinking:false,
            rust_ocr_allowed_endpoint:String::new(),
            silent_ocr_hotkey: default_hotkey_silent_ocr(),
        }
    }
}

#[derive(Debug, thiserror::Error)]
pub enum SettingsFileError {
    #[error("settings I/O failed: {0}")]
    Io(#[from] std::io::Error),
    #[error("settings JSON failed: {0}")]
    Json(#[from] serde_json::Error),
    #[error("settings root must be a JSON object")]
    NotObject,
}

#[derive(Debug, Clone)]
pub struct SettingsFile {
    path: PathBuf,
    values: Map<String, Value>,
    settings: AppSettings,
    valid_profile: bool,
}

impl SettingsFile {
    /// New defaults for a path without reading or overwriting an existing file.
    /// Used when a legacy file is malformed and the UI should still open.
    pub fn defaults(path: &Path) -> Self {
        Self {
            path: path.to_owned(),
            values: Map::new(),
            settings: AppSettings::default(),
            valid_profile: false,
        }
    }

    pub fn load_or_default(path: &Path) -> Result<Self, SettingsFileError> {
        let values = match std::fs::read_to_string(path) {
            Ok(text) => match serde_json::from_str::<Value>(&text)? {
                Value::Object(map) => map,
                _ => return Err(SettingsFileError::NotObject),
            },
            Err(error) if error.kind() == std::io::ErrorKind::NotFound => Map::new(),
            Err(error) => return Err(error.into()),
        };
        let parsed = serde_json::from_value::<AppSettings>(Value::Object(values.clone()));
        let valid_profile = parsed.is_ok();
        let mut settings = parsed.unwrap_or_default();
        // WinUI stored just TargetLanguage before it introduced preferred pairs.
        if !values.contains_key("RustAutoDirection") {
            let legacy =
                !values.contains_key("FirstLanguage") && values.contains_key("TargetLanguage");
            if legacy {
                if let Some(target) = values
                    .get("TargetLanguage")
                    .and_then(Value::as_str)
                    .filter(|t| !crate::Language::from_code(t).is_auto())
                {
                    settings.first_language = target.into();
                    settings.second_language = if target.eq_ignore_ascii_case("en") {
                        default_source()
                    } else {
                        default_target()
                    };
                }
            }
            // Older Rust profiles with no WinUI flag used the pair as fixed selectors.
            let winui_auto = values
                .get("AutoSelectTargetLanguage")
                .and_then(Value::as_bool);
            if winui_auto.is_some() && settings.first_language == settings.second_language {
                settings.first_language = default_source();
                settings.second_language = default_target();
            }
            settings.rust_auto_direction = winui_auto.unwrap_or_else(|| {
                legacy
                    || (!values.contains_key("FirstLanguage")
                        && !values.contains_key("SecondLanguage"))
                    || settings.first_language == settings.second_language
            });
            if winui_auto == Some(false) && settings.rust_manual_languages.is_none() {
                let source = values
                    .get("SourceLanguage")
                    .and_then(Value::as_str)
                    .unwrap_or("auto");
                settings.rust_manual_languages =
                    Some([source.into(), settings.first_language.clone()]);
            }
        }
        if !values.contains_key("CloseToBackground") {
            settings.close_to_background = settings.minimize_to_tray;
        }
        Ok(Self {
            path: path.to_owned(),
            values,
            settings,
            valid_profile,
        })
    }

    /// Current WinUI uses one frame for Main, Mini and Fixed queries.
    /// Read each dimension independently so bad geometry cannot reset credentials
    /// or preferences. Legacy keys may coexist with the newer DIP values.
    pub fn window_size(&self) -> ((f64, f64), bool) {
        let number = |key: &str, old: &str, default: f64| {
            [key, old]
                .into_iter()
                .find_map(|name| self.values.get(name)?.as_f64().filter(|v| *v > 0.0))
                .unwrap_or(default)
        };
        (
            (
                number("WindowWidthDips", "WindowWidth", 600.),
                number("WindowHeightDips", "WindowHeight", 700.),
            ),
            self.values
                .get("EnableDpiAwareness")
                .and_then(Value::as_bool)
                .unwrap_or(true),
        )
    }

    pub fn save_window_size(&mut self, width: f64, height: f64) -> Result<(), SettingsFileError> {
        let (previous, aware) = self.window_size();
        if !aware
            || !width.is_finite()
            || !height.is_finite()
            || width < 400.
            || height < 500.
            || previous == (width, height)
        {
            return Ok(());
        }
        self.values.insert("WindowWidthDips".into(), width.into());
        self.values.insert("WindowHeightDips".into(), height.into());
        self.save()
    }

    /// A missing list allows automatic discovery. An empty list explicitly detaches all archives.
    pub fn dictionary_resources(&self, id: &str) -> Option<Vec<std::path::PathBuf>> {
        let row = self
            .values
            .get("ImportedMdxDictionaries")?
            .as_array()?
            .iter()
            .find(|item| item["ServiceId"] == id)?;
        Some(
            row.get("MddFilePaths")?
                .as_array()?
                .iter()
                .filter_map(Value::as_str)
                .map(Into::into)
                .collect(),
        )
    }

    pub fn set_dictionary_resources(&mut self, id: &str, paths: &[String]) {
        if let Some(row) = self
            .values
            .get_mut("ImportedMdxDictionaries")
            .and_then(Value::as_array_mut)
            .and_then(|items| items.iter_mut().find(|item| item["ServiceId"] == id))
        {
            row["MddFilePaths"] = serde_json::json!(paths);
        }
    }

    pub fn remove_dictionary(&mut self, id: &str) {
        if !id.starts_with("mdx::") {
            return;
        }
        let Some(items) = self
            .values
            .get_mut("ImportedMdxDictionaries")
            .and_then(Value::as_array_mut)
        else {
            return;
        };
        let count = items.len();
        items.retain(|d| d["ServiceId"] != id);
        if items.len() == count {
            return;
        }
        let s = &mut self.settings;
        for (list, flags) in [
            (
                &mut s.main_window_enabled_services,
                &mut s.main_window_service_enabled_query,
            ),
            (
                &mut s.mini_window_enabled_services,
                &mut s.mini_window_service_enabled_query,
            ),
            (
                &mut s.fixed_window_enabled_services,
                &mut s.fixed_window_service_enabled_query,
            ),
        ] {
            list.retain(|key| key != id);
            flags.remove(id);
        }
        if s.hover_word_lookup_service_id == id {
            s.hover_word_lookup_service_id.clear()
        }
        if self.raw_string("RustSelectedService") == Some(id) {
            self.set_raw_string("RustSelectedService", "")
        }
        if let Some(status) = self
            .values
            .get_mut("ServiceTestStatus")
            .and_then(Value::as_object_mut)
        {
            status.remove(id);
        }
    }

    pub fn import_dictionary(&mut self, id: &str, name: &str, path: &str, resources: &[String]) {
        let items = self
            .values
            .entry("ImportedMdxDictionaries")
            .or_insert_with(|| Value::Array(vec![]));
        if let Some(items) = items.as_array_mut()
            && !items.iter().any(|d| d["ServiceId"] == id)
        {
            items.push(serde_json::json!({"ServiceId":id,"DisplayName":name,"FilePath":path,"MddFilePaths":resources,"IsEncrypted":false}));
        }
    }
    /// Only expose the non-secret fields needed to locate a WinUI index.
    pub fn dictionary_sources(&self) -> impl Iterator<Item = (&str, &str, &str)> {
        self.values
            .get("ImportedMdxDictionaries")
            .and_then(Value::as_array)
            .into_iter()
            .flatten()
            .filter_map(|item| {
                let id = item["ServiceId"].as_str()?;
                let name = item["DisplayName"].as_str()?;
                let path = item["FilePath"].as_str()?;
                (id.starts_with("mdx::") && !name.trim().is_empty() && !path.is_empty())
                    .then_some((id, name, path))
            })
    }
    pub fn settings(&self) -> &AppSettings {
        &self.settings
    }

    pub fn settings_mut(&mut self) -> &mut AppSettings {
        &mut self.settings
    }

    /// Borrow the WinUI account collection without rewriting its schema on save.
    pub fn ai_profiles(&self) -> Result<&[Value], &'static str> {
        let version = self.values.get("AiServiceProfilesSchemaVersion");
        let profiles = self.values.get("AiServiceProfiles");
        if version.is_none() && profiles.is_none() {
            return Ok(&[]);
        }
        if version.and_then(Value::as_i64) != Some(1) {
            return Err("不支持的 AI 账户版本");
        }
        profiles
            .and_then(Value::as_array)
            .map(Vec::as_slice)
            .ok_or("AI 账户列表格式无效")
    }

    pub fn set_ai_profiles(&mut self, profiles: Vec<Value>) {
        self.values
            .insert("AiServiceProfilesSchemaVersion".into(), 1.into());
        self.values
            .insert("AiServiceProfiles".into(), Value::Array(profiles));
    }
    pub fn remove_ai_secret(&mut self, profile: &str) {
        self.values
            .remove(&format!("AiProfileSecret:{profile}:apiKey"));
    }
    /// Preserve window order and the replacement's own automatic/manual mode.
    pub fn redirect_ai_service(&mut self, old: &str, new: Option<&str>) {
        fn update(
            ids: &mut Vec<String>,
            flags: &mut std::collections::BTreeMap<String, bool>,
            old: &str,
            new: Option<&str>,
        ) {
            let mut replacement = new.filter(|n| !ids.iter().any(|id| id == n));
            ids.retain_mut(|id| {
                if id != old {
                    return true;
                }
                if let Some(n) = replacement.take() {
                    *id = n.to_owned();
                    true
                } else {
                    false
                }
            });
            if let Some(mode) = flags.remove(old)
                && let Some(n) = new
            {
                flags.entry(n.into()).or_insert(mode);
            }
        }
        let s = &mut self.settings;
        update(
            &mut s.main_window_enabled_services,
            &mut s.main_window_service_enabled_query,
            old,
            new,
        );
        update(
            &mut s.mini_window_enabled_services,
            &mut s.mini_window_service_enabled_query,
            old,
            new,
        );
        update(
            &mut s.fixed_window_enabled_services,
            &mut s.fixed_window_service_enabled_query,
            old,
            new,
        );
        if s.hover_word_lookup_service_id == old {
            s.hover_word_lookup_service_id = new.unwrap_or_default().into()
        }
        for key in ["RustSelectedService", "VisionLayoutServiceId"] {
            if self.raw_string(key) == Some(old) {
                self.set_raw_string(key, new.unwrap_or_default())
            }
        }
        if let Some(status) = self
            .values
            .get_mut("ServiceTestStatus")
            .and_then(Value::as_object_mut)
        {
            status.remove(old);
        }
        if let Some(actions) = self
            .values
            .get_mut("TextActions")
            .and_then(Value::as_array_mut)
        {
            actions.retain_mut(|action| {
                if action["ServiceId"] != old {
                    return true;
                }
                if let Some(n) = new {
                    action["ServiceId"] = n.into();
                    true
                } else {
                    false
                }
            });
        }
    }

    pub fn selected_languages(&self) -> Option<&[Value]> {
        self.values
            .get("SelectedLanguages")?
            .as_array()
            .map(Vec::as_slice)
    }

    pub fn set_selected_languages(&mut self, languages: Vec<String>) {
        self.values
            .insert("SelectedLanguages".into(), Value::from(languages));
    }

    pub fn text_actions(&self) -> Option<&[Value]> {
        self.values
            .get("TextActions")?
            .as_array()
            .map(Vec::as_slice)
    }
    pub fn set_text_actions(&mut self, actions: Vec<Value>) {
        self.values
            .insert("TextActions".into(), Value::Array(actions));
    }

    pub fn valid_profile(&self) -> bool {
        self.valid_profile
    }
    pub fn has_setting(&self, key: &str) -> bool {
        self.values.contains_key(key)
    }

    pub fn bob_root(&self) -> Option<PathBuf> {
        Some(self.path.parent()?.join("plugins").join("bob"))
    }
    pub fn bob_plugins(&self) -> &[Value] {
        self.values
            .get("InstalledBobPlugins")
            .and_then(Value::as_array)
            .map(Vec::as_slice)
            .unwrap_or_default()
    }

    pub fn set_bob_plugins(&mut self, values: Vec<Value>) -> Result<(), &'static str> {
        if self
            .values
            .get("InstalledBobPlugins")
            .is_some_and(|v| !v.is_array())
        {
            return Err("原有 Bob 插件设置不是列表，请检查配置");
        }
        self.values
            .insert("InstalledBobPlugins".to_owned(), Value::Array(values));
        Ok(())
    }
    pub fn remove_bob_option(&mut self, service: &str, option: &str) {
        self.values.remove(&format!("BobOption:{service}:{option}"));
    }

    /// Read raw legacy values without copying credentials into the printable settings model.
    pub fn raw_string(&self, key: &str) -> Option<&str> {
        self.values.get(key).and_then(Value::as_str)
    }

    /// Writes a raw compatibility value. Sensitive callers must pass an
    /// already-protected envelope, never a plaintext API key.
    pub fn set_raw_string(&mut self, key: &str, value: impl Into<String>) {
        self.values
            .insert(key.to_owned(), Value::String(value.into()));
    }

    /// Merge only known typed fields into the original JSON, then atomically replace.
    pub fn save(&mut self) -> Result<(), SettingsFileError> {
        let known = serde_json::to_value(&self.settings)?;
        if let Value::Object(known) = known {
            for (key, value) in known {
                self.values.insert(key, value);
            }
        }
        if let Some(parent) = self.path.parent() {
            std::fs::create_dir_all(parent)?;
        }
        let bytes = serde_json::to_vec_pretty(&Value::Object(self.values.clone()))?;
        let temp = self
            .path
            .with_extension(format!("tmp-{}", std::process::id()));
        std::fs::write(&temp, bytes)?;
        std::fs::rename(&temp, &self.path)?;
        Ok(())
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::time::{SystemTime, UNIX_EPOCH};

    #[test]
    fn legacy_close_preference_only_falls_back_when_absent() {
        let path = temp("tray");
        std::fs::write(
            &path,
            r#"{"MinimizeToTray":false,"MinimizeToTrayOnStartup":true}"#,
        )
        .unwrap();
        let file = SettingsFile::load_or_default(&path).unwrap();
        assert!(!file.settings().close_to_background);
        assert!(file.settings().minimize_to_tray_on_startup);
        std::fs::write(
            &path,
            r#"{"MinimizeToTray":false,"CloseToBackground":true}"#,
        )
        .unwrap();
        assert!(
            SettingsFile::load_or_default(&path)
                .unwrap()
                .settings()
                .close_to_background
        );
        std::fs::remove_file(path).unwrap();
    }
    fn temp(name: &str) -> PathBuf {
        let nonce = SystemTime::now()
            .duration_since(UNIX_EPOCH)
            .unwrap()
            .as_nanos();
        std::env::temp_dir().join(format!("easydict-settings-{name}-{nonce}.json"))
    }

    #[test]
    fn international_services_round_trip_winui_opt_out() {
        let path = temp("international");
        assert!(
            SettingsFile::defaults(&path)
                .settings()
                .enable_international_services
        );
        std::fs::write(&path, r#"{"EnableInternationalServices":false,"MiniWindowEnabledServices":["google","ollama"]}"#).unwrap();
        let mut file = SettingsFile::load_or_default(&path).unwrap();
        assert!(!file.settings().enable_international_services);
        file.settings_mut().enable_international_services = true;
        file.save().unwrap();
        let copy = SettingsFile::load_or_default(&path).unwrap();
        assert!(copy.settings().enable_international_services);
        assert_eq!(
            copy.settings().mini_window_enabled_services,
            ["google", "ollama"]
        );
        std::fs::remove_file(path).unwrap();
    }

    #[test]
    fn translation_cache_honors_winui_opt_out() {
        let path = temp("cache");
        std::fs::write(&path, r#"{"EnableTranslationCache":false}"#).unwrap();
        let mut file = SettingsFile::load_or_default(&path).unwrap();
        assert!(!file.settings().enable_translation_cache);
        file.settings_mut().enable_translation_cache = true;
        file.save().unwrap();
        assert!(
            SettingsFile::load_or_default(&path)
                .unwrap()
                .settings()
                .enable_translation_cache
        );
        std::fs::remove_file(path).unwrap();
    }

    #[test]
    fn winui_preferences_survive_manual_selection_and_restart() {
        let path = temp("winui-pair");
        std::fs::write(
            &path,
            r#"{"FirstLanguage":"ja","SecondLanguage":"ja","AutoSelectTargetLanguage":true}"#,
        )
        .unwrap();
        let file = SettingsFile::load_or_default(&path).unwrap();
        assert_eq!(file.settings().active_languages(), ("zh", "en"));
        std::fs::write(&path, r#"{"TargetLanguage":"en"}"#).unwrap();
        let file = SettingsFile::load_or_default(&path).unwrap();
        assert!(file.settings().rust_auto_direction);
        assert_eq!(file.settings().active_languages(), ("en", "zh"));
        std::fs::write(&path,r#"{"FirstLanguage":"fr","SecondLanguage":"ja","SourceLanguage":"en","AutoSelectTargetLanguage":false}"#).unwrap();
        let file = SettingsFile::load_or_default(&path).unwrap();
        assert_eq!(file.settings().active_languages(), ("en", "fr"));
        std::fs::write(
            &path,
            r#"{"FirstLanguage":"fr","SecondLanguage":"ja","AutoSelectTargetLanguage":true}"#,
        )
        .unwrap();
        let mut file = SettingsFile::load_or_default(&path).unwrap();
        assert!(file.settings().rust_auto_direction);
        file.settings_mut().select_manual("auto", "zh");
        file.save().unwrap();
        let mut file = SettingsFile::load_or_default(&path).unwrap();
        assert_eq!(file.settings().active_languages(), ("auto", "zh"));
        file.settings_mut().rust_auto_direction = true;
        assert_eq!(file.settings().active_languages(), ("fr", "ja"));
        std::fs::remove_file(path).unwrap();
    }
    #[test]
    fn direction_keeps_existing_pairs_and_recovers_duplicate_defaults() {
        let path = temp("pair");
        let fresh = SettingsFile::load_or_default(&path).unwrap();
        assert!(fresh.settings().rust_auto_direction);
        assert_eq!(fresh.settings().second_language, "en");
        std::fs::write(&path, r#"{"FirstLanguage":"en","SecondLanguage":"zh"}"#).unwrap();
        assert!(
            !SettingsFile::load_or_default(&path)
                .unwrap()
                .settings()
                .rust_auto_direction
        );
        std::fs::write(&path, r#"{"FirstLanguage":"zh","SecondLanguage":"zh"}"#).unwrap();
        let mut file = SettingsFile::load_or_default(&path).unwrap();
        assert!(file.settings().rust_auto_direction);
        file.settings_mut().rust_auto_direction = false;
        file.save().unwrap();
        assert!(
            !SettingsFile::load_or_default(&path)
                .unwrap()
                .settings()
                .rust_auto_direction
        );
        std::fs::remove_file(path).unwrap();
    }
    #[test]
    fn missing_file_gives_rust_fresh_defaults() {
        let path = temp("missing");
        let file = SettingsFile::load_or_default(&path).unwrap();
        assert_eq!(file.settings().main_window_enabled_services, ["youdao"]);
        assert_eq!(file.settings().long_doc_max_concurrency, 4);
        assert!(!file.settings().enable_show_window_hotkey);
        assert_eq!(file.settings().app_theme, "System");
        assert!(file.settings().deep_l_use_free_api);
        assert!(!file.settings().deep_l_use_quality_optimized);
        assert_eq!(file.settings().gemini_model, "gemini-2.5-flash");
        assert!(!file.settings().auto_play_translation);
        assert_eq!(file.settings().tts_speed, 1.);
        assert!(file.settings().selected_tts_voice_id.is_empty());
        assert!(!file.settings().enable_translate_selection_hotkey);
        assert_eq!(file.settings().translate_selection_hotkey, "Ctrl+Alt+D");
        assert_eq!(
            file.settings().ollama_endpoint,
            "http://localhost:11434/v1/chat/completions"
        );
        assert_eq!(file.settings().ollama_model, "llama3.2");
        assert_eq!(file.settings().ollama_prompt_style, "Standard");
        assert!(file.settings().custom_openai_endpoint.is_empty());
        assert_eq!(file.settings().custom_openai_model, "gpt-3.5-turbo");
        assert_eq!(
            file.settings().open_ai_endpoint,
            "https://api.openai.com/v1/responses"
        );
        assert_eq!(file.settings().open_ai_model, "gpt-6-luna");
        assert_eq!(file.settings().open_ai_temperature, 0.3);
        assert_eq!(file.settings().open_ai_api_format_override, "Auto");
    }

    #[test]
    fn shared_dimensions_upgrade_without_overwriting_legacy_profiles() {
        let path = std::env::temp_dir().join(format!("window-size-{}.json", std::process::id()));
        std::fs::write(&path,r#"{"AlwaysOnTop":true,"WindowWidth":485,"WindowWidthDips":425.5,"WindowHeight":530,"WindowHeightDips":"bad","MiniWindowXDips":-1280,"FixedWindowIsPinned":false}"#).unwrap();
        let mut file = SettingsFile::load_or_default(&path).unwrap();
        assert_eq!(file.window_size(), ((425.5, 530.), true));
        assert!(file.settings().always_on_top);
        file.save_window_size(100., 10.).unwrap();
        assert_eq!(file.window_size(), ((425.5, 530.), true));
        file.save_window_size(515.5, 690.).unwrap();
        let mut file = SettingsFile::load_or_default(&path).unwrap();
        assert_eq!(file.window_size(), ((515.5, 690.), true));
        assert_eq!(file.values["MiniWindowXDips"], -1280);
        assert_eq!(file.values["FixedWindowIsPinned"], false);
        file.values
            .insert("EnableDpiAwareness".into(), false.into());
        file.save_window_size(720., 750.).unwrap();
        assert_eq!(file.window_size(), ((515.5, 690.), false));
        std::fs::remove_file(path).unwrap();
    }

    #[test]
    fn loads_legacy_fields_including_enabled_hotkey() {
        let path = temp("legacy");
        std::fs::write(
            &path,
            r#"{
              "UILanguage":"zh-CN","AppTheme":"Dark","FirstLanguage":"en","SecondLanguage":"zh",
              "MainWindowEnabledServices":["youdao","deepl"],
              "EnableShowWindowHotkey":true,"ShowWindowHotkey":"Ctrl+Alt+Q",
              "AlwaysOnTop":true,"HistoryEnabled":true,"HistoryRetentionDays":90,
              "DeepLUseFreeApi":false,"DeepLUseQualityOptimized":true,
              "GeminiModel":"gemini-2.5-pro","OllamaEndpoint":"http://127.0.0.1:11435/v1/chat/completions",
              "OllamaModel":"qwen3:8b","OllamaPromptStyle":"Concise","OllamaCustomPrompt":"Custom",
              "CustomOpenAIEndpoint":"http://127.0.0.1:8080/v1/chat/completions","CustomOpenAIModel":"custom-model",
              "OpenAIEndpoint":"https://gateway.example/v1/responses","OpenAIModel":"gpt-5.1","OpenAITemperature":0.85,"OpenAIApiFormatOverride":"ChatCompletions",
              "AutoPlayTranslation":true,"TtsSpeed":2.5,"SelectedTtsVoiceId":"WindowsVoice",
              "EnableTranslateSelectionHotkey":true,"TranslateSelectionHotkey":"Ctrl+Alt+Q"
            }"#,
        )
        .unwrap();
        let file = SettingsFile::load_or_default(&path).unwrap();
        assert_eq!(file.settings().ui_language, "zh-CN");
        assert_eq!(file.settings().app_theme, "Dark");
        assert_eq!(file.settings().second_language, "zh");
        assert_eq!(
            file.settings().main_window_enabled_services,
            ["youdao", "deepl"]
        );
        assert!(file.settings().enable_show_window_hotkey);
        assert_eq!(file.settings().show_window_hotkey, "Ctrl+Alt+Q");
        assert!(file.settings().always_on_top);
        assert_eq!(file.settings().history_retention_days, 90);
        assert!(!file.settings().deep_l_use_free_api);
        assert!(file.settings().deep_l_use_quality_optimized);
        assert_eq!(file.settings().gemini_model, "gemini-2.5-pro");
        assert_eq!(
            file.settings().ollama_endpoint,
            "http://127.0.0.1:11435/v1/chat/completions"
        );
        assert_eq!(file.settings().ollama_model, "qwen3:8b");
        assert_eq!(file.settings().ollama_prompt_style, "Concise");
        assert_eq!(file.settings().ollama_custom_prompt, "Custom");
        assert_eq!(
            file.settings().custom_openai_endpoint,
            "http://127.0.0.1:8080/v1/chat/completions"
        );
        assert_eq!(file.settings().custom_openai_model, "custom-model");
        assert_eq!(
            file.settings().open_ai_endpoint,
            "https://gateway.example/v1/responses"
        );
        assert_eq!(file.settings().open_ai_model, "gpt-5.1");
        assert_eq!(file.settings().open_ai_temperature, 0.85);
        assert_eq!(
            file.settings().open_ai_api_format_override,
            "ChatCompletions"
        );
        assert!(file.settings().auto_play_translation);
        assert_eq!(file.settings().tts_speed, 2.5);
        assert_eq!(file.settings().selected_tts_voice_id, "WindowsVoice");
        assert!(file.settings().enable_translate_selection_hotkey);
        assert_eq!(file.settings().translate_selection_hotkey, "Ctrl+Alt+Q");
        std::fs::remove_file(path).unwrap();
    }

    #[test]
    fn save_is_lossless_for_unmigrated_winui_keys() {
        let path = temp("preserve");
        std::fs::write(
            &path,
            r#"{"AppTheme":"Light","CustomFutureKey":{"nested":[1,2,3]},"ImportedMdxDictionaries":[{"ServiceId":"mdx::x"}]}"#,
        )
        .unwrap();
        let mut file = SettingsFile::load_or_default(&path).unwrap();
        file.settings_mut().app_theme = "Dark".into();
        file.settings_mut().second_language = "en".into();
        file.settings_mut().deep_l_use_quality_optimized = true;
        file.settings_mut().gemini_model = "gemini-2.5-pro".into();
        file.settings_mut().ollama_model = "qwen3:8b".into();
        file.settings_mut().custom_openai_model = "custom-model".into();
        file.settings_mut().open_ai_model = "gpt-5.1".into();
        file.settings_mut().open_ai_temperature = 0.0;
        file.settings_mut().open_ai_api_format_override = "Responses".into();
        file.settings_mut().auto_play_translation = true;
        file.settings_mut().tts_speed = 1.5;
        file.settings_mut().selected_tts_voice_id = "Test".into();
        file.settings_mut().enable_ocr_translate_hotkey = true;
        file.settings_mut().enable_silent_ocr_hotkey = true;
        assert!(!file.settings().rust_use_windows_snipping);
        file.settings_mut().rust_use_windows_snipping = true;
        file.settings_mut().ocr_language = "zh-Hans".into();
        file.settings_mut().enable_translate_selection_hotkey = true;
        file.settings_mut().translate_selection_hotkey = "Ctrl+Alt+Q".into();
        file.save().unwrap();

        let raw: Value = serde_json::from_str(&std::fs::read_to_string(&path).unwrap()).unwrap();
        assert_eq!(raw["AppTheme"], "Dark");
        assert_eq!(raw["SecondLanguage"], "en");
        assert_eq!(raw["DeepLUseQualityOptimized"], true);
        assert_eq!(raw["GeminiModel"], "gemini-2.5-pro");
        assert_eq!(raw["OllamaModel"], "qwen3:8b");
        assert_eq!(raw["CustomOpenAIModel"], "custom-model");
        assert_eq!(raw["OpenAIModel"], "gpt-5.1");
        assert_eq!(raw["OpenAITemperature"], 0.0);
        assert_eq!(raw["OpenAIApiFormatOverride"], "Responses");
        assert_eq!(raw["AutoPlayTranslation"], true);
        assert_eq!(raw["TtsSpeed"], 1.5);
        assert_eq!(raw["SelectedTtsVoiceId"], "Test");
        assert_eq!(raw["RustUseWindowsSnipping"], true);
        assert_eq!(raw["OcrLanguage"], "zh-Hans");
        assert_eq!(raw["EnableOcrTranslateHotkey"], true);
        assert_eq!(raw["EnableSilentOcrHotkey"], true);
        assert_eq!(raw["EnableTranslateSelectionHotkey"], true);
        assert_eq!(raw["TranslateSelectionHotkey"], "Ctrl+Alt+Q");
        assert_eq!(raw["CustomFutureKey"]["nested"][2], 3);
        assert_eq!(raw["ImportedMdxDictionaries"][0]["ServiceId"], "mdx::x");
        let reloaded = SettingsFile::load_or_default(&path).unwrap();
        assert_eq!(reloaded.settings().app_theme, "Dark");
        std::fs::remove_file(path).unwrap();
    }

    #[test]
    fn dictionary_updates_preserve_metadata_and_other_services() {
        let path = temp("mdx");
        let original = serde_json::json!({
            "ImportedMdxDictionaries":[{"ServiceId":"mdx::x","DisplayName":"X","FilePath":"x.mdx","FutureKey":7,"RegistrationCode":"opaque"},{"ServiceId":"mdx::other","DisplayName":"X","FilePath":"y.mdx","MddFilePaths":["y.mdd"]}],
            "ServiceTestStatus":{"mdx::x":"old","mdx::other":"ok"},"MiniWindowServiceEnabledQuery":{"mdx::x":false,"mdx::other":true},
            "HoverWordLookupServiceId":"mdx::x"
        });
        std::fs::write(&path, original.to_string()).unwrap();
        let mut file = SettingsFile::load_or_default(&path).unwrap();
        assert_eq!(file.dictionary_resources("mdx::x"), None);
        file.set_dictionary_resources("mdx::x", &["extra.mdd".into()]);
        file.save().unwrap();
        let data: Value = serde_json::from_slice(&std::fs::read(&path).unwrap()).unwrap();
        assert_eq!(
            data["ImportedMdxDictionaries"][0]["RegistrationCode"],
            "opaque"
        );
        assert_eq!(data["ImportedMdxDictionaries"][0]["FutureKey"], 7);
        file.remove_dictionary("mdx::x");
        file.save().unwrap();
        let data: Value = serde_json::from_slice(&std::fs::read(&path).unwrap()).unwrap();
        assert_eq!(
            data["ImportedMdxDictionaries"][0],
            original["ImportedMdxDictionaries"][1]
        );
        assert_eq!(
            data["ServiceTestStatus"],
            serde_json::json!({"mdx::other":"ok"})
        );
        assert_eq!(
            data["MiniWindowServiceEnabledQuery"],
            serde_json::json!({"mdx::other":true})
        );
        assert_eq!(data["HoverWordLookupServiceId"], "");
        std::fs::remove_file(path).unwrap();
    }

    #[test]
    fn raw_sensitive_values_survive_unrelated_saves() {
        let path = temp("raw-secret");
        let mut file = SettingsFile::load_or_default(&path).unwrap();
        let envelope = "edcred1:user:opaque-ciphertext";
        file.set_raw_string("DeepSeekApiKey", envelope);
        file.save().unwrap();
        file.settings_mut().app_theme = "Dark".into();
        file.save().unwrap();

        let raw: Value = serde_json::from_str(&std::fs::read_to_string(&path).unwrap()).unwrap();
        assert_eq!(raw["DeepSeekApiKey"], envelope);
        let reloaded = SettingsFile::load_or_default(&path).unwrap();
        assert_eq!(reloaded.raw_string("DeepSeekApiKey"), Some(envelope));

        file.set_raw_string("DeepSeekApiKey", "");
        file.save().unwrap();
        let reloaded = SettingsFile::load_or_default(&path).unwrap();
        assert_eq!(reloaded.raw_string("DeepSeekApiKey"), Some(""));
        std::fs::remove_file(path).unwrap();
    }
}
