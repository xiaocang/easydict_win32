//! Searchable PDF output with optional source graphics. Parley does shaping, line breaking and
//! platform font fallback. Krilla embeds the subset and maps glyphs to Unicode.
mod bookmarks;
mod geometry;
mod order;
pub use order::TextLayout;
mod scans;
pub use scans::{Region, ScanMap};
mod template;
use krilla::{
    Document,
    color::rgb,
    geom::Point,
    page::PageSettings,
    paint::Fill,
    text::{Font, GlyphId, KrillaGlyph},
};
use parley::{
    Alignment, AlignmentOptions, FontContext, Layout, LayoutContext, LineHeight, OverflowWrap,
    StyleProperty,
};
use std::collections::HashMap;
pub use template::Origin;
pub(crate) use template::Template;

const WIDTH: f32 = 595.28;
const HEIGHT: f32 = 841.89;
const MARGIN: f32 = 48.;
const BODY: f32 = 11.5;
const TOP: f32 = 76.;
const STEP: f32 = 18.;
const ROWS: usize = ((HEIGHT - TOP - MARGIN) / STEP) as usize;

#[derive(Default)]
struct Typesetter {
    fonts: FontContext,
    context: LayoutContext<()>,
    embedded: HashMap<(u64, u32), Font>,
}

impl Typesetter {
    fn layout(&mut self, text: &str, size: f32) -> Layout<()> {
        self.fit_layout(text, size, WIDTH - 2. * MARGIN)
    }
    fn fit_layout(&mut self, text: &str, size: f32, width: f32) -> Layout<()> {
        let mut builder = self
            .context
            .ranged_builder(&mut self.fonts, text, 1., false);
        builder.push_default(StyleProperty::FontSize(size));
        builder.push_default(StyleProperty::LineHeight(LineHeight::Absolute(STEP)));
        builder.push_default(StyleProperty::OverflowWrap(OverflowWrap::Anywhere));
        let mut layout = builder.build(text);
        layout.break_all_lines(Some(width));
        layout.align(Alignment::Start, AlignmentOptions::default());
        layout
    }

    fn draw(
        &mut self,
        surface: &mut krilla::surface::Surface<'_>,
        line: parley::layout::Line<'_, ()>,
        text: &str,
        y: f32,
    ) -> Result<(), String> {
        self.draw_at(surface, line, text, MARGIN, y)
    }
    fn draw_at(
        &mut self,
        surface: &mut krilla::surface::Surface<'_>,
        line: parley::layout::Line<'_, ()>,
        text: &str,
        left: f32,
        y: f32,
    ) -> Result<(), String> {
        let mut x = left + line.metrics().offset;
        for run in line.runs() {
            let face = run.font();
            let key = (face.data.id(), face.index);
            let font = match self.embedded.entry(key) {
                std::collections::hash_map::Entry::Occupied(e) => e.get().clone(),
                std::collections::hash_map::Entry::Vacant(e) => {
                    let font = Font::new(face.data.as_ref().to_vec().into(), face.index)
                        .ok_or("PDF 字体加载失败")?;
                    e.insert(font).clone()
                }
            };
            let size = run.font_size();
            let mut glyphs = Vec::new();
            for cluster in run.visual_clusters() {
                let mut range = cluster.text_range();
                if cluster.is_ligature_start() {
                    let mut next = cluster.next_logical();
                    while let Some(c) = next.filter(|c| c.is_ligature_continuation()) {
                        range.end = c.text_range().end;
                        next = c.next_logical();
                    }
                }
                for glyph in cluster.glyphs() {
                    if glyph.id == 0 && !text[range.clone()].trim().is_empty() {
                        return Err(format!(
                            "缺少可显示“{}”的字体，请安装相应语言字体",
                            &text[range]
                        ));
                    }
                    glyphs.push(KrillaGlyph::new(
                        GlyphId::new(glyph.id as u32),
                        glyph.advance / size,
                        glyph.x / size,
                        glyph.y / size,
                        0.,
                        range.clone(),
                        None,
                    ));
                }
            }
            if !glyphs.is_empty() {
                surface.draw_glyphs(Point::from_xy(x, y), &glyphs, font, text, size, false);
            }
            x += run.advance();
        }
        Ok(())
    }

