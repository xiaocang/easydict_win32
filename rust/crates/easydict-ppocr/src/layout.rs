//! DocLayout-YOLO for the isolated PDF importer. No network or model downloads.
use super::Session;
use std::path::PathBuf;

const SIDE: usize = 1024;
const PLANE: usize = SIDE * SIDE;

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum Kind {
    Title,
    Body,
    Figure,
    Caption,
    Table,
    Formula,
}

#[derive(Clone, Copy, Debug)]
pub struct Detection {
    pub kind: Kind,
    pub bounds: [u32; 4],
    pub confidence: f32,
}

struct Transform {
    w: usize,
    h: usize,
    scale: f64,
    left: usize,
    top: usize,
}

impl Transform {
    fn prepare(bgra: &[u8], w: usize, h: usize, data: &mut Vec<f32>) -> Result<Self, String> {
        if !(1..=3200).contains(&w) || !(1..=3200).contains(&h) || bgra.len() != 4 * w * h {
            return Err("无效的 PDF 页面像素".into());
        }
        let scale = SIDE as f64 / w.max(h) as f64;
        let size = |x: usize| ((x as f64 * scale).round_ties_even() as usize).clamp(1, SIDE);
        let (width, height) = (size(w), size(h));
        let (left, top) = ((SIDE - width) / 2, (SIDE - height) / 2);
        data.clear();
        data.resize(PLANE * 3, 114. / 255.);
        let indices: Vec<_> = (0..width)
            .map(|x| 4 * (x * w.max(h) / SIDE).min(w - 1))
            .collect();
        for y in 0..height {
            let src = 4 * w * (y * w.max(h) / SIDE).min(h - 1);
            let dst = (top + y) * SIDE + left;
            for (x, &i) in indices.iter().enumerate() {
                let p = &bgra[src + i..];
                data[dst + x] = p[2] as f32 / 255.;
                data[dst + x + PLANE] = p[1] as f32 / 255.;
                data[dst + x + 2 * PLANE] = p[0] as f32 / 255.;
            }
        }
        Ok(Self {
            w,
            h,
            scale,
            left,
            top,
        })
    }

    fn decode(&self, shape: &[i64], data: &[f32]) -> Result<Vec<Detection>, String> {
        let mut hits = vec![];
        let mut push = |xy: [f32; 4], score: f32, class: usize| {
            if !(0.25..=1.).contains(&score) || !xy.iter().all(|x| x.is_finite()) {
                return;
            }
            let kind = match class {
                0 => Kind::Title,
                1 => Kind::Body,
                2 | 3 => Kind::Figure,
                4 | 6 | 7 | 9 => Kind::Caption,
                5 => Kind::Table,
                8 => Kind::Formula,
                _ => return,
            };
            let coord = |p: f32, pad: usize, max: usize| {
                ((p as f64 - pad as f64) / self.scale)
                    .round()
                    .clamp(0., max as f64) as u32
            };
            let [l, t, r, b] = xy;
            let bounds = [
                coord(l, self.left, self.w),
                coord(t, self.top, self.h),
                coord(r, self.left, self.w),
                coord(b, self.top, self.h),
            ];
            if bounds[0] < bounds[2] && bounds[1] < bounds[3] {
                hits.push(Detection {
                    kind,
                    bounds,
                    confidence: score,
                })
            }
        };
        match shape {
            [1, n, 6] if *n != 14 && (1..=65536).contains(n) && data.len() == *n as usize * 6 => {
                for row in data.chunks_exact(6) {
                    if (0.0..=9.).contains(&row[5]) {
                        push(
                            [row[0], row[1], row[2], row[3]],
                            row[4],
                            row[5].round() as usize,
                        )
                    }
                }
            }
            [1, 14, n] if (1..=65536).contains(n) && data.len() == *n as usize * 14 => {
                let stride = *n as usize;
                for i in 0..stride {
                    let v = |c: usize| data[c * stride + i];
                    let best = (0..10)
                        .max_by(|a, b| v(4 + a).total_cmp(&v(4 + b)))
                        .unwrap();
                    let (x, y, w, h) = (v(0), v(1), v(2) / 2., v(3) / 2.);
                    push([x - w, y - h, x + w, y + h], v(4 + best), best)
                }
            }
            _ => return Err(format!("版面模型输出维度异常 {shape:?}")),
        }
        hits.sort_by(|a, b| b.confidence.total_cmp(&a.confidence));
        let mut kept: Vec<Detection> = vec![];
        for hit in hits {
            if !spurious_table(&hit, &kept)
                && !kept
                    .iter()
                    .any(|d| d.kind == hit.kind && iou(d.bounds, hit.bounds) > 0.45)
            {
                kept.push(hit);
                if kept.len() > 500 {
                    return Err("页面区域过多".into());
                }
            }
        }
        Ok(kept)
    }
}

// At some display scales a pair of high-confidence text columns also
// produces a weak table proposal enclosing both. Resolve it before TATR
// so an unavailable table model cannot discard a valid column layout.
fn spurious_table(hit: &Detection, kept: &[Detection]) -> bool {
    if hit.kind != Kind::Table || hit.confidence >= 0.5 {
        return false;
    }
    let mut area = 0u64;
    let mut right = 0;
    let [l, t, r, b] = hit.bounds;
    let mut columns = kept
        .iter()
        .filter(|d| d.kind == Kind::Body && d.confidence >= hit.confidence + 0.25)
        .collect::<Vec<_>>();
    columns.sort_by_key(|d| d.bounds[0]);
    let mut count = 0;
    for column in columns {
        let [x, y, u, v] = column.bounds;
        let h = v.min(b).saturating_sub(y.max(t));
        let w = u.min(r).saturating_sub(x.max(l));
        if x < right || h * 4 < (b - t) * 3 || w * 4 < (u - x) * 3 {
            continue;
        }
        right = u;
        count += 1;
        area += u64::from(w) * u64::from(h);
    }
    count >= 2 && area * 10 >= u64::from(r - l) * u64::from(b - t) * 7
}

