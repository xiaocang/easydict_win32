//! Pointer hit testing uses source pixels even when OCR runs on a larger bitmap.
use super::*;

pub(super) fn monitor_scale(p: Position) -> f64 {
    let (mut x, mut y) = (0, 0);
    let monitor = unsafe { MonitorFromPoint(p.point(), MONITOR_DEFAULTTONEAREST) };
    if !monitor.is_null()
        && unsafe { GetDpiForMonitor(monitor, MDT_EFFECTIVE_DPI, &mut x, &mut y) } == 0
        && x > 0
    {
        x as f64 / 96.
    } else {
        1.
    }
}

pub(super) fn capture_rect(p: Position, scale: f64, screen: Region) -> Region {
    let half = |dips: f64| (dips * scale).round_ties_even().max(24.) as i32;
    let (w, h) = (half(160.), half(32.));
    let x = (p.0 - w).max(screen.x);
    let y = (p.1 - h).max(screen.y);
    Region {
        x,
        y,
        w: (p.0 + w).min(screen.x + screen.w) - x,
        h: (p.1 + h).min(screen.y + screen.h) - y,
    }
}

// Compare squared distance first. For overlapping hits, the smallest
// enclosing rectangle wins. Equidistant near misses keep reading order.
fn rank(x: f64, y: f64, w: f64, h: f64) -> Option<(f64, f64)> {
    if !(w > 0. && h > 0.) {
        return None;
    }
    let dx = (-x).max(x - w).max(0.);
    let dy = (-y).max(y - h).max(0.);
    let distance = dx * dx + dy * dy;
    (distance <= 36.).then_some((distance, if distance == 0. { w * h } else { 0. }))
}

struct Reading {
    word: Option<WordHit>,
    heights: Vec<f64>,
}
fn pass(
    engine: &OcrEngine,
    src: Region,
    dst: Region,
    data: &[u8],
    point: Point,
) -> windows::core::Result<Reading> {
    let bitmap = bitmap::prepare(data, src, dst)?;
    let result = engine.RecognizeAsync(&bitmap)?.join()?;
    let sx = src.w as f64 / dst.w as f64;
    let sy = src.h as f64 / dst.h as f64;
    let mut best = None;
    let mut selected = None;
    let mut heights = Vec::new();
    for line in result.Lines()? {
        let (mut top, mut bottom) = (f64::INFINITY, f64::NEG_INFINITY);
        for word in line.Words()? {
            let b = word.BoundingRect()?;
            top = top.min(b.Y as f64);
            bottom = bottom.max(b.Y as f64 + b.Height as f64);
            if let Some(score) = rank(
                point.0 as f64 - b.X as f64 * sx,
                point.1 as f64 - b.Y as f64 * sy,
                b.Width as f64 * sx,
                b.Height as f64 * sy,
            ) && best.is_none_or(|previous| score < previous)
            {
                best = Some(score);
                let bounds = WordBounds::new(
                    src.x as f64 + b.X as f64 * sx,
                    src.y as f64 + b.Y as f64 * sy,
                    b.Width as f64 * sx,
                    b.Height as f64 * sy,
                );
                selected = Some((word, bounds));
            }
        }
        heights.push(bottom - top);
    }
    let word = if let Some((w, bounds)) = selected {
        normalized(&w.Text()?.to_string()).map(|text| WordHit { text, bounds })
    } else {
        None
    };
    Ok(Reading { word, heights })
}

pub(super) fn word_at(
    engine: &OcrEngine,
    r: Region,
    bytes: &[u8],
    point: Point,
    scale: f64,
    active: &dyn Fn() -> bool,
) -> windows::core::Result<Option<WordHit>> {
    if !active() {
        return Ok(None);
    }
    let max = OcrEngine::MaxImageDimension()? as i32;
    let first_size = if scale < 1.5 && r.w.max(r.h) <= max / 2 {
        Region {
            w: r.w * 2,
            h: r.h * 2,
            ..r
        }
    } else {
        r
    };
    let Reading { mut word, heights } = pass(engine, r, first_size, bytes, point)?;
    // Resample the original pixels directly, avoiding two interpolation passes.
    if active()
        && let Some(larger) = retry_region(first_size, max, heights)
        && let Ok(Reading {
            word: Some(next), ..
        }) = pass(engine, r, larger, bytes, point)
        && prefer_retry(
            word.as_ref().map_or("", |hit| hit.text.as_str()),
            &next.text,
        )
    {
        word = Some(next);
    }
    Ok(if active() {
        word.map(|mut hit| {
            hit.text = correct_il(hit.text);
            hit
        })
    } else {
        None
    })
}

