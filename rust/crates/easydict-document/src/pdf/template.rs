use super::*;
use krilla::{
    geom::Size,
    pdf::{Pdf, PdfDocument},
};
use sha2::{Digest, Sha256};
use std::{path::Path, sync::Arc};

/// Bind the page map to the exact bytes opened by the user. Reopening a job
/// never silently substitutes a newer PDF from the same location.
#[derive(Clone, Debug, serde::Serialize, serde::Deserialize)]
pub struct Origin {
    digest: [u8; 32],
    pub(crate) pages: Vec<u32>,
    #[serde(default, skip_serializing_if = "ScanMap::empty")]
    pub scans: ScanMap,
    #[serde(default, skip_serializing_if = "crate::Protected::empty")]
    pub protected: crate::Protected,
    #[serde(default, skip_serializing_if = "std::collections::BTreeMap::is_empty")]
    order: std::collections::BTreeMap<u32, Vec<u16>>,
}

impl Origin {
    pub(crate) fn new(bytes: &[u8]) -> Self {
        Self {
            digest: Sha256::digest(bytes).into(),
            pages: vec![],
            scans: ScanMap::default(),
            protected: Default::default(),
            order: Default::default(),
        }
    }
    pub(crate) fn extract(
        &mut self,
        doc: &lopdf::Document,
        id: lopdf::ObjectId,
        page: u32,
        detect: &mut impl FnMut(u32, bool) -> Option<TextLayout>,
        rules: &crate::FormulaRules,
        mut offset: usize,
    ) -> Option<String> {
        let mut geometry = geometry::analyze_fonts(doc, id, Some(rules))?;
        // Bound extra serialized data in the import/render worker control frame.
        if geometry.rows.len() >= 2
            && self.order.len() < 1500
            && self.order.values().map(Vec::len).sum::<usize>() + geometry.rows.len() <= 16000
            && let Some(indices) =
                order::detect(doc, id, &geometry.rows, |multi| detect(page, multi))
            && geometry.reorder(&indices).is_some()
        {
            self.order.insert(page, indices);
        }
        for row in &geometry.rows {
            let end = offset + row.text.len();
            if row.math_chars * 10 > row.font_chars * 3 || rules.block(&row.text) {
                self.protected.add(offset..end, 2);
            }
            offset = end + 2;
        }
        Some(geometry.text())
    }
}

pub(crate) struct Template {
    original: PdfDocument,
    background: Option<PdfDocument>,
    pages: Vec<Sheet>,
    bookmarks: Vec<bookmarks::Bookmark>,
}
struct Sheet {
    section: String,
    index: usize,
    w: f32,
    h: f32,
    rows: Option<Vec<Placed>>,
}
struct Placed {
    x: f32,
    y: f32,
    color: [u8; 3],
    text: String,
    layout: Layout<()>,
    mask: Option<krilla::geom::Rect>,
}

