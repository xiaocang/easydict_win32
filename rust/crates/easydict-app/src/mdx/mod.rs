mod reader;
use super::{AppWindow, DictionaryChoice, SettingsFile, SettingsWindow, profiles};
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
            let result = reader::open(&path)
                .and_then(|mut f| Reader::parse(&mut f))
                .map(|_| ());
            let _ = weak.upgrade_in_event_loop(move |ui| {
                ui.set_importing(false);
                if let Err(e) = result {
                    ui.set_dictionary_status(e.into());
                    return;
                }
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
                });
                ui.set_dictionaries(Rc::new(VecModel::from(items)).into());
                ui.set_dictionary_status("已检查词典，保存设置后生效。".into());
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
    fn query(&mut self, path: &Path, query: &str) -> Result<String, &'static str> {
        let (reader, mut file) = self.get(path)?;
        reader.lookup(&mut file, query)
    }
    pub(super) fn suggest(
        &mut self,
        path: &Path,
        prefix: &str,
        stop: &impl Fn() -> bool,
        visit: impl FnMut(String) -> bool,
    ) -> Result<(), &'static str> {
        let (reader, mut file) = self.get(path)?;
        reader.visit(&mut file, prefix, stop, visit)
    }
    fn get(&mut self, path: &Path) -> Result<(&Reader, std::fs::File), &'static str> {
        let mut file = reader::open(path)?;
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
        let reader = Reader::parse(&mut file)?;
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

pub(super) fn install(ui: &AppWindow, file: Arc<Mutex<SettingsFile>>) {
    let weak = ui.as_weak();
    let cache = Arc::new(Mutex::new(Cache::default()));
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
        let path = file.lock().ok().and_then(|f| {
            f.dictionary_sources()
                .find(|(id, _, _)| *id == row.dictionary_id.as_str())
                .map(|(_, _, p)| PathBuf::from(p))
        });
        let Some(path) = path else { return };
        let ticket = counter.get().wrapping_add(1);
        counter.set(ticket);
        row.dictionary_ticket = ticket;
        model.set_row_data(idx as usize, row);
        profiles::display(&ui, idx, "查询中…".into(), true, false);
        let query = ui.get_source_text().to_string();
        let cache = cache.clone();
        let weak = weak.clone();
        std::thread::spawn(move || {
            let now = Instant::now();
            let result = cache
                .lock()
                .map_err(|_| "无法读取词典缓存")
                .and_then(|mut c| c.query(&path, query.trim()));
            let elapsed = now.elapsed();
            let _ = weak.upgrade_in_event_loop(move |ui| {
                if ui.get_source_text().as_str() != query
                    || !ui
                        .get_results()
                        .row_data(idx as usize)
                        .is_some_and(|r| r.dictionary_ticket == ticket)
                {
                    return;
                }
                let ok = result.is_ok();
                profiles::display(
                    &ui,
                    idx,
                    result.unwrap_or_else(str::to_owned).into(),
                    false,
                    ok,
                );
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