pub(crate) fn iou([l, t, r, b]: [u32; 4], [x, y, u, v]: [u32; 4]) -> f32 {
    let common = r.min(u).saturating_sub(l.max(x)) * b.min(v).saturating_sub(t.max(y));
    common as f32 / ((r - l) * (b - t) + (u - x) * (v - y) - common) as f32
}

pub struct Detector {
    session: Session,
    data: Vec<f32>,
}

pub fn directory() -> Option<PathBuf> {
    let dir = PathBuf::from(std::env::var_os("LOCALAPPDATA")?).join("Easydict/Models");
    dir.is_absolute().then_some(dir)
}

impl Detector {
    pub fn open() -> Result<Self, String> {
        let session = open_session("doclayout_yolo.onnx")?;
        if session.inputs().len() != 1 || session.outputs().is_empty() {
            return Err("版面模型输入输出异常".into());
        }
        Ok(Self {
            session,
            data: Vec::new(),
        })
    }

    pub fn detect(
        &mut self,
        pixels: &[u8],
        width: u32,
        height: u32,
    ) -> Result<Vec<Detection>, String> {
        let transform =
            Transform::prepare(pixels, width as usize, height as usize, &mut self.data)?;
        let tensor =
            ort::value::TensorRef::from_array_view(([1usize, 3, SIDE, SIDE], self.data.as_slice()))
                .map_err(|e| e.to_string())?;
        let out = self
            .session
            .run(ort::inputs![tensor])
            .map_err(|e| e.to_string())?;
        let (shape, values) = out[0]
            .try_extract_tensor::<f32>()
            .map_err(|e| e.to_string())?;
        transform.decode(shape, values)
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn weak_table_enclosing_two_strong_columns() {
        let columns = [
            Detection {
                kind: Kind::Body,
                confidence: 0.94,
                bounds: [414, 127, 715, 882],
            },
            Detection {
                kind: Kind::Body,
                confidence: 0.89,
                bounds: [54, 128, 337, 884],
            },
        ];
        let mut table = Detection {
            kind: Kind::Table,
            confidence: 0.26,
            bounds: [52, 122, 718, 882],
        };
        assert!(spurious_table(&table, &columns));
        assert!(!spurious_table(&table, &columns[..1]));
        table.confidence = 0.8;
        assert!(!spurious_table(&table, &columns));
    }
    #[test]
    fn letterbox_classwise_suppression_and_raw_anchors() {
        let mut data = vec![];
        let t =
            Transform::prepare(&[0, 51, 255, 255, 255, 255, 255, 255], 2, 1, &mut data).unwrap();
        assert_eq!(data[0], 114. / 255.);
        assert_eq!(data[256 * SIDE], 1.);
        assert_eq!(data[PLANE + 256 * SIDE], 0.2);
        assert_eq!(data[2 * PLANE + 256 * SIDE], 0.);
        let rows = [
            0., 0., 1024., 1024., 0.8, 1., 0., 256., 1024., 768., 0.9, 1., 0., 256., 1024., 768.,
            0.7, 3., 0., 0., 1024., 1024., 0.1, 4.,
        ];
        let hits = t.decode(&[1, 4, 6], &rows).unwrap();
        assert_eq!(hits.len(), 2);
        assert_eq!(hits[0].confidence, 0.9);
        assert_eq!(hits[0].bounds, [0, 0, 2, 1]);
        assert_eq!(hits[1].kind, Kind::Figure);
        let mut raw = [0.; 14];
        raw[..4].copy_from_slice(&[512., 512., 1024., 512.]);
        raw[9] = 0.95;
        assert_eq!(t.decode(&[1, 14, 1], &raw).unwrap()[0].kind, Kind::Table);
        assert!(t.decode(&[1, 14, 2], &raw).is_err());
    }

    #[test]
    #[ignore = "requires local DocLayout-YOLO"]
    fn installed_detector() {
        let mut d = Detector::open().unwrap();
        let pixels = vec![255; 640 * 900 * 4];
        for _ in 0..2 {
            let start = std::time::Instant::now();
            let boxes = d.detect(&pixels, 640, 900).unwrap();
            eprintln!("{boxes:?} {:?}", start.elapsed());
            assert!(boxes.is_empty());
        }
    }
}

pub(crate) fn open_session(name: &str) -> Result<Session, String> {
    let dir = directory().ok_or("未找到版面模型目录")?;
    let file = dir.join(name);
    if !file.is_file() {
        return Err(format!("未安装 {name}"));
    }
    let dll = dir.join("onnxruntime.dll");
    let env = super::runtime(Some(dll))?;
    let session = Session::builder(&env)
        .map_err(|e| e.to_string())?
        .with_intra_threads(4)
        .map_err(|e| e.to_string())?
        .with_inter_threads(1)
        .map_err(|e| e.to_string())?
        .commit_from_file(file)
        .map_err(|e| e.to_string())?;
    Ok(session)
}