// Only OCR guesses need this correction. Never rewrite accessible text.
fn correct_il(word: String) -> String {
    if !word.contains(['I', 'l'])
        || !word
            .chars()
            .all(|c| c.is_ascii_alphabetic() || matches!(c, '\'' | '’'))
    {
        return word;
    }
    let mut chars = word.chars().collect::<Vec<_>>();
    if matches!(
        chars.as_slice(),
        ['I' | 'l', '\'' | '’', 'm' | 'd']
            | ['I' | 'l', '\'' | '’', 'l', 'l']
            | ['I' | 'l', '\'' | '’', 'v', 'e']
    ) {
        chars[0] = 'I';
    } else if !chars.iter().any(|&c| c.is_ascii_lowercase() && c != 'l') {
        return word.replace('l', "I");
    } else {
        if chars[0] == 'l'
            && chars
                .get(1)
                .is_some_and(|c| "tfnsdmcgkpqvwxzjhr".contains(c.to_ascii_lowercase()))
        {
            chars[0] = 'I'
        }
        for i in 1..chars.len() {
            if chars[i] == 'I'
                && chars[i - 1].is_ascii_lowercase()
                && !(i == 2 && chars.starts_with(&['M', 'c']))
            {
                chars[i] = 'l'
            }
        }
    }
    chars.into_iter().collect()
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn dpi_and_virtual_edges() {
        let screen = Region {
            x: -1920,
            y: -1080,
            w: 3840,
            h: 2160,
        };
        for (scale, w, h) in [
            (1., 320, 64),
            (1.25, 400, 80),
            (1.5, 480, 96),
            (2., 640, 128),
        ] {
            assert_eq!(
                capture_rect(Position(0, 0), scale, screen),
                Region {
                    x: -w / 2,
                    y: -h / 2,
                    w,
                    h
                }
            );
        }
        assert_eq!(
            capture_rect(Position(-1920, -1080), 1., screen),
            Region {
                x: -1920,
                y: -1080,
                w: 160,
                h: 32
            }
        );
        assert_eq!(
            capture_rect(Position(1919, 1079), 2., screen),
            Region {
                x: 1599,
                y: 1015,
                w: 321,
                h: 65
            }
        );
    }
    #[test]
    fn hit_priority() {
        assert!(rank(0., 0., 0., 20.).is_none());
        assert!(rank(1., 1., 5., 5.).unwrap() < rank(2., 2., 8., 8.).unwrap());
        assert!(rank(1., 1., 500., 500.).unwrap() < rank(-1., 1., 5., 5.).unwrap());
        assert_eq!(rank(16., 1., 10., 10.), Some((36., 0.)));
        assert!(rank(16., -1., 10., 10.).is_none());
        assert!(rank(-2., 4., 7., 8.).unwrap() < rank(-3., 4., 7., 8.).unwrap());
    }
    #[test]
    fn corrects_english_ocr_only() {
        for (input, expected) in [
            ("HeIlo", "Hello"),
            ("WiIl", "Will"),
            ("lt", "It"),
            ("lsland", "Island"),
            ("l", "I"),
            ("l'm", "I'm"),
            ("l'll", "I'll"),
            ("l’ll", "I’ll"),
            ("l've", "I've"),
            ("l'd", "I'd"),
            ("MlCROSOFT", "MICROSOFT"),
        ] {
            assert_eq!(correct_il(input.into()), expected);
            assert_eq!(normalized(input).as_deref(), Some(input));
        }
        for input in [
            "I'll", "I’ll", "l'homme", "l'eau", "l'amour", "like", "McIntosh", "mp3", "naïve",
            "你好", "I-ll",
        ] {
            assert_eq!(correct_il(input.into()), input);
        }
    }
}
