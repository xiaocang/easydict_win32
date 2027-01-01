//! Analyze only the spans eligible for translation, retaining document order.
use crate::{Format, plan::pieces};
use serde::{Deserialize, Serialize};
use std::{
    collections::{BTreeMap, BTreeSet},
    sync::{
        atomic::{AtomicBool, AtomicUsize, Ordering},
        mpsc,
    },
};

#[derive(Default, Debug, Serialize, Deserialize)]
#[serde(default)]
pub struct Guide {
    #[serde(skip)]
    matcher: std::sync::OnceLock<Option<aho_corasick::AhoCorasick>>,
    summary: String,
    glossary: BTreeMap<String, String>,
    preservation_hints: BTreeSet<String>,
    pub failed: usize,
}
impl Guide {
    pub fn empty(&self) -> bool {
        self.summary.is_empty() && self.glossary.is_empty() && self.preservation_hints.is_empty()
    }
    pub fn preserves(&self, part: &str) -> bool {
        self.preservation_hints.contains(part)
    }

    // Build once across all translation threads. Overlapping matches matter
    // for nested names (e.g. York and New York).
    pub fn input(&self, part: &str) -> String {
        let index = self.matcher.get_or_init(|| {
            if self.glossary.is_empty() && self.preservation_hints.is_empty() {
                return None;
            }
            aho_corasick::AhoCorasick::new(self.glossary.keys().chain(&self.preservation_hints))
                .ok()
        });
        let mut terms = BTreeMap::new();
        let mut preserve = BTreeSet::new();
        if let Some(index) = index {
            for found in index.find_overlapping_iter(part) {
                let text = &part[found.range()];
                if terms.len() < 48
                    && let Some(value) = self.glossary.get(text)
                {
                    terms.insert(text, value);
                }
                if preserve.len() < 48 && self.preserves(text) {
                    preserve.insert(text);
                }
                if terms.len() >= 48 && preserve.len() >= 48 {
                    break;
                }
            }
        }
        serde_json::json!({"source":part,"summary":self.summary,"glossary":terms,"preserve":preserve}).to_string()
    }
}

fn batches(source: &str, format: Format) -> Vec<String> {
    let mut pages = vec![];
    let mut page = String::new();
    let mut cursor = 0;
    for r in pieces(source, format) {
        let text = &source[r.clone()];
        if !page.is_empty()
            && (source[cursor..r.start].contains('\x0c') || page.len() + text.len() > 12000)
        {
            pages.push(std::mem::take(&mut page));
        }
        if !page.is_empty() {
            page.push_str("\n\n");
        }
        page.push_str(text);
        cursor = r.end;
    }
    if !page.is_empty() {
        pages.push(page);
    }
    pages
}

fn parse(text: &str, page: &str) -> Option<Guide> {
    if text.len() > 131072 {
        return None;
    }
    let raw = text.trim();
    let json = raw
        .strip_prefix("```json")
        .or_else(|| raw.strip_prefix("```"))
        .and_then(|s| s.trim().strip_suffix("```"))
        .unwrap_or(raw);
    let mut g: Guide = serde_json::from_str(json).ok()?;
    g.summary = g.summary.trim().chars().take(1000).collect();
    g.glossary.retain(|k, v| {
        !k.trim().is_empty()
            && k.len() <= 256
            && !v.trim().is_empty()
            && v.len() <= 512
            && page.contains(k.as_str())
    });
    g.preservation_hints
        .retain(|h| h.len() <= 512 && h.trim().chars().count() >= 3 && page.contains(h.as_str()));
    (!g.empty()).then_some(g)
}

