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
            const C=require('crypto-js');
            if(C.MD5('abc').toString()!=='900150983cd24fb0d6963f7d28e17f72' ||
               C.SHA1('abc').toString()!=='a9993e364706816aba3e25717850c26c9cd0d89d' ||
               C.HmacSHA256('The quick brown fox jumps over the lazy dog','key').toString()!=='f7bc83f430538424b13298e6aa6fb143ef4d59a14946175997479dbc2d1a3cd8' ||
               C.enc.Latin1.parse('ÿ').toString()!=='ff') throw Error('hash');
            const key=C.enc.Hex.parse('2b7e151628aed2a6abf7158809cf4f3c');
            const cfg={iv:C.enc.Hex.parse('000102030405060708090a0b0c0d0e0f')};
            const pt=C.enc.Hex.parse('6bc1bee22e409f96e93d7e117393172a');
            const ct=C.AES.encrypt(pt,key,cfg);
            if(!ct.ciphertext.toString().startsWith('7649abac8119b246cee98e9b12e9197d') ||
               C.AES.decrypt(ct,key,cfg).toString()!==pt.toString()) throw Error('aes');
            if(query.text==='word' && $file.read('$sandbox/util.js').toUTF8()!=='缓存') throw Error('persist');
            const blocked=await $http.get({url:"https://example.invalid/"});
            if(!blocked.error || query.to!=='zh-Hans' || query.detectFrom!=='en') throw Error("unexpected");
            query.onStream({result:{toParagraphs:['partial']}});
            if (!$file.exists('info.json') || $file.read('../info.json') || !$file.read('util.js').toUTF8().includes('翻译')) throw Error('files');
            if (!$file.mkdir('$sandbox/cache') || !$file.exists('$sandbox/cache') ||
                !$file.write({path:'cache/test', data:$data.fromHex('00ff')}) ||
                $file.read('$sandbox/cache/test').toBase64()!=='AP8=' ||
                !$file.list('$sandbox/cache').includes('test') ||
                !$file.delete('cache/test') || $file.exists('cache/test') ||
                !$file.write({path:'util.js',data:'缓存'}) ||
                $file.read('$sandbox/util.js').toUTF8()!=='缓存' ||
                !$file.read('util.js').toUTF8().includes('翻译') ||
                $file.write({path:'$sandbox/../escape',data:'bad'})) throw Error('sandbox');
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
                instance: p.instance.clone(),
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
    assert_eq!(
        fs::read_to_string(
            fixture
                .0
                .join("plugins/bob/_sandbox/test.plugin/test/util.js")
        )
        .unwrap(),
        "缓存"
    );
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

#[test]
fn sandbox_separates_instances_and_refuses_unsafe_paths() {
    let f = Fixture::new();
    let base = f.0.join("plugins/bob");
    let package = base.join("test.plugin/1");
    let open = |id| storage::Storage::new(base.clone(), "test.plugin", id).unwrap();
    let mut a = open("first");
    for name in [
        "..",
        r"..\x",
        "/root",
        "$sandbox/../x",
        "file:stream",
        r"C:\dir\file",
        "COM1.txt",
        "$sandbox/a./x",
        "$sandbox/nul",
        "a/../../x",
    ] {
        assert!(
            a.invoke(&package, "write", name, Some("eA==")).is_none(),
            "{name}"
        );
    }
    let key = r"$sandbox\dir\file";
    assert!(a.invoke(&package, "write", key, Some("eA==")).is_some());
    assert!(a.invoke(&package, "write", key, Some("invalid")).is_none());
    assert!(
        a.invoke(
            &package,
            "write",
            key,
            Some(&"A".repeat(MAX.div_ceil(3) * 4))
        )
        .is_none()
    );
    assert_eq!(
        open("first")
            .invoke(&package, "read", "dir/file", None)
            .as_deref(),
        Some("eA==")
    );
    assert!(open("second").invoke(&package, "read", key, None).is_none());
    let dir = base.join("_sandbox/test.plugin/first");
    fs::hard_link(package.join("util.js"), dir.join("alias")).unwrap();
    assert!(a.invoke(&package, "write", "alias", Some("eA==")).is_some());
    assert!(
        fs::read_to_string(package.join("util.js"))
            .unwrap()
            .contains("翻译")
    );
    a.retire();
    assert!(!dir.exists());
}
