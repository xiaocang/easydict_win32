//! PDF block rules shared with WinUI's FormulaPreservationService.
use regex::{Regex, RegexBuilder};
use std::ops::Range;

const FONT: &str = r"CM[^R]|CMSY|CMMI|CMEX|MS\.M|MSAM|MSBM|XY|MT\w*Math|Symbol|Euclid|Mathematica|MathematicalPi|STIX|\bBL\b|\bRM\b|\bEU\b|\bLA\b|\bRS\b|LINE|LCIRCLE|TeX-|rsfs|txsy|wasy|stmary|\w+Sym\w*|\b\w{1,5}Math\w*";
const CHAR: &str = r"[\u2200-\u22FF\u2100-\u214F\u0370-\u03FF\u2070-\u209F\u00B2\u00B3\u00B9\u2150-\u218F\u27C0-\u27EF\u2980-\u29FF\u02B0-\u02FF\u0300-\u036F\u200B-\u200D]";

pub struct FormulaRules {
    font: Regex,
    chars: Regex,
}
impl FormulaRules {
    pub fn new(font: &str, chars: &str) -> Result<Self, &'static str> {
        fn compile(s: &str, default: &str, case: bool) -> Option<Regex> {
            let s = s.trim();
            if s.len() > 4096 {
                return None;
            }
            RegexBuilder::new(if s.is_empty() { default } else { s })
                .case_insensitive(case)
                .size_limit(2 << 20)
                .build()
                .ok()
        }
        Ok(Self {
            font: compile(font, FONT, true).ok_or("公式字体正则表达式无效或过于复杂")?,
            chars: compile(chars, CHAR, false).ok_or("公式字符正则表达式无效或过于复杂")?,
        })
    }
    pub(crate) fn font(&self, name: &str) -> bool {
        self.font.is_match(
            name.split_once('+')
                .filter(|(_, s)| !s.is_empty())
                .map_or(name, |(_, s)| s),
        )
    }
    pub(crate) fn block(&self, s: &str) -> bool {
        let mut digits = 0;
        let mut letters = 0;
        let mut count = 0;
        let mut len = 0;
        for c in s.chars() {
            len += c.len_utf16();
            if c == '\u{fffd}' {
                count += 1
            } else if c.is_ascii_digit() {
                digits += 1
            } else if c.is_alphabetic() {
                letters += 1
            }
        }
        if digits > 0 && letters <= 8 && digits * 100 >= (digits + letters) * 65 {
            return true;
        }
        count * 5 > len || self.chars.find_iter(s).nth(len / 5 - count).is_some()
    }
}

/// Byte ranges refer to occurrences, not strings. Identical labels in a
/// different font elsewhere on the page may still need translation.
#[derive(Default, Debug, Clone, serde::Serialize, serde::Deserialize)]
pub struct Protected(Vec<(usize, usize)>);
impl Protected {
    pub(crate) fn empty(&self) -> bool {
        self.0.is_empty()
    }
    pub(crate) fn add(&mut self, r: Range<usize>, separator: usize) {
        if let Some(prev) = self.0.last_mut()
            && prev.1 + separator == r.start
        {
            prev.1 = r.end
        } else {
            self.0.push((r.start, r.end))
        }
    }
    pub(crate) fn gaps(&self, source: &str) -> Vec<Range<usize>> {
        let mut start = 0;
        let mut gaps = vec![];
        for &(a, b) in &self.0 {
            if a < start || a >= b || source.get(a..b).is_none() {
                return vec![];
            }
            if start < a {
                gaps.push(start..a)
            }
            start = b;
        }
        if start < source.len() {
            gaps.push(start..source.len())
        }
        gaps
    }
    pub fn context<'a>(&self, source: &'a str) -> std::borrow::Cow<'a, str> {
        if self.empty() {
            return source.into();
        }
        let mut filtered = String::with_capacity(source.len());
        for gap in self.gaps(source) {
            if !filtered.is_empty() {
                filtered.push_str("\n\n");
            }
            filtered.push_str(&source[gap]);
        }
        filtered.into()
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn winui_density_and_patterns() {
        let r = FormulaRules::new("", "").unwrap();
        assert!(r.font("ABCDEF+cmmi10"));
        assert!(!r.font("CMMIAB+CMR10"));
        assert!(!r.block("a∑bcd"));
        assert!(r.block("a∑bc"));
        assert!(!r.block("😀∑bc"));
        assert!(r.block("x�"));
        assert!(r.block("base 512 512 5.29 24.9"));
        assert!(!r.block("Section 42"));
        let custom = FormulaRules::new("^Special$", "X").unwrap();
        assert!(custom.font("A+special"));
        assert!(!custom.font("Symbol"));
        assert!(!custom.block("∑xx"));
        assert!(custom.block("Xxx"));
        assert!(FormulaRules::new("", "[").is_err());
    }
}
