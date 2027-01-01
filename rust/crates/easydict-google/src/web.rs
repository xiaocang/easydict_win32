//! WinUI google_web service. The nested WebApp response is distinct from
//! google's dj=1 object response and must not share its translation cache.
use super::{
    Language, ProviderError, TranslationProvider, TranslationRequest, TranslationResult,
    USER_AGENT, decode_from_translate_html, google_language, network_error, supports_language,
};
use easydict_core::dictionary::{Definition, Dictionary};
use easydict_http::timing::TimedSend;
use reqwest::{blocking::Client, redirect::Policy};
use serde_json::Value;
use std::{io::Read, time::Duration};

const ENDPOINT: &str = "https://translate.google.com/translate_a/single";
const MAX_BODY: u64 = 4 * 1024 * 1024;
pub const NAME: &str = "Google Dict";

pub struct GoogleDictionary(Client);
impl Default for GoogleDictionary {
    fn default() -> Self {
        Self(
            easydict_http::blocking()
                .timeout(Duration::from_secs(20))
                .connect_timeout(Duration::from_secs(8))
                .user_agent(USER_AGENT)
                .redirect(Policy::none())
                .build()
                .expect("static Google Dict HTTP configuration"),
        )
    }
}
impl TranslationProvider for GoogleDictionary {
    fn id(&self) -> &str {
        "google_web"
    }
    fn translate(&self, req: &TranslationRequest) -> Result<TranslationResult, ProviderError> {
        self.fetch(ENDPOINT, req)
    }
}
impl GoogleDictionary {
    fn fetch(
        &self,
        endpoint: &str,
        req: &TranslationRequest,
    ) -> Result<TranslationResult, ProviderError> {
        let word = req.text.trim();
        if word.is_empty() {
            return Err(ProviderError::Upstream("empty source text".into()));
        }
        let from = Language::from_code(&req.from);
        let to = Language::from_code(&req.to);
        if !supports_language(from)
            || !supports_language(to)
            || to == Language::Auto
            || (from == Language::Auto && !req.from.trim().eq_ignore_ascii_case("auto"))
        {
            return Err(ProviderError::UnsupportedLanguage);
        }
        let source = google_language(from.code());
        let target = google_language(to.code());
        let response = self
            .0
            .get(endpoint)
            .query(&[
                ("client", "gtx"),
                ("sl", &source),
                ("tl", &target),
                ("dt", "at"),
                ("dt", "bd"),
                ("dt", "ex"),
                ("dt", "ld"),
                ("dt", "md"),
                ("dt", "qca"),
                ("dt", "rw"),
                ("dt", "rm"),
                ("dt", "ss"),
                ("dt", "t"),
                ("ie", "UTF-8"),
                ("oe", "UTF-8"),
                ("q", word),
            ])
            .header("Accept", "*/*")
            .header("Accept-Language", "en-US,en;q=0.9")
            .send_timed()
            .map_err(|err| network_error(err.without_url()))?;
        if !response.status().is_success() {
            return Err(ProviderError::Upstream(format!(
                "{NAME} HTTP {}",
                response.status()
            )));
        }
        let mut bytes = Vec::new();
        response
            .take(MAX_BODY + 1)
            .read_to_end(&mut bytes)
            .map_err(|_| ProviderError::Network("Google Dict response interrupted".into()))?;
        if bytes.len() as u64 > MAX_BODY {
            return Err(ProviderError::Upstream(
                "Google Dict response too large".into(),
            ));
        }
        let root = serde_json::from_slice(&bytes)
            .map_err(|_| ProviderError::Upstream("invalid Google Dict JSON".into()))?;
        parse(&root, req)
    }
}

fn nonempty(value: &Value) -> Option<&str> {
    value.as_str().map(str::trim).filter(|s| !s.is_empty())
}

fn example(raw: &str) -> String {
    // Remove formatting before decoding escaped literals such as &lt;b&gt;.
    let mut out = String::new();
    let mut rest = raw;
    while let Some((head, tail)) = rest.split_once('<') {
        let Some((tag, next)) = tail.split_once('>') else {
            break;
        };
        out.push_str(head);
        if tag.trim_end_matches('/').trim().eq_ignore_ascii_case("br") {
            out.push('\n');
        }
        rest = next;
    }
    out.push_str(rest);
    decode_from_translate_html(&out)
}

fn parse(root: &Value, req: &TranslationRequest) -> Result<TranslationResult, ProviderError> {
    let invalid = || ProviderError::Upstream("Google Dict returned no translation".into());
    let sentences = root[0].as_array().ok_or_else(invalid)?;
    let text = sentences
        .iter()
        .filter_map(|s| s[0].as_str())
        .collect::<String>();
    if text.trim().is_empty() {
        return Err(invalid());
    }
    let detected = root[8]
        .as_array()
        .and_then(|codes| codes.last())
        .and_then(|last| nonempty(&last[0]))
        .or_else(|| nonempty(&root[2]))
        .unwrap_or(&req.from);
    let mut dict = Dictionary::default();
    if let Some(last) = sentences.last() {
        dict.source_reading = nonempty(&last[3]).unwrap_or_default().to_owned();
        dict.target_reading = nonempty(&last[2]).unwrap_or_default().to_owned();
    }
    for entry in root[1].as_array().into_iter().flatten() {
        let mut meanings: Vec<String> = entry[1]
            .as_array()
            .into_iter()
            .flatten()
            .filter_map(nonempty)
            .map(str::to_owned)
            .collect();
        if meanings.is_empty() {
            meanings.extend(
                entry[2]
                    .as_array()
                    .into_iter()
                    .flatten()
                    .filter_map(|v| nonempty(&v[0]))
                    .map(str::to_owned),
            );
        }
        if !meanings.is_empty() {
            dict.definitions.push(Definition {
                pos: nonempty(&entry[0]).unwrap_or_default().into(),
                meanings,
            })
        }
    }
    dict.examples = root[13][0]
        .as_array()
        .into_iter()
        .flatten()
        .filter_map(|e| nonempty(&e[0]))
        .map(example)
        .filter(|s| !s.trim().is_empty())
        .collect();
    Ok(TranslationResult {
        service: NAME.into(),
        text: text.trim().into(),
        from: detected.into(),
        to: req.to.clone(),
        dictionary: dict.boxed(),
        explanation: None,
    })
}

