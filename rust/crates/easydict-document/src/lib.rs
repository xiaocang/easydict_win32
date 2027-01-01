//! Native document import, structural translation and export.
pub mod context;
pub mod export;
mod formula;
pub mod jobs;
pub mod pdf;
mod plan;
pub use formula::{FormulaRules, Protected};
pub use plan::{Completed, Progress, Report, translate};
use std::{fs, path::Path};

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum Format {
    Text,
    Markdown,
    Pdf,
}

pub fn read(path: &Path, pages: &str) -> Result<(String, Format), String> {
    read_with_ocr(
        path,
        pages,
        |_| true,
        |_| Err("此页没有可提取文字，请启用 OCR 或调整页码".into()),
    )
}

pub fn read_with_ocr(
    path: &Path,
    pages: &str,
    proceed: impl FnMut(u32) -> bool,
    ocr: impl FnMut(u32) -> Result<String, String>,
) -> Result<(String, Format), String> {
    let imported = import(path, pages, proceed, ocr)?;
    Ok((imported.text, imported.format))
}

pub struct Imported {
    pub text: String,
    pub format: Format,
    pub origin: Option<pdf::Origin>,
}

pub fn import(
    path: &Path,
    pages: &str,
    proceed: impl FnMut(u32) -> bool,
    ocr: impl FnMut(u32) -> Result<String, String>,
) -> Result<Imported, String> {
    import_with_layout(path, pages, proceed, ocr, |_, _| None)
}

/// The second callback argument indicates multiple likely text columns.
/// Returning None keeps the original baseline order without invoking OCR.
pub fn import_with_layout(
    path: &Path,
    pages: &str,
    proceed: impl FnMut(u32) -> bool,
    ocr: impl FnMut(u32) -> Result<String, String>,
    detect: impl FnMut(u32, bool) -> Option<pdf::TextLayout>,
) -> Result<Imported, String> {
    import_with_rules(
        path,
        pages,
        proceed,
        ocr,
        detect,
        &FormulaRules::new("", "")?,
    )
}

pub fn import_with_rules(
    path: &Path,
    pages: &str,
    mut proceed: impl FnMut(u32) -> bool,
    mut ocr: impl FnMut(u32) -> Result<String, String>,
    mut detect: impl FnMut(u32, bool) -> Option<pdf::TextLayout>,
    rules: &FormulaRules,
) -> Result<Imported, String> {
    let mut origin = None;
    let format = match path
        .extension()
        .and_then(|s| s.to_str())
        .unwrap_or_default()
        .to_ascii_lowercase()
        .as_str()
    {
        "md" | "markdown" => Format::Markdown,
        "txt" => Format::Text,
        "pdf" => Format::Pdf,
        _ => return Err("请选择 TXT、Markdown 或 PDF 文件".into()),
    };
    let text = if format == Format::Pdf {
        let bytes = fs::read(path).map_err(|e| e.to_string())?;
        let pdf = lopdf::Document::load_mem(&bytes).map_err(|e| format!("PDF 读取失败：{e}"))?;
        if pdf.is_encrypted() {
            return Err("请先解锁 PDF".into());
        }
        let page_ids = pdf.get_pages();
        const BREAK: &str = "\n\n\x0c\n\n";
        let selected = page_numbers(pages, page_ids.len() as u32)?;
        let mut text = String::new();
        let mut layout = pdf::Origin::new(&bytes);
        drop(bytes);
        for page in selected {
            if !proceed(page) {
                return Err("已取消读取".into());
            }
            // Geometry already decodes supported text runs. Only fall back to
            // lopdf's generic extractor (which walks the page tree) when needed.
            let layer = layout.extract(
                &pdf,
                page_ids[&page],
                page,
                &mut detect,
                rules,
                text.len() + if text.is_empty() { 0 } else { BREAK.len() },
            );
            let native = layer.is_some();
            let layer = layer.or_else(|| pdf.extract_text(&[page]).ok());
            let chunk = match layer {
                Some(s) if !s.trim().is_empty() => s,
                _ => ocr(page).map_err(|error| format!("第 {page} 页 OCR 失败：{error}"))?,
            };
            let chunk = chunk.trim();
            if !chunk.is_empty() {
                if !text.is_empty() {
                    text.push_str(BREAK);
                }
                if !native {
                    let mut pos = text.len();
                    let mut separator = 0;
                    for line in chunk.split_inclusive('\n') {
                        let part = line.trim_end_matches(['\r', '\n']);
                        if !part.is_empty() && rules.block(part) {
                            layout.protected.add(pos..pos + part.len(), separator);
                        }
                        separator = line.len() - part.len();
                        pos += line.len();
                    }
                }
                text.push_str(chunk);
                layout.pages.push(page);
            }
        }
        origin = Some(layout);
        text
    } else {
        let bytes = fs::read(path).map_err(|e| e.to_string())?;
        decode(&bytes).ok_or("文件编码不支持，请使用 UTF-8 或带 BOM 的 UTF-16")?
    };
    if text.trim().is_empty() {
        return Err("文档没有可读取的文字".into());
    }
    Ok(Imported {
        text,
        format,
        origin,
    })
}

