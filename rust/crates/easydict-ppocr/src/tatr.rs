//! Local Table Transformer. Coordinates are half-open page pixels.
use super::Session;
type Rect = [u32; 4];

pub struct Recognizer {
    session: Session,
    data: Vec<f32>,
}

impl Recognizer {
    pub fn open() -> Result<Self, String> {
        let session = super::layout::open_session("tatr_structure.onnx")?;
        if session.inputs().len() != 1 || session.outputs().len() != 2 {
            return Err("表格模型输入输出异常".into());
        }
        Ok(Self {
            session,
            data: Vec::new(),
        })
    }
    pub fn cells(
        &mut self,
        bgra: &[u8],
        width: u32,
        height: u32,
        crop: Rect,
    ) -> Result<Option<Vec<Rect>>, String> {
        let [l, t, r, b] = crop;
        if l >= r
            || t >= b
            || r > width
            || b > height
            || width > 3200
            || height > 3200
            || bgra.len() != (width * height * 4) as usize
        {
            return Err("表格范围无效".into());
        }
        let (w, h) = (r - l, b - t);
        if w < 16 || h < 16 {
            return Ok(None);
        }
        let scale = (800. / w.min(h) as f64).min(1000. / w.max(h) as f64);
        let nw = (w as f64 * scale).round() as usize;
        let nh = (h as f64 * scale).round() as usize;
        let plane = nw * nh;
        self.data.resize(plane * 3, 0.);
        let xs = (0..nw)
            .map(|x| (l + ((x as f64 / scale) as u32).min(w - 1)) as usize * 4)
            .collect::<Vec<_>>();
        for y in 0..nh {
            let row = ((t + ((y as f64 / scale) as u32).min(h - 1)) * width * 4) as usize;
            for (x, &offset) in xs.iter().enumerate() {
                let i = row + offset;
                let j = y * nw + x;
                self.data[j] = (bgra[i + 2] as f32 / 255. - 0.485) / 0.229;
                self.data[j + plane] = (bgra[i + 1] as f32 / 255. - 0.456) / 0.224;
                self.data[j + 2 * plane] = (bgra[i] as f32 / 255. - 0.406) / 0.225;
            }
        }
        let tensor =
            ort::value::TensorRef::from_array_view(([1usize, 3, nh, nw], self.data.as_slice()))
                .map_err(|e| e.to_string())?;
        let out = self
            .session
            .run(ort::inputs![tensor])
            .map_err(|e| e.to_string())?;
        let (shape, logits) = out[0]
            .try_extract_tensor::<f32>()
            .map_err(|e| e.to_string())?;
        let (dims, boxes) = out[1]
            .try_extract_tensor::<f32>()
            .map_err(|e| e.to_string())?;
        if shape.len() != 3
            || shape[0] != 1
            || shape[2] != 7
            || !(1..=500).contains(&shape[1])
            || &dims[..] != [1, shape[1], 4]
        {
            return Err("表格模型输出形状无效".into());
        }
        Ok(decode(crop, logits, boxes))
    }
}