fn scan_rows(
    scan: &scans::Scan,
    w: f32,
    h: f32,
    src: &str,
    dst: &str,
    typesetter: &mut Typesetter,
) -> Option<Vec<Placed>> {
    if scan.width == 0 || scan.height == 0 || scan.rows.is_empty() {
        return None;
    }
    let sx = w / f32::from(scan.width);
    let sy = h / f32::from(scan.height);
    if (sx / sy - 1.).abs() > 0.025 {
        return None;
    }
    let mut source = src.split("\n\n");
    let mut translated = dst.split("\n\n");
    let mut rows = Vec::new();
    if scan.rows.len() > 500 {
        return None;
    }
    for (i, &[l, t, r, b]) in scan.rows.iter().enumerate() {
        if l == 0 || t == 0 || l >= r || t >= b || r >= scan.width || b >= scan.height {
            return None;
        }
        // Cell lines may share a baseline. Disallow overlapping ink or
        // masks that touch a neighbour, including for restored metadata.
        if scan.rows[..i]
            .iter()
            .any(|&[x, y, right, bottom]| l <= right && r >= x && t <= bottom && b >= y)
        {
            return None;
        }
        let before = source.next()?.trim();
        let text = translated.next()?.trim();
        if text == before {
            continue;
        }
        if text.is_empty() || text.contains(['\n', '\r']) {
            return None;
        }
        let x = f32::from(l) * sx;
        let top = f32::from(t) * sy;
        let width = f32::from(r - l) * sx;
        let height = f32::from(b - t) * sy;
        let mut size = height.min(180.);
        let (layout, y) = loop {
            if size < 6. || size < height * 0.6 {
                return None;
            }
            let layout = typesetter.fit_layout(text, size, width);
            if layout.len() == 1 && layout.width() <= width + 0.05 {
                let line = layout.get(0)?;
                let metrics = line.metrics();
                let extent = metrics.content_block_max_coord - metrics.content_block_min_coord;
                if extent <= height + 0.05 {
                    let y = top + (height - extent) * 0.5 + metrics.baseline
                        - metrics.content_block_min_coord;
                    break (layout, y);
                }
            }
            size *= 0.94;
        };
        let [ml, mt, mr, mb] = scan
            .margins
            .get(i)
            .copied()
            .unwrap_or([1; 4])
            .map(|v| f32::from(v.min(8)));
        let mask = krilla::geom::Rect::from_xywh(
            x - ml * sx,
            top - mt * sy,
            width + (ml + mr) * sx,
            height + (mt + mb) * sy,
        )?;
        rows.push(Placed {
            x,
            y,
            color: [0, 0, 0],
            text: text.to_owned(),
            layout,
            mask: Some(mask),
        });
    }
    (source.next().is_none() && translated.next().is_none()).then_some(rows)
}

fn embedded(bytes: Vec<u8>) -> Result<PdfDocument, String> {
    Pdf::new(bytes)
        .map(|p| PdfDocument::new(Arc::new(p)))
        .map_err(|e| format!("PDF 页面加载失败：{e:?}"))
}

