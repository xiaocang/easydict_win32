use super::Capture;
use easydict_document::pdf::Region;
use easydict_ppocr::layout::{Detector, Kind};

/// The importer owns one session for the entire job. Loading failure or
/// incompatible output disables model retries until the next import.
pub(super) enum Layout {
    Off,
    Auto {
        force: bool,
        session: Option<Box<Detector>>,
    },
}
impl Layout {
    pub fn new(mode: &str) -> Self {
        match mode {
            "Auto" | "" | "OnnxLocal" => Self::Auto {
                force: mode == "OnnxLocal",
                session: None,
            },
            _ => Self::Off,
        }
    }

    pub fn regions(&mut self, image: &Capture) -> Option<Vec<Region>> {
        let Self::Auto { force, session } = self else {
            return None;
        };
        if !*force && !complex(image) {
            return None;
        }
        if session.is_none() {
            let Ok(detector) = Detector::open() else {
                *self = Self::Off;
                return None;
            };
            *session = Some(Box::new(detector));
        }
        let Ok(hits) = session
            .as_mut()?
            .detect(&image.bgra, image.width, image.height)
        else {
            *self = Self::Off;
            return None;
        };
        // Tables have their own rule-preserving pipeline. Don't turn
        // unmatched table borders into running text.
        if hits.iter().any(|d| d.kind == Kind::Table) {
            return None;
        }
        let regions = hits
            .into_iter()
            .map(|hit| Region {
                bounds: hit.bounds,
                preserve: matches!(hit.kind, Kind::Figure | Kind::Formula),
            })
            .collect::<Vec<_>>();
        (regions.len() > 1 && regions.iter().any(|r| !r.preserve)).then_some(regions)
    }
}

// Sample every fourth row before loading a 75 MB model. Normal short,
// single-column scans and blank pages need only the local OCR engine.
fn complex(image: &Capture) -> bool {
    let w = image.width as usize;
    if w < 320 || image.height < 320 {
        return false;
    }
    let mut split = 0;
    let mut dense = 0;
    for row in image.bgra.chunks_exact(4 * w).step_by(4) {
        let mut prior = None;
        let mut gap = false;
        let mut ink = 0;
        for (x, p) in row.chunks_exact(4).enumerate() {
            let min = p[0].min(p[1]).min(p[2]);
            if min > 210 {
                continue;
            }
            if p[0].max(p[1]).max(p[2]) - min > 40 {
                return true;
            }
            if let Some(last) = prior
                && x - last > w / 20
            {
                gap = true
            }
            ink += 1;
            prior = Some(x)
        }
        if gap {
            split += 1
        }
        if ink > w / 3 {
            dense += 1
        }
        if split >= 5 || dense >= 10 {
            return true;
        }
    }
    false
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn auto_skips_blank_and_simple_scans_and_respects_heuristic() {
        let mut image = Capture {
            width: 512,
            height: 512,
            bgra: vec![255; 512 * 512 * 4],
        };
        assert!(!complex(&image));
        for y in 20..48 {
            image.bgra[(y * 512 + 22) * 4..(y * 512 + 60) * 4].fill(0);
        }
        assert!(!complex(&image));
        for y in 20..48 {
            image.bgra[(y * 512 + 322) * 4..(y * 512 + 360) * 4].fill(0);
        }
        assert!(complex(&image));
        for mode in ["Heuristic", "VisionLLM"] {
            assert!(Layout::new(mode).regions(&image).is_none());
        }
    }
}
