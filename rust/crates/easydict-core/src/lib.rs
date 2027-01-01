//! Platform-independent domain contracts for the Rust Easydict rewrite.
//!
//! The WinUI implementation remains the behavioral reference while feature
//! modules move here. This crate intentionally has no UI or Windows dependency
//! so its rules can be tested deterministically.

use serde::{Deserialize, Serialize};
use std::path::Path;

pub mod dictionary;
pub mod grammar;
mod language;
mod persisted_settings;
pub mod refinement;
pub use language::Language;
pub use persisted_settings::{AppSettings, SettingsFile};

pub const DEFAULT_SOURCE_LANGUAGE: &str = "auto";
pub const DEFAULT_TARGET_LANGUAGE: &str = "zh";
pub const DEFAULT_TRANSLATION_SERVICE: &str = "youdao";

/// Internal instructions for a long-document pass, never accepted from wire input.
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct DocumentPrompt {
    pub system: String,
    pub analysis: bool,
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
pub struct TranslationRequest {
    /// Some selects same-language correction and controls explanations.
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub grammar: Option<bool>,
    #[serde(skip)]
    pub revision: Option<std::sync::Arc<refinement::Revision>>,
    #[serde(skip)]
    pub document: Option<DocumentPrompt>,
    pub text: String,
    pub from: String,
    pub to: String,
}

impl TranslationRequest {
    pub fn new(text: impl Into<String>, from: impl Into<String>, to: impl Into<String>) -> Self {
        Self {
            grammar: None,
            revision: None,
            document: None,
            text: text.into(),
            from: from.into(),
            to: to.into(),
        }
    }
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
pub struct TranslationResult {
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub explanation: Option<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub dictionary: Option<Box<dictionary::Dictionary>>,
    pub service: String,
    pub text: String,
    pub from: String,
    pub to: String,
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(default)]
pub struct BootstrapSettings {
    pub source_language: String,
    pub target_language: String,
    pub enabled_services: Vec<String>,
    pub enable_global_hotkeys: bool,
}

impl Default for BootstrapSettings {
    fn default() -> Self {
        Self {
            source_language: DEFAULT_SOURCE_LANGUAGE.to_owned(),
            target_language: DEFAULT_TARGET_LANGUAGE.to_owned(),
            enabled_services: vec![DEFAULT_TRANSLATION_SERVICE.to_owned()],
            // New Rust profiles are opt-in for global shortcuts, matching the
            // intended first-run UX without an OS hotkey conflict modal.
            enable_global_hotkeys: false,
        }
    }
}

#[derive(Debug, thiserror::Error)]
pub enum SettingsError {
    #[error("cannot read settings: {0}")]
    Io(#[from] std::io::Error),
    #[error("invalid settings JSON: {0}")]
    Json(#[from] serde_json::Error),
}

impl BootstrapSettings {
    /// Reads only the keys known to the bootstrap while leaving the existing
    /// WinUI `settings.json` untouched for rollback during the migration.
    pub fn load_pascal_case(path: &Path) -> Result<Self, SettingsError> {
        #[derive(Deserialize, Default)]
        #[serde(default)]
        struct Compat {
            #[serde(rename = "MainWindowEnabledServices")]
            enabled_services: Option<Vec<String>>,
            #[serde(rename = "EnableShowWindowHotkey")]
            enable_show: Option<bool>,
            #[serde(rename = "EnableTranslateSelectionHotkey")]
            enable_selection: Option<bool>,
            #[serde(rename = "EnableShowMiniWindowHotkey")]
            enable_mini: Option<bool>,
            #[serde(rename = "EnableShowFixedWindowHotkey")]
            enable_fixed: Option<bool>,
            #[serde(rename = "EnableOcrTranslateHotkey")]
            enable_ocr: Option<bool>,
            #[serde(rename = "EnableSilentOcrHotkey")]
            enable_silent: Option<bool>,
        }

        let mut result = Self::default();
        if !path.exists() {
            return Ok(result);
        }
        let compat: Compat = serde_json::from_str(&std::fs::read_to_string(path)?)?;
        if let Some(services) = compat.enabled_services {
            if !services.is_empty() {
                result.enabled_services = services;
            }
        }
        if let Some(shown) = compat.enable_show {
            result.enable_global_hotkeys |= shown;
        }
        if let Some(enabled) = compat.enable_selection {
            result.enable_global_hotkeys |= enabled;
        }
        if let Some(enabled) = compat.enable_mini {
            result.enable_global_hotkeys |= enabled;
        }
        if let Some(enabled) = compat.enable_fixed {
            result.enable_global_hotkeys |= enabled;
        }
        if let Some(enabled) = compat.enable_ocr {
            result.enable_global_hotkeys |= enabled;
        }
        if let Some(enabled) = compat.enable_silent {
            result.enable_global_hotkeys |= enabled;
        }
        Ok(result)
    }
}

pub trait TranslationProvider: Send + Sync {
    fn id(&self) -> &str;
    fn translate(&self, request: &TranslationRequest) -> Result<TranslationResult, ProviderError>;
}

#[derive(Debug, thiserror::Error)]
pub enum ProviderError {
    #[error("network error: {0}")]
    Network(String),
    #[error("provider returned an error: {0}")]
    Upstream(String),
    #[error("{0}")]
    FoundryMissing(String),
    #[error("{0}")]
    FoundryUnavailable(String),
    #[error("unsupported language pair")]
    UnsupportedLanguage,
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn new_profiles_default_to_youdao_and_no_hotkeys() {
        let s = BootstrapSettings::default();
        assert_eq!(s.enabled_services, ["youdao"]);
        assert!(!s.enable_global_hotkeys);
    }

    #[test]
    fn legacy_winui_settings_are_read_without_rewriting_them() {
        let nonce = std::time::SystemTime::now()
            .duration_since(std::time::UNIX_EPOCH)
            .unwrap()
            .as_nanos();
        let root =
            std::env::temp_dir().join(format!("easydict-rust-core-{}-{nonce}", std::process::id()));
        std::fs::create_dir_all(&root).unwrap();
        let path = root.join("settings.json");
        let original =
            r#"{"MainWindowEnabledServices":["youdao","deepl"],"EnableShowWindowHotkey":true}"#;
        std::fs::write(&path, original).unwrap();
        let s = BootstrapSettings::load_pascal_case(&path).unwrap();
        assert_eq!(s.enabled_services, ["youdao", "deepl"]);
        assert!(s.enable_global_hotkeys);
        assert_eq!(std::fs::read_to_string(&path).unwrap(), original);
        std::fs::remove_dir_all(root).unwrap();
    }
}
