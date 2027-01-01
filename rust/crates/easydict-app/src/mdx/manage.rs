//! Stage dictionary edits with the other settings. Never delete user files.
use super::{reader, resources, service_id};
use crate::{DictionaryAction, DictionaryChoice, SettingsFile, SettingsWindow};
use raw_window_handle::{HasWindowHandle, RawWindowHandle};
use slint::{ComponentHandle, Model, ModelRc, SharedString, VecModel};
use std::{
    path::{Path, PathBuf},
    rc::Rc,
};

fn model<T: Clone + 'static>(items: Vec<T>) -> ModelRc<T> {
    Rc::new(VecModel::from(items)).into()
}
fn paths(items: Vec<PathBuf>) -> ModelRc<SharedString> {
    model(
        items
            .iter()
            .map(|p| p.to_string_lossy().as_ref().into())
            .collect(),
    )
}
pub(crate) fn cancel(ui: &SettingsWindow) {
    ui.set_dictionary_generation(ui.get_dictionary_generation().wrapping_add(1));
    ui.set_importing(false);
}
pub(crate) fn populate(ui: &SettingsWindow, file: &SettingsFile) {
    cancel(ui);
    ui.set_dictionary_status(Default::default());
    ui.set_dictionary_open(-1);
    let s = file.settings();
    ui.set_suggestions_enabled(s.enable_local_dictionary_suggestions);
    ui.set_dictionaries(model(
        file.dictionary_sources()
            .map(|(id, name, path)| {
                let enabled = |list: &[String]| list.iter().any(|key| key == id);
                let archives = file.dictionary_resources(id);
                DictionaryChoice {
                    id: id.into(),
                    name: name.into(),
                    path: path.into(),
                    main: enabled(&s.main_window_enabled_services),
                    mini: enabled(&s.mini_window_enabled_services),
                    fixed: enabled(&s.fixed_window_enabled_services),
                    automatic_resources: archives.is_none(),
                    resources: paths(archives.unwrap_or_default()),
                    ..Default::default()
                }
            })
            .collect(),
    ));
}
pub(crate) fn save(ui: &SettingsWindow, file: &mut SettingsFile) -> Result<(), &'static str> {
    if ui.get_importing() {
        return Err("请等待词典检查完成");
    }
    file.settings_mut().enable_local_dictionary_suggestions = ui.get_suggestions_enabled();
    for row in ui.get_dictionaries().iter() {
        if row.removed {
            if !row.pending {
                file.remove_dictionary(&row.id)
            }
            continue;
        }
        if row.pending || row.resources_changed {
            let list = row
                .resources
                .iter()
                .map(|p| p.to_string())
                .collect::<Vec<_>>();
            if row.pending {
                file.import_dictionary(&row.id, &row.name, &row.path, &list);
                if !file
                    .dictionary_sources()
                    .any(|(id, _, path)| id == row.id.as_str() && path == row.path.as_str())
                {
                    return Err("无法添加词典，请检查现有词典配置");
                }
            } else {
                file.set_dictionary_resources(&row.id, &list)
            }
        }
        let s = file.settings_mut();
        for (list, selected) in [
            (&mut s.main_window_enabled_services, row.main),
            (&mut s.mini_window_enabled_services, row.mini),
            (&mut s.fixed_window_enabled_services, row.fixed),
        ] {
            if !selected {
                list.retain(|id| id != row.id.as_str())
            } else if !list.iter().any(|id| id == row.id.as_str()) {
                list.push(row.id.to_string())
            }
        }
    }
    Ok(())
}
fn choose(ui: &SettingsWindow, resource: bool) -> Option<PathBuf> {
    let handle = ui.window().window_handle();
    let RawWindowHandle::Win32(win) = handle.window_handle().ok()?.as_raw() else {
        return None;
    };
    let picker = if resource {
        easydict_windows::files::choose_resource
    } else {
        easydict_windows::files::choose_dictionary
    };
    match picker(win.hwnd.get()) {
        Ok(path) => path,
        Err(e) => {
            ui.set_dictionary_status(e.into());
            None
        }
    }
}

