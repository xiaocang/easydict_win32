use super::*;
use Language::*;
use slint::{Model, ModelRc, SharedString, VecModel};

const DEFAULTS: [Language; 7] = [
    SimplifiedChinese,
    Japanese,
    Korean,
    English,
    German,
    French,
    Spanish,
];

fn catalog() -> Vec<Language> {
    let mut all = Language::ALL[1..].to_vec();
    all.retain(|l| *l != ClassicalChinese);
    all.insert(Korean.index(), ClassicalChinese);
    all
}

fn active(file: &SettingsFile) -> Vec<Language> {
    let mut selected: Vec<_> = file
        .selected_languages()
        .unwrap_or_default()
        .iter()
        .filter_map(|v| v.as_str())
        .map(Language::from_code)
        .filter(|l| !l.is_auto())
        .collect();
    selected.sort_by_key(|l| l.index());
    selected.dedup();
    if selected.len() < 2 {
        selected.extend(DEFAULTS);
    }
    // Older Rust profiles and automatic swaps may use a language outside the list.
    selected.push(Language::from_code(&file.settings().first_language));
    selected.push(target_language(language_index(
        &file.settings().second_language,
    )));
    catalog()
        .into_iter()
        .filter(|l| selected.contains(l))
        .collect()
}

fn model<T: Clone + 'static>(rows: Vec<T>) -> ModelRc<T> {
    ModelRc::new(VecModel::from(rows))
}

fn sync(ui: &AppWindow, file: &SettingsFile, source: &AtomicU8, target: &AtomicU8) {
    let s = file.settings();
    let from = source_language_index(&s.first_language);
    let to = language_index(&s.second_language);
    let choices = active(file);
    let position = |l| choices.iter().position(|x| *x == l).map(|i| i as i32);
    let labels: Vec<_> = choices
        .iter()
        .map(|l| SharedString::from(l.compact_label()))
        .collect();
    ui.set_language_ids(model(choices.iter().map(|l| l.index() as i32).collect()));
    let mut sources = labels.clone();
    sources.insert(0, Auto.compact_label().into());
    ui.set_sources(model(sources));
    ui.set_targets(model(labels));
    ui.set_source_choice(position(source_language(from)).unwrap_or(-1) + 1);
    ui.set_target_choice(position(target_language(to)).unwrap_or(0));
    source.store(from, Ordering::Relaxed);
    target.store(to, Ordering::Relaxed);
    ui.set_source_index(from.into());
    ui.set_target_index(to.into());
    ui.set_source_language(source_language_label(from).into());
    ui.set_target_language(language_label(to).into());
    ui.set_auto_direction(s.rust_auto_direction);
}

pub fn install(
    ui: &AppWindow,
    file: Arc<Mutex<SettingsFile>>,
    source: Arc<AtomicU8>,
    target: Arc<AtomicU8>,
) {
    let weak = ui.as_weak();
    ui.on_reload_languages(move || {
        if let (Some(ui), Ok(file)) = (weak.upgrade(), file.lock()) {
            sync(&ui, &file, &source, &target);
        }
    });
    ui.invoke_reload_languages();
}

fn draft(ui: &SettingsWindow, selected: &[Language]) {
    ui.set_language_count(selected.len() as i32);
    ui.set_available_languages(model(
        catalog()
            .into_iter()
            .map(|l| MenuLanguage {
                label: l.compact_label().into(),
                selected: selected.contains(&l),
            })
            .collect(),
    ));
}

pub fn populate(ui: &SettingsWindow, file: &SettingsFile) {
    draft(ui, &active(file));
    ui.set_languages_dirty(false);
    ui.set_languages_open(false);
}