fn decode(bytes: &[u8]) -> Option<String> {
    if bytes.starts_with(&[255, 254]) || bytes.starts_with(&[254, 255]) {
        if bytes.len() % 2 != 0 {
            return None;
        }
        let words = bytes[2..].chunks_exact(2).map(|b| {
            if bytes[0] == 255 {
                u16::from_le_bytes([b[0], b[1]])
            } else {
                u16::from_be_bytes([b[0], b[1]])
            }
        });
        return String::from_utf16(&words.collect::<Vec<_>>()).ok();
    }
    std::str::from_utf8(bytes.strip_prefix(&[239, 187, 191]).unwrap_or(bytes))
        .ok()
        .map(str::to_owned)
}

fn page_numbers(input: &str, total: u32) -> Result<Vec<u32>, String> {
    if total == 0 {
        return Err("PDF 没有页面".into());
    }
    let input = input.trim();
    if input.is_empty() || input.eq_ignore_ascii_case("all") {
        return Ok((1..=total).collect());
    }
    // WinUI accepts mixed lists and clips intervals to the document. Sort
    // before expanding so repeated/overlapping intervals visit each page once.
    let mut ranges: Vec<_> = input
        .split([',', '，'])
        .filter_map(|item| {
            let (a, b) = item.split_once('-').unwrap_or((item, item));
            let start = a.trim().parse::<u32>().ok()?.max(1);
            let end = b.trim().parse::<u32>().ok()?.min(total);
            (start <= end).then_some((start, end))
        })
        .collect();
    if ranges.is_empty() {
        // Never silently send the entire document for a mistyped selection.
        return Err(format!(
            "无有效页码，请输入 1–{total} 范围内的页码，或填 all 读取全部页面"
        ));
    }
    ranges.sort_unstable();
    let mut pages = Vec::new();
    let mut last = 0;
    for (start, end) in ranges {
        if end > last {
            pages.extend(start.max(last + 1)..=end);
            last = end;
        }
    }
    Ok(pages)
}

