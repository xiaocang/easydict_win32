//! Reading order and word boundaries for Windows OCR, matching WinUI OcrTextMerger.
#[derive(Debug)]
pub(super) struct Word {
    pub text: String,
    pub x: f64,
    pub width: f64,
}

pub(super) struct Line {
    pub text: String,
    pub x: f64,
    pub y: f64,
    pub height: f64,
}

fn cjk(c: char) -> bool {
    matches!(c as u32,0x4e00..=0x9fff | 0x3400..=0x4dbf | 0xf900..=0xfaff |
        0x3000..=0x30ff | 0xac00..=0xd7af | 0xff00..=0xffef)
}

fn separates(previous: &Word, current: &Word, rotated: bool, index: usize) -> bool {
    let (a, b) = (&previous.text, &current.text);
    let (Some(last), Some(first)) = (a.chars().next_back(), b.chars().next()) else {
        return false;
    };
    if cjk(last) && cjk(first) || "([{“‘".contains(last) {
        return false;
    }
    // For rotated lines the axis-aligned word boxes may overlap even across spaces.
    let tight = if rotated {
        index > 1 && matches!(a.as_str(), "-" | "/" | "\\")
    } else {
        let gap = current.x - (previous.x + previous.width);
        let mean = (previous.width + current.width)
            / (a.encode_utf16().count() + b.encode_utf16().count()) as f64;
        mean > 0. && gap <= 0.3 * mean
    };
    if !rotated && tight && last.is_ascii_alphabetic() && first.is_ascii_alphabetic() {
        return false;
    }
    const PUNCT: &str = ")]},.;:!?%”’";
    const JOINERS: &str = "-‐‑‒–—/\\";
    if first == '.' && b.len() > 1 {
        return !(tight || (rotated && b.chars().all(|c| PUNCT.contains(c))));
    }
    if PUNCT.contains(first) {
        return !(b.chars().all(|c| PUNCT.contains(c)) || (!rotated && tight));
    }
    if JOINERS.contains(last) {
        return !(tight || (rotated && a != "-"));
    }
    if JOINERS.contains(first) {
        return if rotated {
            b.chars().count() != 1
        } else {
            !tight
        };
    }
    true
}

pub(super) fn merge_words(words: &[Word], rotated: bool) -> String {
    let mut text = String::new();
    for (i, word) in words.iter().enumerate() {
        if i > 0 && separates(&words[i - 1], word, rotated, i) {
            text.push(' ');
        }
        text.push_str(&word.text);
    }
    text
}

pub(super) fn merge_lines(mut lines: Vec<Line>) -> String {
    let (sum, count) = lines
        .iter()
        .filter(|l| l.height > 0.)
        .fold((0., 0usize), |(s, n), l| (s + l.height, n + 1));
    let tolerance = if count == 0 {
        10.
    } else {
        0.5 * sum / count as f64
    };
    lines.sort_by(|a, b| a.y.total_cmp(&b.y));
    let mut start = 0;
    while start < lines.len() {
        let mut end = start + 1;
        let mut sum = lines[start].y;
        while end < lines.len() && (lines[end].y - sum / (end - start) as f64).abs() <= tolerance {
            sum += lines[end].y;
            end += 1;
        }
        lines[start..end].sort_by(|a, b| a.x.total_cmp(&b.x));
        start = end;
    }
    lines
        .into_iter()
        .map(|line| line.text)
        .collect::<Vec<_>>()
        .join("\r\n")
}

#[cfg(test)]
mod tests {
    use super::*;
    fn words(parts: &[&str], gap: f64, rotated: bool) -> String {
        let mut x = 0.;
        let words = parts
            .iter()
            .map(|part| {
                let width = part.chars().count() as f64 * 10.;
                let word = Word {
                    text: part.to_string(),
                    x,
                    width,
                };
                x += width + gap;
                word
            })
            .collect::<Vec<_>>();
        merge_words(&words, rotated)
    }
    #[test]
    fn mixed_scripts_and_punctuation() {
        for rotated in [false, true] {
            assert_eq!(
                words(
                    &["你", "好", "，", "世界", "！", "Rust", "OCR", "."],
                    12.,
                    rotated
                ),
                "你好，世界！ Rust OCR."
            );
            assert_eq!(
                words(&["ひ", "ら", "カ", "ナ", "한", "국", "Ａ"], 12., rotated),
                "ひらカナ한국Ａ"
            );
            assert_eq!(
                words(&["(", "read", "me", ")", ",", "yes", "!"], 8., rotated),
                "(read me), yes!"
            );
            assert_eq!(words(&["a", "", "b"], 8., rotated), "ab");
            assert_eq!(words(&[], 0., rotated), "");
        }
    }
    #[test]
    fn spacing_tracks_gaps_for_extensions_times_and_hyphens() {
        for (parts, joined, spaced) in [
            (vec!["file", ".txt"], "file.txt", "file .txt"),
            (vec!["12", ":30"], "12:30", "12 :30"),
            (
                vec!["one", "-", "two", "/", "three"],
                "one-two/three",
                "one - two / three",
            ),
            (vec!["read", "me", "..."], "readme...", "read me ..."),
            (vec!["run", "--option"], "run--option", "run --option"),
        ] {
            assert_eq!(words(&parts, 3., false), joined);
            assert_eq!(words(&parts, 5., false), spaced);
        }
    }
    #[test]
    fn rotated_lines_ignore_overlapping_boxes() {
        assert_eq!(
            words(&["save", "as", ".txt", "."], -5., true),
            "save as .txt."
        );
        assert_eq!(words(&["well", "-", "known"], -2., true), "well-known");
        assert_eq!(
            words(&["-", "list", "--option"], -2., true),
            "- list --option"
        );
    }
    #[test]
    fn rows_use_running_mean_and_stable_left_to_right_order() {
        let line = |x, y, height, text: &str| Line {
            x,
            y,
            height,
            text: text.into(),
        };
        for h in [0., 20.] {
            assert_eq!(
                merge_lines(vec![
                    line(0., 30., h, "last"),
                    line(30., 0., h, "right"),
                    line(0., 8., h, "left"),
                    line(15., 13., h, "middle")
                ]),
                "left\r\nmiddle\r\nright\r\nlast"
            );
        }
        assert_eq!(merge_lines(vec![]), "");
    }
}
