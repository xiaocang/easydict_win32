//! Read the structured fields in WinUI saved_results.payload_json.
//! Ignore raw HTML, audio links and other provider-specific payloads.
use easydict_core::dictionary::{Definition, Dictionary};
use serde_json::Value;
use std::sync::Arc;

#[derive(Default)]
pub(super) struct Payload {
    pub explanation: Option<String>,
    pub dictionary: Option<Arc<Dictionary>>,
}

fn field<'a>(value: &'a Value, key: &str) -> &'a Value {
    value
        .get(key)
        .or_else(|| {
            value
                .as_object()?
                .iter()
                .find(|(k, _)| k.eq_ignore_ascii_case(key))
                .map(|(_, v)| v)
        })
        .unwrap_or(&Value::Null)
}
fn text<'a>(value: &'a Value, key: &str) -> &'a str {
    field(value, key).as_str().unwrap_or_default().trim()
}
fn items<'a>(value: &'a Value, key: &str) -> impl Iterator<Item = &'a Value> {
    field(value, key).as_array().into_iter().flatten()
}
fn strings(value: &Value, key: &str) -> Vec<String> {
    items(value, key)
        .filter_map(Value::as_str)
        .map(str::trim)
        .filter(|s| !s.is_empty())
        .map(str::to_owned)
        .collect()
}
fn definitions(word: &Value, synonyms: bool) -> Vec<Definition> {
    let (list, terms) = if synonyms {
        ("Synonyms", "Words")
    } else {
        ("Definitions", "Meanings")
    };
    items(word, list)
        .filter_map(|item| {
            let meanings = strings(item, terms);
            if meanings.is_empty() {
                return None;
            }
            let mut pos = text(item, "PartOfSpeech").to_owned();
            if synonyms {
                let meaning = text(item, "Meaning");
                if !meaning.is_empty() {
                    if !pos.is_empty() {
                        pos.push(' ')
                    }
                    pos.push_str(meaning);
                }
            }
            Some(Definition { pos, meanings })
        })
        .collect()
}

pub(super) fn decode(row: &rusqlite::Row<'_>, index: usize, grammar: bool) -> Payload {
    let Some(data) = row
        .get_ref(index)
        .ok()
        .and_then(|v| v.as_str().ok())
        .and_then(|v| serde_json::from_str(v).ok())
    else {
        return Payload::default();
    };
    parse(&data, grammar)
}
fn parse(data: &Value, grammar: bool) -> Payload {
    if grammar {
        return Payload {
            explanation: field(data, "Explanation").as_str().map(str::to_owned),
            dictionary: None,
        };
    }
    let word = field(data, "WordResult");
    let mut dict = Dictionary {
        alternatives: strings(data, "Alternatives"),
        examples: strings(word, "Examples"),
        definitions: definitions(word, false),
        synonyms: definitions(word, true),
        forms: items(word, "WordForms")
            .filter_map(|form| {
                let value = text(form, "Value");
                (!value.is_empty()).then(|| (text(form, "Name").into(), value.into()))
            })
            .collect(),
        ..Default::default()
    };
    for item in items(word, "Phonetics") {
        let value = text(item, "Text");
        if value.is_empty() {
            continue;
        }
        let slot = match text(item, "Accent").to_ascii_lowercase().as_str() {
            "uk" => &mut dict.uk,
            "us" => &mut dict.us,
            "dest" => &mut dict.target_reading,
            _ => &mut dict.source_reading,
        };
        if slot.is_empty() {
            slot.push_str(value)
        }
    }
    Payload {
        explanation: None,
        dictionary: dict.boxed().map(Arc::from),
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use serde_json::json;
    #[test]
    fn reads_winui_dictionary_and_skips_unrelated_payload() {
        let raw = json!({"RawHtml":"not stored","Alternatives":["hi",null],"WordResult":{
            "Phonetics":[{"Accent":"UK","Text":"həˈləʊ","AudioUrl":"not stored"},{"Accent":"US","Text":"həˈloʊ"},{"Accent":"src","Text":"hello"},{"Accent":"dest","Text":"ni hao"}],
            "Definitions":[{"PartOfSpeech":"int.","Meanings":["你好"]},{"Meanings":null}],
            "WordForms":[{"Name":"复数","Value":"hellos"}],
            "Synonyms":[{"PartOfSpeech":"n.","Meaning":"问候","Words":["greeting"]}],
            "Examples":["hello there",null]
        }});
        let dict = parse(&raw, false).dictionary.unwrap();
        assert_eq!(
            dict.phonetics(4),
            "英 /həˈləʊ/  美 /həˈloʊ/  原 /hello/  译 /ni hao/"
        );
        assert_eq!(dict.definitions[0].line(2), "int. 你好");
        assert_eq!(dict.forms[0].1, "hellos");
        assert_eq!(dict.synonyms[0].line(2), "n. 问候 greeting");
        assert_eq!(dict.examples, ["hello there"]);
        assert_eq!(dict.alternatives, ["hi"]);
        assert!(!serde_json::to_string(&dict).unwrap().contains("not stored"));
        assert!(parse(&raw, true).dictionary.is_none());
        assert!(
            parse(&json!({"wordResult":{"definitions":null}}), false)
                .dictionary
                .is_none()
        );
        assert_eq!(
            parse(&json!({"explanation":"why"}), true)
                .explanation
                .as_deref(),
            Some("why")
        );
    }
}
