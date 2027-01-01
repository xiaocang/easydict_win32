//! Regional defaults for new and pre-switch WinUI profiles.
use super::{AppWindow, ProviderKeys, SettingsFile, international_only};
use easydict_core::ProviderError;
use easydict_windows::region as windows;
use std::{collections::BTreeMap, sync::Mutex};

fn replace(list: &mut Vec<String>, modes: &mut BTreeMap<String, bool>) {
    let mut bing = list.iter().any(|id| id.eq_ignore_ascii_case("bing"));
    for i in (0..list.len()).rev() {
        if list[i].eq_ignore_ascii_case("google") {
            if bing {
                list.remove(i);
            } else {
                list[i] = "bing".into();
                bing = true;
                // A manual Google row must not silently become an automatic Bing request.
                if !modes.keys().any(|id| id.eq_ignore_ascii_case("bing"))
                    && modes
                        .iter()
                        .any(|(id, auto)| id.eq_ignore_ascii_case("google") && !auto)
                {
                    modes.insert("bing".into(), false);
                }
            }
        }
    }
}

fn domestic(file: &mut SettingsFile) {
    let s = file.settings_mut();
    s.enable_international_services = false;
    replace(
        &mut s.main_window_enabled_services,
        &mut s.main_window_service_enabled_query,
    );
    replace(
        &mut s.mini_window_enabled_services,
        &mut s.mini_window_service_enabled_query,
    );
    replace(
        &mut s.fixed_window_enabled_services,
        &mut s.fixed_window_service_enabled_query,
    );
}

fn configured(file: &SettingsFile) -> bool {
    file.settings().has_user_configured_services
        || file
            .raw_string("RustSelectedService")
            .is_some_and(|id| !id.trim().is_empty())
}

fn defaults(file: &mut SettingsFile, mainland: bool, phi: impl FnOnce() -> bool) -> bool {
    if !file.valid_profile() {
        return false;
    }
    let [main, mini, fixed] = [
        "MainWindowEnabledServices",
        "MiniWindowEnabledServices",
        "FixedWindowEnabledServices",
    ]
    .map(|key| file.has_setting(key));
    let detect = !file.has_setting("EnableInternationalServices") && !configured(file);
    let mut list = vec![
        if file.settings().enable_international_services {
            "google"
        } else {
            "bing"
        }
        .to_string(),
    ];
    if !(main || mini || fixed || configured(file)) && phi() {
        list.push("windows-local-ai".into())
    }
    let s = file.settings_mut();
    if !main {
        s.main_window_enabled_services = list.clone()
    }
    if !mini {
        s.mini_window_enabled_services = list.clone()
    }
    if !fixed {
        s.fixed_window_enabled_services = list
    }
    if detect && mainland {
        domestic(file);
        return true;
    }
    false
}

pub(super) fn initialize(file: &mut SettingsFile) {
    if defaults(
        file,
        windows::mainland_ui(),
        easydict_windows::phi::supported_for_default,
    ) && file.save().is_err()
    {
        eprintln!("[region] unable to save regional defaults");
    }
}

fn fallback(
    file: &mut SettingsFile,
    engine: u8,
    error: &ProviderError,
    mainland: bool,
    zone: impl FnOnce() -> bool,
) -> bool {
    if !file.valid_profile()
        || !file.settings().enable_international_services
        || configured(file)
        || !international_only(engine)
        || !matches!(error, ProviderError::Network(_))
        || mainland
        || !zone()
    {
        return false;
    }
    domestic(file);
    true
}