impl Template {
    pub fn prepare(
        file: &Path,
        origin: &Origin,
        source: &str,
        translated: &str,
    ) -> Result<Self, String> {
        let bytes = std::fs::read(file).map_err(|e| format!("读取原 PDF 失败：{e}"))?;
        if Origin::new(&bytes).digest != origin.digest {
            return Err("原 PDF 已变更，请重新导入或关闭保留版面".into());
        }
        let mut doc = lopdf::Document::load_mem(&bytes).map_err(|e| e.to_string())?;
        let original = Arc::new(Pdf::new(bytes).map_err(|e| format!("PDF 页面加载失败：{e:?}"))?);
        let mut pages = vec![];
        let page_ids = doc.get_pages();
        let mut typesetter = Typesetter::default();
        let mut sources = source.split('\x0c');
        let mut translations = translated.split('\x0c');
        for &number in &origin.pages {
            let index = number.checked_sub(1).ok_or("无效页码")? as usize;
            let page = original.pages().get(index).ok_or("原 PDF 页码不匹配")?;
            let (w, h) = page.render_dimensions();
            if !w.is_finite() || !h.is_finite() || w <= 0. || h <= 0. {
                return Err(format!("第 {number} 页尺寸无效"));
            }
            let crop = page.intersected_crop_box();
            let src = sources.next().ok_or("原文页数不匹配")?.trim();
            let dst = translations.next().ok_or("译文页数不匹配")?.trim();
            let id = *page_ids.get(&number).ok_or("原 PDF 页码不匹配")?;
            let rows = if let Some(scan) = origin.scans.lookup(number, src) {
                scan_rows(scan, w, h, src, dst, &mut typesetter)
            } else {
                (|| {
                    let mut geometry = geometry::analyze(&doc, id)?;
                    if let Some(order) = origin.order.get(&number) {
                        geometry.reorder(order)?;
                    }
                    if geometry.text() != src {
                        return None;
                    }
                    let parts: Vec<_> = dst.split("\n\n").map(str::trim).collect();
                    if parts.len() != geometry.rows.len() {
                        return None;
                    }
                    let mut rows = Vec::new();
                    for (row, &text) in geometry.rows.iter().zip(&parts) {
                        if text == row.text {
                            continue;
                        }
                        if text.is_empty() || text.contains(['\n', '\r']) {
                            return None;
                        }
                        let x = row.x - crop.x0 as f32;
                        let y = crop.y1 as f32 - row.y;
                        let width = (row.right - crop.x0 as f32).min(w - 2.) - x;
                        if x < 0. || width <= 0. || y < row.size * 0.65 || y + row.size * 0.18 > h {
                            return None;
                        }
                        let mut size = row.size;
                        let fitted = loop {
                            let layout = typesetter.fit_layout(text, size, width);
                            if layout.len() == 1 && layout.width() <= width + 0.05 {
                                break layout;
                            }
                            size *= 0.94;
                            if size < row.size * 0.65 || size < 6. {
                                return None;
                            }
                        };
                        rows.push(Placed {
                            x,
                            y,
                            color: row.color,
                            text: text.to_owned(),
                            layout: fitted,
                            mask: None,
                        });
                    }
                    let data = geometry.background(&parts)?;
                    // Allocate a private stream even when the original Contents
                    // object was shared with another selected page.
                    let stream = doc.add_object(lopdf::Stream::new(lopdf::Dictionary::new(), data));
                    doc.get_object_mut(id)
                        .ok()?
                        .as_dict_mut()
                        .ok()?
                        .set("Contents", stream);
                    Some(rows)
                })()
            };
            pages.push(Sheet {
                section: dst.to_owned(),
                index,
                w,
                h,
                rows,
            });
        }
        if pages.is_empty() || sources.next().is_some() || translations.next().is_some() {
            return Err("文档页数已改变，请关闭保留版面后导出".into());
        }
        // Every selected page id was validated while constructing its sheet.
        let bookmarks = bookmarks::read(&doc, origin.pages.iter().map(|n| page_ids[n]));
        let background = if pages.iter().any(|p| {
            p.rows
                .as_ref()
                .is_some_and(|rows| rows.iter().any(|r| r.mask.is_none()))
        }) {
            let mut bytes = Vec::new();
            doc.save_to(&mut bytes).map_err(|e| e.to_string())?;
            Some(embedded(bytes)?)
        } else {
            None
        };
        Ok(Self {
            original: PdfDocument::new(original),
            background,
            pages,
            bookmarks,
        })
    }

    pub fn reflowed(&self) -> Vec<usize> {
        self.pages
            .iter()
            .filter(|p| p.rows.is_none())
            .map(|p| p.index + 1)
            .collect()
    }

