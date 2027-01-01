//! Structured dictionary data. The plain translation remains the copy/TTS value.
use serde::{Deserialize, Serialize};

pub fn is_word_query(text: &str) -> bool {
    let text = text.trim();
    if text.is_empty()
        || text.len() > 150
        || text.contains(['\n', '\r', '.', '!', '?', '。', '！', '？'])
    {
        return false;
    }
    let (mut size, mut cjk, mut letters) = (0, 0, 0);
    for c in text.chars() {
        size += c.len_utf16();
        if size > 50 {
            return false;
        }
        if matches!(c,'\u{3400}'..='\u{4dbf}'|'\u{4e00}'..='\u{9fff}'|'\u{3040}'..='\u{30ff}'|'\u{ac00}'..='\u{d7af}')
        {
            cjk += 1;
        }
        if c.is_alphabetic() || matches!(c, '-' | '\'' | ' ') {
            letters += 1;
        }
    }
    if cjk > 0 {
        cjk <= 3 && cjk == size
    } else {
        letters * 5 >= size * 4
    }
}

#[derive(Clone, Debug, Default, PartialEq, Eq, Serialize, Deserialize)]
#[serde(default)]
pub struct Dictionary {
    pub uk: String,
    pub us: String,
    pub source_reading: String,
    pub target_reading: String,
    pub definitions: Vec<Definition>,
    pub forms: Vec<(String, String)>,
    pub synonyms: Vec<Definition>,
    pub alternatives: Vec<String>,
    pub examples: Vec<String>,
}

#[derive(Clone, Debug, PartialEq, Eq, Serialize, Deserialize)]
pub struct Definition {
    pub pos: String,
    pub meanings: Vec<String>,
}

impl Definition {
    pub fn line(&self, limit: usize) -> String {
        let meanings = self
            .meanings
            .iter()
            .map(|m| m.trim())
            .filter(|m| !m.is_empty())
            .take(limit)
            .collect::<Vec<_>>()
            .join("; ");
        if meanings.is_empty() {
            return String::new();
        }
        format!("{} {}", self.pos.trim(), meanings)
            .trim_start()
            .to_owned()
    }
}
impl Dictionary {
    pub fn boxed(self) -> Option<Box<Self>> {
        (self != Self::default()).then(|| Box::new(self))
    }
    pub fn phonetics(&self, limit: usize) -> String {
        let mut seen = Vec::new();
        let mut lines = Vec::new();
        for (label, value) in [
            ("英", &self.uk),
            ("美", &self.us),
            ("原", &self.source_reading),
            ("译", &self.target_reading),
        ] {
            let value = value.trim().trim_matches('/').trim();
            if value.is_empty() || seen.contains(&value) {
                continue;
            }
            seen.push(value);
            lines.push(format!("{label} /{value}/"));
            if lines.len() >= limit {
                break;
            }
        }
        lines.join("  ")
    }

    pub fn summary(&self) -> String {
        self.definitions
            .iter()
            .map(|d| d.line(usize::MAX))
            .filter(|s| !s.is_empty())
            .take(3)
            .collect::<Vec<_>>()
            .join("\n")
    }

    pub fn body(&self, translation: &str, compact: bool) -> String {
        let mut lines = Vec::new();
        let translated = translation.trim();
        if !translated.is_empty() && translated != self.summary() {
            lines.push(translated.to_owned());
        }
        let (rows, terms, alternates) = if compact {
            (6, 4, 3)
        } else {
            (usize::MAX, usize::MAX, usize::MAX)
        };
        lines.extend(
            self.definitions
                .iter()
                .map(|d| d.line(terms))
                .filter(|s| !s.is_empty())
                .take(rows),
        );
        let mut extra = Vec::new();
        for text in &self.alternatives {
            let text = text.trim();
            if !text.is_empty() && text != translated && !extra.contains(&text) {
                extra.push(text);
            }
            if extra.len() >= alternates {
                break;
            }
        }
        if !extra.is_empty() {
            lines.push(extra.join("; "));
        }
        if !compact {
            if !self.forms.is_empty() {
                lines.push(
                    self.forms
                        .iter()
                        .map(|(form, word)| format!("{form} {word}"))
                        .collect::<Vec<_>>()
                        .join("  ·  "),
                );
            }
            for syn in &self.synonyms {
                lines.push(format!("近义词  {}", syn.line(usize::MAX)));
            }
            for example in &self.examples {
                lines.push(format!("例句  {example}"));
            }
        }
        lines.join("\n")
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn short_query_rules() {
        for word in [
            "hello",
            "it's",
            "one-way",
            "  New York  ",
            "中文",
            "ひら",
            "단어",
            &"a".repeat(50),
        ] {
            assert!(is_word_query(word), "{word}");
        }
        for text in [
            "",
            "123",
            "hello!",
            "how\nare",
            "是吗？",
            "中文测试",
            "中文a",
            &"b".repeat(51),
        ] {
            assert!(!is_word_query(text), "{text}");
        }
    }
    #[test]
    fn compact_preview_deduplicates_and_limits() {
        let mut d = Dictionary {
            uk: "/test/".into(),
            us: "test".into(),
            source_reading: "tesuto".into(),
            target_reading: "测".into(),
            ..Default::default()
        };
        assert_eq!(d.phonetics(2), "英 /test/  原 /tesuto/");
        d.definitions = (0..8)
            .map(|i| Definition {
                pos: format!("{i}."),
                meanings: vec![
                    "一".into(),
                    "二".into(),
                    "三".into(),
                    "四".into(),
                    "五".into(),
                ],
            })
            .collect();
        d.alternatives = ["甲", "乙", "甲", "丙", "丁"].map(String::from).to_vec();
        let body = d.body(&d.summary(), true);
        assert_eq!(body.lines().count(), 7);
        assert!(!body.contains('五'));
        assert!(body.ends_with("甲; 乙; 丙"));
        assert!(
            d.body("translation", false)
                .contains("7. 一; 二; 三; 四; 五")
        );
    }
}
