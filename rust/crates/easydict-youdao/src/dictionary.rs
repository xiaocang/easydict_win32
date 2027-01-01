use super::*;
use easydict_core::dictionary::{Definition, Dictionary, is_word_query};
use easydict_http::timing::TimedSend;
use serde_json::Value;

const ENDPOINT: &str = "https://dict.youdao.com/jsonapi_s?doctype=json&jsonversion=4";

fn section(request: &TranslationRequest) -> Option<&'static str> {
    if !is_word_query(&request.text) {
        return None;
    }
    match (
        youdao_language(&request.from).as_str(),
        youdao_language(&request.to).as_str(),
    ) {
        ("auto" | "en", "zh-CHS") => Some("ec"),
        ("auto" | "zh-CHS" | "zh-CHT", "en") => Some("ce"),
        _ => None,
    }
}

impl YoudaoProvider {
    /// Interactive lookups prefer a dictionary entry. Document translations
    /// continue using the sentence API even when a span contains one word.
    pub fn lookup(&self, request: &TranslationRequest) -> Result<TranslationResult, ProviderError> {
        self.dictionary(request, ENDPOINT)
            .map_or_else(|| self.translate(request), Ok)
    }
    fn dictionary(
        &self,
        request: &TranslationRequest,
        endpoint: &str,
    ) -> Option<TranslationResult> {
        let section = section(request)?;
        let text = request.text.trim();
        let input = format!("{text}webdict");
        let t = (input.encode_utf16().count() % 10).to_string();
        let salt = md5_hex(&input);
        let sign = md5_hex(&format!(
            "web{text}{t}Mk6hqtUp33DGGtoS63tTJbMUYjRrG1Lu{salt}"
        ));
        let response = self
            .client
            .post(endpoint)
            .timeout(Duration::from_secs(3))
            .header("Referer", "https://dict.youdao.com/")
            .form(&[
                ("q", text),
                ("le", "en"),
                ("client", "web"),
                ("t", t.as_str()),
                ("sign", sign.as_str()),
                ("keyfrom", "webdict"),
            ])
            .send_timed()
            .ok()?
            .error_for_status()
            .ok()?;
        let value: Value = serde_json::from_reader(response).ok()?;
        let entry = parse(&value, section)?;
        Some(TranslationResult {
            explanation: None,
            service: "Youdao".into(),
            from: request.from.clone(),
            to: request.to.clone(),
            text: entry.summary(),
            dictionary: Some(Box::new(entry)),
        })
    }
}

fn word(section: &Value) -> &Value {
    let word = &section["word"];
    word.get(0).unwrap_or(word)
}
fn field<'a>(value: &'a Value, key: &str) -> &'a str {
    value[key].as_str().unwrap_or_default().trim()
}
fn list<'a>(value: &'a Value, key: &str) -> impl Iterator<Item = &'a Value> {
    value[key].as_array().into_iter().flatten()
}
fn parse(root: &Value, section: &str) -> Option<Dictionary> {
    let data = word(&root[section]);
    let mut entry = Dictionary::default();
    for row in list(data, "trs") {
        let mut meanings = Vec::new();
        for key in ["tran", "#text", "translation"] {
            let meaning = field(row, key);
            if !meaning.is_empty() {
                meanings.push(meaning.to_owned());
                break;
            }
        }
        if meanings.is_empty() {
            for tr in list(row, "tr") {
                for item in list(tr, "l").chain(list(&tr["l"], "i")) {
                    if let Some(text) = item.as_str().map(str::trim).filter(|s| !s.is_empty()) {
                        meanings.push(text.to_owned());
                    }
                }
            }
        }
        if !meanings.is_empty() {
            entry.definitions.push(Definition {
                pos: field(row, "pos").into(),
                meanings,
            });
        }
    }
    if entry.definitions.is_empty() {
        return None;
    }
    if section == "ec" {
        let simple = word(&root["simple"]);
        let phone = |key| {
            [simple, data]
                .into_iter()
                .map(|v| field(v, key))
                .find(|s| !s.is_empty())
                .unwrap_or_default()
                .to_owned()
        };
        entry.uk = phone("ukphone");
        entry.us = phone("usphone");
        for row in list(data, "wfs") {
            let wf = &row["wf"];
            for form in field(wf, "value")
                .split('或')
                .map(str::trim)
                .filter(|s| !s.is_empty())
            {
                entry
                    .forms
                    .push((field(wf, "name").into(), form.to_owned()));
            }
        }
        for row in list(&root["syno"], "synos") {
            let meanings: Vec<_> = list(row, "ws")
                .map(|w| w.as_str().unwrap_or_else(|| field(w, "w")).trim())
                .filter(|s| !s.is_empty())
                .map(str::to_owned)
                .collect();
            if !meanings.is_empty() {
                let pos = format!("{} {}", field(row, "pos"), field(row, "tran"));
                entry.synonyms.push(Definition {
                    pos: pos.trim().into(),
                    meanings,
                });
            }
        }
    }
    Some(entry)
}

