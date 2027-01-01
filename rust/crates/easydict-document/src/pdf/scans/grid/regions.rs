//! Order model detections by whitespace cuts. Work on the original raster
//! so letterbox coordinates never determine the edges of a translated line.
use super::{Line, Page, Range, ScanMap};

#[derive(Clone, Copy, Debug)]
pub struct Region {
    pub bounds: [u32; 4],
    pub preserve: bool,
}

impl Region {
    fn range(&self, axis: usize) -> Range<usize> {
        self.bounds[axis] as usize..self.bounds[axis + 2] as usize
    }
}

impl Page<'_> {
    fn partition(
        &self,
        boxes: &mut [Region],
        area: [Range<usize>; 2],
        depth: usize,
        lines: &mut Vec<Line>,
    ) -> Option<()> {
        if depth > 64 {
            return None;
        }
        if boxes.len() == 1 {
            let [x, y] = area;
            if boxes[0].preserve {
                // Only leave the illustration untouched if no separate
                // unassigned ink lies outside the detected box.
                let [l, t, r, b] = boxes[0].bounds.map(|n| n as usize);
                for j in y {
                    if x.clone().any(|i| {
                        (i + 4 < l || j + 4 < t || i >= r + 4 || j >= b + 4) && self.ink(i, j)
                    }) {
                        return None;
                    }
                }
                return Some(());
            }
            let start = lines.len();
            self.cell(x, y, lines)?;
            if start == lines.len() {
                return None;
            }
            // RGB subpixel antialiasing is common even on black text. Use
            // the model envelope and original whitespace instead of treating
            // every coloured edge as part of an illustration.
            let [l, t, r, b] = boxes[0].bounds.map(|v| v as usize);
            for line in &lines[start..] {
                let tolerance = line.y.len().max(8);
                if line.x.start + tolerance < l
                    || line.x.end > r + tolerance
                    || line.y.start + tolerance < t
                    || line.y.end > b + tolerance
                {
                    return None;
                }
            }
            return Some(());
        }
        // Prefer vertical gutters. A spanning heading prevents this cut until
        // separated horizontally from the text columns below it.
        for axis in [0, 1] {
            boxes.sort_by_key(|b| b.bounds[axis]);
            let mut end = 0;
            let mut gaps = Vec::new();
            for i in 1..boxes.len() {
                end = end.max(boxes[i - 1].range(axis).end);
                let next = boxes[i].range(axis).start;
                if next >= end + 4 {
                    gaps.push((i, end + (next - end) / 2))
                }
            }
            // Among horizontal breaks prefer a separator that frees a
            // spanning header/footer. Otherwise bisect long columns.
            gaps.sort_by_key(|&(i, _)| {
                let edge = axis == 1
                    && ((i == 1 && boxes[0].range(0).len() * 3 > area[0].len() * 2)
                        || (i == boxes.len() - 1
                            && boxes[i].range(0).len() * 3 > area[0].len() * 2));
                (!edge, i.abs_diff(boxes.len() / 2))
            });
            for (i, cut) in gaps {
                let clear = (cut - 2..cut + 2).all(|p| {
                    area[1 - axis].clone().all(|q| {
                        if axis == 0 {
                            !self.ink(p, q)
                        } else {
                            !self.ink(q, p)
                        }
                    })
                });
                if !clear {
                    continue;
                }
                let mut a = area.clone();
                let mut b = area;
                a[axis].end = cut;
                b[axis].start = cut;
                let (before, after) = boxes.split_at_mut(i);
                self.partition(before, a, depth + 1, lines)?;
                return self.partition(after, b, depth + 1, lines);
            }
        }
        None
    }
}

impl ScanMap {
    pub fn recognize_regions(
        &mut self,
        page: u32,
        w: u32,
        h: u32,
        pixels: &[u8],
        mut regions: Vec<Region>,
        recognize: impl FnMut(u32, u32, Vec<u8>) -> Result<String, String>,
    ) -> Result<Option<String>, String> {
        if !(1..=3200).contains(&w)
            || !(1..=3200).contains(&h)
            || pixels.len() != (w * h * 4) as usize
            || self.0.len() >= 1500
            || !(2..=500).contains(&regions.len())
            || regions.iter().any(|hit| {
                let [l, t, r, b] = hit.bounds;
                l >= r || t >= b || r > w || b > h
            })
        {
            return Ok(None);
        }
        let mut lines = Vec::new();
        let image = Page {
            w: w as usize,
            pixels,
        };
        if image
            .partition(&mut regions, [0..w as usize, 0..h as usize], 0, &mut lines)
            .is_none()
        {
            return Ok(None);
        }
        self.recognize_lines(page, image, h, lines, recognize)
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    fn data() -> (Vec<u8>, Vec<Region>) {
        let mut pixels = vec![255; 200 * 200 * 4];
        let mut boxes = Vec::new();
        for (x, y, width, preserve) in [
            (110, 120, 64, true),
            (10, 65, 60, false),
            (18, 10, 160, false),
            (110, 60, 64, false),
            (10, 130, 60, false),
        ] {
            for j in y..y + 16 {
                for i in x..x + width {
                    let pos = (j * 200 + i) * 4;
                    if preserve {
                        pixels[pos] = 0
                    } else if i % 4 == 0 {
                        pixels[pos..pos + 3].fill(0)
                    }
                }
            }
            boxes.push(Region {
                bounds: [x as u32, y as u32, (x + width) as u32, (y + 16) as u32],
                preserve,
            });
        }
        (pixels, boxes)
    }
    #[test]
    fn heading_then_left_column_then_right_with_figure_intact() {
        let (pixels, boxes) = data();
        let mut map = ScanMap::default();
        let text = map
            .recognize_regions(1, 200, 200, &pixels, boxes, |_, _, sheet| {
                assert!(sheet.chunks_exact(4).all(|p| p[0] == p[1]));
                Ok("Heading\nLeft top\nLeft bottom\nRight".into())
            })
            .unwrap()
            .unwrap();
        let coords = map
            .lookup(1, &text)
            .unwrap()
            .rows
            .iter()
            .map(|r| r[1])
            .collect::<Vec<_>>();
        assert_eq!(coords, [10, 65, 130, 60]);
    }
    #[test]
    fn ambiguous_overlap_or_unassigned_text_falls_back() {
        let (mut pixels, mut boxes) = data();
        let mut map = ScanMap::default();
        pixels[4 * (170 * 200 + 147)] = 0;
        assert!(
            map.recognize_regions(1, 200, 200, &pixels, boxes.clone(), |_, _, _| panic!())
                .unwrap()
                .is_none()
        );
        boxes.push(boxes[1]);
        assert!(
            map.recognize_regions(1, 200, 200, &pixels, boxes, |_, _, _| panic!())
                .unwrap()
                .is_none()
        );
        assert!(map.empty());
    }
}
