use super::*;
use serde_json::{Value, json};
use std::{
    io::{BufRead, BufReader, Read, Write},
    net::TcpListener,
    time::Duration,
};

fn request(listener: &TcpListener, reply: Option<Value>) -> Value {
    let (mut stream, _) = listener.accept().unwrap();
    stream
        .set_read_timeout(Some(Duration::from_secs(3)))
        .unwrap();
    let mut reader = BufReader::new(&stream);
    let mut len = 0;
    for line in reader.by_ref().lines() {
        let line = line.unwrap().to_ascii_lowercase();
        if line.is_empty() {
            break;
        }
        if let Some(size) = line.strip_prefix("content-length:") {
            len = size.trim().parse().unwrap();
        }
    }
    let mut body = vec![0; len];
    reader.read_exact(&mut body).unwrap();
    let req: Value = serde_json::from_slice(&body).unwrap();
    assert_eq!(req["version"], 6);
    if let Some(reply) = reply {
        let bytes = reply.to_string();
        write!(stream,"HTTP/1.1 200 OK\r\nConnection: close\r\nContent-Type: application/json\r\nContent-Length: {}\r\n\r\n{}",bytes.len(),bytes).unwrap();
    }
    req
}
fn fixture() -> HistoryEntry {
    serde_json::from_value(json!({"created_at":0,"service":"test","source":"A<& {Translation}","translation":"你好\r\n世界","from":"en","to":"zh",
        "dictionary":{"uk":"a","us":"b","definitions":[{"pos":"n.","meanings":["one","two"]},{"pos":"v.","meanings":["go"]}]}})).unwrap()
}

#[test]
fn expansion_is_single_pass_and_escapes_only_dynamic_values() {
    let v = Values::new(&fixture());
    assert_eq!(
        v.expand("<b>{wOrD}</b> {phonetic} {Definition} {translation} {extra}"),
        "<b>A&lt;&amp; {Translation}</b> a b n. one; two<br>v. go 你好<br>世界 {extra}"
    );
}

#[test]
fn local_definition_is_available_in_both_anki_fields() {
    let mut e = fixture();
    e.dictionary = None;
    e.translation = "苹果 & pear\nfruit!".into();
    assert_eq!(Values::new(&e).expand("{Definition}"), "");
    e.service_id = "mdx::fruit".into();
    let v = Values::new(&e);
    assert_eq!(v.expand("{Definition}"), "苹果 &amp; pear<br>fruit!");
    assert_eq!(v.expand("{Definition}"), v.expand("{Translation}"));
}

#[test]
fn remembered_deck_and_note_type_are_a_pair() {
    let s = AppSettings {
        anki_remember_last: true,
        anki_last_deck: "A".into(),
        anki_last_model: "Custom".into(),
        anki_deck: "B".into(),
        anki_model: "Basic".into(),
        ..Default::default()
    };
    let mut templates = Templates::new();
    assert_eq!(target(&s, &templates), ("B".into(), "Basic".into()));
    templates.insert(
        "Custom".into(),
        Fields::from([("Text".into(), "{Word}".into())]),
    );
    assert_eq!(target(&s, &templates), ("A".into(), "Custom".into()));
}

#[test]
fn duplicate_or_interrupted_add_is_not_retried() {
    for bad in ["file:///test", "https://secret@host/", "not-a-url"] {
        assert!(client::endpoint(bad).is_err());
    }
    let listener = TcpListener::bind("127.0.0.1:0").unwrap();
    let api = Anki::new(&format!("http://{}", listener.local_addr().unwrap())).unwrap();
    let server = std::thread::spawn(move || {
        for reply in [
            Some(json!({"error":"duplicate private note contents","result":null})),
            None,
        ] {
            assert_eq!(request(&listener, reply)["action"], "addNote");
        }
        listener.set_nonblocking(true).unwrap();
        std::thread::sleep(Duration::from_millis(80));
        assert!(listener.accept().is_err());
    });
    let add = || {
        api.add(
            "deck",
            "model",
            &Fields::from([("Front".into(), "x".into())]),
        )
    };
    assert_eq!(add().unwrap_err(), "Anki 已有重复笔记");
    assert!(add().is_err());
    server.join().unwrap();
}