/// Only a still-current result row can reach here. Never resubmit its text.
pub(super) fn failed(
    ui: &AppWindow,
    file: &Mutex<SettingsFile>,
    keys: &Mutex<ProviderKeys>,
    engine: u8,
    error: &ProviderError,
) {
    if !matches!(error, ProviderError::Network(_)) || !international_only(engine) {
        return;
    }
    let saved = {
        let Ok(mut file) = file.lock() else { return };
        let Ok(mut keys) = keys.lock() else { return };
        if !fallback(
            &mut file,
            engine,
            error,
            windows::mainland_ui(),
            windows::china_time_zone,
        ) {
            return;
        }
        keys.international = false;
        file.save().is_ok()
    };
    ui.invoke_refresh_services();
    ui.invoke_reload_hover();
    ui.set_status_text(
        if saved {
            "国际服务连接失败，已切换到国内默认设置，请重新查询"
        } else {
            "已切换到国内默认设置，保存失败"
        }
        .into(),
    );
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::{fs, path::PathBuf};

    fn load(json: &str) -> (PathBuf, SettingsFile) {
        let path = std::env::temp_dir().join(format!("region-{}.json", uuid::Uuid::new_v4()));
        fs::write(&path, json).unwrap();
        let file = SettingsFile::load_or_default(&path).unwrap();
        fs::remove_file(&path).unwrap();
        (path, file)
    }
    #[test]
    fn fresh_defaults_include_supported_local_model_only_once() {
        for mainland in [true, false] {
            for phi in [true, false] {
                let (path, mut file) = load("{}");
                assert_eq!(defaults(&mut file, mainland, || phi), mainland);
                let mut expected = vec![if mainland { "bing" } else { "google" }];
                if phi {
                    expected.push("windows-local-ai")
                }
                let s = file.settings();
                assert_eq!(s.enable_international_services, !mainland);
                assert_eq!(s.main_window_enabled_services, expected);
                assert_eq!(s.mini_window_enabled_services, expected);
                assert_eq!(s.fixed_window_enabled_services, expected);
                file.save().unwrap();
                let mut copy = SettingsFile::load_or_default(&path).unwrap();
                assert!(!defaults(&mut copy, !mainland, || panic!()));
                assert_eq!(copy.settings(), file.settings());
                fs::remove_file(path).unwrap();
            }
        }
    }
    #[test]
    fn migration_keeps_order_and_manual_rows() {
        let (path, mut file) = load(
            r#"{"MainWindowEnabledServices":["Google","other","google","mdx::x"],
        "MainWindowServiceEnabledQuery":{"GOOGLE":false},
        "MiniWindowEnabledServices":["google","other","BING"],"MiniWindowServiceEnabledQuery":{"bing":false},
        "FixedWindowEnabledServices":[],"FutureSetting":"preserve"}"#,
        );
        assert!(defaults(&mut file, true, || panic!()));
        let s = file.settings();
        assert_eq!(s.main_window_enabled_services, ["other", "bing", "mdx::x"]);
        assert_eq!(s.mini_window_enabled_services, ["other", "BING"]);
        assert!(s.fixed_window_enabled_services.is_empty());
        assert!(!s.main_window_service_enabled_query["bing"]);
        assert!(!s.mini_window_service_enabled_query["bing"]);
        file.save().unwrap();
        let copy = SettingsFile::load_or_default(&path).unwrap();
        assert_eq!(copy.raw_string("FutureSetting"), Some("preserve"));
        assert!(!copy.settings().has_user_configured_services);
        fs::remove_file(path).unwrap();
    }
    #[test]
    fn explicit_preferences_and_invalid_profiles_are_not_replaced() {
        for json in [
            r#"{"EnableInternationalServices":true,"MiniWindowEnabledServices":["google"]}"#,
            r#"{"HasUserConfiguredServices":true,"MiniWindowEnabledServices":["google"]}"#,
            r#"{"RustSelectedService":"google","MiniWindowEnabledServices":["google"]}"#,
        ] {
            let (_, mut file) = load(json);
            assert!(!defaults(&mut file, true, || panic!()));
            assert!(file.settings().enable_international_services);
            assert_eq!(file.settings().mini_window_enabled_services, ["google"]);
        }
        let (_, mut invalid) = load(r#"{"MainWindowEnabledServices":42}"#);
        assert!(!invalid.valid_profile());
        assert!(!defaults(&mut invalid, true, || panic!()));
    }

    #[test]
    fn failure_requires_network_international_zone_and_unconfigured_profile() {
        let net = ProviderError::Network("timeout".into());
        let (_, mut file) = load("{}");
        defaults(&mut file, false, || false);
        let before = file.settings().clone();
        assert!(!fallback(
            &mut file,
            1,
            &ProviderError::Upstream("HTTP 429".into()),
            false,
            || panic!()
        ));
        assert!(!fallback(&mut file, crate::BING, &net, false, || panic!()));
        assert!(!fallback(&mut file, 1, &net, true, || panic!()));
        assert!(!fallback(&mut file, 1, &net, false, || false));
        file.settings_mut().has_user_configured_services = true;
        assert!(!fallback(&mut file, 1, &net, false, || panic!()));
        file.settings_mut().has_user_configured_services = false;
        assert_eq!(file.settings(), &before);
        assert!(fallback(&mut file, 1, &net, false, || true));
        assert_eq!(file.settings().mini_window_enabled_services, ["bing"]);
        assert!(!file.settings().enable_international_services);
        assert!(!fallback(&mut file, 1, &net, false, || panic!()));
    }
}
