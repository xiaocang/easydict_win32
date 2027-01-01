//! Domain glossary post-processing ported from DomainGlossaryProcessor.cs.
//! Terms are applied once, longest first, against the original text; text just
//! inserted by a replacement is never rewritten by a shorter rule.

use regex::Regex;
use std::sync::LazyLock;

/// Parses `source => target`, `source = target`, or `source → target` lines.
/// Blank lines and `#` / `//` comments are ignored; the last duplicate wins.
pub fn parse_terms(input: &str) -> Vec<(String, String)> {
    let mut terms: Vec<(String, String)> = Vec::new();
    let mut positions = std::collections::HashMap::<String, usize>::new();
    for line in input
        .split(['\r', '\n'])
        .map(str::trim)
        .filter(|line| !line.is_empty())
    {
        if line.starts_with('#') || line.starts_with("//") {
            continue;
        }
        let (separator, width) = if let Some(index) = line.find("=>") {
            (index, 2)
        } else if let Some(index) = line.find('=') {
            (index, 1)
        } else if let Some(index) = line.find('→') {
            (index, '→'.len_utf8())
        } else {
            continue;
        };
        let source = line[..separator].trim();
        let target = line[separator + width..].trim();
        if source.is_empty() || target.is_empty() {
            continue;
        }
        let key = source.to_ascii_lowercase();
        if let Some(&index) = positions.get(&key) {
            terms[index].1 = target.to_owned();
        } else {
            positions.insert(key, terms.len());
            terms.push((source.to_owned(), target.to_owned()));
        }
    }
    terms.sort_by(|a, b| b.0.len().cmp(&a.0.len()));
    terms
}

static PLACEHOLDERS: LazyLock<Regex> = LazyLock::new(|| {
    Regex::new(r"(?im)\{v\d+\}|\[\[EQ_SOFT\]\][\s\S]*?\[\[/EQ_SOFT\]\]|^[ \t]{0,3}\[[^\]\r\n]+\]:[ \t]*(?:<[^>\r\n]*>|\S+)").expect("static regex")
});
static URL: LazyLock<Regex> =
    LazyLock::new(|| Regex::new(r"(?i)https?://|www\.").expect("static regex"));
static EMAIL: LazyLock<Regex> = LazyLock::new(|| {
    Regex::new(r"[A-Za-z0-9._%+\-]+@[\p{L}\p{N}][\p{L}\p{M}\p{N}-]*(?:[.。．｡][\p{L}\p{N}][\p{L}\p{M}\p{N}-]*)+").expect("static regex")
});
static MATH: LazyLock<Regex> = LazyLock::new(|| {
    Regex::new(r"\$\$(?:\\.|[^$\\])+\$\$|\$(?:\\.|[^$\\])+\$").expect("static regex")
});
static LATEX: LazyLock<Regex> =
    LazyLock::new(|| Regex::new(r"(?s)\\\(.+?\\\)|\\\[.+?\\\]").expect("static regex"));

/// Replaces glossary terms while preserving code, URLs, link destinations,
/// emails, prose-like inline LaTeX and formula-like dollar spans.
pub fn replace_terms(text: &str, terms: &[(String, String)]) -> String {
    Glossary::from(terms.to_vec()).replace(text)
}

#[derive(Default)]
pub struct Glossary {
    buckets: Vec<Vec<(String, String)>>,
    fingerprint: [u8; 32],
}
impl From<Vec<(String, String)>> for Glossary {
    fn from(mut terms: Vec<(String, String)>) -> Self {
        use sha2::{Digest, Sha256};
        if terms.is_empty() {
            return Self::default();
        }
        let mut hash = Sha256::new();
        let mut buckets = vec![Vec::new(); 256];
        terms.sort_by_key(|(key, _)| std::cmp::Reverse(key.len()));
        for (key, value) in terms {
            let Some(first) = key.as_bytes().first() else {
                continue;
            };
            for field in [&key, &value] {
                hash.update((field.len() as u64).to_le_bytes());
                hash.update(field.as_bytes());
            }
            buckets[first.to_ascii_lowercase() as usize].push((key, value));
        }
        Self {
            buckets,
            fingerprint: hash.finalize().into(),
        }
    }
}

