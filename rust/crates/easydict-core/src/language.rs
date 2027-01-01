//! Language catalog migrated from WinUI `Language` and `LanguageExtensions`.
//!
//! Codes are the legacy settings/BCP-47-compatible short identifiers. Provider
//! crates map them to service-specific request codes where required.

/// All language states known by the legacy application. `Auto` is only valid
/// as a source language; target selection skips index zero.
#[repr(u8)]
#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash)]
pub enum Language {
    Auto = 0,
    SimplifiedChinese,
    TraditionalChinese,
    Japanese,
    Korean,
    English,
    German,
    Dutch,
    Swedish,
    Norwegian,
    Danish,
    French,
    Spanish,
    Portuguese,
    Italian,
    Romanian,
    Russian,
    Polish,
    Czech,
    Ukrainian,
    Bulgarian,
    Slovak,
    Slovenian,
    Estonian,
    Latvian,
    Lithuanian,
    Greek,
    Hungarian,
    Finnish,
    Turkish,
    Arabic,
    Persian,
    Hebrew,
    Hindi,
    Bengali,
    Tamil,
    Telugu,
    Urdu,
    Vietnamese,
    Thai,
    Indonesian,
    Malay,
    Filipino,
    ClassicalChinese,
}

impl Language {
    pub const ALL: [Self; 44] = [
        Self::Auto,
        Self::SimplifiedChinese,
        Self::TraditionalChinese,
        Self::Japanese,
        Self::Korean,
        Self::English,
        Self::German,
        Self::Dutch,
        Self::Swedish,
        Self::Norwegian,
        Self::Danish,
        Self::French,
        Self::Spanish,
        Self::Portuguese,
        Self::Italian,
        Self::Romanian,
        Self::Russian,
        Self::Polish,
        Self::Czech,
        Self::Ukrainian,
        Self::Bulgarian,
        Self::Slovak,
        Self::Slovenian,
        Self::Estonian,
        Self::Latvian,
        Self::Lithuanian,
        Self::Greek,
        Self::Hungarian,
        Self::Finnish,
        Self::Turkish,
        Self::Arabic,
        Self::Persian,
        Self::Hebrew,
        Self::Hindi,
        Self::Bengali,
        Self::Tamil,
        Self::Telugu,
        Self::Urdu,
        Self::Vietnamese,
        Self::Thai,
        Self::Indonesian,
        Self::Malay,
        Self::Filipino,
        Self::ClassicalChinese,
    ];