    fn page(
        &mut self,
        doc: &mut Document,
        heading: &str,
        text: &str,
        layout: &Layout<()>,
        start: usize,
    ) -> Result<(), String> {
        let mut page = doc.start_page_with(PageSettings::from_wh(WIDTH, HEIGHT).unwrap());
        let mut surface = page.surface();
        let header = self.layout(heading, 9.);
        surface.set_fill(Some(Fill {
            paint: rgb::Color::new(21, 94, 117).into(),
            ..Default::default()
        }));
        for line in header.lines() {
            self.draw(&mut surface, line, heading, 40.)?;
        }
        surface.set_fill(Some(Fill {
            paint: rgb::Color::new(28, 42, 52).into(),
            ..Default::default()
        }));
        for row in 0..ROWS {
            let Some(line) = layout.get(start + row) else {
                break;
            };
            self.draw(&mut surface, line, text, TOP + STEP * row as f32)?;
        }
        surface.finish();
        page.finish();
        Ok(())
    }
}

/// Form feeds from PDF import mark original page boundaries. For bilingual
/// output, interleave source and translated sheets within each logical page.
pub fn export(source: &str, translated: &str, bilingual: bool) -> Result<Vec<u8>, String> {
    if translated.trim().is_empty() {
        return Err("没有可导出的译文".into());
    }
    let clean = |s: &str| {
        s.trim()
            .replace("\r\n", "\n")
            .replace('\r', "\n")
            .replace('\t', "    ")
    };
    let mut typesetter = Typesetter::default();
    let mut doc = Document::new();
    let mut originals = source.split('\x0c');
    let mut number = 0;
    for section in translated.split('\x0c') {
        let text = clean(section);
        let layout = typesetter.layout(&text, BODY);
        let original = if bilingual {
            Some(clean(originals.next().ok_or("原文和译文页数不一致")?))
        } else {
            None
        };
        let original_layout = original.as_ref().map(|s| typesetter.layout(s, BODY));
        let lines = layout
            .len()
            .max(original_layout.as_ref().map_or(0, |l| l.len()));
        for start in (0..lines).step_by(ROWS) {
            if let (Some(s), Some(l)) = (&original, &original_layout) {
                if start < l.len() {
                    number += 1;
                    typesetter.page(
                        &mut doc,
                        &format!("EASYDICT   /   {number:03}   /   ORIGINAL"),
                        s,
                        l,
                        start,
                    )?;
                }
            }
            if start < layout.len() {
                number += 1;
                typesetter.page(
                    &mut doc,
                    &format!("EASYDICT   /   {number:03}   /   TRANSLATION"),
                    &text,
                    &layout,
                    start,
                )?;
            }
        }
    }
    if bilingual && originals.next().is_some() {
        return Err("原文和译文页数不一致".into());
    }
    doc.finish().map_err(|e| format!("PDF 生成失败：{e:?}"))
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn searchable_multilingual_pdf() {
        let bytes = export(
            "Example\n\nSecond paragraph",
            "你好，世界！\n\nRust 123",
            true,
        )
        .unwrap();
        let doc = lopdf::Document::load_mem(&bytes).unwrap();
        assert_eq!(doc.get_pages().len(), 2);
        let first = doc.extract_text(&[1]).unwrap();
        let second = doc.extract_text(&[2]).unwrap();
        assert!(first.contains("Example"), "{first:?}");
        assert!(
            second.contains("你好，世界！") && second.contains("Rust 123"),
            "{second:?}"
        );
    }
    #[test]
    #[ignore = "writes a visual inspection fixture in the test temp directory"]
    fn render_fixture() {
        let text = "第一章　保留段落和符号\n\n这是一段中英文混排的测试。Easydict 可以导出单语和双语文档。\n\nTranslation and typography — café, naïve, office, 123.45\n\n用户界面与操作系统\n\nWindows OCR 识别图片中的文字。导出文档时，中文标点、英文字母和数字应当保留正确的间距。Rust 负责排版、分行和分页。\n\n";
        let bytes = export("Source", &text.repeat(6), false).unwrap();
        std::fs::write(
            std::env::temp_dir().join("rust-easydict-reflow-fixture.pdf"),
            bytes,
        )
        .unwrap();
    }
    #[test]
    fn long_words_and_page_boundaries() {
        let body = format!("start\n{}\nend\x0cnext", "abcdef".repeat(1300));
        let bytes = export("", &body, false).unwrap();
        let doc = lopdf::Document::load_mem(&bytes).unwrap();
        let pages: Vec<_> = doc.get_pages().keys().copied().collect();
        assert!(pages.len() >= 3);
        let mut body_only = String::new();
        for page in pages {
            let page_text = doc.extract_text(&[page]).unwrap();
            let mut lines = page_text.lines();
            assert!(lines.next().unwrap().starts_with("EASYDICT"));
            for line in lines {
                body_only.push_str(line.trim_end());
            }
        }
        assert_eq!(body_only, body.replace(['\n', '\x0c'], ""));
    }
}
