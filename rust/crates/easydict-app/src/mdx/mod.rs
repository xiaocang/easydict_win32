mod reader;
mod resources;
use super::{
    AppWindow, DictionaryChoice, HistoryEntry, HistoryKind, HistoryStore, Language, SettingsFile,
    SettingsWindow, profiles, saved,
};
use reader::Reader;
use slint::{ComponentHandle, Model, VecModel};
use std::{
    path::{Path, PathBuf},
    rc::Rc,
    sync::{Arc, Mutex},
    time::{Instant, SystemTime},
};

fn service_id(name: &str, path: &str) -> String {
    use sha2::{Digest, Sha256};
    let name = name.to_ascii_lowercase();
    let slug = name
        .split(|c: char| !c.is_ascii_alphanumeric())
        .filter(|s| !s.is_empty())
        .collect::<Vec<_>>()
        .join("-");
    let digest = Sha256::digest(path.as_bytes())[..4]
        .iter()
        .map(|b| format!("{b:02x}"))
        .collect::<String>();
    format!(
        "mdx::{}-{}",
        if slug.is_empty() { "dictionary" } else { &slug },
        digest
    )
}

pub(super) fn importer(ui: &SettingsWindow) {
    use raw_window_handle::{HasWindowHandle, RawWindowHandle};
    let weak = ui.as_weak();
    ui.on_import_dictionary(move || {
        let Some(ui) = weak.upgrade() else { return };
        let handle = ui.window().window_handle();
        let Ok(raw) = handle.window_handle() else {
            return;
        };
        let RawWindowHandle::Win32(win) = raw.as_raw() else {
            return;
        };
        let path = match easydict_windows::files::choose_dictionary(win.hwnd.get()) {
            Ok(Some(p)) => p,
            Ok(None) => return,
            Err(e) => {
                ui.set_dictionary_status(e.into());
                return;
            }
        };
        if ui
            .get_dictionaries()
            .iter()
            .any(|d| d.path.eq_ignore_ascii_case(&path.to_string_lossy()))
        {
            ui.set_dictionary_status("已导入该词典".into());
            return;
        }
        let weak = weak.clone();
        ui.set_dictionary_status("正在检查词典…".into());
        ui.set_importing(true);
        std::thread::spawn(move || {
            let result = reader::open(&path, false)
                .and_then(|mut f| Reader::parse(&mut f, false))
                .map(|_| resources::discover(&path));
            let _ = weak.upgrade_in_event_loop(move |ui| {
                ui.set_importing(false);
                let paths = match result {
                    Ok(paths) => paths,
                    Err(e) => {
                        ui.set_dictionary_status(e.into());
                        return;
                    }
                };
                let count = paths.len();
                let Some(name) = path.file_stem().and_then(|s| s.to_str()) else {
                    ui.set_dictionary_status("文件名无效".into());
                    return;
                };
                let path = path.to_string_lossy();
                let mut items = ui.get_dictionaries().iter().collect::<Vec<_>>();
                items.push(DictionaryChoice {
                    id: service_id(name, &path).into(),
                    path: path.as_ref().into(),
                    name: format!("📚 {name}").into(),
                    main: true,
                    mini: true,
                    fixed: true,
                    pending: true,
                    resources: Rc::new(VecModel::from(
                        paths
                            .into_iter()
                            .map(|p| slint::SharedString::from(p.to_string_lossy().as_ref()))
                            .collect::<Vec<_>>(),
                    ))
                    .into(),
                });
                ui.set_dictionaries(Rc::new(VecModel::from(items)).into());
                ui.set_dictionary_status(
                    format!("已检查词典，找到 {count} 个 MDD 资源包。保存设置后生效。").into(),
                );
            });
        });
    });
}

struct Cached {
    path: PathBuf,
    stamp: (u64, SystemTime),
    reader: Reader,
}
#[derive(Default)]
pub(super) struct Cache(Vec<Cached>);
impl Cache {
    #[cfg(test)]
    fn query(&mut self, path: &Path, query: &str) -> Result<String, &'static str> {
        self.lookup(path, query, &[]).map(|r| r.0)
    }
    fn lookup(
        &mut self,
        path: &Path,
        query: &str,
        paths: &[PathBuf],
    ) -> Result<(String, Vec<image::RgbaImage>, Vec<String>), &'static str> {
        let (reader, mut file) = self.get(path, false)?;
        let (text, raw) = reader.lookup(&mut file, query)?;
        let images = resources::images(self, path, paths, &raw);
        let sounds = resources::recordings(&raw);
        Ok((text, images, sounds))
    }
    pub(super) fn suggest(
        &mut self,
        path: &Path,
        prefix: &str,
        stop: &impl Fn() -> bool,
        visit: impl FnMut(String) -> bool,
    ) -> Result<(), &'static str> {
        let (reader, mut file) = self.get(path, false)?;
        reader.visit(&mut file, prefix, stop, visit)
    }
    fn get(
        &mut self,
        path: &Path,
        resource: bool,
    ) -> Result<(&Reader, std::fs::File), &'static str> {
        let mut file = reader::open(path, resource)?;
        let meta = file.metadata().map_err(|_| "无法读取词典信息")?;
        let stamp = (meta.len(), meta.modified().map_err(|_| "无法读取词典时间")?);
        if let Some(i) = self
            .0
            .iter()
            .position(|c| c.path == path && c.stamp == stamp)
        {
            return Ok((&self.0[i].reader, file));
        }
        self.0.retain(|c| c.path != path);
        let reader = Reader::parse(&mut file, resource)?;
        if self.0.len() >= 4 {
            self.0.remove(0);
        }
        self.0.push(Cached {
            path: path.into(),
            stamp,
            reader,
        });
        Ok((&self.0.last().unwrap().reader, file))
    }
}