    pub fn code(self) -> &'static str {
        match self {
            Self::Auto => "auto",
            Self::SimplifiedChinese => "zh",
            Self::TraditionalChinese => "zh-tw",
            Self::Japanese => "ja",
            Self::Korean => "ko",
            Self::English => "en",
            Self::German => "de",
            Self::Dutch => "nl",
            Self::Swedish => "sv",
            Self::Norwegian => "no",
            Self::Danish => "da",
            Self::French => "fr",
            Self::Spanish => "es",
            Self::Portuguese => "pt",
            Self::Italian => "it",
            Self::Romanian => "ro",
            Self::Russian => "ru",
            Self::Polish => "pl",
            Self::Czech => "cs",
            Self::Ukrainian => "uk",
            Self::Bulgarian => "bg",
            Self::Slovak => "sk",
            Self::Slovenian => "sl",
            Self::Estonian => "et",
            Self::Latvian => "lv",
            Self::Lithuanian => "lt",
            Self::Greek => "el",
            Self::Hungarian => "hu",
            Self::Finnish => "fi",
            Self::Turkish => "tr",
            Self::Arabic => "ar",
            Self::Persian => "fa",
            Self::Hebrew => "he",
            Self::Hindi => "hi",
            Self::Bengali => "bn",
            Self::Tamil => "ta",
            Self::Telugu => "te",
            Self::Urdu => "ur",
            Self::Vietnamese => "vi",
            Self::Thai => "th",
            Self::Indonesian => "id",
            Self::Malay => "ms",
            Self::Filipino => "tl",
            Self::ClassicalChinese => "zh-classical",
        }
    }

    pub fn display_name(self) -> &'static str {
        match self {
            Self::Auto => "Auto Detect",
            Self::SimplifiedChinese => "Chinese (Simplified)",
            Self::TraditionalChinese => "Chinese (Traditional)",
            Self::Japanese => "Japanese",
            Self::Korean => "Korean",
            Self::English => "English",
            Self::German => "German",
            Self::Dutch => "Dutch",
            Self::Swedish => "Swedish",
            Self::Norwegian => "Norwegian",
            Self::Danish => "Danish",
            Self::French => "French",
            Self::Spanish => "Spanish",
            Self::Portuguese => "Portuguese",
            Self::Italian => "Italian",
            Self::Romanian => "Romanian",
            Self::Russian => "Russian",
            Self::Polish => "Polish",
            Self::Czech => "Czech",
            Self::Ukrainian => "Ukrainian",
            Self::Bulgarian => "Bulgarian",
            Self::Slovak => "Slovak",
            Self::Slovenian => "Slovenian",
            Self::Estonian => "Estonian",
            Self::Latvian => "Latvian",
            Self::Lithuanian => "Lithuanian",
            Self::Greek => "Greek",
            Self::Hungarian => "Hungarian",
            Self::Finnish => "Finnish",
            Self::Turkish => "Turkish",
            Self::Arabic => "Arabic",
            Self::Persian => "Persian",
            Self::Hebrew => "Hebrew",
            Self::Hindi => "Hindi",
            Self::Bengali => "Bengali",
            Self::Tamil => "Tamil",
            Self::Telugu => "Telugu",
            Self::Urdu => "Urdu",
            Self::Vietnamese => "Vietnamese",
            Self::Thai => "Thai",
            Self::Indonesian => "Indonesian",
            Self::Malay => "Malay",
            Self::Filipino => "Filipino",
            Self::ClassicalChinese => "Classical Chinese",
        }
    }

    /// Compact selectors use the WinUI zh-CN resource labels.
    pub fn compact_label(self) -> &'static str {
        match self {
            Self::Auto => "自动",
            Self::SimplifiedChinese => "简体中文",
            Self::TraditionalChinese => "繁体中文",
            Self::Japanese => "日语",
            Self::Korean => "韩语",
            Self::English => "英语",
            Self::German => "德语",
            Self::Dutch => "荷兰语",
            Self::Swedish => "瑞典语",
            Self::Norwegian => "挪威语",
            Self::Danish => "丹麦语",
            Self::French => "法语",
            Self::Spanish => "西班牙语",
            Self::Portuguese => "葡萄牙语",
            Self::Italian => "意大利语",
            Self::Romanian => "罗马尼亚语",
            Self::Russian => "俄语",
            Self::Polish => "波兰语",
            Self::Czech => "捷克语",
            Self::Ukrainian => "乌克兰语",
            Self::Bulgarian => "保加利亚语",
            Self::Slovak => "斯洛伐克语",
            Self::Slovenian => "斯洛文尼亚语",
            Self::Estonian => "爱沙尼亚语",
            Self::Latvian => "拉脱维亚语",
            Self::Lithuanian => "立陶宛语",
            Self::Greek => "希腊语",
            Self::Hungarian => "匈牙利语",
            Self::Finnish => "芬兰语",
            Self::Turkish => "土耳其语",
            Self::Arabic => "阿拉伯语",
            Self::Persian => "波斯语",
            Self::Hebrew => "希伯来语",
            Self::Hindi => "印地语",
            Self::Bengali => "孟加拉语",
            Self::Tamil => "泰米尔语",
            Self::Telugu => "泰卢固语",
            Self::Urdu => "乌尔都语",
            Self::Vietnamese => "越南语",
            Self::Thai => "泰语",
            Self::Indonesian => "印尼语",
            Self::Malay => "马来语",
            Self::Filipino => "菲律宾语",
            Self::ClassicalChinese => "文言文",
        }
    }

    /// BCP-47 locale used by Windows speech voices and legacy TTS selection.
    pub fn bcp47(self) -> &'static str {
        match self {
            Self::Auto => "en-US",
            Self::SimplifiedChinese => "zh-CN",
            Self::TraditionalChinese => "zh-TW",
            Self::Japanese => "ja-JP",
            Self::Korean => "ko-KR",
            Self::English => "en-US",
            Self::German => "de-DE",
            Self::Dutch => "nl-NL",
            Self::Swedish => "sv-SE",
            Self::Norwegian => "nb-NO",
            Self::Danish => "da-DK",
            Self::French => "fr-FR",
            Self::Spanish => "es-ES",
            Self::Portuguese => "pt-BR",
            Self::Italian => "it-IT",
            Self::Romanian => "ro-RO",
            Self::Russian => "ru-RU",
            Self::Polish => "pl-PL",
            Self::Czech => "cs-CZ",
            Self::Ukrainian => "uk-UA",
            Self::Bulgarian => "bg-BG",
            Self::Slovak => "sk-SK",
            Self::Slovenian => "sl-SI",
            Self::Estonian => "et-EE",
            Self::Latvian => "lv-LV",
            Self::Lithuanian => "lt-LT",
            Self::Greek => "el-GR",
            Self::Hungarian => "hu-HU",
            Self::Finnish => "fi-FI",
            Self::Turkish => "tr-TR",
            Self::Arabic => "ar-SA",
            Self::Persian => "fa-IR",
            Self::Hebrew => "he-IL",
            Self::Hindi => "hi-IN",
            Self::Bengali => "bn-IN",
            Self::Tamil => "ta-IN",
            Self::Telugu => "te-IN",
            Self::Urdu => "ur-PK",
            Self::Vietnamese => "vi-VN",
            Self::Thai => "th-TH",
            Self::Indonesian => "id-ID",
            Self::Malay => "ms-MY",
            Self::Filipino => "fil-PH",
            Self::ClassicalChinese => "zh-CN",
        }
    }

    /// Parses a legacy settings code, ISO code or WinUI display-name alias.
    /// Unknown values fall back to `Auto`, matching `LanguageExtensions.FromCode`.
    pub fn from_code(code: &str) -> Self {
        let normalized = code.trim().to_ascii_lowercase().replace('_', "-");
        match normalized.as_str() {
            "" | "auto" | "automatic" => Self::Auto,
            "zh"
            | "zh-cn"
            | "zh-chs"
            | "zh-hans"
            | "chinese"
            | "chinese (simplified)"
            | "simplified chinese"
            | "simplifiedchinese"
            | "chinese-simplified" => Self::SimplifiedChinese,
            "zh-tw"
            | "zh-cht"
            | "zh-hant"
            | "zh-hk"
            | "chinese (traditional)"
            | "traditional chinese"
            | "traditionalchinese"
            | "chinese-traditional" => Self::TraditionalChinese,
            "zh-classical" | "classical chinese" | "classicalchinese" => Self::ClassicalChinese,
            "en" | "english" => Self::English,
            "ja" | "jp" | "japanese" => Self::Japanese,
            "ko" | "kr" | "korean" => Self::Korean,
            "de" | "german" => Self::German,
            "nl" | "dutch" => Self::Dutch,
            "sv" | "swedish" => Self::Swedish,
            "no" | "nb" | "norwegian" => Self::Norwegian,
            "da" | "danish" => Self::Danish,
            "fr" | "french" => Self::French,
            "es" | "spanish" => Self::Spanish,
            "pt" | "portuguese" => Self::Portuguese,
            "it" | "italian" => Self::Italian,
            "ro" | "romanian" => Self::Romanian,
            "ru" | "russian" => Self::Russian,
            "pl" | "polish" => Self::Polish,
            "cs" | "czech" => Self::Czech,
            "uk" | "ukrainian" => Self::Ukrainian,
            "bg" | "bulgarian" => Self::Bulgarian,
            "sk" | "slovak" => Self::Slovak,
            "sl" | "slovenian" => Self::Slovenian,
            "et" | "estonian" => Self::Estonian,
            "lv" | "latvian" => Self::Latvian,
            "lt" | "lithuanian" => Self::Lithuanian,
            "el" | "greek" => Self::Greek,
            "hu" | "hungarian" => Self::Hungarian,
            "fi" | "finnish" => Self::Finnish,
            "tr" | "turkish" => Self::Turkish,
            "ar" | "arabic" => Self::Arabic,
            "fa" | "persian" => Self::Persian,
            "he" | "iw" | "hebrew" => Self::Hebrew,
            "hi" | "hindi" => Self::Hindi,
            "bn" | "bengali" => Self::Bengali,
            "ta" | "tamil" => Self::Tamil,
            "te" | "telugu" => Self::Telugu,
            "ur" | "urdu" => Self::Urdu,
            "vi" | "vietnamese" => Self::Vietnamese,
            "th" | "thai" => Self::Thai,
            "id" | "indonesian" => Self::Indonesian,
            "ms" | "malay" => Self::Malay,
            "tl" | "fil" | "filipino" | "tagalog" => Self::Filipino,
            _ => Self::Auto,
        }
    }

    pub fn index(self) -> usize {
        self as usize
    }

    pub fn from_index(index: usize) -> Self {
        Self::ALL[index % Self::ALL.len()]
    }

    pub fn is_auto(self) -> bool {
        self == Self::Auto
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn every_language_code_and_name_roundtrips() {
        for (index, language) in Language::ALL.iter().enumerate() {
            assert_eq!(language.index(), index);
            assert_eq!(Language::from_code(language.code()), *language);
            assert!(!language.display_name().is_empty());
            assert!(!language.compact_label().is_empty());
            assert!(!language.bcp47().is_empty());
            assert_eq!(Language::from_index(index), *language);
        }
    }

    #[test]
    fn settings_codes_aliases_and_names_map_to_legacy_variants() {
        assert_eq!(Language::from_code("zh"), Language::SimplifiedChinese);
        assert_eq!(Language::from_code("zh-CHS"), Language::SimplifiedChinese);
        assert_eq!(Language::from_code("zh-Hant"), Language::TraditionalChinese);
        assert_eq!(
            Language::from_code("zh-classical"),
            Language::ClassicalChinese
        );
        assert_eq!(Language::from_code("jp"), Language::Japanese);
        assert_eq!(Language::from_code("fil"), Language::Filipino);
        assert_eq!(Language::from_code("nb"), Language::Norwegian);
        assert_eq!(Language::from_code("iw"), Language::Hebrew);
        assert_eq!(
            Language::from_code("Chinese (Traditional)"),
            Language::TraditionalChinese
        );
        assert_eq!(Language::from_code("unknown"), Language::Auto);
        assert_eq!(Language::from_code(""), Language::Auto);
        assert_eq!(Language::SimplifiedChinese.bcp47(), "zh-CN");
        assert_eq!(Language::TraditionalChinese.bcp47(), "zh-TW");
        assert_eq!(Language::Norwegian.bcp47(), "nb-NO");
        assert_eq!(Language::Filipino.bcp47(), "fil-PH");
    }

    #[test]
    fn catalog_matches_legacy_cardinality() {
        assert_eq!(Language::ALL.len(), 44);
        assert_eq!(Language::Auto.index(), 0);
        assert!(Language::Auto.is_auto());
        assert_eq!(Language::ClassicalChinese.index(), 43);
    }
}
