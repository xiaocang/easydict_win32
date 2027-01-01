use super::*;
use std::fs;
struct Fixture(PathBuf);
impl Fixture {
    fn new() -> Self {
        let root = std::env::temp_dir().join(format!("bob-fixture-{}", uuid::Uuid::new_v4()));
        let dir = root.join("plugins/bob/test.plugin/1");
        fs::create_dir_all(&dir).unwrap();
        fs::write(
            dir.join("info.json"),
            r#"{"category":"translate","name":"Demo","identifier":"test.plugin","version":"1"}"#,
        )
        .unwrap();
        fs::write(dir.join("util.js"), "exports.label = '翻译';").unwrap();
        fs::write(dir.join("main.js"),r#"
        const helper=require('./util');
        exports.translate=async function(query,completion){
            if(query.text==='wait') {setTimeout(()=>completion({}),10000);return;}
            const blocked=await $http.get({url:"https://example.invalid/"});
            if(!blocked.error || query.to!=='zh-Hans' || query.detectFrom!=='en') throw Error("unexpected");
            query.onStream({result:{toParagraphs:['partial']}});
            if (!$file.exists('info.json') || $file.read('../info.json') || !$file.read('util.js').toUTF8().includes('翻译')) throw Error('files');
            const message=$data.fromUTF8(query.text).toUTF8();
            setTimeout(()=>completion({result:{from:'en',to:'zh-Hans',
                toParagraphs:[helper.label+$option.prefix,message],
                toDict:{parts:[{part:'n.',means:['示例']}],phonetics:[{type:'us',value:'abc'}]}}}),1);
        }"#).unwrap();
        let settings = json!({"InstalledBobPlugins":[{"ServiceId":"bob:test.plugin:test","PluginIdentifier":"test.plugin","InstanceId":"test","Version":"1","DisplayName":"Demo","InstallDirectory":dir,"OptionValues":{"prefix":"!"},"SupportedLanguageCodes":["en","zh-Hans"]}]});
        fs::write(root.join("settings.json"), settings.to_string()).unwrap();
        Self(root)
    }
    fn file(&self) -> SettingsFile {
        SettingsFile::load_or_default(&self.0.join("settings.json")).unwrap()
    }
}
impl Drop for Fixture {
    fn drop(&mut self) {
        let _ = fs::remove_dir_all(&self.0);
    }
}

#[test]
fn installed_bob_options_manifest_and_callbacks() {
    let fixture = Fixture::new();
    let mut file = fixture.file();
    let mut data = file.bob_plugins()[0].clone();
    data["SecureOptionIds"] = json!(["token"]);
    file.set_raw_string(
        "BobOption:bob:test.plugin:test:token",
        credentials::protect("fixture").unwrap(),
    );
    let p = Plugin::load(&file, &data).unwrap();
    assert!(p.supports(Language::SimplifiedChinese) && !p.supports(Language::Japanese));
    assert!(!p.cache && !p.retry && !p.network);
    let options = p.options(&file).unwrap();
    assert_eq!(options["token"], "fixture");
    let events = std::rc::Rc::new(std::cell::RefCell::new(Vec::new()));
    let run = |version: &str| {
        let events = events.clone();
        runtime::execute(
            Job {
                directory: p.directory.clone(),
                identifier: p.identifier.clone(),
                version: version.into(),
                network: false,
                options: options.clone(),
                query: json!({"text":"test🐤","detectFrom":"en","to":"zh-Hans"}),
            },
            move |e| events.borrow_mut().push(e),
        )
    };
    assert!(run("2").is_none());
    let v = run("1").unwrap();
    assert!(matches!(events.borrow().as_slice(), [Event::Stream(_)]));
    let result = map(&p.label, &TranslationRequest::new("test🐤", "en", "zh"), &v).unwrap();
    assert_eq!(result.text, "翻译!\ntest🐤");
    assert_eq!(result.to, "zh");
    let d = result.dictionary.unwrap();
    assert_eq!(d.us, "abc");
    assert_eq!(d.definitions[0].meanings, ["示例"]);
    data["InstallDirectory"] = json!(fixture.0.join("plugins/bob/../escape"));
    assert!(Plugin::load(&file, &data).is_none());
    data["ServiceId"] = "google".into();
    assert!(Plugin::load(&file, &data).is_none());
}

#[test]
#[ignore = "requires EASYDICT_TEST_BINARY and a dedicated test process"]
fn isolated_bob_translation_and_cancel() {
    let fixture = Fixture::new();
    let file = fixture.file();
    crate::accounts::init(&file);
    let slot = crate::engine_index_for_service("bob:test.plugin:test").unwrap();
    assert_eq!(crate::engine_name(slot), "Demo");
    assert_eq!(crate::engine_id(slot), "bob:test.plugin:test");
    let mut translator = crate::requests::tests::test_translator();
    translator.selected_engine = slot;
    translator.keys = crate::ProviderKeys::load(&file);
    assert!(!translator.allow_cache());
    let req = |text| TranslationRequest::new(text, "en", "zh");
    let mut streamed = String::new();
    let result = translator
        .run(req("hello"), |s| streamed.push_str(s), &|| false)
        .unwrap();
    assert_eq!(result.text, "翻译!\nhello");
    assert_eq!(streamed, "partial");
    let now = Instant::now();
    let err = translator
        .translate_span(req("wait"), &|| now.elapsed() > Duration::from_millis(150))
        .unwrap_err();
    assert!(err.to_string().contains("取消"));
    assert!(now.elapsed() < Duration::from_secs(3));
    assert_eq!(
        translator
            .translate_span(req("word"), &|| false)
            .unwrap()
            .text,
        "翻译!\nword"
    );
}
