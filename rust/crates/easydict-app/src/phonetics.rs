//! Bind each dictionary reading to the correct side of its translation.
use super::*;
use easydict_core::dictionary::{Dictionary, is_word_query};
use slint::{Model, ModelRc, VecModel};

fn english_word(text: &str) -> bool {
    is_word_query(text)
        && text.bytes().any(|c| c.is_ascii_alphabetic())
        && text
            .trim()
            .bytes()
            .all(|c| c.is_ascii_alphabetic() || matches!(c, b' ' | b'-' | b'\''))
}

pub(super) fn readings(
    dict: &Dictionary,
    source: &str,
    answer: &str,
    from: &str,
    to: &str,
) -> ModelRc<SpeechReading> {
    if !is_word_query(source) && !is_word_query(answer) {
        return Default::default();
    }
    let from = Language::from_code(from);
    let to = Language::from_code(to);
    // Script fallback is display-only. Never fetch a pronunciation based on script.
    let english = if to == Language::English {
        Some(true)
    } else if from == Language::English || english_word(source) {
        Some(false)
    } else if english_word(answer) {
        Some(true)
    } else {
        None
    };
    let mut badges = Vec::new();
    let mut add = |label: &str, value: &str, destination: bool, tag: &str| {
        let value = value.trim().trim_matches('/').trim();
        if value.is_empty()
            || (if destination { answer } else { source })
                .trim()
                .is_empty()
        {
            return;
        }
        badges.push(SpeechReading {
            label: format!("{label} /{value}/").into(),
            destination,
            tag: tag.into(),
        });
    };
    if let Some(dest) = english {
        add("英", &dict.uk, dest, "en-GB");
        add("美", &dict.us, dest, "en-US");
    }
    let language = |tag: Language, text: &str| {
        if tag.is_auto() {
            languages::direction(text, Language::Auto, Language::Auto).0
        } else {
            tag
        }
    };
    if !dict.source_reading.is_empty() {
        add(
            "原",
            &dict.source_reading,
            false,
            language(from, source).bcp47(),
        );
    }
    if !dict.target_reading.is_empty() {
        add(
            "译",
            &dict.target_reading,
            true,
            language(to, answer).bcp47(),
        );
    }
    if badges.is_empty() {
        return Default::default();
    }
    ModelRc::new(VecModel::from(badges))
}

pub(super) fn saved(entry: &HistoryEntry) -> ModelRc<SpeechReading> {
    if entry.kind == HistoryKind::Grammar {
        return Default::default();
    }
    entry
        .dictionary
        .as_deref()
        .map(|d| readings(d, &entry.source, &entry.translation, &entry.from, &entry.to))
        .unwrap_or_default()
}

pub(super) fn subject(
    ui: &AppWindow,
    current: &saved::Current,
    row: i32,
    index: i32,
) -> Option<(String, slint::SharedString)> {
    let badges = if row == -1 {
        ui.get_readings()
    } else {
        ui.get_results()
            .row_data(usize::try_from(row).ok()?)?
            .readings
    };
    let badge = badges.row_data(usize::try_from(index).ok()?)?;
    let active = current.lock().ok()?;
    let entry = active.get(&row)?;
    if !saved::visible(ui, row, entry) {
        return None;
    }
    let text = if badge.destination {
        &entry.translation
    } else {
        &entry.source
    };
    Some((text.clone(), badge.tag))
}

pub(super) fn install(ui: &AppWindow, current: Arc<saved::Current>, speech: speech::Speech) {
    let weak = ui.as_weak();
    ui.on_speak_reading(move |row, index| {
        let Some(ui) = weak.upgrade() else { return };
        if let Some((text, tag)) = subject(&ui, &current, row, index) {
            speech.toggle_at(&ui, row, index, &text, &tag);
        }
    });
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn accents_follow_english_side_and_romanization_keeps_its_own_language() {
        let dict = Dictionary {
            uk: "/bæŋk/".into(),
            us: "bæŋk".into(),
            source_reading: "yín háng".into(),
            target_reading: "bank".into(),
            ..Default::default()
        };
        let badges = readings(&dict, "银行", "bank", "auto", "en");
        assert_eq!(badges.row_count(), 4);
        for (i, (label, destination, tag)) in [
            ("英 /bæŋk/", true, "en-GB"),
            ("美 /bæŋk/", true, "en-US"),
            ("原 /yín háng/", false, "zh-CN"),
            ("译 /bank/", true, "en-US"),
        ]
        .into_iter()
        .enumerate()
        {
            let badge = badges.row_data(i).unwrap();
            assert_eq!(badge.label, label);
            assert_eq!(badge.destination, destination);
            assert_eq!(badge.tag, tag);
        }
        let reverse = readings(&dict, "bank", "银行", "auto", "zh");
        assert!(!reverse.row_data(0).unwrap().destination);
        assert_eq!(reverse.row_data(3).unwrap().tag, "zh-CN");
        assert_eq!(readings(&dict, "本", "书", "ja", "zh").row_count(), 2);
        assert_eq!(
            readings(&dict, "A whole sentence.", "这是一个句子。", "en", "zh").row_count(),
            0
        );
    }
}