#[cfg(test)]
mod tests {
    use super::*;
    use serde_json::json;
    #[test]
    fn variants_and_missing_fields() {
        let root = json!({
            "simple":{"word":[{"ukphone":"həˈləʊ"}]},
            "ec":{"word":{"usphone":"həˈloʊ","trs":[{},{"pos":"int.","tran":"你好"}],"wfs":[{"wf":{"name":"复数","value":"hellos 或 helloes"}}]}},
            "syno":{"synos":[{"pos":"int.","ws":["hi",{"w":"hey"},null]}]}
        });
        let entry = parse(&root, "ec").unwrap();
        assert_eq!(entry.phonetics(2), "英 /həˈləʊ/  美 /həˈloʊ/");
        assert_eq!(entry.summary(), "int. 你好");
        assert_eq!(entry.forms.len(), 2);
        assert_eq!(entry.synonyms[0].meanings, ["hi", "hey"]);
        assert!(parse(&root, "ce").is_none());
        assert!(parse(&json!({"ec":{"word":[{"usphone":"a"}]}}), "ec").is_none());
        let ce = json!({"ce":{"word":[{"trs":[{"#text":"hello"}]}]}});
        assert_eq!(parse(&ce, "ce").unwrap().summary(), "hello");
    }

    #[test]
    fn bypasses_sentences_and_other_targets() {
        for (text, to) in [("Hi!", "zh"), ("word", "fr"), ("one\ntwo", "zh")] {
            assert_eq!(section(&TranslationRequest::new(text, "auto", to)), None);
        }
        assert_eq!(
            section(&TranslationRequest::new("word", "en", "zh")),
            Some("ec")
        );
        assert_eq!(
            section(&TranslationRequest::new("单词", "zh", "en")),
            Some("ce")
        );
    }

    #[test]
    fn loopback_dictionary_form_and_result() {
        use std::{
            io::{BufRead, BufReader, Read, Write},
            net::TcpListener,
        };
        let server = TcpListener::bind("127.0.0.1:0").unwrap();
        let url = format!("http://{}/jsonapi_s", server.local_addr().unwrap());
        let handle = std::thread::spawn(move || {
            let (mut stream, _) = server.accept().unwrap();
            stream
                .set_read_timeout(Some(Duration::from_secs(3)))
                .unwrap();
            let mut reader = BufReader::new(&stream);
            let mut size = 0;
            for line in reader.by_ref().lines() {
                let line = line.unwrap();
                if line.is_empty() {
                    break;
                }
                if let Some(length) = line.to_lowercase().strip_prefix("content-length:") {
                    size = length.trim().parse().unwrap();
                }
            }
            let mut form = vec![0; size];
            reader.read_exact(&mut form).unwrap();
            let form = String::from_utf8(form).unwrap();
            assert!(form.starts_with("q=hello&le=en&client=web&t=2&sign="));
            let body =
                r#"{"ec":{"word":[{"usphone":"hello","trs":[{"pos":"int.","tran":"你好"}]}]}}"#;
            write!(
                stream,
                "HTTP/1.1 200 OK\r\nContent-Length: {}\r\nConnection: close\r\n\r\n{body}",
                body.len()
            )
            .unwrap();
        });
        let provider = YoudaoProvider {
            client: reqwest::blocking::Client::builder()
                .no_proxy()
                .build()
                .unwrap(),
            sign_key: Mutex::new(None),
        };
        let result = provider
            .dictionary(&TranslationRequest::new("hello", "auto", "zh"), &url)
            .unwrap();
        handle.join().unwrap();
        assert_eq!(result.text, "int. 你好");
        assert_eq!(result.dictionary.unwrap().us, "hello");
    }
    #[test]
    #[ignore = "requires the live Youdao dictionary"]
    fn live_dictionary() {
        let entry = YoudaoProvider::new()
            .dictionary(&TranslationRequest::new("hello", "auto", "zh"), ENDPOINT)
            .expect("dictionary unavailable");
        assert!(!entry.dictionary.unwrap().phonetics(2).is_empty());
        let chinese = YoudaoProvider::new()
            .dictionary(&TranslationRequest::new("世界", "zh", "en"), ENDPOINT)
            .expect("Chinese dictionary unavailable");
        assert!(chinese.text.to_lowercase().contains("world"));
    }
}
