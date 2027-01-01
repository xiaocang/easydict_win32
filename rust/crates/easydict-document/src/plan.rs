use super::Format;
use pulldown_cmark::{Event, LinkType, Options, Parser, Tag, TagEnd};
use regex::Regex;
use std::{
    collections::HashMap,
    ops::Range,
    sync::{
        LazyLock,
        atomic::{AtomicBool, Ordering},
    },
};
use unicode_segmentation::UnicodeSegmentation;

#[derive(Clone, Copy, Debug)]
pub struct Progress {
    pub done: usize,
    pub total: usize,
    pub failed: usize,
}

#[derive(Debug)]
pub struct Report {
    pub text: String,
    pub progress: Progress,
    pub first_error: Option<String>,
}

const LIMIT: usize = 1400;
static PROTECTED: LazyLock<Regex> = LazyLock::new(|| {
    Regex::new(
    r"(?s)\$\$.*?\$\$|\$[^$\n]+\$|\\\(.*?\\\)|\\\[.*?\\\]|https?://[^\s<>]+|[\w.+-]+@[\w.-]+\.\w+|(?m:^[ \t]*[\w.]+\s*=\s*[\w.+*/^()√-]+[ \t]*\r?$)"
).unwrap()
});
static PARAGRAPH: LazyLock<Regex> = LazyLock::new(|| Regex::new(r"\r?\n[ \t]*\r?\n").unwrap());

fn pieces(source: &str, format: Format) -> Vec<Range<usize>> {
    let mut ranges = Vec::new();
    if format == Format::Markdown {
        let flags = Options::ENABLE_MATH
            | Options::ENABLE_TABLES
            | Options::ENABLE_FOOTNOTES
            | Options::ENABLE_TASKLISTS
            | Options::ENABLE_STRIKETHROUGH
            | Options::ENABLE_YAML_STYLE_METADATA_BLOCKS
            | Options::ENABLE_PLUSES_DELIMITED_METADATA_BLOCKS;
        let mut skip = 0;
        for (event, range) in Parser::new_ext(source, flags).into_offset_iter() {
            match event {
                Event::Start(Tag::CodeBlock(_) | Tag::MetadataBlock(_)) => skip += 1,
                Event::End(TagEnd::CodeBlock | TagEnd::MetadataBlock(_)) => skip -= 1,
                Event::Start(Tag::Link {
                    link_type: LinkType::Email | LinkType::Autolink,
                    ..
                }) => skip += 1,
                Event::End(TagEnd::Link) if skip > 0 => skip -= 1,
                Event::Text(_) if skip == 0 => ranges.push(range),
                _ => {}
            }
        }
    } else {
        ranges.push(0..source.len());
    }
    let mut result = Vec::new();
    for range in ranges {
        let text = &source[range.clone()];
        let mut cursor = 0;
        for protected in PROTECTED
            .find_iter(text)
            .map(|m| m.range())
            .chain(std::iter::once(text.len()..text.len()))
        {
            let chunk = &text[cursor..protected.start];
            let mut start = 0;
            for end in PARAGRAPH
                .find_iter(chunk)
                .map(|m| m.range())
                .chain(std::iter::once(chunk.len()..chunk.len()))
            {
                split(
                    &chunk[start..end.start],
                    range.start + cursor + start,
                    &mut result,
                );
                start = end.end;
            }
            cursor = protected.end;
        }
    }
    result
}

// Prefer sentence and word boundaries; never cut a grapheme in half.
fn split(mut text: &str, mut offset: usize, out: &mut Vec<Range<usize>>) {
    while !text.is_empty() {
        let mut boundary = 0;
        let mut end = text.len();
        for (i, (byte, g)) in text.grapheme_indices(true).enumerate() {
            if i == LIMIT {
                end = if boundary > 0 { boundary } else { byte };
                break;
            }
            if i >= LIMIT / 2 && (g.trim().is_empty() || "。！？.!?;；".contains(g)) {
                boundary = byte + g.len();
            }
        }
        let part = &text[..end];
        let trimmed = part.trim();
        if trimmed.chars().any(char::is_alphabetic) {
            let begin = offset + part.len() - part.trim_start().len();
            out.push(begin..begin + trimmed.len());
        }
        text = &text[end..];
        offset += end;
    }
}