#[cfg(test)]
mod tests {
    use super::*;
    use serde_json::json;
    #[test]
    fn web_dictionary_preserves_variants_readings_and_examples() {
        let req = TranslationRequest::new("世界", "auto", "en");
        let mut data = json!([
            [
                ["the ", "世"],
                ["world", "界"],
                [null, null, "wɜːld", "shìjiè"]
            ],
            [
                ["noun", ["world", "earth", null]],
                ["adj", [], [["global", 1], ["worldwide"]]],
                ["empty", null]
            ],
            "zh-CN",
            null,
            null,
            null,
            null,
            null,
            [["zh"], [1], ["zh-TW"]],
            null,
            null,
            null,
            null,
            [[["<b>the</b> world &amp; &lt;friends&gt;"], ["one<br/>two"]]]
        ]);
        let result = parse(&data, &req).unwrap();
        assert_eq!(result.text, "the world");
        assert_eq!(result.from, "zh-TW");
        assert_eq!(result.to, "en");
        let dict = result.dictionary.unwrap();
        assert_eq!(dict.phonetics(2), "原 /shìjiè/  译 /wɜːld/");
        assert_eq!(dict.definitions.len(), 2);
        assert_eq!(dict.definitions[0].meanings, ["world", "earth"]);
        assert_eq!(dict.definitions[1].meanings, ["global", "worldwide"]);
        assert_eq!(dict.examples, ["the world & <friends>", "one\ntwo"]);
        data[8] = Value::Null;
        assert_eq!(parse(&data, &req).unwrap().from, "zh-CN");
        for value in [json!({}), json!([]), json!([[[null, null, "reading"]]])] {
            assert!(parse(&value, &req).is_err());
        }
    }

    #[test]
    fn web_request_keeps_repeated_fields_and_encodes_input() {
        use std::{
            io::{BufRead, BufReader, Write},
            net::TcpListener,
        };
        let listener = TcpListener::bind("127.0.0.1:0").unwrap();
        let url = format!(
            "http://{}/translate_a/single",
            listener.local_addr().unwrap()
        );
        let worker = std::thread::spawn(move || {
            let (mut stream, _) = listener.accept().unwrap();
            let mut reader = BufReader::new(&stream);
            let mut line = String::new();
            reader.read_line(&mut line).unwrap();
            let target = line.split_whitespace().nth(1).unwrap();
            let path = reqwest::Url::parse(&format!("http://localhost{target}")).unwrap();
            let pairs = path.query_pairs().collect::<Vec<_>>();
            assert_eq!(pairs.iter().filter(|(k, _)| k == "dt").count(), 10);
            for (key, value) in [
                ("sl", "auto"),
                ("tl", "zh-TW"),
                ("q", "a+b & #字"),
                ("dt", "bd"),
                ("dt", "ex"),
            ] {
                assert!(pairs.iter().any(|(k, v)| k == key && v == value));
            }
            assert!(!pairs.iter().any(|(k, _)| k == "dj"));
            for h in reader.lines() {
                if h.unwrap().is_empty() {
                    break;
                }
            }
            let body = r#"[[["你好","hello"]],null,"en"]"#;
            write!(
                stream,
                "HTTP/1.1 200 OK\r\nContent-Length: {}\r\nConnection: close\r\n\r\n{}",
                body.len(),
                body
            )
            .unwrap();
        });
        let provider = GoogleDictionary(
            Client::builder()
                .no_proxy()
                .timeout(Duration::from_secs(4))
                .build()
                .unwrap(),
        );
        assert_eq!(provider.id(), "google_web");
        let result = provider
            .fetch(&url, &TranslationRequest::new("a+b & #字", "auto", "zh-tw"))
            .unwrap();
        assert_eq!(result.text, "你好");
        assert!(result.dictionary.is_none());
        worker.join().unwrap();
        assert!(matches!(
            provider.fetch(&url, &TranslationRequest::new("abc", "en", "auto")),
            Err(ProviderError::UnsupportedLanguage)
        ));
    }
    #[test]
    #[ignore = "requires live Google Dict network access"]
    fn live_google_web() {
        let answer = GoogleDictionary::default()
            .translate(&TranslationRequest::new("world", "en", "zh"))
            .unwrap();
        assert!(!answer.text.is_empty());
        assert!(!answer.dictionary.unwrap().definitions.is_empty());
    }
}