// Exercise real callbacks on the app's shared headless Slint platform.
pub fn verify(pump: impl Fn()) {
    let listener = TcpListener::bind("127.0.0.1:0").unwrap();
    let endpoint = format!("http://{}", listener.local_addr().unwrap());
    let server = std::thread::spawn(move || {
        for _ in 0..2 {
            for (action, result) in [
                ("version", json!(6)),
                ("deckNames", json!(["Default", "Other"])),
                ("modelNames", json!(["Basic"])),
                ("modelFieldNames", json!(["Front", "Back"])),
            ] {
                let req = request(&listener, Some(json!({"error":null,"result":result})));
                assert_eq!(req["action"], action);
                if action == "modelFieldNames" {
                    assert_eq!(req["params"]["modelName"], "Basic");
                }
            }
        }
        let req = request(&listener, Some(json!({"error":null,"result":12345})));
        assert_eq!(req["action"], "addNote");
        assert_eq!(
            req["params"]["note"],
            json!({"deckName":"Other","modelName":"Basic",
            "fields":{"Front":"A&lt;&amp; {Translation}","Back":"<b>你好<br>世界</b>"},"tags":[],"options":{"allowDuplicate":false}})
        );
    });
    let path = std::env::temp_dir().join(format!("anki-{}.json", uuid::Uuid::new_v4()));
    let file = Arc::new(Mutex::new(SettingsFile::defaults(&path)));
    let main = AppWindow::new().unwrap();
    let (ui, state) = dialog(main.as_weak(), file.clone()).unwrap();
    let wait = || {
        while ui.get_busy() {
            pump();
        }
    };
    ui.set_setup(true);
    ui.set_use_anki(true);
    ui.set_remember(true);
    ui.set_endpoint(endpoint.into());
    ui.invoke_connect_now();
    wait();
    assert_eq!(ui.get_fields().row_count(), 2, "{}", ui.get_status());
    let mut back = ui.get_fields().row_data(1).unwrap();
    back.value = "<b>{Translation}</b>".into();
    ui.get_fields().set_row_data(1, back);
    ui.invoke_confirm();
    assert!(main.get_anki_enabled());
    ui.set_setup(false);
    state.borrow_mut().entry = Some(Values::new(&fixture()));
    state.borrow_mut().preferred = ("Default".into(), "Basic".into());
    ui.invoke_connect_now();
    wait();
    assert_eq!(
        ui.get_fields().row_data(1).unwrap().value,
        "<b>你好<br>世界</b>"
    );
    ui.set_deck(1);
    ui.invoke_confirm();
    assert!(ui.get_sending());
    ui.invoke_confirm();
    wait();
    assert_eq!(ui.get_status(), "已添加到 Anki");
    server.join().unwrap();
    let saved = SettingsFile::load_or_default(&path).unwrap();
    assert_eq!(saved.settings().anki_last_deck, "Other");
    assert_eq!(saved.settings().anki_deck, "Default");
    assert!(!std::fs::read_to_string(&path).unwrap().contains("你好"));
    // With history off a current, completed service row is still eligible.
    let quick = TcpListener::bind("127.0.0.1:0").unwrap();
    {
        let mut locked = file.lock().unwrap();
        let s = locked.settings_mut();
        s.anki_endpoint = format!("http://{}", quick.local_addr().unwrap());
        s.anki_quick_add = true;
        s.anki_remember_last = false;
        s.history_enabled = false;
    }
    let server = std::thread::spawn(move || {
        let body = request(&quick, Some(json!({"error":null,"result":12346})));
        assert_eq!(body["action"], "addNote");
        assert_eq!(body["params"]["note"]["deckName"], "Default");
        assert_eq!(
            body["params"]["note"]["fields"]["Back"],
            "<b>你好<br>世界</b>"
        );
    });
    let entry = fixture();
    main.set_results(model(vec![ServiceRow {
        success: true,
        name: entry.service.clone().into(),
        answer: entry.translation.clone().into(),
        ..Default::default()
    }]));
    let current = Arc::new(saved::Current::default());
    current.lock().unwrap().insert(0, entry);
    install(&main, file.clone(), current);
    main.invoke_anki(1);
    assert!(main.get_status_text().contains("失效"));
    main.invoke_anki(0);
    main.invoke_anki(0);
    while file.lock().unwrap().settings().anki_last_deck != "Default" {
        pump();
    }
    server.join().unwrap();
    std::fs::remove_file(path).unwrap();
}