pub fn install_settings(ui: &SettingsWindow) {
    let weak = ui.as_weak();
    ui.on_toggle_language(move |i| {
        let Some(ui) = weak.upgrade() else { return };
        let rows = ui.get_available_languages();
        let Some(mut row) = rows.row_data(i as usize) else {
            return;
        };
        if row.selected && ui.get_language_count() <= 2 {
            return;
        }
        row.selected = !row.selected;
        ui.set_language_count(ui.get_language_count() + if row.selected { 1 } else { -1 });
        rows.set_row_data(i as usize, row);
        ui.set_languages_dirty(true);
    });
    let weak = ui.as_weak();
    ui.on_reset_languages(move |all| {
        let Some(ui) = weak.upgrade() else { return };
        draft(&ui, if all { &Language::ALL[1..] } else { &DEFAULTS });
        ui.set_languages_dirty(true);
    });
}

pub fn save(ui: &SettingsWindow, file: &mut SettingsFile) -> bool {
    if !ui.get_languages_dirty() {
        return false;
    }
    let selected: Vec<_> = catalog()
        .into_iter()
        .zip(ui.get_available_languages().iter())
        .filter_map(|(l, row)| row.selected.then_some(l))
        .collect();
    if selected.len() < 2 {
        return false;
    }
    let mut codes: Vec<String> = selected.iter().map(|l| l.code().into()).collect();
    codes.extend(
        file.selected_languages()
            .unwrap_or_default()
            .iter()
            .filter_map(|v| v.as_str())
            .filter(|tag| Language::from_code(tag).is_auto() && !tag.eq_ignore_ascii_case("auto"))
            .map(str::to_owned),
    );
    file.set_selected_languages(codes);
    let s = file.settings_mut();
    let mut first = Language::from_code(&s.first_language);
    let second = Language::from_code(&s.second_language);
    if !first.is_auto() && !selected.contains(&first) {
        first = selected[0];
        s.first_language = first.code().into();
    }
    if !selected.contains(&second) {
        s.second_language = selected
            .iter()
            .find(|l| **l != first)
            .unwrap()
            .code()
            .into();
    }
    true
}

#[cfg(test)]
pub fn verify(config: &SettingsWindow) {
    let path = std::env::temp_dir().join(format!("menu-{}.json", std::process::id()));
    let mut file = SettingsFile::defaults(&path);
    assert_eq!(active(&file), DEFAULTS);
    file.settings_mut().first_language = "nl".into();
    assert!(active(&file).contains(&Dutch));
    file.set_selected_languages(["FR", "ja", "ja", "future"].map(String::from).to_vec());
    file.settings_mut().first_language = "ja".into();
    file.settings_mut().second_language = "fr".into();
    install_settings(config);
    populate(config, &file);
    config.invoke_toggle_language(2);
    assert!(!save(config, &mut file));
    config.invoke_reset_languages(true);
    assert_eq!(config.get_language_count(), 43);
    populate(config, &file);
    assert_eq!(config.get_language_count(), 2);
    let ui = AppWindow::new().unwrap();
    let source = AtomicU8::new(0);
    let target = AtomicU8::new(0);
    sync(&ui, &file, &source, &target);
    assert_eq!(ui.get_source_choice(), 1);
    assert_eq!(ui.get_target_choice(), 1);
    assert_eq!(
        ui.get_language_ids().row_data(1),
        Some(French.index() as i32)
    );
    assert_eq!(target_language(target.load(Ordering::Relaxed)), French);
    config.invoke_toggle_language(4);
    config.invoke_toggle_language(2);
    assert!(save(config, &mut file));
    file.save().unwrap();
    let mut file = SettingsFile::load_or_default(&path).unwrap();
    std::fs::remove_file(path).unwrap();
    assert_eq!(active(&file), [ClassicalChinese, French]);
    assert_eq!(file.settings().first_language, "zh-classical");
    assert!(
        file.selected_languages()
            .unwrap()
            .iter()
            .any(|v| v == "future")
    );
    file.settings_mut().first_language = "fr".into();
    config.invoke_reset_languages(false);
    assert!(save(config, &mut file));
    assert_eq!(
        file.settings().first_language,
        file.settings().second_language
    );
    assert_eq!(active(&file), DEFAULTS);
}