impl Glossary {
    pub fn configured(enabled: bool, custom: &str) -> Self {
        if !enabled {
            return Self::default();
        }
        Self::from(parse_terms(&format!(
            "{}\n{custom}",
            include_str!("builtin.txt")
        )))
    }
    pub fn fingerprint(&self) -> &[u8; 32] {
        &self.fingerprint
    }
    pub fn is_empty(&self) -> bool {
        self.buckets.is_empty()
    }
    pub fn replace(&self, text: &str) -> String {
        if self.is_empty() || text.is_empty() {
            return text.to_owned();
        }
        let ranges = protected_ranges(text);
        let mut output = String::with_capacity(text.len());
        let mut cursor = 0;
        for (start, end) in ranges {
            if start > cursor {
                replace_unprotected(&text[cursor..start], self, &mut output);
            }
            output.push_str(&text[start..end]);
            cursor = end;
        }
        if cursor < text.len() {
            replace_unprotected(&text[cursor..], self, &mut output);
        }
        output
    }
}

fn protected_ranges(text: &str) -> Vec<(usize, usize)> {
    let mut ranges: Vec<(usize, usize)> = Vec::new();
    use pulldown_cmark::{Event, LinkType, Parser, Tag};
    // Use original byte offsets, including quote/list prefixes and CRLF.
    if text.contains(['[', '~', '`', '\t']) || text.contains("    ") {
        for (event, range) in Parser::new(text).into_offset_iter() {
            match event {
                Event::Code(_) | Event::Start(Tag::CodeBlock(_)) => {
                    ranges.push((range.start, range.end))
                }
                Event::Start(
                    Tag::Link {
                        link_type: LinkType::Inline,
                        dest_url,
                        ..
                    }
                    | Tag::Image {
                        link_type: LinkType::Inline,
                        dest_url,
                        ..
                    },
                ) => {
                    let raw = &text[range.clone()];
                    let limit = raw.rfind(dest_url.as_ref()).unwrap_or(raw.len());
                    if let Some(start) = raw[..limit].rfind("](") {
                        ranges.push((range.start + start + 2, range.end - 1));
                    }
                }
                _ => {}
            }
        }
    }
    if text.contains(['[', '{']) {
        ranges.extend(PLACEHOLDERS.find_iter(text).map(|m| (m.start(), m.end())));
    }
    if text.contains('@') {
        ranges.extend(EMAIL.find_iter(text).map(|m| (m.start(), m.end())));
    }
    for regex in [&*LATEX, &*MATH] {
        let mut cursor = 0;
        while let Some(found) = regex.find_at(text, cursor) {
            if text[..found.start()]
                .bytes()
                .rev()
                .take_while(|&b| b == b'\\')
                .count()
                % 2
                == 1
            {
                cursor = found.start() + 1;
                continue;
            }
            if !found.as_str().starts_with('$') || is_formula_like(found.as_str()) {
                ranges.push((found.start(), found.end()));
            }
            cursor = found.end();
        }
    }
    for found in URL.find_iter(text) {
        ranges.push((found.start(), url_end(text, found.start())));
    }
    ranges.sort_unstable();
    let mut merged: Vec<(usize, usize)> = Vec::new();
    for (start, end) in ranges {
        if start >= text.len() || end <= start {
            continue;
        }
        if let Some(last) = merged.last_mut() {
            if start <= last.1 {
                last.1 = last.1.max(end);
                continue;
            }
        }
        merged.push((start, end));
    }
    merged
}

