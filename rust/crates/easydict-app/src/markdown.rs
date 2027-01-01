//! Render completed translation cards without modifying the provider response.
use super::{AppWindow, MarkdownBlock, ResultFormatting};
use pulldown_cmark::{Event, Options, Parser, Tag, TagEnd};
use regex::Regex;
use slint::{ComponentHandle, StyledText, VecModel};
use std::{rc::Rc, sync::LazyLock};

pub fn install(ui: &AppWindow) {
    ui.global::<ResultFormatting>()
        .on_format(|s| Rc::new(VecModel::from(format_blocks(&s))).into());
}

fn inline(s: &str) -> StyledText {
    // Never interpret provider HTML as Slint styling, or strip TeX escapes.
    if !s.contains(['<', '$'])
        && !s.contains(r"\(")
        && !s.contains(r"\[")
        && let Ok(text) = StyledText::from_markdown(s)
    {
        return text;
    }
    StyledText::from_plain_text(s)
}

fn single(cell: StyledText) -> MarkdownBlock {
    MarkdownBlock {
        cells: [cell].into(),
        ..Default::default()
    }
}

fn format_blocks(source: &str) -> Vec<MarkdownBlock> {
    // Keep ordinary prose verbatim. Bound native item creation on the UI thread.
    static MARKUP: LazyLock<Regex> = LazyLock::new(|| {
        Regex::new(
        r"(?m)^ {0,3}(?:#{1,6}\s|[>+*-]\s|[0-9]+\.\s|\|?\s*:?-+:?\s*\||~~~)|\*\*[^\n]+?\*\*|__[^\n]+?__|\x60[^\n]*\x60"
    ).unwrap()
    });
    if source.len() > 256 * 1024 || !MARKUP.is_match(source) {
        return vec![];
    }
    let mut blocks = Vec::new();
    let mut events = Parser::new_ext(source, Options::ENABLE_TABLES).into_offset_iter();
    let mut budget = 512usize;
    while let Some((event, range)) = events.next() {
        let raw = source[range].trim_end_matches(['\n', '\r']);
        let Event::Start(tag) = event else {
            if !raw.is_empty() {
                blocks.push(single(StyledText::from_plain_text(raw)));
            }
            if blocks.len() > 512 {
                return vec![];
            }
            continue;
        };
        // Start events span their complete block. Only descend for code and
        // table cells. Slint handles inline spans and nested lists itself.
        let mut depth = 1;
        let mut code = String::new();
        let mut cells = Vec::new();
        for (inner, offset) in events.by_ref() {
            match &inner {
                Event::Start(_) => depth += 1,
                Event::End(_) => depth -= 1,
                _ => {}
            }
            if depth == 0 {
                break;
            }
            if depth > 64 {
                return vec![];
            }
            match (&tag, inner) {
                (Tag::CodeBlock(_), Event::Text(t)) => code.push_str(&t),
                (Tag::Table(_), Event::Start(Tag::TableCell)) => {
                    if budget == 0 {
                        return vec![];
                    }
                    budget -= 1;
                    cells.push(inline(source[offset].trim()));
                }
                (Tag::Table(_), Event::End(TagEnd::TableHead | TagEnd::TableRow)) => {
                    blocks.push(MarkdownBlock {
                        cells: Rc::new(VecModel::from(std::mem::take(&mut cells))).into(),
                        table: true,
                        ..Default::default()
                    });
                }
                _ => {}
            }
        }
        if blocks.len() >= 512 {
            return vec![];
        }
        blocks.push(match tag {
            Tag::Table(_) => continue,
            Tag::Heading { level, .. } => {
                let title = raw.trim_start().trim_start_matches('#').trim();
                let title = title
                    .strip_suffix('#')
                    .map(|_| title.trim_end_matches('#'))
                    .filter(|s| s.ends_with(char::is_whitespace))
                    .unwrap_or(title);
                MarkdownBlock {
                    heading: level as i32,
                    ..single(inline(title.trim_end()))
                }
            }
            Tag::BlockQuote(_) => {
                let quote = raw
                    .lines()
                    .map(|s| s.trim_start().strip_prefix('>').unwrap_or(s).trim_start())
                    .collect::<Vec<_>>()
                    .join("\n");
                MarkdownBlock {
                    quote: true,
                    ..single(inline(&quote))
                }
            }
            Tag::CodeBlock(_) => MarkdownBlock {
                code: true,
                ..single(StyledText::from_plain_text(
                    code.strip_suffix('\n').unwrap_or(&code),
                ))
            },
            Tag::HtmlBlock => single(StyledText::from_plain_text(raw)),
            _ => single(inline(raw)),
        });
    }
    blocks
}

#[cfg(test)]
mod tests {
    use super::*;
    use slint::Model;
    fn text(block: &MarkdownBlock, i: usize) -> String {
        i_slint_core::styled_text::get_raw_text(&block.cells.row_data(i).unwrap()).into_owned()
    }
    #[test]
    fn ordinary_or_excessive_results_stay_plain() {
        for plain in [
            "  keep  spaces\n\n下一行",
            "C# and C++",
            "a_b_c",
            "cost $5",
            "2 * 4",
        ] {
            assert!(format_blocks(plain).is_empty());
        }
        assert!(format_blocks(&"# 段落\n".repeat(513)).is_empty());
        assert!(format_blocks(&"**abc**".repeat(40000)).is_empty());
    }
    #[test]
    fn mixed_blocks_preserve_code_and_unicode() {
        let blocks = format_blocks(
            "# C#\r\n\r\n**译文** 和 \x60Rust\x60\n\n> 引用\n\n~~~rs\n  **literal**\n~~~\n\n- one\n- two",
        );
        assert_eq!(blocks.len(), 5);
        assert_eq!(blocks[0].heading, 1);
        assert_eq!(text(&blocks[0], 0), "C#");
        assert_eq!(text(&blocks[1], 0), "译文 和 Rust");
        assert!(blocks[2].quote);
        assert_eq!(text(&blocks[2], 0), "引用");
        assert!(blocks[3].code);
        assert_eq!(text(&blocks[3], 0), "  **literal**");
        assert!(text(&blocks[4], 0).contains("two"));
    }
    #[test]
    fn pipe_cells_and_literal_untrusted_content() {
        let blocks = format_blocks(
            "| A | 中 |\n|---|---|\n| **a** | b\\|c |\n\n<script>alert(1)</script>\n\n\\(x_1\\)",
        );
        assert_eq!(blocks.len(), 4);
        assert!(blocks[0].table);
        assert_eq!(text(&blocks[0], 1), "中");
        assert_eq!(text(&blocks[1], 0), "a");
        assert_eq!(text(&blocks[1], 1), "b|c");
        assert_eq!(text(&blocks[2], 0), "<script>alert(1)</script>");
        assert_eq!(text(&blocks[3], 0), r"\(x_1\)");
    }
}