/// Translate each distinct span once. Original bytes fill untouched regions and
/// failed spans. Cancellation discards the draft before it can replace the UI.
pub fn translate(
    source: &str,
    format: Format,
    cancel: &AtomicBool,
    mut request: impl FnMut(&str) -> Result<String, String>,
    mut progress: impl FnMut(Progress),
) -> Option<Report> {
    let pieces = pieces(source, format);
    let mut results = HashMap::<&str, Option<String>>::new();
    for span in &pieces {
        results.insert(&source[span.clone()], None);
    }
    let mut state = Progress {
        total: results.len(),
        done: 0,
        failed: 0,
    };
    progress(state);
    let mut output = String::with_capacity(source.len());
    let mut cursor = 0;
    let mut first_error = None;
    for span in pieces {
        if cancel.load(Ordering::Acquire) {
            return None;
        }
        output.push_str(&source[cursor..span.start]);
        cursor = span.end;
        let text = &source[span];
        let slot = results.get_mut(text).unwrap();
        if slot.is_none() {
            let mut error = String::new();
            for _ in 0..=1 {
                if cancel.load(Ordering::Acquire) {
                    return None;
                }
                match request(text) {
                    Ok(value) if !value.trim().is_empty() => {
                        *slot = Some(value.trim().to_owned());
                        break;
                    }
                    Ok(_) => error = "翻译服务返回空文本".into(),
                    Err(e) => error = e,
                }
            }
            if slot.is_none() {
                state.failed += 1;
                first_error.get_or_insert(error);
                *slot = Some(text.to_owned());
            }
            state.done += 1;
            progress(state);
        }
        output.push_str(slot.as_deref().unwrap());
    }
    output.push_str(&source[cursor..]);
    (!cancel.load(Ordering::Acquire)).then_some(Report {
        text: output,
        progress: state,
        first_error,
    })
}

#[cfg(test)]
mod tests {
    use super::*;
    fn upper(input: &str, format: Format) -> Report {
        translate(
            input,
            format,
            &AtomicBool::new(false),
            |s| Ok(s.to_uppercase()),
            |_| {},
        )
        .unwrap()
    }
    #[test]
    fn keeps_markdown_structure_and_hidden_payloads() {
        let input = "---\ntitle: private\n---\n# title\n\n[link](https://example.org) *bold* §code§ $x_i$ <a@b.com>\n\n~~~rust\nlet value = 1;\n~~~";
        let input = input.replace('§', "\x60");
        assert_eq!(
            upper(&input, Format::Markdown).text,
            input
                .replace("# title", "# TITLE")
                .replace("link", "LINK")
                .replace("bold", "BOLD")
        );
    }
    #[test]
    fn preserves_formulae_numeric_data_and_newlines() {
        let s =
            "  hello $x+y$ ok\r\n\r\nhello\r\n\r\nx=y+1\r\n\r\n123.45\n\nhttps://test.example/a";
        let r = upper(s, Format::Text);
        assert_eq!(r.text, s.replace("hello", "HELLO").replace("ok", "OK"));
        assert_eq!(r.progress.total, 2);
    }
    #[test]
    fn bounds_unbroken_text_without_cutting_graphemes() {
        let input = "e\u{301}".repeat(LIMIT + 2);
        let parts = pieces(&input, Format::Text);
        assert_eq!(parts.len(), 2);
        assert_eq!(&input[parts[1].clone()], "e\u{301}e\u{301}");
    }
    #[test]
    fn reports_partial_results_and_retries_once_per_unique_span() {
        let mut calls = Vec::new();
        let r = translate(
            "a\n\nb\n\nb",
            Format::Text,
            &AtomicBool::new(false),
            |s| {
                calls.push(s.to_owned());
                if s == "b" {
                    Err("failed".into())
                } else {
                    Ok("A".into())
                }
            },
            |_| {},
        )
        .unwrap();
        assert_eq!(calls, ["a", "b", "b"]);
        assert_eq!(r.progress.failed, 1);
        assert_eq!(r.text, "A\n\nb\n\nb");
    }
    #[test]
    fn cancellation_prevents_retries_and_followup_requests() {
        let cancel = AtomicBool::new(false);
        let mut n = 0;
        assert!(
            translate(
                "a\n\nb",
                Format::Text,
                &cancel,
                |_| {
                    n += 1;
                    cancel.store(true, Ordering::Release);
                    Err("stop".into())
                },
                |_| {}
            )
            .is_none()
        );
        assert_eq!(n, 1);
    }
}
