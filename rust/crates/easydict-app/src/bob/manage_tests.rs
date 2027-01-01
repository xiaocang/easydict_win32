use super::*;
use std::fs;
use zip::{ZipWriter, write::SimpleFileOptions};

struct Temp(PathBuf);
impl Temp {
    fn new() -> Self {
        let p = std::env::temp_dir().join(format!("ed-bob-import-{}", uuid::Uuid::new_v4()));
        fs::create_dir(&p).unwrap();
        Self(p)
    }
    fn archive(&self, version: &str, extra: &str) -> PathBuf {
        let path = self.0.join("test.bobplugin");
        let mut zip = ZipWriter::new(fs::File::create(&path).unwrap());
        let info = json!({"identifier":"org.test.demo","version":version,"name":"测试插件","category":"translate","options":[
            {"identifier":"key","textConfig":{"type":"secure"}},
            {"identifier":"style","type":"menu","menuValues":[{"title":"简洁","value":"short"},{"title":"详细","value":"long"}]},
            {"identifier":"label","defaultValue":"original"}]});
        for (p, s) in [
            ("Demo/info.json", info.to_string()),
            (
                "Demo/main.js",
                "exports.translate = (q, done)=>done({result:{toParagraphs:[$option.label]}});"
                    .into(),
            ),
            (extra, "data".into()),
        ] {
            zip.start_file(p, SimpleFileOptions::default()).unwrap();
            zip.write_all(s.as_bytes()).unwrap()
        }
        zip.finish().unwrap();
        path
    }
}
impl Drop for Temp {
    fn drop(&mut self) {
        let _ = fs::remove_dir_all(&self.0);
    }
}

#[test]
fn rejects_bad_archives_without_replacing_plugins() {
    let tmp = Temp::new();
    let root = tmp.0.join("plugins/bob");
    for name in [
        "Demo/../../escape",
        "Demo/CON.js",
        "Demo/main.JS",
        "Demo/C:/bad",
        "Demo/aux.txt",
        "Demo/dir./bad",
        "Demo/bad\\file",
        "Other/asset",
    ] {
        let path = tmp.archive("1", name);
        assert!(package::extract(&path, &root).is_err(), "{name}");
    }
    assert!(package::info(r#"{"category":"ocr","identifier":"test"}"#).is_err());
    assert!(package::info(r#"{"category":"translate","identifier":"t","options":[{"identifier":"k"},{"identifier":"k"}]}"#).is_err());
    let p = package::extract(&tmp.archive("1", "Demo/test.txt"), &root).unwrap();
    let directory = p.path.clone();
    assert_eq!(
        fs::read_to_string(directory.join("test.txt")).unwrap(),
        "data"
    );
    drop(p);
    assert!(!directory.exists());
}

pub(super) fn verify(ui: &SettingsWindow) {
    let tmp = Temp::new();
    let path = tmp.0.join("settings.json");
    let file = SettingsFile::defaults(&path);
    let root = file.bob_root().unwrap();
    let session = Shared::default();
    reset(ui, &session);
    ui.set_bob_ready(true);
    let add = |version, file: &SettingsFile| {
        let p = package::extract(&tmp.archive(version, "Demo/data.json"), &root).unwrap();
        stage(ui, &mut session.lock().unwrap(), file, p);
    };
    add("1", &file);
    let mut next = file.clone();
    assert!(apply(ui, &mut next, &session).is_err());
    let mut row = ui.get_bob_rows().row_data(0).unwrap();
    row.trusted = true;
    row.retry = true;
    let id = row.id.to_string();
    let key = format!("BobOption:{id}:key");
    for (i, mut f) in row.fields.iter().enumerate() {
        match i {
            0 => {
                assert!(f.secret);
                f.value = "protected-test-value".into()
            }
            1 => {
                assert_eq!(f.choices.row_count(), 2);
                f.choice = 1
            }
            _ => f.value = "edited".into(),
        }
        row.fields.set_row_data(i, f)
    }
    ui.get_bob_rows().set_row_data(0, row);
    assert!(apply(ui, &mut next, &session).unwrap());
    next.save().unwrap();
    commit(&session, &file, &next);
    reset(ui, &session);
    assert!(
        !fs::read_to_string(&path)
            .unwrap()
            .contains("protected-test-value")
    );
    let file = SettingsFile::load_or_default(&path).unwrap();
    assert!(file.settings().main_window_enabled_services.contains(&id));
    assert_eq!(
        file.settings().main_window_service_enabled_query[&id],
        false
    );
    let p = Plugin::load(&file, &file.bob_plugins()[0]).unwrap();
    assert_eq!(p.options(&file).unwrap()["key"], "protected-test-value");
    assert_eq!(p.options(&file).unwrap()["style"], "long");
    assert!(p.retry);
    let response = runtime::execute(
        Job {
            directory: p.directory.clone(),
            instance: p.instance.clone(),
            identifier: p.identifier.clone(),
            version: p.version.clone(),
            network: false,
            proxy: None,
            options: p.options(&file).unwrap(),
            query: json!({"text":"hello","from":"en","to":"zh-Hans"}),
        },
        |_| {},
    )
    .unwrap();
    assert_eq!(paragraphs(&response).as_deref(), Some("edited"));
    assert!(p.directory.join("main.js").exists());
    ui.set_bob_ready(true);
    let info = package::read_info(&p.directory).unwrap();
    let old = draft(&file, &file.bob_plugins()[0], Some(&info));
    assert!(old.fields.row_data(0).unwrap().value.is_empty());
    ui.set_bob_rows(list(vec![old]));
    add("2", &file);
    let mut row = ui.get_bob_rows().row_data(0).unwrap();
    assert_eq!(row.id.as_str(), id);
    assert_eq!(row.fields.row_data(2).unwrap().value.as_str(), "edited");
    row.trusted = true;
    ui.get_bob_rows().set_row_data(0, row.clone());
    let mut next = file.clone();
    assert!(apply(ui, &mut next, &session).unwrap());
    let updated = Plugin::load(&next, &next.bob_plugins()[0]).unwrap();
    assert_ne!(p.directory, updated.directory);
    assert_eq!(updated.version, "2");
    assert_eq!(
        updated.options(&next).unwrap()["key"],
        "protected-test-value"
    );
    assert!(updated.retry);
    assert!(p.directory.join("main.js").exists());
    row.removed = true;
    ui.get_bob_rows().set_row_data(0, row);
    let mut removed = file.clone();
    assert!(apply(ui, &mut removed, &session).unwrap());
    assert!(removed.bob_plugins().is_empty());
    assert!(
        !removed
            .settings()
            .main_window_enabled_services
            .contains(&id)
    );
    assert!(removed.raw_string(&key).is_none());
    reset(ui, &session);
    assert!(!updated.directory.exists());
    assert!(p.directory.exists());
    assert!(package::retire(&root, &p.directory, "wrong").is_none());
    package::retire(&root, &p.directory, &p.identifier).unwrap();
    assert!(!p.directory.exists());
}