fn decode([l, t, r, b]: Rect, logits: &[f32], boxes: &[f32]) -> Option<Vec<Rect>> {
    let mut hits = Vec::new();
    for (scores, pos) in logits.chunks_exact(7).zip(boxes.chunks_exact(4)) {
        if scores.iter().chain(pos).any(|n| !n.is_finite()) {
            return None;
        }
        let (kind, &peak) = scores
            .iter()
            .enumerate()
            .max_by(|a, b| a.1.total_cmp(b.1))?;
        if !matches!(kind, 1 | 2 | 5) {
            continue;
        }
        let score = 1. / scores.iter().map(|n| (n - peak).exp()).sum::<f32>();
        if score < 0.3 {
            continue;
        }
        let x = |p: f32| l + ((r - l) as f32 * p.clamp(0., 1.)).round() as u32;
        let y = |p: f32| t + ((b - t) as f32 * p.clamp(0., 1.)).round() as u32;
        let rect = [
            x(pos[0] - pos[2] / 2.),
            y(pos[1] - pos[3] / 2.),
            x(pos[0] + pos[2] / 2.),
            y(pos[1] + pos[3] / 2.),
        ];
        if rect[0] + 4 <= rect[2] && rect[1] + 4 <= rect[3] {
            hits.push((score, kind, rect))
        }
    }
    hits.sort_by(|a, b| b.0.total_cmp(&a.0));
    let mut groups: [Vec<Rect>; 3] = Default::default();
    for (_, kind, rect) in hits {
        let group = &mut groups[match kind {
            1 => 0,
            2 => 1,
            _ => 2,
        }];
        if !group
            .iter()
            .any(|&other| super::layout::iou(rect, other) > 0.8)
        {
            group.push(rect);
        }
    }
    let [mut columns, mut rows, spans] = groups;
    if rows.len() < 2 || columns.len() < 2 || rows.len() * columns.len() > 400 {
        return None;
    }
    // Share boundaries between adjacent predictions, so gaps and overlaps
    // never cause dropped or duplicated ink.
    let edges = |bands: &mut [Rect], axis: usize, start, end| {
        bands.sort_by_key(|v| v[axis] + v[axis + 2]);
        let mut cuts = vec![start];
        for pair in bands.windows(2) {
            cuts.push((pair[0][axis + 2] + pair[1][axis]) / 2)
        }
        cuts.push(end);
        cuts.windows(2).all(|p| p[0] + 4 <= p[1]).then_some(cuts)
    };
    let xs = edges(&mut columns, 0, l, r)?;
    let ys = edges(&mut rows, 1, t, b)?;
    let mut cells = Vec::new();
    let mut used = vec![false; rows.len() * columns.len()];
    for [left, top, right, bottom] in spans {
        let covered = |cuts: &[u32], lo, hi| {
            let a = cuts.windows(2).position(|p| (p[0] + p[1]) / 2 >= lo)?;
            let z = cuts.windows(2).rposition(|p| (p[0] + p[1]) / 2 < hi)?;
            (a <= z).then_some(a..z + 1)
        };
        let (Some(cx), Some(cy)) = (covered(&xs, left, right), covered(&ys, top, bottom)) else {
            continue;
        };
        if cx.len() * cy.len() < 2 {
            continue;
        }
        for y in cy.clone() {
            for x in cx.clone() {
                if std::mem::replace(&mut used[y * columns.len() + x], true) {
                    return None;
                }
            }
        }
        cells.push([xs[cx.start], ys[cy.start], xs[cx.end], ys[cy.end]]);
    }
    for (y, row) in ys.windows(2).enumerate() {
        for (x, col) in xs.windows(2).enumerate() {
            if !used[y * columns.len() + x] {
                cells.push([col[0], row[0], col[1], row[1]])
            }
        }
    }
    cells.sort_by_key(|v| (v[1], v[0]));
    (cells.len() >= 2).then_some(cells)
}
#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn merged_header_duplicate_column_and_no_object() {
        let mut logits = vec![];
        for class in [1, 1, 1, 2, 2, 5, 6] {
            let mut scores = [0.; 7];
            scores[class] = 1000.;
            logits.extend(scores);
        }
        let boxes = [
            0.25, 0.5, 0.5, 1., 0.75, 0.5, 0.5, 1., 0.251, 0.5, 0.5, 1., 0.5, 0.25, 1., 0.5, 0.5,
            0.75, 1., 0.5, 0.5, 0.25, 1., 0.5, 0.5, 0.5, 1., 1.,
        ];
        assert_eq!(
            decode([10, 20, 210, 120], &logits, &boxes).unwrap(),
            [[10, 20, 210, 70], [10, 70, 110, 120], [110, 70, 210, 120]]
        );
        logits[0] = f32::NAN;
        assert!(decode([10, 20, 210, 120], &logits, &boxes).is_none());
    }
}