fn background<T: Send + 'static>(
    ui: &SettingsWindow,
    work: impl FnOnce() -> Result<T, &'static str> + Send + 'static,
    apply: impl FnOnce(&SettingsWindow, T) + Send + 'static,
) {
    let generation = ui.get_dictionary_generation();
    let weak = ui.as_weak();
    ui.set_importing(true);
    ui.set_dictionary_status("正在检查词典文件…".into());
    std::thread::spawn(move || {
        let result = work();
        let _ = weak.upgrade_in_event_loop(move |ui| {
            if generation != ui.get_dictionary_generation() {
                return;
            }
            ui.set_importing(false);
            ui.set_dictionary_status(Default::default());
            match result {
                Ok(value) => apply(&ui, value),
                Err(e) => ui.set_dictionary_status(e.into()),
            }
        });
    });
}
fn inspect(path: &Path, resource: bool) -> Result<usize, &'static str> {
    let mut f = reader::open(path, resource)?;
    Ok(reader::Reader::parse(&mut f, resource)?.entry_count())
}
fn import(ui: &SettingsWindow, path: PathBuf) {
    if ui.get_importing() {
        return;
    }
    if let Some(i) = ui
        .get_dictionaries()
        .iter()
        .position(|d| d.path.eq_ignore_ascii_case(&path.to_string_lossy()))
    {
        ui.set_dictionary_open(i as i32);
        ui.set_dictionary_status("此词典已在列表中".into());
        return;
    }
    background(
        ui,
        move || {
            let count = inspect(&path, false)?;
            let archives = resources::discover(&path);
            Ok((path, archives, count))
        },
        |ui, (path, archives, count)| {
            let Some(name) = path.file_stem().and_then(|s| s.to_str()) else {
                ui.set_dictionary_status("文件名无效".into());
                return;
            };
            let path = path.to_string_lossy();
            let mut items = ui.get_dictionaries().iter().collect::<Vec<_>>();
            let i = items.len();
            items.push(DictionaryChoice {
                id: service_id(name, &path).into(),
                name: format!("📚 {name}").into(),
                path: path.as_ref().into(),
                main: true,
                mini: true,
                fixed: true,
                pending: true,
                resources: paths(archives),
                status: format!("已读取 {count} 个词头，保存后生效。").into(),
                ..Default::default()
            });
            ui.set_dictionaries(model(items));
            crate::hover::refresh(ui);
            ui.set_dictionary_open(i as i32);
        },
    );
}
fn replace(ui: &SettingsWindow, i: usize, list: Vec<PathBuf>) {
    let rows = ui.get_dictionaries();
    let Some(mut row) = rows.row_data(i) else {
        return;
    };
    row.resources = paths(list);
    row.automatic_resources = false;
    row.resources_changed = true;
    row.status = "资源包列表已更新，保存后生效。".into();
    rows.set_row_data(i, row);
}
fn add(ui: &SettingsWindow, i: usize, path: PathBuf) {
    let Some(row) = ui.get_dictionaries().row_data(i) else {
        return;
    };
    let mut list = row
        .resources
        .iter()
        .map(|p| PathBuf::from(p.as_str()))
        .collect::<Vec<_>>();
    let automatic = row.automatic_resources;
    let source = PathBuf::from(row.path.as_str());
    background(
        ui,
        move || {
            inspect(&path, true)?;
            if automatic {
                reader::open(&source, false)?;
                list = resources::discover(&source);
            }
            if list.iter().any(|p| {
                p.to_string_lossy()
                    .eq_ignore_ascii_case(&path.to_string_lossy())
            }) {
                if automatic {
                    return Ok(list);
                }
                return Err("该资源包已经关联");
            }
            if list.len() >= 100 {
                return Err("每部词典最多关联 100 个资源包");
            }
            list.push(path);
            Ok(list)
        },
        move |ui, list| replace(ui, i, list),
    );
}
fn action(ui: &SettingsWindow, op: DictionaryAction, i: usize, j: usize) {
    if ui.get_importing() {
        return;
    }
    let rows = ui.get_dictionaries();
    let Some(mut row) = rows.row_data(i) else {
        return;
    };
    ui.set_dictionary_status(Default::default());
    let path = PathBuf::from(row.path.as_str());
    match op {
        DictionaryAction::Add => {
            if let Some(p) = choose(ui, true) {
                add(ui, i, p)
            }
        }
        DictionaryAction::Rescan => background(
            ui,
            move || {
                reader::open(&path, false)?;
                Ok(resources::discover(&path))
            },
            move |ui, list| replace(ui, i, list),
        ),
        DictionaryAction::Check => {
            let files = row
                .resources
                .iter()
                .map(|v| PathBuf::from(v.as_str()))
                .collect::<Vec<_>>();
            let auto = row.automatic_resources;
            background(
                ui,
                move || {
                    let count = inspect(&path, false)?;
                    let files = if auto {
                        resources::discover(&path)
                    } else {
                        files
                    };
                    let valid = files.iter().filter(|p| inspect(p, true).is_ok()).count();
                    Ok(format!(
                        "可读取 {count} 个词头，资源包可用 {valid}/{}。",
                        files.len()
                    ))
                },
                move |ui, status| {
                    let rows = ui.get_dictionaries();
                    if let Some(mut row) = rows.row_data(i) {
                        row.status = status.into();
                        rows.set_row_data(i, row)
                    }
                },
            )
        }
        DictionaryAction::Detach => {
            let mut list = row
                .resources
                .iter()
                .map(|v| PathBuf::from(v.as_str()))
                .collect::<Vec<_>>();
            if j < list.len() {
                list.remove(j);
                replace(ui, i, list)
            }
        }
        DictionaryAction::Remove => {
            row.removed = !row.removed;
            rows.set_row_data(i, row);
            crate::hover::refresh(ui);
        }
    }
}
pub(crate) fn install(ui: &SettingsWindow) {
    let weak = ui.as_weak();
    ui.on_import_dictionary(move || {
        if let Some(ui) = weak.upgrade()
            && let Some(path) = choose(&ui, false)
        {
            import(&ui, path)
        }
    });
    let weak = ui.as_weak();
    ui.on_dictionary_action(move |op, i, j| {
        if let Some(ui) = weak.upgrade() {
            action(&ui, op, i as usize, j as usize)
        }
    });
}