fn entry(
    ui: &AppWindow,
    row: &super::ServiceRow,
    source: String,
    translation: String,
) -> HistoryEntry {
    let first = super::source_language(ui.get_source_index() as u8);
    let second = super::target_language(ui.get_target_index() as u8);
    let (from, to) = if ui.get_grammar_fallback() {
        (first, Language::from_code(&ui.get_query_language()))
    } else if ui.get_auto_direction() {
        super::languages::direction(&source, first, second)
    } else {
        (first, second)
    };
    HistoryEntry {
        query: None,
        kind: if ui.get_screenshot_query() {
            HistoryKind::ScreenshotTranslation
        } else {
            HistoryKind::Translation
        },
        created_at: 0,
        service: row.name.to_string(),
        service_id: row.dictionary_id.to_string(),
        source,
        translation,
        from: from.code().into(),
        to: to.code().into(),
        dictionary: None,
        explanation: None,
        favorite: false,
        hidden: false,
        pinned: false,
        tags: vec![],
        note: String::new(),
    }
}

fn locations(file: &Mutex<SettingsFile>, id: &str) -> Option<(PathBuf, Vec<PathBuf>)> {
    let f = file.lock().ok()?;
    let (_, _, path) = f.dictionary_sources().find(|(key, _, _)| *key == id)?;
    Some((path.into(), f.dictionary_resources(id)))
}
pub(super) fn install(
    ui: &AppWindow,
    speech: super::speech::Speech,
    file: Arc<Mutex<SettingsFile>>,
    ledger: Arc<Mutex<HistoryStore>>,
    current: Arc<saved::Current>,
) {
    let weak = ui.as_weak();
    let cache = Arc::new(Mutex::new(Cache::default()));
    ui.on_stop_recording({
        let weak = weak.clone();
        let speech = speech.clone();
        move || {
            if let Some(ui) = weak.upgrade() {
                speech.stop_recording(&ui)
            }
        }
    });
    ui.on_play_recording({
        let weak = weak.clone();
        let cache = cache.clone();
        let file = file.clone();
        move |idx, index| {
            let Some(ui) = weak.upgrade() else { return };
            if idx == ui.get_recording_row() && index == ui.get_recording_index() {
                ui.invoke_stop_recording();
                return;
            }
            let Some(row) = ui.get_results().row_data(idx as usize) else {
                return;
            };
            if !row.success || row.busy {
                return;
            }
            let Some(recording) = row.recordings.row_data(index as usize) else {
                return;
            };
            let Some((path, paths)) = locations(&file, &row.dictionary_id) else {
                return;
            };
            let key = recording.key.to_string();
            let cache = cache.clone();
            speech.recording(
                &ui,
                idx,
                index,
                Box::new(move || {
                    let mut cache = cache.lock().map_err(|_| "无法读取词典缓存")?;
                    resources::recording(&mut cache, &path, &paths, &key)
                }),
            );
        }
    });
    let counter = std::cell::Cell::new(0i32);
    ui.on_query_dictionary(move |idx| {
        let Some(ui) = weak.upgrade() else { return };
        let model = ui.get_results();
        let Some(mut row) = model.row_data(idx as usize) else {
            return;
        };
        if row.busy || row.dictionary_id.is_empty() {
            return;
        }
        let Some((path, paths)) = locations(&file, &row.dictionary_id) else {
            return;
        };
        if idx == ui.get_recording_row() {
            ui.invoke_stop_recording()
        }
        row.recordings = Default::default();
        let ticket = counter.get().wrapping_add(1);
        counter.set(ticket);
        row.illustrations = Default::default();
        row.dictionary_ticket = ticket;
        model.set_row_data(idx as usize, row);
        profiles::display(&ui, idx, "查询中…".into(), true, false);
        let query = ui.get_source_text().to_string();
        let cache = cache.clone();
        let ledger = ledger.clone();
        let current = current.clone();
        let weak = weak.clone();
        std::thread::spawn(move || {
            let now = Instant::now();
            let result = cache
                .lock()
                .map_err(|_| "无法读取词典缓存")
                .and_then(|mut c| c.lookup(&path, query.trim(), &paths));
            let elapsed = now.elapsed();
            let _ = weak.upgrade_in_event_loop(move |ui| {
                let Some(mut row) = ui.get_results().row_data(idx as usize) else {
                    return;
                };
                if ui.get_source_text().as_str() != query
                    || row.dictionary_ticket != ticket
                    || !row.busy
                {
                    return;
                }
                match result {
                    Ok((text, images, sounds)) => {
                        if !images.is_empty() || !sounds.is_empty() {
                            let clips = sounds
                                .into_iter()
                                .map(|key| {
                                    let label = key
                                        .rsplit('\\')
                                        .next()
                                        .unwrap_or("")
                                        .chars()
                                        .take(24)
                                        .collect::<String>();
                                    super::Pronunciation {
                                        key: key.into(),
                                        label: label.into(),
                                    }
                                })
                                .collect::<Vec<_>>();
                            row.recordings = Rc::new(VecModel::from(clips)).into();
                            row.illustrations = resources::model(images);
                            ui.get_results().set_row_data(idx as usize, row.clone());
                        }
                        profiles::display(&ui, idx, text.as_str().into(), false, true);
                        if !saved::record(
                            &ui,
                            &ledger,
                            &current,
                            idx,
                            entry(&ui, &row, query, text),
                        ) {
                            ui.set_status_text("词典查询成功，历史记录保存失败".into());
                        }
                    }
                    Err(message) => profiles::display(&ui, idx, message.into(), false, false),
                }
                profiles::set_elapsed(&ui, idx, &format!("{} ms", elapsed.as_millis()));
            });
        });
    });
}

