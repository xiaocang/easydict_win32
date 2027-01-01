use super::Language;
use Language::*;

#[derive(Default)]
struct Scripts {
    han: usize,
    kana: usize,
    hangul: usize,
    latin: usize,
    other: usize,
    fallback: Option<Language>,
}

impl Scripts {
    fn count(text: &str) -> Self {
        let mut s = Self::default();
        for c in text.chars() {
            match c {
                '\u{3040}'..='\u{30ff}' | '\u{31f0}'..='\u{31ff}' | '\u{ff66}'..='\u{ff9f}' => {
                    s.kana += 1
                }
                '\u{ac00}'..='\u{d7af}' | '\u{1100}'..='\u{11ff}' | '\u{3130}'..='\u{318f}' => {
                    s.hangul += 1
                }
                '\u{3400}'..='\u{4dbf}'
                | '\u{4e00}'..='\u{9fff}'
                | '\u{f900}'..='\u{faff}'
                | '\u{20000}'..='\u{2fa1f}' => s.han += 1,
                _ if !c.is_alphabetic() => (),
                '\0'..='\u{024f}' | '\u{1e00}'..='\u{1eff}' | '\u{ff21}'..='\u{ff5a}' => {
                    s.latin += 1
                }
                _ => {
                    s.other += 1;
                    let script = match c {
                        '\u{0400}'..='\u{052f}' => Russian,
                        '\u{0600}'..='\u{06ff}' => Arabic,
                        '\u{0370}'..='\u{03ff}' => Greek,
                        '\u{0590}'..='\u{05ff}' => Hebrew,
                        '\u{0900}'..='\u{097f}' => Hindi,
                        '\u{0980}'..='\u{09ff}' => Bengali,
                        '\u{0b80}'..='\u{0bff}' => Tamil,
                        '\u{0c00}'..='\u{0c7f}' => Telugu,
                        '\u{0e00}'..='\u{0e7f}' => Thai,
                        _ => continue,
                    };
                    s.fallback.get_or_insert(script);
                }
            }
        }
        s
    }

    // WinUI DetectByScript: a quoted word shouldn't determine the language
    // of an entire sentence. Han alone can't distinguish Japanese or variants.
    fn certain(&self, pair: [Language; 2]) -> Option<Language> {
        if self.other > 0 {
            return None;
        }
        if self.kana > 0 && self.hangul == 0 {
            return (self.kana * 3 >= self.latin).then_some(Japanese);
        }
        if self.hangul > 0 && self.kana == 0 && self.han == 0 {
            return (self.hangul * 3 >= self.latin).then_some(Korean);
        }
        if self.han == 0
            || self.hangul > 0
            || self.han * 3 < self.latin
            || pair
                .iter()
                .any(|l| matches!(l, Japanese | ClassicalChinese))
        {
            return None;
        }
        let mut variants = pair
            .into_iter()
            .filter(|l| matches!(l, SimplifiedChinese | TraditionalChinese));
        let one = variants.next()?;
        variants.next().is_none().then_some(one)
    }

    fn guess(&self, pair: [Language; 2]) -> Language {
        let script = if self.kana > 0 && self.kana * 3 >= self.latin && self.kana >= self.hangul {
            Japanese
        } else if self.hangul > 0 && self.hangul * 3 >= self.latin {
            Korean
        } else if self.other > self.latin && self.fallback.is_some() {
            self.fallback.unwrap_or(English)
        } else if self.han > 0 && self.han * 3 >= self.latin {
            SimplifiedChinese
        } else {
            English
        };
        pair.into_iter()
            .find(|&l| group(l) == script)
            .unwrap_or(script)
    }
}

fn group(l: Language) -> Language {
    match l {
        TraditionalChinese | ClassicalChinese | Japanese => SimplifiedChinese,
        Ukrainian | Bulgarian => Russian,
        Persian | Urdu => Arabic,
        Auto | SimplifiedChinese | Korean | Russian | Arabic | Greek | Hebrew | Hindi | Bengali
        | Tamil | Telugu | Thai => l,
        _ => English,
    }
}