#[cfg(test)]
pub(crate) fn verify(pump: impl Fn()) {
    use DictionaryAction::*;
    use std::fs;
    let dir = std::env::temp_dir().join(format!("mdx-manager-{}", uuid::Uuid::new_v4()));
    fs::create_dir(&dir).unwrap();
    let config = dir.join("settings.json");
    let mdx = dir.join("苹果.mdx");
    let mdd = mdx.with_extension("mdd");
    let extra = dir.join("单独.mdd");
    fs::write(&mdx, include_bytes!("fruit.mdx")).unwrap();
    fs::write(&mdd, include_bytes!("fruit.mdd")).unwrap();
    fs::write(&extra, include_bytes!("sound.mdd")).unwrap();
    let mut file = SettingsFile::defaults(&config);
    let ui = SettingsWindow::new().unwrap();
    install(&ui);
    populate(&ui, &file);
    let wait = || {
        while ui.get_importing() {
            pump()
        }
    };
    let row = || ui.get_dictionaries().row_data(0).unwrap();
    import(&ui, mdx.clone());
    assert!(save(&ui, &mut file).is_err());
    // Closing and reopening settings must invalidate the old asynchronous import.
    populate(&ui, &file);
    pump();
    assert_eq!(ui.get_dictionaries().row_count(), 0);
    import(&ui, mdx.clone());
    wait();
    assert_eq!(row().resources.row_count(), 1);
    let id = row().id.to_string();
    let index = ui
        .get_hover_ids()
        .iter()
        .position(|key| key == id.as_str())
        .unwrap();
    ui.set_hover_service(index as i32);
    crate::hover::save(&ui, file.settings_mut());
    assert_eq!(file.settings().hover_word_lookup_service_id, id);
    add(&ui, 0, extra.clone());
    wait();
    assert_eq!(row().resources.row_count(), 2);
    add(&ui, 0, extra.clone());
    wait();
    assert!(ui.get_dictionary_status().contains("已经关联"));
    save(&ui, &mut file).unwrap();
    file.save().unwrap();
    let mut file = SettingsFile::load_or_default(&config).unwrap();
    assert_eq!(
        file.dictionary_resources(&id).unwrap(),
        [mdd.clone(), extra.clone()]
    );
    populate(&ui, &file);
    assert!(!row().pending);
    ui.invoke_dictionary_action(Check, 0, 0);
    wait();
    assert!(row().status.contains("2/2"));
    fs::write(mdx.with_extension("1.mdd"), include_bytes!("fruit.mdd")).unwrap();
    ui.invoke_dictionary_action(Rescan, 0, 0);
    wait();
    assert_eq!(row().resources.row_count(), 2);
    assert!(row().resources.row_data(1).unwrap().ends_with("1.mdd"));
    ui.invoke_dictionary_action(Detach, 0, 1);
    ui.invoke_dictionary_action(Detach, 0, 0);
    save(&ui, &mut file).unwrap();
    assert_eq!(file.dictionary_resources(&id), Some(vec![]));
    ui.invoke_dictionary_action(Remove, 0, 0);
    assert!(row().removed);
    ui.invoke_dictionary_action(Remove, 0, 0);
    assert!(!row().removed);
    save(&ui, &mut file).unwrap();
    assert_eq!(file.dictionary_sources().count(), 1);
    ui.invoke_dictionary_action(Remove, 0, 0);
    save(&ui, &mut file).unwrap();
    file.save().unwrap();
    let file = SettingsFile::load_or_default(&config).unwrap();
    assert_eq!(file.dictionary_sources().count(), 0);
    let s = file.settings();
    for list in [
        &s.main_window_enabled_services,
        &s.mini_window_enabled_services,
        &s.fixed_window_enabled_services,
    ] {
        assert!(!list.contains(&id));
    }
    assert!(mdx.is_file() && mdd.is_file() && extra.is_file());
    fs::remove_dir_all(dir).unwrap();
}
