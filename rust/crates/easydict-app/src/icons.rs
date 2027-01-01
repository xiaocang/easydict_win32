//! Resolve marks by provider, never by a user-editable account label.
use super::{ENGINE_COUNT, ENGINE_IDS, accounts, builtin_index, builtin_name};
use slint::{Image, SharedString};
use std::{cell::RefCell, collections::HashMap};

pub fn provider(slot: u8) -> SharedString {
    let base = accounts::get(slot).map_or(slot, |a| a.base);
    ENGINE_IDS
        .get(base as usize)
        .copied()
        .unwrap_or_default()
        .into()
}

pub fn saved(id: &str, label: &str) -> SharedString {
    if let Some(slot) = accounts::index(id) {
        return provider(slot);
    }
    // Only records predating stable IDs may fall back to the display name.
    let slot = if id.is_empty() {
        builtin_index(label)
            .or_else(|| (0..ENGINE_COUNT).find(|&i| builtin_name(i).eq_ignore_ascii_case(label)))
    } else {
        builtin_index(id)
    };
    slot.map(provider).unwrap_or_default()
}

macro_rules! asset {
    ($file:literal) => {
        include_bytes!(concat!(
            "../../../../dotnet/src/Easydict.WinUI/Assets/ServiceIcons/",
            $file,
            ".scale-200.png"
        ))
    };
}

// Match WinUI names exactly, including case for cross-compilation.
fn bytes(key: &str) -> Option<&'static [u8]> {
    Some(match key {
        "youdao" => asset!("Youdao"),
        "claude-code" => asset!("claude-code"),
        "codex" => asset!("codex"),
        "bing" => asset!("Bing"),
        "google" => asset!("Google"),
        "google_web" => asset!("google_web"),
        "deepseek" => asset!("DeepSeek"),
        "groq" => asset!("Groq"),
        "zhipu" => asset!("Zhipu"),
        "kimi" => asset!("Kimi"),
        "openrouter" => asset!("OpenRouter"),
        "github" | "copilot" => asset!("GitHub"),
        "github-light" => asset!("GitHubOnLight"),
        "deepl" => asset!("DeepL"),
        "gemini" => asset!("Gemini"),
        "ollama" => asset!("Ollama"),
        "orcarouter" => asset!("OrcaRouter"),
        "custom-openai" => asset!("CustomOpenAI"),
        "openai" => asset!("OpenAI"),
        "doubao" => asset!("Doubao"),
        "caiyun" => asset!("Caiyun"),
        "niutrans" => asset!("NiuTrans"),
        "volcano" => asset!("Volcano"),
        "magpie" => asset!("Magpie"),
        "windows-local-ai" => asset!("windows-local-ai"),
        _ => return None,
    })
}

thread_local! {
    // Slint images are thread-affine. Only bundled keys can enter this cache.
    static ICONS:RefCell<HashMap<SharedString,Image>>=RefCell::new(HashMap::new());
}
pub fn strip(slot: u8, dark: bool) -> Option<&'static [u8]> {
    let key = provider(slot);
    bytes(if (key == "github" || key == "copilot") && !dark {
        "github-light"
    } else {
        &key
    })
}
pub fn load(provider: SharedString, dark: bool) -> Image {
    let key = if (provider == "github" || provider == "copilot") && !dark {
        "github-light".into()
    } else {
        provider
    };
    let Some(data) = bytes(&key) else {
        return Image::default();
    };
    ICONS.with_borrow_mut(|icons| {
        icons
            .entry(key)
            .or_insert_with(|| Image::load_from_data(data, Some("png")).unwrap_or_default())
            .clone()
    })
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn every_provider_decodes_once_with_a_separate_light_github_mark() {
        for &id in &ENGINE_IDS {
            for dark in [true, false, true] {
                let image = load(id.into(), dark);
                assert_eq!((image.size().width, image.size().height), (64, 64), "{id}");
            }
        }
        assert_ne!(bytes("github"), bytes("github-light"));
        assert_eq!(load("unknown".into(), false).size().width, 0);
        assert_eq!(ICONS.with_borrow(HashMap::len), ENGINE_IDS.len() + 1);
    }
    #[test]
    fn history_uses_stable_ids_even_for_ambiguous_labels() {
        assert_eq!(saved("github_models", "Google"), "github");
        assert_eq!(saved("custom_openai", "DeepL"), "custom-openai");
        assert_eq!(saved("", "Google Translate"), "google");
        assert_eq!(saved("openvino-local-ai", ""), "windows-local-ai");
        assert!(saved("ai-profile:gone", "Google").is_empty());
        assert!(provider(u8::MAX).is_empty());
    }
}
