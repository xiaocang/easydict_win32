use super::Format;
use pulldown_cmark::{Event, LinkType, Options, Parser, Tag, TagEnd};
use regex::Regex;
use std::sync::{atomic::AtomicUsize, mpsc};
use std::{
    collections::HashMap,
    ops::Range,
    sync::{
        LazyLock,
        atomic::{AtomicBool, Ordering},
    },
};
use unicode_segmentation::UnicodeSegmentation;

#[derive(Clone, Copy, Debug, serde::Serialize, serde::Deserialize)]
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
    pub failed_indices: Vec<usize>,
    pub completed: Completed,
}

const LIMIT: usize = 1400;
static PROTECTED: LazyLock<Regex> = LazyLock::new(|| {
    Regex::new(
    r"(?s)\$\$.*?\$\$|\$[^$\n]+\$|\\\(.*?\\\)|\\\[.*?\\\]|https?://[^\s<>]+|[\w.+-]+@[\w.-]+\.\w+|(?m:^[ \t]*[\w.]+\s*=\s*[\w.+*/^()√-]+[ \t]*\r?$)"
).unwrap()
});
static PARAGRAPH: LazyLock<Regex> = LazyLock::new(|| Regex::new(r"\r?\n[ \t]*\r?\n").unwrap());

pub(crate) fn pieces(source: &str, format: Format) -> Vec<Range<usize>> {
    planned(source, format, &Default::default())
}
fn planned(source: &str, format: Format, protected: &crate::Protected) -> Vec<Range<usize>> {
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
        ranges = protected.gaps(source);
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

/// Successful spans from a single job, scoped to that input and language pair.
#[derive(Default, Debug, Clone)]
pub struct Completed {
    pub(crate) spans: HashMap<String, String>,
    pub protected: crate::Protected,
    pub disable_retry: bool,
}

impl IntoIterator for Completed {
    type Item = (String, String);
    type IntoIter = std::collections::hash_map::IntoIter<String, String>;
    fn into_iter(self) -> Self::IntoIter {
        self.spans.into_iter()
    }
}
impl FromIterator<(String, String)> for Completed {
    fn from_iter<I: IntoIterator<Item = (String, String)>>(items: I) -> Self {
        Self {
            spans: items.into_iter().collect(),
            ..Default::default()
        }
    }
}
impl Completed {
    pub fn for_import(origin: Option<&crate::pdf::Origin>) -> Self {
        let mut result = Self::default();
        if let Some(origin) = origin {
            result.protected = origin.protected.clone()
        }
        result
    }
    /// Rebuild a draft locally; missing spans retain their original text.
    pub fn preview(&self, source: &str, format: Format) -> (String, usize) {
        let spans = planned(source, format, &self.protected);
        let remaining = spans
            .iter()
            .map(|r| &source[r.clone()])
            .filter(|s| !self.spans.contains_key(*s))
            .collect::<std::collections::HashSet<_>>()
            .len();
        (self.assemble(source, spans), remaining)
    }

    /// Pair blocks by source offsets, not by line numbers in the provider reply.
    pub fn interleaved(&self, source: &str, format: Format, markdown: bool) -> String {
        use std::fmt::Write;
        let spans = planned(source, format, &self.protected);
        let mut out = String::new();
        let mut start = 0;
        let mut cursor = 0;
        let mut translated = String::new();
        let mut block = |end: usize, translated: &str, start: usize| {
            let original = source[start..end].trim();
            if original.is_empty() {
                return;
            }
            if !out.is_empty() {
                out.push_str("\n\n---\n\n")
            }
            if markdown {
                for line in original.lines() {
                    let _ = writeln!(out, "> {line}");
                }
            } else {
                let _ = writeln!(out, "{original}");
            }
            out.push('\n');
            out.push_str(translated.trim());
        };
        for span in spans {
            let gap = &source[cursor..span.start];
            if cursor > start
                && let Some(separator) = PARAGRAPH.find(gap)
            {
                let end = cursor + separator.start();
                translated.push_str(&source[cursor..end]);
                block(end, &translated, start);
                translated.clear();
                cursor += separator.end();
                start = cursor;
            }
            translated.push_str(&source[cursor..span.start]);
            cursor = span.end;
            let part = &source[span];
            translated.push_str(self.spans.get(part).map(String::as_str).unwrap_or(part));
        }
        translated.push_str(&source[cursor..]);
        block(source.len(), &translated, start);
        out
    }

    fn assemble(&self, source: &str, pieces: Vec<Range<usize>>) -> String {
        let mut output = String::with_capacity(source.len());
        let mut cursor = 0;
        for span in pieces {
            output.push_str(&source[cursor..span.start]);
            cursor = span.end;
            let text = &source[span];
            output.push_str(self.spans.get(text).map(String::as_str).unwrap_or(text));
        }
        output.push_str(&source[cursor..]);

        output
    }
}

/// Requests can finish in any order. Only the coordinator updates progress,
/// records results, and restores the source order after the workers join.
pub fn translate(
    source: &str,
    format: Format,
    cancel: &AtomicBool,
    concurrency: usize,
    mut completed: Completed,
    request: impl Fn(&str) -> Result<String, String> + Sync,
    mut progress: impl FnMut(Progress, Option<(&str, &str)>),
) -> Option<Report> {
    if cancel.load(Ordering::Acquire) {
        return None;
    }
    let retries = usize::from(!completed.disable_retry);
    let pieces = planned(source, format, &completed.protected);
    let mut unique = std::collections::HashSet::new();
    let pending: Vec<_> = pieces
        .iter()
        .map(|span| &source[span.clone()])
        .filter(|text| unique.insert(*text) && !completed.spans.contains_key(*text))
        .collect();
    let mut state = Progress {
        total: unique.len(),
        done: unique.len() - pending.len(),
        failed: 0,
    };
    progress(state, None);
    let mut first_error = None;
    let mut failed_indices = Vec::new();
    let cursor = AtomicUsize::new(0);
    std::thread::scope(|scope| {
        let (tx, rx) = mpsc::channel();
        for _ in 0..concurrency.clamp(1, 16).min(pending.len()) {
            let tx = tx.clone();
            let (pending, cursor, request) = (&pending, &cursor, &request);
            scope.spawn(move || {
                while !cancel.load(Ordering::Acquire) {
                    let index = cursor.fetch_add(1, Ordering::Relaxed);
                    let Some(&text) = pending.get(index) else {
                        break;
                    };
                    let mut result = Err("翻译服务返回空文本".to_string());
                    for _ in 0..=retries {
                        if cancel.load(Ordering::Acquire) {
                            return;
                        }
                        result =
                            match std::panic::catch_unwind(std::panic::AssertUnwindSafe(|| {
                                request(text)
                            })) {
                                Ok(Ok(value)) if !value.trim().is_empty() => {
                                    Ok(value.trim().to_owned())
                                }
                                Ok(Ok(_)) => Err("翻译服务返回空文本".into()),
                                Ok(Err(error)) => Err(error),
                                Err(_) => Err("翻译线程异常".into()),
                            };
                        if result.is_ok() {
                            break;
                        }
                    }
                    if tx.send((index, text, result)).is_err() {
                        return;
                    }
                }
            });
        }
        drop(tx);
        for (index, text, result) in rx {
            let saved = match result {
                Ok(value) => {
                    let stored = completed.spans.entry(text.to_owned()).or_insert(value);
                    Some((text, stored.as_str()))
                }
                Err(error) => {
                    failed_indices.push(index + 1);
                    state.failed += 1;
                    first_error.get_or_insert(error);
                    None
                }
            };
            state.done += 1;
            progress(state, saved);
        }
    });
    if cancel.load(Ordering::Acquire) {
        return None;
    }
    let output = completed.assemble(source, pieces);
    failed_indices.sort_unstable();
    Some(Report {
        failed_indices,
        text: output,
        progress: state,
        first_error,
        completed,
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
            1,
            Completed::default(),
            |s| Ok(s.to_uppercase()),
            |_, _| {},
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
        let calls = std::sync::Mutex::new(Vec::new());
        let r = translate(
            "a\n\nb\n\nb",
            Format::Text,
            &AtomicBool::new(false),
            1,
            Completed::default(),
            |s| {
                calls.lock().unwrap().push(s.to_owned());
                if s == "b" {
                    Err("failed".into())
                } else {
                    Ok("A".into())
                }
            },
            |_, _| {},
        )
        .unwrap();
        assert_eq!(calls.into_inner().unwrap(), ["a", "b", "b"]);
        assert_eq!(r.progress.failed, 1);
        assert_eq!(r.text, "A\n\nb\n\nb");
    }
    #[test]
    fn parallel_work_reassembles_in_order_and_retries_only_failed_spans() {
        let source = "one\n\ntwo\n\none\n\nthree";
        let stop = AtomicBool::new(false);
        let (signal, wait) = mpsc::channel();
        let wait = std::sync::Mutex::new(wait);
        let mut steps = Vec::new();
        let first = translate(
            source,
            Format::Text,
            &stop,
            2,
            Completed::default(),
            |s| match s {
                "one" => {
                    wait.lock()
                        .unwrap()
                        .recv_timeout(std::time::Duration::from_secs(3))
                        .unwrap();
                    Ok("1".into())
                }
                "two" => {
                    signal.send(()).unwrap();
                    Ok("2".into())
                }
                _ => Err("offline".into()),
            },
            |p, _| steps.push(p.done),
        )
        .unwrap();
        assert_eq!(steps, [0, 1, 2, 3]);
        assert_eq!(first.text, "1\n\n2\n\n1\n\nthree");
        let second = translate(
            source,
            Format::Text,
            &stop,
            4,
            first.completed,
            |s| {
                assert_eq!(s, "three");
                Ok("3".into())
            },
            |p, _| assert!(p.done >= 2),
        )
        .unwrap();
        assert_eq!(second.text, "1\n\n2\n\n1\n\n3");
        assert_eq!(second.progress.failed, 0);
    }
    #[test]
    fn cancellation_prevents_retries_and_followup_requests() {
        let cancel = AtomicBool::new(false);
        let n = AtomicUsize::new(0);
        assert!(
            translate(
                "a\n\nb",
                Format::Text,
                &cancel,
                1,
                Completed::default(),
                |_| {
                    n.fetch_add(1, Ordering::Relaxed);
                    cancel.store(true, Ordering::Release);
                    Err("stop".into())
                },
                |_, _| {}
            )
            .is_none()
        );
        assert_eq!(n.load(Ordering::Relaxed), 1);
    }
}
