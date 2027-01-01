//! A conservative row map for single-column scans and ruled tables. Positions use the
//! rendered page coordinate system, including cropping and page rotation.
mod grid;
pub use grid::Region;
use serde::{Deserialize, Serialize};
use sha2::{Digest, Sha256};
use std::collections::BTreeMap;

#[derive(Clone, Debug, Default, Serialize, Deserialize)]
#[serde(transparent)]
pub struct ScanMap(BTreeMap<u32, Scan>);

#[derive(Clone, Debug, Serialize, Deserialize)]
pub(super) struct Scan {
    pub width: u16,
    pub height: u16,
    pub rows: Vec<[u16; 4]>,
    // Extra verified paper around each line, in raster pixels. Earlier
    // jobs used a one-pixel margin and have no clearance information.
    #[serde(default, skip_serializing_if = "Vec::is_empty")]
    pub margins: Vec<[u8; 4]>,
    digest: [u8; 32],
}

impl ScanMap {
    pub(super) fn empty(&self) -> bool {
        self.0.is_empty()
    }
    pub(super) fn lookup(&self, page: u32, text: &str) -> Option<&Scan> {
        let scan = self.0.get(&page)?;
        if scan.digest != <[u8; 32]>::from(Sha256::digest(text.as_bytes())) {
            return None;
        }
        Some(scan)
    }

    /// Keep the same row separators as native PDF geometry so the document
    /// planner translates each row separately. Unmatched OCR stays untouched.
    pub fn record(&mut self, page: u32, w: u32, h: u32, pixels: &[u8], text: &mut String) {
        if self.0.len() >= 1500 || text.trim().is_empty() || text.contains('\x0c') {
            return;
        }
        let n = text.lines().filter(|l| !l.trim().is_empty()).count();
        // Reserve space for page numbers, paths and framing in the 1 MiB IPC header.
        if !self.room(n) {
            return;
        }
        let Some(rows) = bands(w as usize, h as usize, pixels, n) else {
            return;
        };
        *text = text
            .lines()
            .map(str::trim)
            .filter(|s| !s.is_empty())
            .collect::<Vec<_>>()
            .join("\n\n");
        self.store(page, w, h, rows, text, pixels);
    }
    fn room(&self, n: usize) -> bool {
        (1..=500).contains(&n) && self.0.values().map(|p| p.rows.len()).sum::<usize>() + n <= 12000
    }
    fn store(&mut self, page: u32, w: u32, h: u32, rows: Vec<[u16; 4]>, text: &str, pixels: &[u8]) {
        let margins = rows
            .iter()
            .map(|&bounds| paper_margins(w as usize, h as usize, pixels, bounds))
            .collect();
        self.0.insert(
            page,
            Scan {
                width: w as u16,
                height: h as u16,
                rows,
                margins,
                digest: Sha256::digest(text.as_bytes()).into(),
            },
        );
    }
}

// A single raster pixel can be much smaller than one output pixel when
// viewing the PDF. Extend each edge only over uninterrupted white paper.
fn paper_margins(w: usize, h: usize, pixels: &[u8], bounds: [u16; 4]) -> [u8; 4] {
    let [l, t, r, b] = bounds.map(usize::from);
    let white = |x: usize, y: usize| {
        let offset = (y * w + x) * 4;
        pixels[offset..offset + 4].iter().all(|&c| c >= 245)
    };
    let left = (l.saturating_sub(8)..l)
        .rev()
        .take_while(|&x| (t..b).all(|y| white(x, y)))
        .count();
    let right = (r..(r + 8).min(w))
        .take_while(|&x| (t..b).all(|y| white(x, y)))
        .count();
    let clear = |y| (l - left..r + right).all(|x| white(x, y));
    let top = (t.saturating_sub(8)..t)
        .rev()
        .take_while(|&y| clear(y))
        .count();
    let bottom = (b..(b + 8).min(h)).take_while(|&y| clear(y)).count();
    [left as u8, top as u8, right as u8, bottom as u8]
}

