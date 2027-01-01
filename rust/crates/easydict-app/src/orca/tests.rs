use super::*;
use serde_json::json;
use std::fs;
fn temp() -> std::path::PathBuf {
    std::env::temp_dir()
        .join(format!("orca-test-{}", uuid::Uuid::new_v4()))
        .join("settings.json")
}
#[test]
fn login_replaces_only_the_default_service_and_rejects_stale_results() {
    let path = temp();
    let mut file = SettingsFile::defaults(&path);
    file.set_ai_profiles(vec![
        json!({"ServiceId":"orcarouter","ProviderType":"orcarouter","ProfileId":"primary","Name":"OrcaRouter"}),
        json!({"ServiceId":"ai-profile:other","ProviderType":"orcarouter","ProfileId":"other","Name":"Other"})
    ]);
    let primary = "AiProfileSecret:primary:apiKey";
    let other = "AiProfileSecret:other:apiKey";
    file.set_raw_string(other, "untouched");
    let stale = Target::read(&file).unwrap();
    file.set_raw_string(primary, "manual");
    assert_eq!(commit(&mut file, &stale, Some("late")), Err(CHANGED));
    let target = Target::read(&file).unwrap();
    assert_eq!(commit(&mut file, &target, None), Err(CHANGED));
    commit(&mut file, &target, Some("orca-test-only")).unwrap();
    let mut file = SettingsFile::load_or_default(&path).unwrap();
    assert!(signed(&file));
    assert_eq!(file.raw_string(primary), file.raw_string(KEY));
    assert_eq!(file.raw_string(other), Some("untouched"));
    assert_eq!(file.ai_profiles().unwrap()[0]["ConfigurationRevision"], 1);
    let text = fs::read_to_string(&path).unwrap();
    assert!(text.contains("OrcaRouterSignedInViaSso"));
    assert!(!text.contains("orca-test-only"));
    let target = Target::read(&file).unwrap();
    commit(&mut file, &target, None).unwrap();
    assert!(!signed(&file));
    assert!(file.raw_string(primary).is_none());
    assert_eq!(file.raw_string(other), Some("untouched"));
    let target = Target::read(&file).unwrap();
    commit(&mut file, &target, Some("next")).unwrap();
    file.set_raw_string(primary, "separate");
    let target = Target::read(&file).unwrap();
    commit(&mut file, &target, None).unwrap();
    assert_eq!(file.raw_string(primary), Some("separate"));
    fs::remove_dir_all(path.parent().unwrap()).unwrap();
}

#[test]
fn failed_save_preserves_the_previous_key() {
    let path = temp();
    fs::write(path.parent().unwrap(), "not a directory").unwrap();
    let mut file = SettingsFile::defaults(&path);
    file.set_raw_string(KEY, "old");
    let target = Target::read(&file).unwrap();
    assert_eq!(commit(&mut file, &target, Some("new")), Err(SAVE));
    assert!(!signed(&file));
    assert_eq!(file.raw_string(KEY), Some("old"));
    fs::remove_file(path.parent().unwrap()).unwrap();
}

pub(super) fn verify(ui: &SettingsWindow) {
    let path = temp();
    let file = SettingsFile::defaults(&path);
    presets::populate(ui, &file);
    let main = AppWindow::new().unwrap();
    main.set_engine_index(ID.into());
    let keys = Arc::new(Mutex::new(ProviderKeys::load(&file)));
    let target = Target::read(&file).unwrap();
    let binding = Binding {
        main: main.as_weak(),
        file: Arc::new(Mutex::new(file)),
        keys,
    };
    install(
        ui,
        binding.main.clone(),
        binding.file.clone(),
        binding.keys.clone(),
    );
    binding.apply(ui, &target, Some("test-orca-local")).unwrap();
    assert!(ui.get_orca_signed());
    assert!(!main.get_api_key_enabled());
    assert!(main.get_api_key_input().is_empty());
    ui.invoke_orca_choose("fixture-model".into());
    let mut staged = binding.file.lock().unwrap().clone();
    presets::save(ui, &mut staged);
    assert_eq!(staged.raw_string("OrcaRouterModel"), Some("fixture-model"));
    ui.invoke_orca_action();
    assert!(!ui.get_orca_signed());
    assert!(main.get_api_key_enabled());
    assert!(!signed(&SettingsFile::load_or_default(&path).unwrap()));
    fs::remove_dir_all(path.parent().unwrap()).unwrap();
}
