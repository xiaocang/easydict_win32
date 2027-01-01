//! Detect rectangular cells in monochrome scans, including merged rows and
//! columns. Plain text and vertically separated tables share reading order.
use super::ScanMap;
mod regions;
pub use regions::Region;
use std::ops::Range;

struct Page<'a> {
    w: usize,
    pixels: &'a [u8],
}

struct Line {
    x: Range<usize>,
    y: Range<usize>,
    limit: usize,
}

fn runs(range: Range<usize>, mut filled: impl FnMut(usize) -> bool) -> Vec<Range<usize>> {
    let mut result: Vec<Range<usize>> = Vec::new();
    for i in range.filter(|&i| filled(i)) {
        if let Some(prev) = result.last_mut()
            && prev.end == i
        {
            prev.end += 1
        } else {
            result.push(i..i + 1)
        }
    }
    result
}

impl Page<'_> {
    fn ink(&self, x: usize, y: usize) -> bool {
        let p = &self.pixels[(y * self.w + x) * 4..];
        p[0].min(p[1]).min(p[2]) < 245
    }

    fn lines(&self, h: usize) -> Option<Vec<Line>> {
        let mut blocks = Vec::new();
        let mut has_table = false;
        for y in runs(0..h, |y| (0..self.w).any(|x| self.ink(x, y))) {
            let first = y.start;
            let left = (0..self.w).find(|&x| self.ink(x, first))?;
            let right = (left..self.w).rev().find(|&x| self.ink(x, first))? + 1;
            let table =
                y.len() >= 32 && right - left >= 48 && (left..right).all(|x| self.ink(x, first));
            has_table |= table;
            blocks.push((y, table.then_some(left..right)));
        }
        if !has_table || blocks.len() > 500 {
            return None;
        }
        let mut result = Vec::new();
        for (y, columns) in blocks {
            if let Some(x) = columns {
                self.table(x, y, &mut result)?;
            } else {
                // Require a single unambiguous text line. Never drop headings
                // or notes simply because they lie outside the table.
                if y.start == 0 || y.end == h || result.len() >= 500 {
                    return None;
                }
                let stride = self.w * 4;
                let slice = &self.pixels[(y.start - 1) * stride..(y.end + 1) * stride];
                let [left, _, right, _] = super::bands(self.w, y.len() + 2, slice, 1)?[0];
                let x = left as usize..right as usize;
                result.push(Line { limit: x.end, x, y });
            }
        }
        (result.len() >= 2).then_some(result)
    }

    fn table(&self, cols: Range<usize>, rows: Range<usize>, result: &mut Vec<Line>) -> Option<()> {
        let mut covered = vec![0; self.w];
        let mut cells = 0;
        let mut multiple_rows = false;
        let mut multiple_columns = false;
        let mut first_top = None;
        let mut first_left = None;
        // Sweep the whitespace inside the rules. The first uncovered white
        // pixel starts a cell. A merged cell remains covered until its own
        // bottom edge, even if another column has several intervening rows.
        for y in rows.clone() {
            for (x, p) in self.pixels[y * self.w * 4..(y + 1) * self.w * 4]
                .chunks_exact(4)
                .enumerate()
            {
                let min = p[0].min(p[1]).min(p[2]);
                if p[3] != 255 || p[0].max(p[1]).max(p[2]) - min > 16 {
                    return None;
                }
                if !cols.contains(&x) {
                    if min < 245 {
                        return None;
                    }
                    continue;
                }
                if covered[x] > y || min < 245 {
                    continue;
                }
                if x == cols.start || y == rows.start {
                    return None;
                }
                let right = (x..cols.end).find(|&u| self.ink(u, y))?;
                let bottom = (y..rows.end).find(|&v| self.ink(x, v))?;
                let cell = x..right;
                let body = y..bottom;
                if cell.len() < 8 || body.len() < 10 || cells >= 16000 {
                    return None;
                }
                // All four borders must be continuous. A broken divider
                // cannot turn two distinct cells into a wider translation.
                if !cell
                    .clone()
                    .all(|u| covered[u] <= y && self.ink(u, y - 1) && self.ink(u, bottom))
                    || !body
                        .clone()
                        .all(|v| self.ink(x - 1, v) && self.ink(right, v))
                {
                    return None;
                }
                multiple_rows |= *first_top.get_or_insert(y) != y;
                multiple_columns |= *first_left.get_or_insert(x) != x;
                covered[cell.clone()].fill(bottom);
                cells += 1;
                self.cell(cell, body, result)?;
            }
        }
        (multiple_rows && multiple_columns).then_some(())
    }

    fn cell(&self, cell: Range<usize>, body: Range<usize>, result: &mut Vec<Line>) -> Option<()> {
        let occupied = runs(body.clone(), |y| cell.clone().any(|x| self.ink(x, y)));
        for y in occupied {
            if y.len() < 6
                || y.start < body.start + 2
                || y.end + 2 > body.end
                || result.len() >= 500
            {
                return None;
            }
            let mut ink = 0;
            let cols = runs(cell.clone(), |x| {
                let n = y.clone().filter(|&i| self.ink(x, i)).count();
                ink += n;
                n != 0
            });
            let x = cols.first()?.start..cols.last()?.end;
            let area = x.len() * y.len();
            if x.start < cell.start + 2
                || x.end + 2 > cell.end
                || ink * 100 < area * 3
                || ink * 100 > area * 68
                || cols.windows(2).any(|c| c[1].start - c[0].end > y.len() * 2)
            {
                return None;
            }
            result.push(Line {
                x,
                y,
                limit: cell.end - 2,
            });
        }
        Some(())
    }
}

