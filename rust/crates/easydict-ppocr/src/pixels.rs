//! BGRA input, detector probability map and greedy CTC decoding.
pub struct Image<'a> {
    pub bgra: &'a [u8],
    pub w: usize,
    pub h: usize,
}
#[derive(Clone, Copy, Debug, PartialEq)]
pub struct Rect {
    pub x: usize,
    pub y: usize,
    pub w: usize,
    pub h: usize,
}
pub struct Input {
    pub data: Vec<f32>,
    pub shape: [usize; 4],
}

fn detector_size(w: usize, h: usize) -> (usize, usize) {
    let ratio = (64. / w.min(h) as f64).max(1.);
    let (w, h) = (
        (w as f64 * ratio).round_ties_even(),
        (h as f64 * ratio).round_ties_even(),
    );
    let limit = (4000. / w.max(h)).min(1.);
    let side = |s: f64| {
        32 * ((s * limit).round_ties_even() / 32.)
            .round_ties_even()
            .max(1.) as usize
    };
    (side(w), side(h))
}
impl Image<'_> {
    pub fn input(&self, crop: Option<Rect>) -> Input {
        let r = crop.unwrap_or(Rect {
            x: 0,
            y: 0,
            w: self.w,
            h: self.h,
        });
        let rotate = crop.is_some() && r.h * 2 > r.w * 3;
        let (sw, sh) = if rotate { (r.h, r.w) } else { (r.w, r.h) };
        let (w, h) = if crop.is_some() {
            ((48 * sw).div_ceil(sh).clamp(1, 3200), 48)
        } else {
            detector_size(sw, sh)
        };
        // Each 8-bit channel has only 256 possible normalized values. Reuse
        // these tables across lines instead of dividing for every RGB sample.
        static DET: std::sync::LazyLock<[[f32; 256]; 3]> = std::sync::LazyLock::new(|| {
            std::array::from_fn(|c| {
                std::array::from_fn(|n| {
                    (n as f32 / 255. - [0.485, 0.456, 0.406][c]) / [0.229, 0.224, 0.225][c]
                })
            })
        });
        static REC: std::sync::LazyLock<[[f32; 256]; 3]> =
            std::sync::LazyLock::new(|| [std::array::from_fn(|n| n as f32 / 127.5 - 1.); 3]);
        let lut = if crop.is_some() { &*REC } else { &*DET };
        let x_offsets: Vec<_> = (0..w)
            .map(|x| {
                let sx = (2 * x + 1) * sw / (2 * w);
                if rotate { sx * self.w * 4 } else { sx * 4 }
            })
            .collect();
        let mut data = vec![0.; w * h * 3];
        let (red, gb) = data.split_at_mut(w * h);
        let (green, blue) = gb.split_at_mut(w * h);
        for y in 0..h {
            let sy = (2 * y + 1) * sh / (2 * h);
            let base = (r.y * self.w + r.x + if rotate { r.w - 1 - sy } else { sy * self.w }) * 4;
            let src = &self.bgra[base..];
            for (x, &offset) in x_offsets.iter().enumerate() {
                let i = y * w + x;
                red[i] = lut[0][src[offset + 2] as usize];
                green[i] = lut[1][src[offset + 1] as usize];
                blue[i] = lut[2][src[offset] as usize];
            }
        }
        Input {
            data,
            shape: [1, 3, h, w],
        }
    }

    pub fn boxes(&self, map: &mut [f32], shape: &[i64]) -> Result<Vec<Rect>, String> {
        let [.., h, w] = shape else {
            return Err("检测输出维度异常".into());
        };
        let (w, h) = (*w as usize, *h as usize);
        if shape.len() < 3
            || w == 0
            || h == 0
            || w.checked_mul(h) != Some(map.len())
            || map.len() > 16_777_216
        {
            return Err("检测输出大小异常".into());
        }
        // The detector output is consumed exactly once. Mark visited pixels
        // directly in it rather than copying the full probability map.
        let scores = map;
        for v in scores.iter_mut() {
            if !v.is_finite() {
                *v = 0.;
            } else if !(0.0..=1.).contains(v) {
                *v = 1. / (1. + (-*v).exp());
            }
        }
        let mut out = vec![];
        // Consume each horizontal run once. Only pending spans stay on
        // the stack, even when a component fills the entire screenshot.
        let mut pending = Vec::new();
        for start in 0..scores.len() {
            if scores[start] < 0.2 {
                continue;
            }
            let mut component = Component::default();
            let (x, y) = (start % w, start / w);
            component.take_run(&mut scores[y * w..][..w], x, y, &mut pending);
            let (mut left, mut top, mut right, mut bottom) = (x, y, x + 1, y + 1);
            while let Some((offset, len)) = pending.pop() {
                let (a, y) = (offset as usize % w, offset as usize / w);
                let b = a + len as usize;
                left = left.min(a);
                right = right.max(b);
                top = top.min(y);
                bottom = bottom.max(y + 1);
                // Include the two diagonal neighbours for 8-connectivity.
                for ny in [y.wrapping_sub(1), y + 1] {
                    if ny >= h {
                        continue;
                    }
                    let row = &mut scores[ny * w..][..w];
                    let mut i = a.saturating_sub(1);
                    while i <= b && i < w {
                        if row[i] >= 0.2 {
                            i = component.take_run(row, i, ny, &mut pending);
                        } else {
                            i += 1;
                        }
                    }
                }
            }
            let (bw, bh) = (right - left, bottom - top);
            if bw < 4 || bh < 4 || component.total / (component.count as f64) < 0.45 {
                continue;
            }
            let pad = (bw * bh) as f64 * 1.4 / (2 * (bw + bh)) as f64;
            let scale = |a: usize, b: usize, src: usize, dst: usize| {
                let k = dst as f64 / src as f64;
                let start = (((a as f64 - pad) * k).floor() as usize).min(dst - 1);
                let end = (((b as f64 + pad) * k).ceil() as usize).clamp(start + 1, dst);
                (start, end - start)
            };
            let (x, width) = scale(left, right, w, self.w);
            let (y, height) = scale(top, bottom, h, self.h);
            out.push(Rect {
                x,
                y,
                w: width,
                h: height,
            });
        }
        out.sort_by_key(|r| (r.y, r.x));
        Ok(out)
    }
}

