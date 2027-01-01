//! Domain glossary post-processing ported from DomainGlossaryProcessor.cs.
//! Terms are applied once, longest first, against the original text; text just
//! inserted by a replacement is never rewritten by a shorter rule.

use regex::Regex;
use std::sync::LazyLock;

/// Parses `source => target`, `source = target`, or `source → target` lines.
/// Blank lines and `#` / `//` comments are ignored; the last duplicate wins.
pub fn parse_terms(input: &str) -> Vec<(String, String)> {
    let mut terms: Vec<(String, String)> = Vec::new();
    for line in input.lines().map(str::trim).filter(|line| !line.is_empty()) {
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
        if let Some(existing) = terms
            .iter_mut()
            .find(|(key, _)| key.eq_ignore_ascii_case(source))
        {
            existing.1 = target.to_owned();
        } else {
            terms.push((source.to_owned(), target.to_owned()));
        }
    }
    terms.sort_by(|a, b| b.0.len().cmp(&a.0.len()));
    terms
}

static INLINE_CODE: LazyLock<Regex> =
    LazyLock::new(|| Regex::new(r"`[^`\r\n]+`").expect("static regex"));
static URL: LazyLock<Regex> =
    LazyLock::new(|| Regex::new(r"(?i)https?://|www\.").expect("static regex"));
static EMAIL: LazyLock<Regex> = LazyLock::new(|| {
    Regex::new(r"[A-Za-z0-9._%+\-]+@[A-Za-z0-9.\-]+\.[A-Za-z]{2,}").expect("static regex")
});
static MATH: LazyLock<Regex> = LazyLock::new(|| {
    Regex::new(r"\$\$(?:\\.|[^$\\])+\$\$|\$(?:\\.|[^$\\])+\$").expect("static regex")
});
static LATEX: LazyLock<Regex> =
    LazyLock::new(|| Regex::new(r"(?s)\\\(.+?\\\)|\\\[.+?\\\]").expect("static regex"));
static LINK_DEST: LazyLock<Regex> =
    LazyLock::new(|| Regex::new(r"\]\(([^)\s]+)(?:\s+[^)]*)?\)").expect("static regex"));

/// Replaces glossary terms while preserving code, URLs, link destinations,
/// emails, prose-like inline LaTeX and formula-like dollar spans.
pub fn replace_terms(text: &str, terms: &[(String, String)]) -> String {
    if terms.is_empty() || text.is_empty() {
        return text.to_owned();
    }
    let ranges = protected_ranges(text);
    let mut output = String::with_capacity(text.len());
    let mut cursor = 0;
    for (start, end) in ranges {
        if start > cursor {
            replace_unprotected(&text[cursor..start], terms, &mut output);
        }
        output.push_str(&text[start..end]);
        cursor = end;
    }
    if cursor < text.len() {
        replace_unprotected(&text[cursor..], terms, &mut output);
    }
    output
}

fn protected_ranges(text: &str) -> Vec<(usize, usize)> {
    let mut ranges: Vec<(usize, usize)> = Vec::new();
    // Fenced code: from an opening run of 3+ backticks or tildes through its closing run.
    let mut fence: Option<(char, usize)> = None;
    let mut offset = 0;
    for line in text.split_inclusive('\n') {
        let trimmed = line.trim_start();
        if let Some((ch, start)) = fence {
            if trimmed.starts_with(&ch.to_string().repeat(3)) {
                ranges.push((start, offset + line.trim_end_matches(['\r', '\n']).len()));
                fence = None;
            }
        } else if trimmed.starts_with("```") || trimmed.starts_with("~~~") {
            fence = Some((
                trimmed.chars().next().unwrap(),
                offset + line.len() - trimmed.len(),
            ));
        }
        offset += line.len();
    }
    for regex in [&*INLINE_CODE, &*LATEX, &*EMAIL] {
        for found in regex.find_iter(text) {
            ranges.push((found.start(), found.end()));
        }
    }
    for found in MATH.find_iter(text) {
        if is_formula_like(&text[found.start()..found.end()]) {
            ranges.push((found.start(), found.end()));
        }
    }
    for captures in LINK_DEST.captures_iter(text) {
        if let Some(destination) = captures.get(1) {
            ranges.push((destination.start(), destination.end()));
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

fn replace_unprotected(text: &str, terms: &[(String, String)], output: &mut String) {
    let mut index = 0;
    'position: while index < text.len() {
        for (source, target) in terms {
            if source.is_empty() {
                continue;
            }
            let Some(candidate) = text[index..].get(..source.len()) else {
                continue;
            };
            let matches = if source.is_ascii() {
                candidate.eq_ignore_ascii_case(source)
            } else {
                candidate == source
            };
            if matches && (!source.is_ascii() || word_boundaries(text, index, index + source.len()))
            {
                output.push_str(target);
                index += source.len();
                continue 'position;
            }
        }
        let ch = text[index..].chars().next().expect("valid char boundary");
        output.push(ch);
        index += ch.len_utf8();
    }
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
    fn preserves_fenced_code_blocks() {
        let input = "GPU\n```\nGPU code\n```\nGPU";
        assert_eq!(
            replace_terms(input, &terms("GPU => 图形处理器")),
            "图形处理器\n```\nGPU code\n```\n图形处理器"
        );
    }
}