impl ScanMap {
    /// Stack nonempty lines in reading order, leaving space for the detector.
    /// Only commit the map after every batch returns exactly one line per box.
    pub fn recognize_table(
        &mut self,
        page: u32,
        w: u32,
        h: u32,
        pixels: &[u8],
        recognize: impl FnMut(u32, u32, Vec<u8>) -> Result<String, String>,
    ) -> Result<Option<String>, String> {
        if !(48..=3200).contains(&w)
            || !(32..=3200).contains(&h)
            || pixels.len() != (w * h * 4) as usize
            || self.0.len() >= 1500
        {
            return Ok(None);
        }
        let image = Page {
            w: w as usize,
            pixels,
        };
        let Some(lines) = image.lines(h as usize) else {
            return Ok(None);
        };
        self.recognize_lines(page, image, h, lines, recognize)
    }
    fn recognize_lines(
        &mut self,
        page: u32,
        image: Page<'_>,
        h: u32,
        lines: Vec<Line>,
        mut recognize: impl FnMut(u32, u32, Vec<u8>) -> Result<String, String>,
    ) -> Result<Option<String>, String> {
        let pixels = image.pixels;
        let w = image.w as u32;
        if !self.room(lines.len()) {
            return Ok(None);
        }
        let mut text = String::new();
        let mut remaining = lines.as_slice();
        while !remaining.is_empty() {
            let mut height = 0;
            let mut width = 0;
            let mut count = 0;
            // Keep adjacent lines distinct even for large headings. An
            // absolute 64 px cap crowded tall glyphs on high-DPI pages.
            let pad = |l: &Line| ((l.y.len() * 2 + 2) / 5).clamp(12, 160);
            for line in remaining {
                let next = height + line.y.len() + 2 * pad(line);
                if next > 3200 || line.x.len() + 2 * pad(line) > 3200 {
                    break;
                }
                height = next;
                width = width.max(line.x.len() + 2 * pad(line));
                count += 1;
            }
            if count == 0 {
                return Ok(None);
            }
            let (batch, rest) = remaining.split_at(count);
            let mut sheet = vec![255; 4 * width * height];
            let mut top = 0;
            for line in batch {
                top += pad(line);
                for y in line.y.clone() {
                    let src = (y * image.w + line.x.start) * 4;
                    let dst = (top * width + pad(line)) * 4;
                    let len = line.x.len() * 4;
                    sheet[dst..dst + len].copy_from_slice(&pixels[src..src + len]);
                    top += 1;
                }
                top += pad(line);
            }
            let reply = recognize(width as u32, height as u32, sheet)?;
            if reply.contains('\x0c') {
                return Ok(None);
            }
            let mut values = reply.lines().map(str::trim).filter(|v| !v.is_empty());
            for _ in batch {
                let Some(value) = values.next() else {
                    return Ok(None);
                };
                if text.len() + value.len() + 2 > 16 * 1024 * 1024 {
                    return Ok(None);
                }
                if !text.is_empty() {
                    text.push_str("\n\n")
                }
                text.push_str(value);
            }
            if values.next().is_some() {
                return Ok(None);
            }
            remaining = rest;
        }
        let rows = lines
            .iter()
            .map(|l| {
                [
                    l.x.start as u16,
                    l.y.start as u16,
                    l.limit as u16,
                    l.y.end as u16,
                ]
            })
            .collect();
        self.store(page, w, h, rows, &text, pixels);
        Ok(Some(text))
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    fn fixture() -> Vec<u8> {
        let mut data = vec![255; 120 * 100 * 4];
        for y in 3..=96 {
            for x in 3..=116 {
                let border =
                    [3, 32, 65, 96].contains(&y) || x == 3 || x == 116 || (x == 60 && y > 32);
                let letter = [(15, 11), (15, 44), (80, 42), (80, 74)]
                    .iter()
                    .any(|&(l, t)| {
                        (t..t + 12).contains(&y) && (l..l + 12).contains(&x) && (x - l) % 4 == 0
                    });
                if border || letter {
                    data[(y * 120 + x) * 4..(y * 120 + x) * 4 + 3].fill(0)
                }
            }
        }
        data
    }

    #[test]
    fn merged_heading_and_blank_cell_are_preserved_in_reading_order() {
        let mut map = ScanMap::default();
        let mut calls = 0;
        let text = map
            .recognize_table(1, 120, 100, &fixture(), |w, h, sheet| {
                calls += 1;
                assert_eq!((w, h), (33, 144));
                assert_eq!(
                    sheet.chunks_exact(4).filter(|p| p[0] == 0).count(),
                    4 * 3 * 12
                );
                Ok("Title\r\nLeft\r\nRight\nBottom".into())
            })
            .unwrap()
            .unwrap();
        assert_eq!(calls, 1);
        assert_eq!(text, "Title\n\nLeft\n\nRight\n\nBottom");
        assert_eq!(
            map.lookup(1, &text).unwrap().rows,
            [
                [15, 11, 114, 23],
                [15, 44, 58, 56],
                [80, 42, 114, 54],
                [80, 74, 114, 86]
            ]
        );
    }

    #[test]
    fn stacked_tables_keep_notes_and_merged_cells_in_reading_order() {
        let mut table = fixture();
        // Keep the partial rule in the right column only. Move the left
        // label below the right one so sorting text by baseline would fail.
        for x in 4..60 {
            let offset = 4 * (65 * 120 + x);
            table[offset..offset + 3].fill(255);
        }
        for y in 44..56 {
            let offset = 4 * (120 * y + 15);
            table.copy_within(offset..offset + 48, offset + 4 * 120 * 20);
            table[offset..offset + 48].fill(255);
        }
        let mut page = vec![255; 4 * 120 * 260];
        for top in [20, 140] {
            page[top * 480..(top + 100) * 480].copy_from_slice(&table);
        }
        for top in [0, 120, 240] {
            for j in 0..10 {
                for x in [10, 14, 18, 22, 26] {
                    let offset = 4 * ((top + 4 + j) * 120 + x);
                    page[offset..offset + 3].fill(0);
                }
            }
        }
        let mut map = ScanMap::default();
        let labels = "Caption\nTitle\nGroup\nOne\nTwo\nNote\nTitle\nGroup\nOne\nTwo\nFooter";
        let text = map
            .recognize_table(4, 120, 260, &page, |_, _, _| Ok(labels.into()))
            .unwrap()
            .unwrap();
        assert_eq!(text, labels.replace('\n', "\n\n"));
        let rows = &map.lookup(4, &text).unwrap().rows;
        assert_eq!(rows[0], [10, 4, 27, 14]);
        assert_eq!(rows[2], [15, 84, 58, 96]);
        assert_eq!(rows[3], [80, 62, 114, 74]);
        assert_eq!(rows[5], [10, 124, 27, 134]);
        assert_eq!(rows[7], [15, 204, 58, 216]);
        assert_eq!(rows[10], [10, 244, 27, 254]);
        // Unrelated colour artwork must not be discarded as a caption.
        page[(125 * 120 + 14) * 4] = 255;
        assert!(
            map.recognize_table(5, 120, 260, &page, |_, _, _| panic!())
                .unwrap()
                .is_none()
        );
    }

    #[test]
    fn damaged_grids_and_incomplete_results_never_commit_cell_positions() {
        let mut map = ScanMap::default();
        let mut data = fixture();
        for response in ["one\ntwo", "1\n2\n3\n4\n5", "1\n2\x0c\n3\n4"] {
            assert!(
                map.recognize_table(1, 120, 100, &data, |_, _, _| Ok(response.into()))
                    .unwrap()
                    .is_none()
            );
        }
        let mut text = "whole table".to_string();
        map.record(1, 120, 100, &data, &mut text);
        assert!(map.empty());
        assert!(
            map.recognize_table(1, 120, 100, &data, |_, _, _| Err("stopped".into()))
                .is_err()
        );
        data[(40 * 120 + 60) * 4..(40 * 120 + 60) * 4 + 3].fill(255);
        assert!(
            map.recognize_table(1, 120, 100, &data, |_, _, _| panic!())
                .unwrap()
                .is_none()
        );
        assert!(map.empty());
    }
}