#[derive(Default)]
struct Component {
    count: usize,
    total: f64,
}

impl Component {
    fn take_run(
        &mut self,
        row: &mut [f32],
        x: usize,
        y: usize,
        pending: &mut Vec<(u32, u32)>,
    ) -> usize {
        let mut left = x;
        while left > 0 && row[left - 1] >= 0.2 {
            left -= 1;
        }
        let mut end = left;
        while end < row.len() && row[end] >= 0.2 {
            self.total += std::mem::take(&mut row[end]) as f64;
            end += 1;
        }
        self.count += end - left;
        // The validated map has at most 2^24 pixels.
        pending.push(((y * row.len() + left) as u32, (end - left) as u32));
        end
    }
}

pub fn dictionary(config: &str) -> Result<Vec<String>, String> {
    let mut chars = vec![];
    let mut lines = config.lines();
    if !lines.any(|line| line.trim() == "character_dict:") {
        return Err("模型缺少字符表".into());
    }
    for line in lines {
        let Some(entry) = line.trim_start().strip_prefix("- ") else {
            break;
        };
        let v = entry.trim();
        chars.push(
            if let Some(v) = v.strip_prefix('\'').and_then(|v| v.strip_suffix('\'')) {
                v.replace("''", "'")
            } else if let Some(v) = v.strip_prefix('"').and_then(|v| v.strip_suffix('"')) {
                v.to_owned()
            } else {
                v.to_owned()
            },
        );
    }
    if chars.is_empty() {
        return Err("模型字符表为空".into());
    }
    if !chars.last().is_some_and(|c| c == " ") {
        chars.push(" ".into());
    }
    Ok(chars)
}

