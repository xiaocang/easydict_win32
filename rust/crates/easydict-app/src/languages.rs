use super::Language;
pub(super) fn direction(word: &str, first: Language, second: Language) -> (Language, Language) {
    use Language::*;
    // Match the script to the configured language pair before choosing a
    // direction. In particular a Latin word need not be English.
    let group = |l| match l {
        TraditionalChinese | ClassicalChinese | Japanese => SimplifiedChinese,
        Ukrainian | Bulgarian => Russian,
        Persian | Urdu => Arabic,
        Auto | SimplifiedChinese | Korean | Russian | Arabic | Greek | Hebrew | Hindi | Bengali
        | Tamil | Telugu | Thai => l,
        _ => English,
    };
    let mut script = English;
    for c in word.chars() {
        script = match c {
            '\u{3040}'..='\u{30ff}' => {
                script = Japanese;
                break;
            }
            '\u{ac00}'..='\u{d7af}' => {
                script = Korean;
                break;
            }
            '\u{3400}'..='\u{9fff}' | '\u{f900}'..='\u{faff}' => SimplifiedChinese,
            '\u{0400}'..='\u{052f}' => Russian,
            '\u{0600}'..='\u{06ff}' => Arabic,
            '\u{0370}'..='\u{03ff}' => Greek,
            '\u{0590}'..='\u{05ff}' => Hebrew,
            '\u{0900}'..='\u{097f}' => Hindi,
            '\u{0980}'..='\u{09ff}' => Bengali,
            '\u{0b80}'..='\u{0bff}' => Tamil,
            '\u{0c00}'..='\u{0c7f}' => Telugu,
            '\u{0e00}'..='\u{0e7f}' => Thai,
            _ => script,
        }
    }
    let source = [first, second]
        .into_iter()
        .find(|&l| group(l) == script)
        .unwrap_or(script);
    let target = [first, second, English, SimplifiedChinese]
        .into_iter()
        .find(|&l| l != Auto && l != source)
        .unwrap();
    (source, target)
}

#[cfg(test)]
mod tests {
    use super::*;
    use Language::*;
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