/// Bilingual HTML always escapes both sides, including provider-generated text.
pub fn bilingual_html(source: &str, translated: &str) -> String {
    let escape = |s: &str| {
        s.replace('&', "&amp;")
            .replace('<', "&lt;")
            .replace('>', "&gt;")
    };
    format!(
        r#"<!doctype html><html lang="zh"><meta charset="utf-8"><meta name="viewport" content="width=device-width,initial-scale=1"><title>双语对照 · Easydict</title>
<style>body{{font:17px/1.75 system-ui;color:#163237;max-width:1300px;margin:3vw auto;padding:0 4vw}}main{{display:grid;grid-template-columns:repeat(2,minmax(0,1fr));gap:4vw}}h2{{color:#155e75;font-size:18px;border-bottom:2px solid #bfdbdf}}pre{{white-space:pre-wrap;overflow-wrap:anywhere;font:inherit}}@media(max-width:650px){{main{{display:block}}}}</style>
<main><section><h2>原文</h2><pre>{}</pre></section><section><h2>译文</h2><pre>{}</pre></section></main></html>"#,
        escape(source),
        escape(translated)
    )
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn pages_validate_and_deduplicate() {
        assert_eq!(page_numbers("3, 1-2，2", 5).unwrap(), [1, 2, 3]);
        assert_eq!(page_numbers("", 2).unwrap(), [1, 2]);
        assert_eq!(page_numbers(" AlL ", 2).unwrap(), [1, 2]);
        assert_eq!(page_numbers("0,1,abc,3,9,", 5).unwrap(), [1, 3]);
        assert_eq!(page_numbers("0-2, 4 - 99,4,5-5", 5).unwrap(), [1, 2, 4, 5]);
        assert_eq!(
            page_numbers("2-9,1-4,2-5,3-8", 8).unwrap(),
            (1..=8).collect::<Vec<_>>()
        );
        for invalid in ["0", "9", "2-1", ",", "-1", "1-2-3", "abc"] {
            assert!(page_numbers(invalid, 4).is_err());
        }
    }
    #[test]
    fn text_encodings() {
        assert_eq!(decode(b"\xef\xbb\xbfabc").unwrap(), "abc");
        assert_eq!(decode(&[255, 254, 0x60, 0x4f]).unwrap(), "你");
        assert_eq!(decode(&[254, 255, 0x4f, 0x60]).unwrap(), "你");
        assert!(decode(&[254, 255, 0]).is_none());
    }
    #[test]
    fn html_escapes_both_columns() {
        let html = bilingual_html("a&b", "<script>x</script>");
        assert!(
            html.contains("a&amp;b")
                && html.contains("&lt;script&gt;")
                && !html.contains("<script>")
        );
    }
    #[test]
    fn loads_selected_pdf_text_layer() {
        use lopdf::{Document, Object, Stream, dictionary};
        let mut pdf = Document::with_version("1.5");
        let root = pdf.new_object_id();
        let font =
            pdf.add_object(dictionary! {"Type"=>"Font","Subtype"=>"Type1","BaseFont"=>"Helvetica"});
        let mut kids: Vec<Object> = Vec::new();
        for word in ["first", "second"] {
            let content = pdf.add_object(Stream::new(
                dictionary! {},
                format!("BT /F1 12 Tf 60 100 Td ({word}) Tj ET").into_bytes(),
            ));
            let page=pdf.add_object(dictionary!{"Type"=>"Page","Parent"=>root,"Contents"=>content,"Resources"=>dictionary!{"Font"=>dictionary!{"F1"=>font}}});
            kids.push(page.into());
        }
        pdf.objects.insert(root,dictionary!{"Type"=>"Pages","Kids"=>kids,"Count"=>2,"MediaBox"=>vec![0.into(),0.into(),600.into(),800.into()]}.into());
        let catalog = pdf.add_object(dictionary! {"Type"=>"Catalog","Pages"=>root});
        pdf.trailer.set("Root", catalog);
        let path = std::env::temp_dir().join(format!("easydict-pdf-{}.pdf", std::process::id()));
        pdf.save(&path).unwrap();
        let result = read(&path, "2");
        let (both, format) = read(&path, "1-2").unwrap();
        let translated = translate(
            &both,
            format,
            &std::sync::atomic::AtomicBool::new(false),
            2,
            Completed::default(),
            |part| Ok(part.to_uppercase()),
            |_, _| {},
        )
        .unwrap();
        assert_eq!(translated.progress.total, 2);
        let exported = crate::pdf::export(&both, &translated.text, true).unwrap();
        let rendered = lopdf::Document::load_mem(&exported).unwrap();
        assert_eq!(rendered.get_pages().len(), 4);
        for (n, expected) in ["first", "FIRST", "second", "SECOND"].iter().enumerate() {
            assert!(
                rendered
                    .extract_text(&[n as u32 + 1])
                    .unwrap()
                    .contains(expected)
            );
        }
        assert!(read_with_ocr(&path, "", |_| false, |_| panic!()).is_err());
        assert_eq!(
            read_with_ocr(&path, "1", |_| true, |_| panic!()).unwrap().0,
            "first"
        );
        fs::remove_file(path).unwrap();
        assert_eq!(result.unwrap(), ("second".into(), Format::Pdf));
    }
}

#[cfg(all(windows, test))]
#[test]
#[ignore = "requires the English Windows OCR language pack"]
fn reads_scanned_pdf_without_text_layer() {
    use lopdf::{Document, Stream, dictionary};
    // Draw HELLO using filled shapes, without PDF fonts or a text layer.
    let mut content = String::from("0 g\n");
    for (i, strokes) in [
        &[(0, 0, 6, 64), (36, 0, 6, 64), (0, 29, 42, 6)][..],
        &[(0, 0, 6, 64), (0, 58, 40, 6), (0, 29, 34, 6), (0, 0, 40, 6)],
        &[(0, 0, 6, 64), (0, 0, 38, 6)],
        &[(0, 0, 6, 64), (0, 0, 38, 6)],
        &[(0, 5, 6, 54), (36, 5, 6, 54), (5, 58, 32, 6), (5, 0, 32, 6)],
    ]
    .into_iter()
    .enumerate()
    {
        for &(x, y, w, h) in strokes {
            content.push_str(&format!("{} {} {w} {h} re f\n", 20 + 50 * i + x, 20 + y));
        }
    }
    let mut pdf = Document::with_version("1.5");
    let root = pdf.new_object_id();
    let stream = pdf.add_object(Stream::new(dictionary! {}, content.into_bytes()));
    let page = pdf.add_object(
        dictionary! {"Type"=>"Page","Parent"=>root,"Contents"=>stream,"Resources"=>dictionary!{}},
    );
    pdf.objects.insert(root,dictionary!{"Type"=>"Pages","Kids"=>vec![page.into()],"Count"=>1,"MediaBox"=>vec![0.into(),0.into(),290.into(),104.into()]}.into());
    let catalog = pdf.add_object(dictionary! {"Type"=>"Catalog","Pages"=>root});
    pdf.trailer.set("Root", catalog);
    let path = std::env::temp_dir().join(format!("easydict-scanned-{}.pdf", std::process::id()));
    pdf.save(&path).unwrap();
    assert!(read(&path, "").is_err());
    let result = read_with_ocr(
        &path,
        "",
        |_| true,
        |page| easydict_windows::ocr::PdfReader::open(&path, "en-US")?.page_text(page),
    );
    fs::remove_file(path).unwrap();
    assert_eq!(result.unwrap().0.to_uppercase().replace(' ', ""), "HELLO");
}
