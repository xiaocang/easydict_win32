//! Model-only settings for the built-in translation services.
use super::*;
use easydict_openai::{DOUBAO_DEFAULT_ENDPOINT, DOUBAO_DEFAULT_MODEL};
use slint::Model;

pub const DOUBAO: u8 = 14;

// Keep legacy setting names independent of the service labels.
const MODELS: &[(u8, &str, &str, &str)] = &[
    (
        2,
        "DeepSeekModel",
        "DEEPSEEK_MODEL",
        easydict_openai::DEEPSEEK_DEFAULT_MODEL,
    ),
    (3, "GroqModel", "GROQ_MODEL", "llama-3.3-70b-versatile"),
    (4, "ZhipuModel", "ZHIPU_MODEL", "glm-4.5-flash"),
    (5, "KimiModel", "KIMI_MODEL", "kimi-k2-turbo-preview"),
    (6, "OpenRouterModel", "OPENROUTER_MODEL", "openrouter/free"),
    (7, "GitHubModelsModel", "GITHUB_MODELS_MODEL", "gpt-4.1"),
    (11, "OrcaRouterModel", "ORCAROUTER_MODEL", "orcarouter/free"),
    (DOUBAO, "DoubaoModel", "DOUBAO_MODEL", DOUBAO_DEFAULT_MODEL),
];

pub(super) fn default_model(base: u8) -> &'static str {
    MODELS.iter().find(|m| m.0 == base).map_or("", |m| m.3)
}

#[derive(Default)]
pub struct Preset {
    pub model: String,
    pub endpoint: String,
}
pub type Catalog = [Option<Arc<Preset>>; ENGINE_COUNT as usize];

fn stored(file: &SettingsFile, key: &str, default: &str) -> String {
    nonempty_or(file.raw_string(key).unwrap_or_default(), default)
}

pub fn load(file: &SettingsFile) -> Catalog {
    let mut catalog: Catalog = Default::default();
    for &(id, key, env, default) in MODELS {
        let model = environment_value(&[env]).unwrap_or_else(|| stored(file, key, default));
        let endpoint = if id == DOUBAO {
            environment_value(&["DOUBAO_ENDPOINT"])
                .unwrap_or_else(|| stored(file, "DoubaoEndpoint", DOUBAO_DEFAULT_ENDPOINT))
        } else {
            String::new()
        };
        catalog[id as usize] = Some(Arc::new(Preset { model, endpoint }));
    }
    catalog
}

pub fn populate(window: &SettingsWindow, file: &SettingsFile) {
    let rows = MODELS
        .iter()
        .map(|&(id, key, _, default)| PresetRow {
            label: engine_name(id).into(),
            value: stored(file, key, default).into(),
            hint: default.into(),
        })
        .collect::<Vec<_>>();
    window.set_preset_rows(slint::ModelRc::new(slint::VecModel::from(rows)));
    window.set_doubao_endpoint(stored(file, "DoubaoEndpoint", DOUBAO_DEFAULT_ENDPOINT).into());
}

pub fn save(window: &SettingsWindow, file: &mut SettingsFile) {
    for (&(_, key, _, default), row) in MODELS.iter().zip(window.get_preset_rows().iter()) {
        file.set_raw_string(key, nonempty_or(&row.value, default));
    }
    file.set_raw_string(
        "DoubaoEndpoint",
        nonempty_or(&window.get_doubao_endpoint(), DOUBAO_DEFAULT_ENDPOINT),
    );
}

#[cfg(test)]
pub fn verify(window: &SettingsWindow) {
    let mut file = SettingsFile::defaults(std::path::Path::new("test"));
    file.set_raw_string("ZhipuModel", "glm-local");
    file.set_raw_string("DoubaoEndpoint", "http://127.0.0.1:9999/responses");
    populate(window, &file);
    let rows = window.get_preset_rows();
    assert_eq!(rows.row_count(), MODELS.len());
    assert_eq!(rows.row_data(2).unwrap().value, "glm-local");
    let mut row = rows.row_data(2).unwrap();
    row.value = " glm-revised ".into();
    rows.set_row_data(2, row);
    save(window, &mut file);
    assert_eq!(file.raw_string("ZhipuModel"), Some("glm-revised"));
    assert_eq!(
        file.raw_string("DoubaoEndpoint"),
        Some("http://127.0.0.1:9999/responses")
    );
    assert_eq!(file.raw_string("DoubaoModel"), Some(DOUBAO_DEFAULT_MODEL));
}