fn system_language(text: &str) -> Option<Language> {
    let tag = easydict_windows::language::detect(text)?;
    let mut language = Language::from_code(&tag);
    if language.is_auto() {
        language = Language::from_code(tag.split('-').next()?);
    }
    (!language.is_auto()).then_some(language)
}

fn infer(
    sample: &str,
    pair: [Language; 2],
    detect: impl FnOnce(&str) -> Option<Language>,
) -> Language {
    let s = Scripts::count(sample);
    if let Some(l) = s.certain(pair) {
        return l;
    }
    // Single words are unreliable for statistical detection. Preserve the
    // preferred script match for dictionary lookups and short OCR fragments.
    if s.latin + s.other >= 12 || s.han >= 4 {
        let cjk = s.han + s.kana + s.hangul;
        if cjk > 0 && s.other == 0 && s.latin > 3 * cjk {
            // Windows may report the language of a single quoted word even
            // when the surrounding sentence is much longer. Only normalize
            // the detection sample, never the text passed to translators.
            let sentence: String = sample
                .chars()
                .map(|c| {
                    if c >= '\u{0250}' && !matches!(c, '\u{1e00}'..='\u{1eff}') {
                        ' '
                    } else {
                        c
                    }
                })
                .collect();
            if let Some(l) = detect(&sentence).filter(|&l| group(l) == English) {
                return l;
            }
        } else if let Some(l) = detect(sample) {
            return l;
        }
    }
    s.guess(pair)
}

pub(super) fn direction(word: &str, first: Language, second: Language) -> (Language, Language) {
    cached_direction(word, first, second, system_language)
}

fn cached_direction(
    word: &str,
    first: Language,
    second: Language,
    detect: impl FnOnce(&str) -> Option<Language>,
) -> (Language, Language) {
    // All result cards for the same query share one detection. Retain only a
    // keyed fingerprint, not a second copy of clipboard or screenshot text.
    use std::cell::Cell;
    use std::hash::{BuildHasher, RandomState};
    thread_local! {
        static HASH:RandomState=RandomState::new();
        static LAST:Cell<Option<(u64,Language)>>=const{Cell::new(None)};
    }
    let sample = &word[..word.floor_char_boundary(word.len().min(2048))];
    let key = HASH.with(|h| h.hash_one((sample, first, second)));
    let source = LAST.with(|last| {
        if let Some((prev, l)) = last.get()
            && prev == key
        {
            return l;
        }
        let l = infer(sample, [first, second], detect);
        last.set(Some((key, l)));
        l
    });
    let target = [first, second, English, SimplifiedChinese]
        .into_iter()
        .find(|&l| l != Auto && l != source)
        .unwrap();
    (source, target)
}