fn bands(w: usize, h: usize, bgra: &[u8], count: usize) -> Option<Vec<[u16; 4]>> {
    if !(8..=3200).contains(&w) || !(8..=3200).contains(&h) || bgra.len() != w * h * 4 {
        return None;
    }
    let mut rows = Vec::with_capacity(count);
    let mut columns = vec![false; w];
    let mut top = 0;
    let mut ink = 0;
    let mut edges = (0, 0);
    for y in 0..=h {
        let mut hits = 0;
        if y < h {
            for (x, pixel) in bgra[y * w * 4..(y + 1) * w * 4].chunks_exact(4).enumerate() {
                let [b, g, r, a] = [pixel[0], pixel[1], pixel[2], pixel[3]];
                if a != 255 || b.max(g).max(r) - b.min(g).min(r) > 16 {
                    return None;
                }
                if b.min(g).min(r) < 245 {
                    hits += 1;
                    columns[x] = true;
                }
            }
        }
        if hits > 0 {
            if ink == 0 {
                top = y;
                edges.0 = hits
            }
            edges.1 = hits;
            ink += hits;
        } else if ink > 0 {
            let left = columns.iter().position(|&v| v)?;
            let right = columns.iter().rposition(|&v| v)? + 1;
            let height = y - top;
            let area = (right - left) * height;
            // Reject touching borders, rules, dense artwork and large gutters
            // between columns, even if OCR returned a single merged line.
            if rows.len() >= count
                || height < 6
                || top == 0
                || left == 0
                || right == w
                || y == h
                || (height >= 32 && edges == (right - left, right - left))
                || ink * 100 < area * 3
                || ink * 100 > area * 68
                || columns[left..right]
                    .split(|&v| v)
                    .any(|gap| gap.len() > height * 2)
            {
                return None;
            }
            rows.push([left as u16, top as u16, right as u16, y as u16]);
            columns.fill(false);
            ink = 0;
        }
    }
    (rows.len() == count).then_some(rows)
}

#[cfg(test)]
mod tests {
    use super::*;
    fn fixture() -> Vec<u8> {
        let mut pixels = vec![255; 100 * 60 * 4];
        for top in [5, 30] {
            for y in top..top + 12 {
                for x in [8, 9, 14, 15, 20, 21, 26, 27] {
                    let i = 4 * (y * 100 + x);
                    pixels[i..i + 3].fill(0);
                }
            }
        }
        pixels
    }
    #[test]
    fn scan_rows_are_bound_to_the_recognized_page() {
        let mut map = ScanMap::default();
        let mut text = " First \r\nSecond ".to_string();
        map.record(7, 100, 60, &fixture(), &mut text);
        assert_eq!(text, "First\n\nSecond");
        let map: ScanMap = serde_json::from_slice(&serde_json::to_vec(&map).unwrap()).unwrap();
        assert_eq!(
            map.lookup(7, &text).unwrap().rows,
            [[8, 5, 28, 17], [8, 30, 28, 42]]
        );
        assert!(map.lookup(8, &text).is_none());
        assert!(map.lookup(7, "Edited\n\nSecond").is_none());
    }
    #[test]
    fn margins_stop_at_nearby_ink_and_page_edges() {
        let mut p = fixture();
        p[(14 * 100 + 31) * 4] = 0;
        p[(20 * 100 + 6) * 4] = 0;
        assert_eq!(paper_margins(100, 60, &p, [8, 5, 28, 17]), [8, 5, 3, 3]);
    }
    #[test]
    fn uncertain_layout_keeps_original_text() {
        let mut pixels = fixture();
        assert!(bands(100, 60, &pixels, 1).is_none());
        assert!(bands(100, 60, &pixels[4..], 2).is_none());
        let mut text = "A\r\nB".to_string();
        for color in [[0, 0, 0], [0, 0, 255]] {
            pixels[4 * 580..4 * 580 + 3].copy_from_slice(&color);
            let mut map = ScanMap::default();
            map.record(1, 100, 60, &pixels, &mut text);
            assert!(map.empty());
            assert_eq!(text, "A\r\nB");
        }
    }
}