pub fn extract(
    source: &str,
    format: Format,
    limit: usize,
    cancel: &AtomicBool,
    ask: impl Fn(bool, &str) -> Option<String> + Sync,
    mut progress: impl FnMut(usize, usize),
) -> Guide {
    let ask = |merge, text: &str| {
        std::panic::catch_unwind(std::panic::AssertUnwindSafe(|| ask(merge, text)))
            .ok()
            .flatten()
    };
    let pages = batches(source, format);
    let mut results: Vec<Option<Guide>> = (0..pages.len()).map(|_| None).collect();
    let next = AtomicUsize::new(0);
    progress(0, pages.len());
    std::thread::scope(|scope| {
        let (tx, rx) = mpsc::channel();
        for _ in 0..limit.clamp(1, 16).min(pages.len()) {
            let (tx, pages, next, ask) = (tx.clone(), &pages, &next, &ask);
            scope.spawn(move || {
                while !cancel.load(Ordering::Acquire) {
                    let i = next.fetch_add(1, Ordering::Relaxed);
                    let Some(page) = pages.get(i) else { break };
                    let result = ask(false, page).and_then(|s| parse(&s, page));
                    if tx.send((i, result)).is_err() {
                        break;
                    }
                }
            });
        }
        drop(tx);
        for (i, (idx, result)) in rx.into_iter().enumerate() {
            results[idx] = result;
            progress(i + 1, pages.len());
        }
    });
    let mut guide = Guide::default();
    let mut votes = BTreeMap::<String, BTreeMap<String, (usize, std::cmp::Reverse<usize>)>>::new();
    let mut summaries = vec![];
    for (i, item) in results.into_iter().enumerate() {
        let Some(g) = item else {
            guide.failed += 1;
            continue;
        };
        if !g.summary.is_empty() {
            summaries.push(g.summary);
        }
        for (k, v) in g.glossary {
            votes
                .entry(k)
                .or_default()
                .entry(v)
                .or_insert((0, std::cmp::Reverse(i)))
                .0 += 1;
        }
        guide.preservation_hints.extend(g.preservation_hints);
    }
    for (k, options) in votes {
        if let Some((v, _)) = options.into_iter().max_by_key(|(_, count)| *count) {
            guide.glossary.insert(k, v);
        }
    }
    // Bound each reduction request independently of total document length.
    while summaries.len() > 1 {
        let mut merged = vec![];
        for group in summaries.chunks(8) {
            if cancel.load(Ordering::Acquire) {
                return Guide::default();
            }
            let input = group.join("\n");
            let summary = if group.len() == 1 {
                input
            } else {
                ask(true, &input)
                    .filter(|s| !s.trim().is_empty())
                    .unwrap_or_else(|| {
                        guide.failed += 1;
                        input
                    })
            };
            merged.push(summary.trim().chars().take(1000).collect());
        }
        summaries = merged;
    }
    guide.summary = summaries.pop().unwrap_or_default();
    guide
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn votes_tie_by_page_and_partial_failure() {
        let g = extract(
            "bank code one\n\n\x0c\n\nbank code two\n\n\x0c\n\nbank three\n\n\x0c\n\nbroken",
            Format::Text,
            3,
            &AtomicBool::new(false),
            |merge, page| {
                if merge {
                    assert_eq!(page, "one\ntwo\nthree");
                    return Some("banking".into());
                }
                if page == "broken" {
                    return Some("invalid".into());
                }
                let n = page.split_whitespace().last().unwrap();
                Some(serde_json::json!({"summary":n,"glossary":{"bank":if n=="one"{"shore"}else{"institution"},"code":n,"absent":"ignore"},"preservation_hints":["one","xx","unrelated"]}).to_string())
            },
            |_, _| {},
        );
        assert_eq!(g.failed, 1);
        assert_eq!(g.summary, "banking");
        assert_eq!(g.glossary["bank"], "institution");
        assert_eq!(g.glossary["code"], "one");
        assert_eq!(g.glossary.len(), 2);
        assert_eq!(g.preservation_hints.len(), 1);
        assert!(!g.input("bank").contains("code"));
    }
    #[test]
    fn shared_index_keeps_overlapping_terms_and_ignores_absent_hints() {
        let guide=parse(r#"{"glossary":{"New York":"纽约","York":"约克","大阪":"Osaka"},"preservation_hints":["New York","other"]}"#,"New York 大阪 other").unwrap();
        let input: serde_json::Value = serde_json::from_str(&guide.input("New York")).unwrap();
        assert_eq!(input["glossary"]["York"], "约克");
        assert_eq!(input["glossary"]["New York"], "纽约");
        assert_eq!(input["preserve"], serde_json::json!(["New York"]));
        assert!(!guide.input("大阪").contains("York"));
        assert!(guide.input("大阪").contains("Osaka"));
    }

    #[test]
    fn protected_spans_and_cancellation() {
        let pages = batches(
            "# title\n\n~~~\nprivate_code\n~~~\n\n[link](https://hidden.test) and `secret`",
            Format::Markdown,
        );
        assert_eq!(pages.join(""), "title\n\nlink\n\nand");
        assert!(
            extract(
                "skip",
                Format::Text,
                4,
                &AtomicBool::new(true),
                |_, _| panic!(),
                |_, _| {}
            )
            .empty()
        );
    }
}

pub fn scope(base: &str, prompt: &str, pass: bool, format: Format) -> String {
    use sha2::{Digest, Sha256};
    let mut hash = Sha256::new();
    hash.update(base.as_bytes());
    hash.update([pass as u8, (format == Format::Markdown) as u8]);
    hash.update(prompt.as_bytes());
    use std::fmt::Write;
    let mut key = String::from("doc-context-v1:");
    for byte in hash.finalize() {
        write!(key, "{byte:02x}").unwrap();
    }
    key
}