fn url_end(text: &str, start: usize) -> usize {
    let end = text[start..]
        .char_indices()
        .find(|(_, ch)| ch.is_whitespace() || *ch == ')' || *ch == ']' || *ch == '>' || *ch == '<')
        .map(|(index, _)| start + index)
        .unwrap_or(text.len());
    // Do not consume sentence punctuation.
    let trimmed = text[start..end].trim_end_matches(['.', ',', ';', ':']);
    start + trimmed.len()
}

fn is_formula_like(span: &str) -> bool {
    let delimiter = if span.starts_with("$$") { 2 } else { 1 };
    let content = span[delimiter..span.len() - delimiter].trim();
    if content.is_empty() {
        return false;
    }
    content.starts_with('\\')
        || content.contains("x1")
        || content
            .chars()
            .any(|ch| matches!(ch, '\\' | '_' | '^' | '=' | '+' | '-' | '*' | '/'))
}

fn replace_unprotected(text: &str, terms: &Glossary, output: &mut String) {
    let mut index = 0;
    'position: while index < text.len() {
        let bucket = &terms.buckets[text.as_bytes()[index].to_ascii_lowercase() as usize];
        for (source, target) in bucket {
            let rest = &text[index..];
            let end = if source.is_ascii() {
                let Some(len) = match_ascii(rest, source) else {
                    continue;
                };
                if !word_boundaries(text, index, index + len) {
                    continue;
                }
                index + len
            } else if rest.starts_with(source) {
                index + source.len()
            } else {
                continue;
            };
            output.push_str(target);
            index = end;
            continue 'position;
        }
        let ch = text[index..].chars().next().expect("valid char boundary");
        output.push(ch);
        index += ch.len_utf8();
    }
}

// OCR may split phrases over lines or insert several spaces.
fn match_ascii(text: &str, source: &str) -> Option<usize> {
    let mut remaining = text;
    for word in source.split(' ').filter(|word| !word.is_empty()) {
        if remaining.len() != text.len() {
            let next = remaining.trim_start();
            if next.len() == remaining.len() {
                return None;
            }
            remaining = next;
        }
        if !remaining.get(..word.len())?.eq_ignore_ascii_case(word) {
            return None;
        }
        remaining = &remaining[word.len()..];
    }
    (remaining.len() < text.len()).then_some(text.len() - remaining.len())
}

fn word_boundaries(text: &str, start: usize, end: usize) -> bool {
    let is_word = |byte: u8| byte.is_ascii_alphanumeric() || byte == b'_';
    let before_ok = text[..start]
        .as_bytes()
        .last()
        .is_none_or(|byte| !is_word(*byte));
    let after_ok = text[end..]
        .as_bytes()
        .first()
        .is_none_or(|byte| !is_word(*byte));
    before_ok && after_ok
}

#[cfg(test)]
mod tests {
    use super::*;

    fn terms(input: &str) -> Vec<(String, String)> {
        parse_terms(input)
    }

    #[test]
    fn mixed_width_terms_skip_incomplete_utf8_and_empty_keys() {
        let mut rules = terms("World => Planet\n你好 => Hello\nabcde => other");
        rules.push(Default::default());
        assert_eq!(
            replace_terms("你好世界🌐WORLD你好 café", &rules),
            "Hello世界🌐PlanetHello café"
        );
    }

    #[test]
    fn builtin_overrides_spacing_and_protected_tokens() {
        let g = Glossary::configured(true, "accuracy = 正确率\nv1 = 错误");
        assert_eq!(
            g.replace("Computer\n VISION与Open-Vocabulary\t detection accuracy"),
            "计算机视觉与开放词汇检测 正确率"
        );
        assert_eq!(
            g.replace("accuracy2 {v1} [[EQ_SOFT]]accuracy[[/EQ_SOFT]]\n~~~\naccuracy"),
            "accuracy2 {v1} [[EQ_SOFT]]accuracy[[/EQ_SOFT]]\n~~~\naccuracy"
        );
        assert_eq!(g.replace("latency recall"), "延迟 召回率");
        assert_eq!(
            Glossary::configured(false, "A=B").replace("A latency"),
            "A latency"
        );
        assert_ne!(
            g.fingerprint(),
            Glossary::configured(true, "").fingerprint()
        );
    }