    pub fn render(&self, bilingual: bool) -> Result<Vec<u8>, String> {
        let mut doc = Document::new();
        let mut typesetter = Typesetter::default();
        let mut starts = Vec::with_capacity(self.pages.len());
        let mut output_pages = 0;
        for sheet in &self.pages {
            // In dual mode the original is always the first sheet in a group.
            starts.push(output_pages);
            let size = Size::from_wh(sheet.w, sheet.h).ok_or("PDF 页面尺寸异常")?;
            let settings = || PageSettings::from_wh(sheet.w, sheet.h).unwrap();
            if bilingual {
                let mut page = doc.start_page_with(settings());
                let mut surface = page.surface();
                surface.draw_pdf_page(&self.original, size, sheet.index);
                surface.finish();
                page.finish();
                output_pages += 1;
            }
            if let Some(rows) = &sheet.rows {
                let mut page = doc.start_page_with(settings());
                let mut surface = page.surface();
                let background = if rows.iter().any(|r| r.mask.is_none()) {
                    self.background.as_ref().unwrap()
                } else {
                    &self.original
                };
                surface.draw_pdf_page(background, size, sheet.index);
                for rect in rows.iter().filter_map(|r| r.mask) {
                    surface.set_fill(Some(Fill {
                        paint: rgb::Color::new(255, 255, 255).into(),
                        ..Default::default()
                    }));
                    let mut path = krilla::geom::PathBuilder::new();
                    path.push_rect(rect);
                    surface.draw_path(&path.finish().ok_or("扫描行位置无效")?);
                }
                for row in rows {
                    let [r, g, b] = row.color;
                    surface.set_fill(Some(Fill {
                        paint: rgb::Color::new(r, g, b).into(),
                        ..Default::default()
                    }));
                    typesetter.draw_at(
                        &mut surface,
                        row.layout.get(0).unwrap(),
                        &row.text,
                        row.x,
                        row.y,
                    )?;
                }
                surface.finish();
                page.finish();
                output_pages += 1;
            } else {
                let text = sheet
                    .section
                    .trim()
                    .replace("\r\n", "\n")
                    .replace('\t', "    ");
                let layout = typesetter.layout(&text, BODY);
                for start in (0..layout.len().max(1)).step_by(ROWS) {
                    let heading = format!(
                        "EASYDICT   /   SOURCE PAGE {}   /   TRANSLATION",
                        sheet.index + 1
                    );
                    typesetter.page(&mut doc, &heading, &text, &layout, start)?;
                    output_pages += 1;
                }
            }
        }
        bookmarks::attach(&mut doc, &self.bookmarks, &starts);
        doc.finish()
            .map_err(|e| format!("保留版面导出失败：{e:?}，可关闭保留版面重试"))
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::{
        export::{Mode, save_with_layout},
        jobs::Store,
    };
    use lopdf::{Document as Doc, Stream, dictionary};
    use std::{fs, sync::atomic::AtomicBool};

    fn fixture(file: &Path) {
        let mut doc = Doc::with_version("1.7");
        let root = doc.new_object_id();
        let font=doc.add_object(dictionary!{"Type"=>"Font","Subtype"=>"Type1","BaseFont"=>"Helvetica","Encoding"=>"WinAnsiEncoding"});
        let image=doc.add_object(Stream::new(dictionary!{"Type"=>"XObject","Subtype"=>"Image","Width"=>1,"Height"=>1,"ColorSpace"=>"DeviceRGB","BitsPerComponent"=>8},vec![12,154,140]));
        let mut kids = vec![];
        for data in [
            "BT /F1 14 Tf 30 200 Td (Excluded) Tj ET",
            "q 40 0 0 40 30 30 cm /Logo Do Q
        20 130 360 100 re 180 130 m 180 230 l 20 180 m 380 180 l S
        BT /F1 14 Tf 0.1 0.2 0.6 rg 1 0 0 1 30 200 Tm (Name) Tj 160 0 Td (Value) Tj
        0 g 1 0 0 1 30 150 Tm (Apple) Tj 160 0 Td (12) Tj ET",
        ] {
            let stream = doc.add_object(Stream::new(dictionary! {}, data.as_bytes().to_vec()));
            let page=doc.add_object(dictionary!{"Type"=>"Page","Parent"=>root,"Contents"=>stream,"MediaBox"=>vec![0.into(),0.into(),400.into(),250.into()],"Resources"=>dictionary!{"Font"=>dictionary!{"F1"=>font},"XObject"=>dictionary!{"Logo"=>image}}});
            kids.push(page.into());
        }
        doc.objects.insert(
            root,
            dictionary! {"Type"=>"Pages","Kids"=>kids,"Count"=>2}.into(),
        );
        let catalog = doc.add_object(dictionary! {"Type"=>"Catalog","Pages"=>root});
        doc.trailer.set("Root", catalog);
        let pages = doc.get_pages();
        let dest = |n: u32| lopdf::Object::Array(vec![pages[&n].into(), "Fit".into()]);
        let outlines = doc.new_object_id();
        let section = doc.new_object_id();
        let child = doc.new_object_id();
        let excluded = doc.new_object_id();
        let label = doc.add_object(lopdf::text_string("第二页 · 表格"));
        let name = lopdf::Object::string_literal("table");
        let bookmark = doc.add_object(dictionary! {"D"=>dest(2)});
        let leaf = doc.add_object(dictionary! {"Names"=>vec![name.clone(),bookmark.into()]});
        let names = doc.add_object(dictionary! {"Kids"=>vec![leaf.into()]});
        let action = doc.add_object(dictionary! {"S"=>"GoTo","D"=>name});
        doc.objects.insert(
            outlines,
            dictionary! {"Type"=>"Outlines","First"=>section,"Last"=>excluded,"Count"=>3}.into(),
        );
        doc.objects.insert(section,dictionary!{"Title"=>lopdf::text_string("Section"),"Parent"=>outlines,"Dest"=>dest(1),"Next"=>excluded,"Count"=>1,"First"=>child,"Last"=>child}.into());
        doc.objects.insert(
            child,
            dictionary! {"Title"=>label,"Parent"=>section,"A"=>action}.into(),
        );
        doc.objects.insert(excluded,dictionary!{"Title"=>lopdf::text_string("Introduction"),"Parent"=>outlines,"Prev"=>section,"Dest"=>"intro"}.into());
        let catalog = doc.catalog_mut().unwrap();
        catalog.set("Outlines", outlines);
        catalog.set("Names", dictionary! {"Dests"=>names});
        catalog.set("Dests", dictionary! {"intro"=>dest(1)});
        doc.save(file).unwrap();
    }

    fn entries(pdf: &Doc) -> Vec<(usize, String, usize)> {
        let toc = pdf.get_toc().unwrap();
        assert!(toc.errors.is_empty(), "{:?}", toc.errors);
        toc.toc
            .into_iter()
            .map(|e| (e.level, e.title, e.page))
            .collect()
    }

    #[test]
    fn formula_font_keeps_one_occurrence_after_resume() {
        let file = std::env::temp_dir().join(format!("{}.pdf", uuid::Uuid::new_v4()));
        fixture(&file);
        let mut doc = Doc::load(&file).unwrap();
        let normal=doc.add_object(dictionary!{"Type"=>"Font","Subtype"=>"Type1","BaseFont"=>"Helvetica","Encoding"=>"WinAnsiEncoding"});
        let math=doc.add_object(dictionary!{"Type"=>"Font","Subtype"=>"Type1","BaseFont"=>"ABCDXY+Special","Encoding"=>"WinAnsiEncoding"});
        let id = doc.get_pages()[&2];
        doc.get_dictionary_mut(id).unwrap().set(
            "Resources",
            dictionary! {"Font"=>dictionary!{"F1"=>normal,"F2"=>math}},
        );
        doc.change_page_content(
            id,
            b"BT /F2 14 Tf 30 200 Td (Va) Tj /F1 14 Tf (lue) Tj /F2 14 Tf 0 -50 Td (V) Tj /F1 14 Tf (alue) Tj 0 -50 Td (ABC) Tj ET"
                .to_vec(),
        )
        .unwrap();
        doc.save(&file).unwrap();
        let input = crate::import_with_rules(
            &file,
            "",
            |_| true,
            |_| panic!(),
            |_, _| None,
            &crate::FormulaRules::new("^special$", "[ABC]").unwrap(),
        )
        .unwrap();
        fs::remove_file(file).unwrap();
        assert_eq!(input.text, "Excluded\n\n\x0c\n\nValue\n\nValue\n\nABC");
        let mut store = Store::session().unwrap();
        let id = store
            .begin_with_origin(
                &input.text,
                crate::Format::Text,
                None,
                "",
                "test",
                input.origin.as_ref(),
            )
            .unwrap();
        store.save_span(id, "Value", "数值").unwrap();
        let job = store.load(id).unwrap();
        let context = job.completed.protected.context(&job.source);
        assert_eq!(context.matches("Value").count(), 1);
        assert!(!context.contains("ABC"));
        assert_eq!(
            job.completed.preview(&job.source, job.format),
            ("Excluded\n\n\x0c\n\nValue\n\n数值\n\nABC".into(), 1)
        );
        let report = crate::translate(
            &job.source,
            job.format,
            &AtomicBool::new(false),
            2,
            job.completed,
            |part| {
                assert_eq!(part, "Excluded");
                Ok("排除".into())
            },
            |_, _| {},
        )
        .unwrap();
        assert_eq!(report.text, "排除\n\n\x0c\n\nValue\n\n数值\n\nABC");
    }

    #[test]
    fn overflowing_translation_shifts_subsequent_bookmarks() {
        let file = std::env::temp_dir().join(format!("{}.pdf", uuid::Uuid::new_v4()));
        fixture(&file);
        let input = crate::import(&file, "", |_| true, |_| panic!()).unwrap();
        let translated = format!(
            "{}\n\n\x0c\n\n名称\n\n数量\n\n苹果\n\n12",
            "First page wraps.\n".repeat(105)
        );
        let template = Template::prepare(
            &file,
            input.origin.as_ref().unwrap(),
            &input.text,
            &translated,
        )
        .unwrap();
        fs::remove_file(file).unwrap();
        assert_eq!(template.reflowed(), [1]);
        for dual in [false, true] {
            let output = Doc::load_mem(&template.render(dual).unwrap()).unwrap();
            let total = output.get_pages().len();
            let second_page = total - usize::from(dual);
            assert!(second_page > 3);
            assert_eq!(
                entries(&output),
                vec![
                    (1, "Section".into(), 1),
                    (2, "第二页 · 表格".into(), second_page),
                    (1, "Introduction".into(), 1)
                ]
            );
            assert!(
                output
                    .extract_text(&[total as u32])
                    .unwrap()
                    .contains("苹果")
            );
        }
    }

    #[test]
    fn text_layer_order_is_validated_and_restored() {
        let dir = std::env::temp_dir().join(uuid::Uuid::new_v4().to_string());
        fs::create_dir(&dir).unwrap();
        let file = dir.join("columns.pdf");
        fixture(&file);
        let make = |bounds| Region {
            bounds,
            preserve: false,
            cells: None,
        };
        let input = crate::import_with_layout(
            &file,
            "2",
            |_| true,
            |_| panic!("must not OCR"),
            |page, multi| {
                assert_eq!(page, 2);
                assert!(multi);
                Some(TextLayout {
                    width: 800,
                    height: 500,
                    regions: vec![make([360, 60, 740, 220]), make([40, 60, 340, 220])],
                })
            },
        )
        .unwrap();
        assert_eq!(input.text, "Name\n\nApple\n\nValue\n\n12");
        let mut store = Store::session().unwrap();
        let id = store
            .begin_with_origin(
                &input.text,
                input.format,
                Some(&file),
                "2",
                "test",
                input.origin.as_ref(),
            )
            .unwrap();
        let job = store.load(id).unwrap();
        let mut origin = job.origin.unwrap();
        assert_eq!(origin.order[&2], [0, 2, 1, 3]);
        let translated = "First\n\nFruit\n\nPrice\n\n12";
        let template = Template::prepare(&file, &origin, &job.source, translated).unwrap();
        let rows = template.pages[0].rows.as_ref().unwrap();
        assert_eq!(
            rows.iter()
                .map(|r| (r.text.as_str(), r.x, r.y))
                .collect::<Vec<_>>(),
            [
                ("First", 30., 50.),
                ("Fruit", 30., 100.),
                ("Price", 190., 50.)
            ]
        );
        for invalid in [
            vec![0, 0, 1, 3],
            vec![0, 2, 1, 9],
            vec![1, 2],
            vec![0, 1, 2, 3],
        ] {
            origin.order.insert(2, invalid);
            assert!(
                Template::prepare(&file, &origin, &job.source, translated)
                    .unwrap()
                    .pages[0]
                    .rows
                    .is_none()
            );
        }
        let partial = crate::import_with_layout(
            &file,
            "2",
            |_| true,
            |_| panic!(),
            |_, _| {
                Some(TextLayout {
                    width: 800,
                    height: 500,
                    regions: vec![make([40, 60, 340, 220])],
                })
            },
        )
        .unwrap();
        assert_eq!(partial.text, "Name\n\nValue\n\nApple\n\n12");
        assert!(partial.origin.unwrap().order.is_empty());
        fs::remove_dir_all(dir).unwrap();
    }
    #[test]
    fn selected_table_survives_restore_and_dual_export() {
        let dir = std::env::temp_dir().join(uuid::Uuid::new_v4().to_string());
        fs::create_dir(&dir).unwrap();
        let file = dir.join("source.pdf");
        fixture(&file);
        let input = crate::import(&file, "2", |_| true, |_| panic!()).unwrap();
        assert_eq!(input.text, "Name\n\nValue\n\nApple\n\n12");
        let mut store = Store::session().unwrap();
        let id = store
            .begin_with_origin(
                &input.text,
                input.format,
                Some(&file),
                "2",
                "demo",
                input.origin.as_ref(),
            )
            .unwrap();
        let job = store.load(id).unwrap();
        let origin = job.origin.unwrap();
        assert_eq!(origin.pages, [2]);
        let translated = "名称\n\n数量\n\n苹果\n\n12";
        let out = dir.join("out.pdf");
        let (dual, fallback) = save_with_layout(
            &out,
            &job.source,
            translated,
            Mode::Both,
            &AtomicBool::new(false),
            Some((&file, &origin)),
        )
        .unwrap();
        assert!(fallback.is_empty());
        let dual = dual.unwrap();
        let mono = Doc::load(out).unwrap();
        assert_eq!(mono.get_pages().len(), 1);
        let both = Doc::load(&dual).unwrap();
        assert_eq!(both.get_pages().len(), 2);
        for pdf in [&mono, &both] {
            assert_eq!(
                entries(pdf),
                vec![(1, "Section".into(), 1), (2, "第二页 · 表格".into(), 1)]
            );
            let outlines = pdf
                .get_dict_in_dict(pdf.catalog().unwrap(), b"Outlines")
                .unwrap();
            let parent = pdf.get_dict_in_dict(outlines, b"First").unwrap();
            assert_eq!(parent.get(b"Count").unwrap().as_i64().unwrap(), 1);
        }
        assert!(both.extract_text(&[2]).unwrap().contains("苹果"));
        for stream in mono.objects.values().filter_map(|v| v.as_stream().ok()) {
            let bytes = stream.get_plain_content().unwrap_or_default();
            assert!(!String::from_utf8_lossy(&bytes).contains("Apple"));
        }
        if let Some(dest) = std::env::var_os("EASYDICT_LAYOUT_FIXTURE") {
            fs::copy(dual, dest).unwrap();
        }
        let long = translated.replace("苹果", &"字".repeat(100));
        let template = Template::prepare(&file, &origin, &job.source, &long).unwrap();
        assert_eq!(template.reflowed(), [2]);
        assert_eq!(
            Doc::load_mem(&template.render(true).unwrap())
                .unwrap()
                .get_pages()
                .len(),
            2
        );
        let mut rotated = Doc::load(&file).unwrap();
        let page = rotated.get_pages()[&2];
        rotated
            .get_object_mut(page)
            .unwrap()
            .as_dict_mut()
            .unwrap()
            .set("Rotate", 90);
        assert!(geometry::analyze(&rotated, page).is_none());
        fs::write(&file, b"changed").unwrap();
        assert!(Template::prepare(&file, &origin, &job.source, translated).is_err());
        fs::remove_dir_all(dir).unwrap();
    }
}