pub(super) fn swapped(
    input: &str,
    first: Language,
    second: Language,
    auto: bool,
) -> Option<(Language, Language)> {
    let (source, target) = if !input.trim().is_empty() && (auto || first.is_auto()) {
        direction(input, first, second)
    } else if first.is_auto() {
        (
            if second == Language::English {
                Language::SimplifiedChinese
            } else {
                Language::English
            },
            second,
        )
    } else {
        (first, second)
    };
    (source != target).then_some((target, source))
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn winui_unambiguous_scripts_skip_system_detection() {
        for (sentence, expected) in [
            ("こんにちは世界", Japanese),
            ("東京の天気", Japanese),
            ("こんにちは world", Japanese),
            ("ㇰ", Japanese),
            ("ｶﾀｶﾅ", Japanese),
            ("안녕하세요 세계", Korean),
            ("안녕하세요 hello", Korean),
            ("ㄱㄴ", Korean),
            ("熟能生巧", SimplifiedChinese),
            ("我用 Python 写代码", SimplifiedChinese),
        ] {
            assert_eq!(
                infer(sentence, [SimplifiedChinese, English], |_| panic!(
                    "unexpected detection"
                )),
                expected
            );
        }
        assert_eq!(
            Scripts::count("熟能生巧").certain([English, TraditionalChinese]),
            Some(TraditionalChinese)
        );
    }

    #[test]
    fn ambiguous_scripts_and_quotes_preserve_the_sentence() {
        for sentence in [
            "Practice makes perfect",
            "Bonjour le monde",
            "The word 你好 means hello",
            "What does あ mean?",
            "What does 안 mean?",
            "What あ汉字汉字汉字",
            "Привет 世界",
        ] {
            assert_eq!(
                Scripts::count(sentence).certain([SimplifiedChinese, English]),
                None
            );
        }
        for pair in [
            [Japanese, English],
            [SimplifiedChinese, TraditionalChinese],
            [English, French],
        ] {
            assert_eq!(Scripts::count("熟能生巧").certain(pair), None);
        }
        for sentence in [
            "The word 你好 means hello",
            "What does あ mean?",
            "What does 안 mean?",
        ] {
            assert_eq!(
                infer(sentence, [SimplifiedChinese, English], |_| None),
                English
            );
        }
        assert_eq!(
            infer("Bonjour le monde", [English, French], |_| Some(French)),
            French
        );
        assert_eq!(
            infer("Haus", [German, English], |_| panic!("short word")),
            German
        );
        assert_eq!(infer("Привіт", [Ukrainian, English], |_| None), Ukrainian);
        assert_eq!(
            direction(&"界".repeat(5000), TraditionalChinese, English),
            (TraditionalChinese, English)
        );
    }

    #[test]
    fn cards_share_detection_until_input_or_preferences_change() {
        let text = "Le français est ma langue maternelle.";
        assert_eq!(
            cached_direction(text, English, French, |_| Some(French)),
            (French, English)
        );
        assert_eq!(
            cached_direction(text, English, French, |_| panic!("duplicate detection")),
            (French, English)
        );
        assert_eq!(
            cached_direction(text, German, French, |_| Some(French)),
            (French, German)
        );
        assert_eq!(
            cached_direction("Das ist ein neuer Satz.", German, French, |_| Some(German)),
            (German, French)
        );
    }

    #[test]
    #[ignore = "requires Windows ELS"]
    fn system_directions() {
        for (text, first, second) in [
            (
                "Bonjour le monde, comment allez-vous aujourd'hui ?",
                French,
                English,
            ),
            (
                "Please choose the language you would like to translate into.",
                English,
                French,
            ),
            (
                "這是一個繁體中文的句子，我們正在測試語言識別。",
                TraditionalChinese,
                SimplifiedChinese,
            ),
            (
                "这是一个中文句子，我们正在测试语言识别。",
                SimplifiedChinese,
                TraditionalChinese,
            ),
            ("The word 你好 means hello", English, SimplifiedChinese),
            ("What does あ mean?", English, Japanese),
            ("What does 안 mean?", English, Korean),
        ] {
            assert_eq!(direction(text, second, first), (first, second), "{text}");
            assert_eq!(direction(text, first, second), (first, second), "{text}");
        }
    }

    #[test]
    fn swap_uses_effective_direction_and_preserves_equal_languages() {
        assert_eq!(
            swapped("hello", SimplifiedChinese, English, true),
            Some((SimplifiedChinese, English))
        );
        assert_eq!(
            swapped("hello", SimplifiedChinese, English, false),
            Some((English, SimplifiedChinese))
        );
        assert_eq!(
            swapped("你好", Auto, English, false),
            Some((English, SimplifiedChinese))
        );
        assert_eq!(swapped("", English, English, false), None);
    }
    #[test]
    fn detects_direction_for_scripts_and_repeated_preferences() {
        assert_eq!(
            direction("hello", SimplifiedChinese, English),
            (English, SimplifiedChinese)
        );
        assert_eq!(
            direction("你好", SimplifiedChinese, English),
            (SimplifiedChinese, English)
        );
        assert_eq!(direction("한국", Korean, English), (Korean, English));
        assert_eq!(direction("Русский", Auto, English), (Russian, English));
        assert_eq!(
            direction("你好", SimplifiedChinese, SimplifiedChinese),
            (SimplifiedChinese, English)
        );
    }
}