pub fn decode(data: &[f32], shape: &[i64], chars: &[String]) -> Result<String, String> {
    let n = chars.len() + 1;
    if shape.len() != 3
        || shape[0] != 1
        || shape[2] != n as i64
        || data.len() % n != 0
        || shape[1] != (data.len() / n) as i64
    {
        return Err("识别模型与字符表不匹配".into());
    }
    let mut text = String::new();
    let mut prev = 0;
    for row in data.chunks_exact(n) {
        let mut best = 0;
        for i in 1..n {
            if row[i] > row[best] {
                best = i;
            }
        }
        if best != 0 && best != prev {
            text.push_str(&chars[best - 1]);
        }
        prev = best;
    }
    Ok(text)
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn scale_and_rotation_preserve_channel_order() {
        assert_eq!(detector_size(1920, 1080), (1920, 1088));
        assert_eq!(detector_size(20, 20), (64, 64));
        assert_eq!(detector_size(8192, 1), (4000, 32));
        let pixels = [0, 0, 255, 255, 0, 255, 0, 255, 255, 0, 0, 255];
        let image = Image {
            bgra: &pixels,
            w: 1,
            h: 3,
        };
        let det = image.input(None);
        assert_eq!(det.data[0], (1. - 0.485) / 0.229);
        let rec = image.input(Some(Rect {
            x: 0,
            y: 0,
            w: 1,
            h: 3,
        }));
        assert_eq!(rec.shape, [1, 3, 48, 144]);
        let plane = 48 * 144;
        assert_eq!(
            [rec.data[0], rec.data[plane + 72], rec.data[2 * plane + 143]],
            [1., 1., 1.]
        );
        assert_eq!(rec.data[143], -1.);
    }

    #[test]
    fn detector_discards_noise_and_restores_reading_order() {
        let image = Image {
            bgra: &[],
            w: 200,
            h: 160,
        };
        let mut map = vec![0.; 320];
        for y in 0..4 {
            for x in 0..4 {
                map[y * 20 + x + 12] = 0.9;
                map[(y + 10) * 20 + x] = 4.;
                map[y * 20 + x] = 0.21;
            }
        }
        map[100] = f32::NAN;
        let boxes = image.boxes(&mut map, &[1, 1, 16, 20]).unwrap();
        assert_eq!(boxes.len(), 2);
        assert_eq!(boxes[0].y, 0);
        assert_eq!(boxes[1].x, 0);
        assert!(boxes[0].x > boxes[1].x);
        assert!(image.boxes(&mut map, &[1, 2, 3]).is_err());
    }

    #[test]
    fn spans_follow_diagonals_and_branch_at_image_edges() {
        let image = Image {
            bgra: &[],
            w: 12,
            h: 8,
        };
        let mut map = [
            "#...#.......",
            ".#.#........",
            "..#.........",
            ".#.#........",
            "#...#...####",
            "........#..#",
            "........#..#",
            "........####",
        ]
        .into_iter()
        .flat_map(str::bytes)
        .map(|v| if v == b'#' { 0.9 } else { 0. })
        .collect::<Vec<_>>();
        assert_eq!(
            image.boxes(&mut map, &[1, 8, 12]).unwrap(),
            [
                Rect {
                    x: 0,
                    y: 0,
                    w: 7,
                    h: 7
                },
                Rect {
                    x: 6,
                    y: 2,
                    w: 6,
                    h: 6
                },
            ]
        );
        assert!(map.iter().all(|&p| p == 0.));
    }

    #[test]
    fn ctc_collapses_repeats_and_respects_blanks() {
        let chars = dictionary("  character_dict:\n  - '你'\n  - ''''\n").unwrap();
        assert_eq!(chars, ["你", "'", " "]);
        let mut data = vec![0.; 24];
        for (i, class) in [1, 1, 0, 1, 3, 2].into_iter().enumerate() {
            data[i * 4 + class] = 1.;
        }
        assert_eq!(decode(&data, &[1, 6, 4], &chars).unwrap(), "你你 '");
        assert!(decode(&data, &[1, 8, 3], &chars).is_err());
    }
}
