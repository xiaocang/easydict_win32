//! Apply a detector's reading order to existing PDF text-show operations.
//! Preserve a one-to-one mapping: never replace selectable text with OCR.
use super::{
    Region,
    geometry::{Geometry, Row},
};
use lopdf::{Document, ObjectId};

pub struct TextLayout {
    pub width: u32,
    pub height: u32,
    pub regions: Vec<Region>,
}

impl Geometry {
    pub(super) fn reorder(&mut self, indices: &[u16]) -> Option<()> {
        if indices.len() != self.rows.len() {
            return None;
        }
        let mut positions = vec![usize::MAX; indices.len()];
        for (position, &index) in indices.iter().enumerate() {
            let slot = positions.get_mut(index as usize)?;
            if *slot != usize::MAX {
                return None;
            }
            *slot = position;
        }
        // Move rows with their original operator lists, including unchanged runs.
        for i in 0..positions.len() {
            while positions[i] != i {
                let dest = positions[i];
                self.rows.swap(i, dest);
                positions.swap(i, dest);
            }
        }
        Some(())
    }
}

fn crop(doc: &Document, mut id: ObjectId) -> Option<[f32; 4]> {
    let mut media = None;
    let mut crop = None;
    for _ in 0..64 {
        let page = doc.get_dictionary(id).ok()?;
        for (name, target) in [
            (b"MediaBox".as_slice(), &mut media),
            (b"CropBox".as_slice(), &mut crop),
        ] {
            if target.is_some() {
                continue;
            }
            if let Ok(obj) = page.get(name) {
                let v = doc.dereference(obj).ok()?.1.as_array().ok()?;
                let mut rect = [0.; 4];
                for (i, value) in rect.iter_mut().enumerate() {
                    *value = v.get(i)?.as_float().ok()?;
                    if !value.is_finite() {
                        return None;
                    }
                }
                *target = Some(rect);
            }
        }
        let Ok(parent) = page.get(b"Parent") else {
            break;
        };
        id = parent.as_reference().ok()?;
    }
    let [l, b, r, t] = media?;
    let [x, y, u, v] = crop.unwrap_or([l, b, r, t]);
    let result = [l.max(x), b.max(y), r.min(u), t.min(v)];
    (result[2] > result[0] && result[3] > result[1]).then_some(result)
}

// Split along column gutters first. A full-width heading forces a horizontal
// split before the body can separate into columns.
fn reading_order(regions: &mut [Region], depth: usize) -> Option<()> {
    if regions.len() <= 1 {
        return Some(());
    }
    if depth > 64 {
        return None;
    }
    for axis in [0, 1] {
        regions.sort_by_key(|r| r.bounds[axis]);
        let mut end = 0;
        let mut best = None;
        for i in 1..regions.len() {
            end = end.max(regions[i - 1].bounds[axis + 2]);
            let next = regions[i].bounds[axis];
            if next >= end {
                let gap = next - end;
                if best.is_none_or(|(size, _)| gap > size) {
                    best = Some((gap, i))
                }
            }
        }
        if let Some((_, i)) = best {
            let (left, right) = regions.split_at_mut(i);
            reading_order(left, depth + 1)?;
            return reading_order(right, depth + 1);
        }
    }
    None
}

pub(super) fn detect(
    doc: &Document,
    id: ObjectId,
    rows: &[Row],
    render: impl FnOnce(bool) -> Option<TextLayout>,
) -> Option<Vec<u16>> {
    let [l, b, r, t] = crop(doc, id)?;
    let w = r - l;
    let h = t - b;
    let middle = l + w * 0.4;
    let left = rows.iter().filter(|row| row.x < middle).count();
    let multi = left >= 2 && rows.len() - left >= 2;
    let TextLayout {
        width,
        height,
        mut regions,
    } = render(multi)?;
    if width == 0 || height == 0 || regions.is_empty() || regions.len() > 500 {
        return None;
    }
    let sx = width as f32 / w;
    let sy = height as f32 / h;
    if (sx / sy - 1.).abs() > 0.025 {
        return None;
    }
    for region in &regions {
        let [x, y, u, v] = region.bounds;
        if x >= u || y >= v || u > width || v > height {
            return None;
        }
    }
    reading_order(&mut regions, 0)?;
    let mut keys = Vec::with_capacity(rows.len());
    for (i, row) in rows.iter().enumerate() {
        let x = (row.x + row.size * 0.3 - l) * sx;
        let y = (t - row.y - row.size * 0.35) * sy;
        let inside = |[a, b, c, d]: [u32; 4], pad: f32| {
            x >= a as f32 - pad && x < c as f32 + pad && y >= b as f32 - pad && y < d as f32 + pad
        };
        let index = regions
            .iter()
            .position(|reg| inside(reg.bounds, 0.))
            .or_else(|| {
                // A model can trim the first few glyphs of a heading.
                // Allow a short leading inset only if no other region fits.
                let reach = row.text.chars().take(6).count() as f32 * 0.32 * row.size * sx;
                let mut close = regions.iter().enumerate().filter(|(_, reg)| {
                    let mut bounds = reg.bounds;
                    bounds[0] = bounds[0].saturating_sub(reach as u32);
                    inside(bounds, (row.size * sy * 0.6).max(3.))
                });
                let (index, _) = close.next()?;
                close.next().is_none().then_some(index)
            })?;
        let cell = match &regions[index].cells {
            Some(cells) => cells.iter().position(|&rect| inside(rect, 0.))?,
            None => 0,
        };
        keys.push((index, cell, i as u16));
    }
    if keys.is_sorted() {
        return None;
    }
    keys.sort_unstable();
    Some(keys.into_iter().map(|(_, _, i)| i).collect())
}
