//! Offline completions for imported WinUI MDX indexes.
mod index;
use super::{AppWindow, DictionaryChoice, SettingsFile, SettingsWindow, Suggestion};
use slint::{ComponentHandle, Model, VecModel};
use std::{
    collections::HashSet,
    ops::Range,
    path::{Path, PathBuf},
    rc::Rc,
    sync::{
        Arc, Mutex,
        atomic::{AtomicU64, Ordering},
    },
    time::Duration,
};

#[derive(Clone)]
struct Dictionary {
    id: String,
    name: String,
    path: String,
}
fn configured(file: &SettingsFile, profile: i32) -> Vec<Dictionary> {
    let s = file.settings();
    if !s.enable_local_dictionary_suggestions {
        return vec![];
    }
    let services = match profile {
        1 => &s.mini_window_enabled_services,
        2 => &s.fixed_window_enabled_services,
        _ => &s.main_window_enabled_services,
    };
    services
        .iter()
        .filter(|id| id.starts_with("mdx::"))
        .filter_map(|service| {
            let (id, name, path) = file.dictionary_sources().find(|(id, _, _)| id == service)?;
            Some(Dictionary {
                id: id.into(),
                name: name.into(),
                path: path.into(),
            })
        })
        .collect()
}
pub fn populate(window: &SettingsWindow, file: &SettingsFile) {
    let s = file.settings();
    window.set_dictionary_status(Default::default());
    window.set_suggestions_enabled(s.enable_local_dictionary_suggestions);
    let items = file
        .dictionary_sources()
        .map(|(id, name, path)| {
            let selected = |list: &[String]| list.iter().any(|key| key == id);
            DictionaryChoice {
                path: path.into(),
                pending: false,
                resources: Default::default(),
                id: id.into(),
                name: name.into(),
                main: selected(&s.main_window_enabled_services),
                mini: selected(&s.mini_window_enabled_services),
                fixed: selected(&s.fixed_window_enabled_services),
            }
        })
        .collect::<Vec<_>>();
    window.set_dictionaries(Rc::new(VecModel::from(items)).into());
}
pub fn save(window: &SettingsWindow, file: &mut SettingsFile) {
    for row in window.get_dictionaries().iter().filter(|r| r.pending) {
        file.import_dictionary(
            &row.id,
            &row.name,
            &row.path,
            &row.resources
                .iter()
                .map(|p| p.to_string())
                .collect::<Vec<_>>(),
        );
    }
    let s = file.settings_mut();
    s.enable_local_dictionary_suggestions = window.get_suggestions_enabled();
    for row in window.get_dictionaries().iter() {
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
}

fn token(text: &str, caret: usize, wild: bool) -> Option<Range<usize>> {
    if text.len() > 480
        || text.encode_utf16().count() > 120
        || text.contains(['\n', '\r'])
        || !text.is_char_boundary(caret)
    {
        return None;
    }
    let is_word =
        |c: char| c.is_alphanumeric() || matches!(c, '-' | '\'') || wild && matches!(c, '*' | '?');
    let start = text[..caret]
        .rfind(char::is_whitespace)
        .map_or(0, |i| i + text[i..].chars().next().unwrap().len_utf8());
    let end = caret
        + text[caret..]
            .find(char::is_whitespace)
            .unwrap_or(text.len() - caret);
    let raw = &text[start..end];
    if !wild && raw.contains(['*', '?']) {
        return None;
    }
    let first = start + raw.find(is_word)?;
    if first > caret {
        return None;
    }
    let last = start + raw.trim_end_matches(|c| !is_word(c)).len();
    let word = &text[first..last];
    if !word.chars().all(is_word)
        || wild && (!word.contains(['*', '?']) || word.trim_matches(['*', '?']).is_empty())
    {
        return None;
    }
    Some(first..last)
}

#[derive(Default)]
struct Cache {
    native: super::mdx::Cache,
    entries: std::collections::HashMap<String, Option<(String, index::Stamp, index::Index)>>,
}
impl Cache {
    fn query(
        &mut self,
        root: &Path,
        dicts: &[Dictionary],
        query: &str,
        wild: bool,
        stop: impl Fn() -> bool,
    ) -> Vec<(String, String)> {
        let mut result = vec![];
        let mut seen = HashSet::new();
        for d in dicts {
            if stop() {
                break;
            }
            let entry = self.entries.entry(d.id.clone()).or_default();
            let words = if index::open(root, d, entry).is_some() {
                entry.as_ref().unwrap().2.find(query, wild, &stop)
            } else {
                self.entries.remove(&d.id);
                let q = index::normalize(query);
                let Some((prefix, pattern)) = index::matcher(&q, wild) else {
                    continue;
                };
                let mut words = vec![];
                let mut local = HashSet::new();
                let _ = self
                    .native
                    .suggest(Path::new(&d.path), prefix, &stop, |word| {
                        let key = index::normalize(&word);
                        if key.starts_with(prefix)
                            && pattern.as_ref().is_none_or(|p| p.is_match(&key))
                            && word.len() <= 2048
                            && !word.chars().any(char::is_control)
                            && local.insert(key)
                        {
                            words.push(word);
                        }
                        words.len() < if wild { 10 } else { 5 }
                    });
                words
            };
            for word in words {
                if seen.insert(index::normalize(&word)) {
                    result.push((word, d.name.clone()))
                }
                if result.len() == if wild { 10 } else { 5 } {
                    break;
                }
            }
            if self
                .entries
                .values()
                .flatten()
                .map(|(_, _, i)| i.size())
                .sum::<usize>()
                > 64 * 1024 * 1024
            {
                self.entries.retain(|key, _| key == &d.id);
            }
            if result.len() == if wild { 10 } else { 5 } {
                break;
            }
        }
        result
    }
}

pub fn install(ui: &AppWindow, file: Arc<Mutex<SettingsFile>>, root: PathBuf) {
    let epoch = Arc::new(AtomicU64::new(0));
    let timer = Rc::new(slint::Timer::default());
    let cache = Arc::new(Mutex::new(Cache::default()));
    let active = Rc::new(std::cell::RefCell::new(
        None::<(String, Range<usize>, usize)>,
    ));
    ui.on_dismiss_suggestions({
        let weak = ui.as_weak();
        let epoch = epoch.clone();
        let timer = timer.clone();
        let active = active.clone();
        move || {
            epoch.fetch_add(1, Ordering::Relaxed);
            timer.stop();
            active.take();
            if let Some(ui) = weak.upgrade() {
                if ui.get_suggestions().row_count() != 0 {
                    ui.set_suggestions(Default::default())
                }
                ui.set_suggestion_index(-1);
            }
        }
    });
    ui.on_accept_suggestion({
        let weak = ui.as_weak();
        let active = active.clone();
        move |i| {
            let Some(ui) = weak.upgrade() else { return };
            let Some(row) = ui.get_suggestions().row_data(i as usize) else {
                return;
            };
            let Some((mut text, range, caret)) = active.take() else {
                return;
            };
            ui.invoke_dismiss_suggestions();
            if text != ui.get_source_text().as_str() || caret != ui.get_caret() as usize {
                return;
            }
            let next = range.start + row.word.len();
            text.replace_range(range, &row.word);
            ui.invoke_invalidate_translation();
            ui.set_source_text(text.into());
            ui.invoke_position_source(next as i32);
        }
    });
    ui.on_suggest({
        let weak = ui.as_weak();
        move |wild| {
            let Some(ui) = weak.upgrade() else {
                return false;
            };
            ui.invoke_dismiss_suggestions();
            if !ui.get_suggestions_enabled() || ui.get_ocr_active() {
                return false;
            }
            let text = ui.get_source_text();
            let caret = ui.get_caret() as usize;
            let Some(range) = token(&text, caret, wild) else {
                return false;
            };
            let profile = ui.get_next_profile();
            let Ok(file) = file.lock() else { return false };
            let dicts = configured(&file, profile);
            if dicts.is_empty() {
                return false;
            }
            let query = text[range.clone()].to_owned();
            let text = text.to_string();
            let ticket = epoch.load(Ordering::Relaxed);
            let epoch = epoch.clone();
            let weak = weak.clone();
            let root = root.clone();
            let cache = cache.clone();
            let perform = move || {
                let stop = || epoch.load(Ordering::Relaxed) != ticket;
                if stop() {
                    return;
                }
                let Ok(mut cache) = cache.lock() else { return };
                let found = cache.query(&root, &dicts, &query, wild, stop);
                if stop() {
                    return;
                }
                let _ = weak.upgrade_in_event_loop(move |ui| {
                    if epoch.load(Ordering::Relaxed) != ticket
                        || !ui.get_source_focused()
                        || ui.get_caret() as usize != caret
                        || ui.get_next_profile() != profile
                        || ui.get_source_text().as_str() != text
                    {
                        return;
                    }
                    let rows = found
                        .into_iter()
                        .map(|(word, dictionary)| Suggestion {
                            word: word.into(),
                            dictionary: dictionary.into(),
                        })
                        .collect::<Vec<_>>();
                    if rows.is_empty() && wild {
                        ui.set_status_text("本地词典没有匹配项，请检查索引或修改通配符".into())
                    }
                    ui.set_suggestions(Rc::new(VecModel::from(rows)).into());
                });
            };
            active.replace(Some((ui.get_source_text().to_string(), range, caret)));
            timer.start(
                slint::TimerMode::SingleShot,
                Duration::from_millis(if wild { 0 } else { 150 }),
                {
                    let mut task = Some(perform);
                    move || {
                        if let Some(f) = task.take() {
                            std::thread::spawn(f);
                        }
                    }
                },
            );
            true
        }
    });
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn imported_profiles_and_stale_sources() {
        use std::fs;
        let root = std::env::temp_dir().join(format!(
            "lex-test-{}-{}",
            std::process::id(),
            std::time::SystemTime::now()
                .duration_since(std::time::UNIX_EPOCH)
                .unwrap()
                .as_nanos()
        ));
        let dir = root.join("mdx%3A%3Ax");
        fs::create_dir_all(&dir).unwrap();
        let path = root.join("source.mdx");
        fs::write(&path, b"mdx").unwrap();
        let settings = root.join("settings.json");
        fs::write(&settings,serde_json::json!({
            "ImportedMdxDictionaries":[{"ServiceId":"mdx::x","DisplayName":"Local","FilePath":path}],
            "EnableLocalDictionarySuggestions":true,
            "MainWindowEnabledServices":["mdx::x"]
        }).to_string()).unwrap();
        let file = SettingsFile::load_or_default(&settings).unwrap();
        let dicts = configured(&file, 0);
        assert_eq!(dicts.len(), 1);
        assert!(configured(&file, 1).is_empty());
        let time =
            chrono::DateTime::<chrono::Utc>::from(path.metadata().unwrap().modified().unwrap());
        fs::write(dir.join("manifest.json"),serde_json::json!({
            "ServiceId":"mdx::x","SourcePath":path,"SourceLength":3,"SourceLastWriteUtc":time.to_rfc3339(),
            "IndexFormatVersion":1,"NormalizationId":"nfkc-lower-invariant-v1","EntryCount":17
        }).to_string()).unwrap();
        fs::write(dir.join("index.bin"), include_bytes!("fixture.bin")).unwrap();
        let mut cache = Cache::default();
        let mut lookup = || cache.query(&root, &dicts, "app", false, || false);
        let rows = lookup();
        assert_eq!(rows.len(), 5);
        assert_eq!(rows[1], ("Apple".into(), "Local".into()));
        assert_eq!(lookup(), rows);
        fs::write(path, b"modified").unwrap();
        assert!(lookup().is_empty());
        fs::remove_dir_all(root).unwrap();
    }
    #[test]
    fn direct_mdx_without_winui_index() {
        let root = Path::new(env!("CARGO_MANIFEST_DIR")).join("src/mdx");
        let dicts = [Dictionary {
            id: "mdx::fruit".into(),
            name: "Fruit".into(),
            path: root.join("fruit.mdx").to_str().unwrap().into(),
        }];
        let mut c = Cache::default();
        assert_eq!(
            c.query(&root, &dicts, "ap", false, || false),
            [("Apple".into(), "Fruit".into())]
        );
        assert_eq!(
            c.query(&root, &dicts, "*文", true, || false),
            [("中文".into(), "Fruit".into())]
        );
    }
    #[test]
    fn token_replacement_is_utf8_safe() {
        let text = "有 (café!) and ice-cream";
        assert_eq!(&text[token(text, 8, false).unwrap()], "café");
        assert_eq!(&text[token(text, text.len(), false).unwrap()], "ice-cream");
        assert!(token(text, 1, false).is_none());
        for bad in ["a.b", "abc ", "a*b", "a\nb"] {
            assert!(token(bad, bad.len(), false).is_none())
        }
        for bad in ["***", "?*?", "apple"] {
            assert!(token(bad, bad.len(), true).is_none())
        }
        assert_eq!(token("x a?t*!", 6, true), Some(2..6));
    }
}