    #[test]
    fn parses_comments_separators_and_duplicates() {
        let parsed = terms(
            "# comment\n// note\nx1 => 错误\ngpu = 图形处理器\nCPU → 中央处理器\nx1 = 新错误\nignored line\n=> empty\n",
        );
        assert!(parsed.contains(&("x1".into(), "新错误".into())));
        assert!(parsed.contains(&("gpu".into(), "图形处理器".into())));
        assert!(parsed.contains(&("CPU".into(), "中央处理器".into())));
        assert!(!parsed.iter().any(|(k, _)| k == "ignored line"));
    }

    #[test]
    fn matches_ascii_terms_case_insensitively_only_on_word_boundaries() {
        let result = replace_terms("GPU, gpu2 and a small gpu.", &terms("GPU => 图形处理器"));
        assert_eq!(result, "图形处理器, gpu2 and a small 图形处理器.");
    }

    #[test]
    fn longest_rule_wins_and_targets_are_not_reprocessed() {
        let result = replace_terms(
            "graphics processing unit and GPU",
            &terms("graphics processing unit => GPU\nGPU => 图形处理器"),
        );
        assert_eq!(result, "GPU and 图形处理器");
    }

    #[test]
    fn preserves_code_urls_emails_and_formulas() {
        let result = replace_terms(
            "GPU `GPU` https://GPU.example/a GPU@GPU.example $GPU + 1$ \\(GPU\\) GPU",
            &terms("GPU => 图形处理器"),
        );
        assert_eq!(
            result,
            "图形处理器 `GPU` https://GPU.example/a GPU@GPU.example $GPU + 1$ \\(GPU\\) 图形处理器"
        );
    }

    #[test]
    fn does_not_treat_currency_as_math() {
        let result = replace_terms("GPU costs $5 or $6", &terms("GPU => 图形处理器"));
        assert_eq!(result, "图形处理器 costs $5 or $6");
    }

    #[test]
    fn protects_legacy_markdown_email_and_math() {
        let g = Glossary::configured(true, "precision => 精度");
        for (source, expected) in [
            (
                "[![precision](docs/(precision))](docs/precision)",
                "[![精度](docs/(precision))](docs/precision)",
            ),
            (
                "[precision](<docs/(precision>)",
                "[精度](<docs/(precision>)",
            ),
            (
                r"[literal \](precision)](docs/precision)",
                r"[literal \](精度)](docs/precision)",
            ),
            (
                "> [a\r\n> ![precision](docs/precision)](docs/precision)",
                "> [a\r\n> ![精度](docs/precision)](docs/precision)",
            ),
            (
                "precision\n\n    precision\n\nprecision",
                "精度\n\n    precision\n\n精度",
            ),
            (
                "> ~~~\n> precision\n> ~~~\nprecision",
                "> ~~~\n> precision\n> ~~~\n精度",
            ),
            (
                "precision@例子。precision.cn precision@𠮷.中国 precision@",
                "precision@例子。precision.cn precision@𠮷.中国 精度@",
            ),
            (
                r"\$5 $precision+1$ \\(precision\\)",
                r"\$5 $precision+1$ \\(精度\\)",
            ),
        ] {
            assert_eq!(g.replace(source), expected, "{source}");
        }
    }

    #[test]
    fn preserves_fenced_code_blocks() {
        let input = "GPU\n```\nGPU code\n```\nGPU";
        assert_eq!(
            replace_terms(input, &terms("GPU => 图形处理器")),
            "图形处理器\n```\nGPU code\n```\n图形处理器"
        );
    }
}