#[cfg(test)]
mod tests {
    use super::*;
    fn fixture(name: &str) -> PathBuf {
        Path::new(env!("CARGO_MANIFEST_DIR"))
            .join("src/mdx")
            .join(name)
    }
    #[test]
    fn mdd_sound_and_mdx_v1_lzo_blocks() {
        // LZO1X blocks encoded with the original MDict.Csharp compressor.
        let path = fixture("sound.mdx");
        let mut cache = Cache::default();
        let (text, images, sounds) = cache.lookup(&path, "APPLE", &[]).unwrap();
        assert_eq!(text, "Listen\nApple fruit");
        assert!(images.is_empty());
        assert_eq!(sounds, [r"\voice\apple.wav"]);
        let data = resources::recording(&mut cache, &path, &[], &sounds[0]).unwrap();
        assert_eq!(&data[..4], b"RIFF");
        assert_eq!(data.len(), 4844);
        assert!(resources::recording(&mut cache, &path, &[], r"\absent.wav").is_err());
    }
    #[test]
    fn illustrations_follow_redirects_but_are_optional() {
        let mut cache = Cache::default();
        let path = fixture("fruit.mdx");
        let (text, images, _) = cache.lookup(&path, "alias", &[]).unwrap();
        assert_eq!(images.len(), 1);
        let (plain, missing, _) = cache
            .lookup(&path, "alias", &[fixture("absent.mdd")])
            .unwrap();
        assert_eq!(plain, text);
        assert!(missing.is_empty());
        let (_, explicit, _) = cache
            .lookup(&fixture("split.mdx"), "Apple", &[fixture("fruit.mdd")])
            .unwrap();
        assert_eq!(explicit.len(), 1);
    }
    #[test]
    fn reads_plain_and_zlib_records_across_block_boundaries() {
        let mut cache = Cache::default();
        for name in ["fruit.mdx", "split.mdx"] {
            let path = fixture(name);
            for word in ["Apple", "aPPle", "alias"] {
                assert_eq!(cache.query(&path, word).unwrap(), "苹果 & pear\nfruit!");
            }
            assert_eq!(cache.query(&path, "banana").unwrap(), "banana fruit");
            assert_eq!(cache.query(&path, "中文").unwrap(), "汉语");
            assert!(cache.query(&path, "loop").unwrap_err().contains("循环"));
            assert!(cache.query(&path, "absent").is_err());
        }
    }
    #[test]
    fn rejects_corrupt_blocks_and_changed_files() {
        let mut cache = Cache::default();
        let path = std::env::temp_dir().join(format!("mdx-{}.mdx", std::process::id()));
        let mut buf = include_bytes!("fruit.mdx").to_vec();
        std::fs::write(&path, &buf).unwrap();
        assert_eq!(cache.query(&path, "中文").unwrap(), "汉语");
        *buf.last_mut().unwrap() ^= 1;
        std::fs::write(&path, &buf).unwrap();
        assert!(cache.query(&path, "中文").is_err());
        for size in [0, 4, 33, buf.len() - 1] {
            std::fs::write(&path, &buf[..size]).unwrap();
            assert!(cache.query(&path, "Apple").is_err());
        }
        std::fs::remove_file(&path).unwrap();
    }
    #[test]
    fn stable_service_names() {
        assert_eq!(
            service_id(" Test- 名 123! ", "abc"),
            "mdx::test-123-ba7816bf"
        );
        assert_eq!(service_id("中文", "abc"), "mdx::dictionary-ba7816bf");
    }
}
