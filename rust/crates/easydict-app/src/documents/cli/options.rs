use super::*;
use easydict_core::AppSettings;

pub(super) const HELP: &str = r#"Easydict for Windows
  easydict-rust.exe --translate-long-doc -i <file> -t <language> [options]
  easydict-rust.exe translate-long-doc --list-services [-e <file>]

  -i, --input                 .txt, .md, .markdown or .pdf (also positional)
  -o, --output                default <stem>_translated.<ext>
  -t, --target-language, --to target language code or name
      --source-language, --from source language (default auto)
  -s, --service, --service-id service ID (default first configured by name)
  -e, --env-file              provider and document configuration, this run only
      --output-mode           Monolingual, Bilingual or Both
      --pdf-export-mode       Overlay
      --layout                Auto, Heuristic, OnnxLocal or VisionLLM
      --page-range, --pages, --page  PDF pages, e.g. 1-3,5
      --max-concurrency       1-16
      --vision-endpoint, --vision-api-key, --vision-model   VisionLLM overrides
      --list-services         print configuration status without translating
      --help, -h              show help

Translation sends document text to the chosen service. Explicit VisionLLM
also sends PDF page previews. Prefer environment variables over inline keys.
Exit: 0 success, 1 error, 2 partial translation, 130 cancelled."#;

#[derive(Default)]
pub(super) struct Options {
    pub input: Option<PathBuf>,
    pub output: Option<PathBuf>,
    pub env: Option<PathBuf>,
    pub service: Option<String>,
    pub list: bool,
    pub from: Option<Language>,
    pub to: Option<Language>,
    pub pages: Option<String>,
    pub concurrency: Option<i32>,
    pub layout: Option<String>,
    pub mode: Option<Mode>,
    pub endpoint: Option<String>,
    pub key: Option<String>,
    pub model: Option<String>,
}
fn token(s: &str) -> String {
    s.chars()
        .filter(|c| c.is_alphanumeric())
        .flat_map(char::to_lowercase)
        .collect()
}
fn lang(s: &str, auto: bool) -> Result<Language, String> {
    if auto && s.eq_ignore_ascii_case("auto") {
        return Ok(Language::Auto);
    }
    let l = Language::from_code(s);
    if !l.is_auto() {
        return Ok(l);
    }
    let name = token(s);
    Language::ALL
        .into_iter()
        .find(|v| {
            !v.is_auto() && (token(v.display_name()) == name || token(&format!("{v:?}")) == name)
        })
        .ok_or_else(|| "Unknown language".into())
}
fn mode(s: &str) -> Result<Mode, String> {
    match token(s).as_str() {
        "monolingual" | "translated" | "mono" => Ok(Mode::Monolingual),
        "bilingual" | "dual" => Ok(Mode::Bilingual),
        "both" => Ok(Mode::Both),
        _ => Err("Unsupported output mode".into()),
    }
}
fn layout(s: &str) -> Result<String, String> {
    Ok(match token(s).as_str() {
        "auto" => "Auto",
        "onnx" | "onnxlocal" => "OnnxLocal",
        "heuristic" => "Heuristic",
        "vision" | "visionllm" => "VisionLLM",
        _ => return Err("Unsupported layout mode".into()),
    }
    .into())
}
fn concurrency(s: &str) -> Result<i32, String> {
    s.parse()
        .ok()
        .filter(|n| (1..=16).contains(n))
        .ok_or_else(|| "Concurrency must be 1-16".into())
}

impl Options {
    pub fn parse(args: Vec<String>) -> Result<Self, String> {
        let mut o = Self::default();
        let mut args = args.into_iter();
        while let Some(arg) = args.next() {
            let mut value = || {
                args.next()
                    .filter(|v| !v.trim().is_empty())
                    .ok_or("Missing option value")
            };
            match arg.as_str() {
                "--list-services" => o.list = true,
                "--input" | "-i" => o.input = Some(value()?.into()),
                "--output" | "-o" => o.output = Some(value()?.into()),
                "--env-file" | "-e" => o.env = Some(value()?.into()),
                "--service" | "--service-id" | "-s" => o.service = Some(value()?),
                "--source-language" | "--from" => o.from = Some(lang(&value()?, true)?),
                "--target-language" | "--to" | "-t" => o.to = Some(lang(&value()?, false)?),
                "--page-range" | "--pages" | "--page" => o.pages = Some(value()?),
                "--max-concurrency" => o.concurrency = Some(concurrency(&value()?)?),
                "--layout" => o.layout = Some(layout(&value()?)?),
                "--output-mode" => o.mode = Some(mode(&value()?)?),
                "--pdf-export-mode" => {
                    if !matches!(
                        token(&value()?).as_str(),
                        "overlay"
                            | "mupdf"
                            | "contentstream"
                            | "contentstreamreplacement"
                            | "reconstruct"
                    ) {
                        return Err("Unsupported PDF export mode".into());
                    }
                }
                "--vision-endpoint" => o.endpoint = Some(value()?),
                "--vision-api-key" => o.key = Some(value()?),
                "--vision-model" => o.model = Some(value()?),
                _ if !arg.starts_with('-') && o.input.is_none() => o.input = Some(arg.into()),
                _ => return Err("Unexpected argument. See --help".into()),
            }
        }
        if !o.list && (o.input.is_none() || o.to.is_none()) {
            return Err("Input and target language are required".into());
        }
        Ok(o)
    }

    pub fn apply(&mut self, s: &mut AppSettings) -> Result<(), String> {
        let env = |key: &str| environment_value(&[key]);
        if self.service.is_none() {
            self.service =
                environment_value(&["EASYDICT_SERVICE_ID", "LONGDOC_SERVICE_ID", "SERVICE_ID"])
        }
        if self.pages.is_none() {
            self.pages = env("EASYDICT_LONGDOC_PAGE_RANGE")
        }
        if self.mode.is_none() {
            self.mode = env("EASYDICT_DOCUMENT_OUTPUT_MODE")
                .map(|v| mode(&v))
                .transpose()?
        }
        if self.layout.is_none() {
            self.layout = env("EASYDICT_LAYOUT_DETECTION_MODE")
                .map(|v| layout(&v))
                .transpose()?
        }
        if self.concurrency.is_none() {
            self.concurrency = env("EASYDICT_LONGDOC_MAX_CONCURRENCY")
                .map(|v| concurrency(&v))
                .transpose()?
        }
        if let Some(n) = self.concurrency {
            s.long_doc_max_concurrency = n
        }
        if let Some(v) = env("EASYDICT_PROXY_URI") {
            s.proxy_uri = v
        }
        if let Some(v) = env("EASYDICT_LONGDOC_CUSTOM_PROMPT") {
            s.long_doc_custom_prompt = v
        }
        for (name, field) in [
            ("EASYDICT_PROXY_ENABLED", &mut s.proxy_enabled),
            ("EASYDICT_PROXY_BYPASS_LOCAL", &mut s.proxy_bypass_local),
            ("EASYDICT_PROXY_BYPASS_CHINA", &mut s.proxy_bypass_china),
            (
                "EASYDICT_LONGDOC_DOCUMENT_CONTEXT_PASS",
                &mut s.long_doc_enable_document_context_pass,
            ),
            (
                "EASYDICT_LONGDOC_ENABLE_TATR",
                &mut s.enable_tatr_table_structure,
            ),
            (
                "EASYDICT_ENABLE_TRANSLATION_CACHE",
                &mut s.enable_translation_cache,
            ),
            ("DEEPL_USE_FREE_API", &mut s.deep_l_use_free_api),
        ] {
            if let Some(v) = env(name) {
                *field = match v.trim().to_ascii_lowercase().as_str() {
                    "1" | "true" | "yes" | "on" => true,
                    "0" | "false" | "no" | "off" => false,
                    _ => return Err(format!("Invalid boolean for {name}")),
                }
            }
        }
        Ok(())
    }
}

fn entry(line: &str) -> Option<(String, String)> {
    let line = line.trim_start_matches('\u{feff}').trim();
    if line.starts_with('#') {
        return None;
    }
    let line = if line
        .get(..7)
        .is_some_and(|s| s.eq_ignore_ascii_case("export "))
    {
        &line[7..]
    } else {
        line
    };
    let (k, v) = line.split_once('=')?;
    let v = v.trim();
    let value = if let Some(inner) = v.strip_prefix('"').and_then(|s| s.strip_suffix('"')) {
        inner
            .replace("\\n", "\n")
            .replace("\\r", "\r")
            .replace("\\t", "\t")
            .replace("\\\"", "\"")
    } else if let Some(inner) = v.strip_prefix('\'').and_then(|s| s.strip_suffix('\'')) {
        inner.to_owned()
    } else {
        v.split(" #").next()?.trim_end().to_owned()
    };
    let name = k.trim().to_ascii_uppercase();
    let name = match name.as_str() {
        "ARK_API_KEY" => "DOUBAO_API_KEY",
        "ARK_ENDPOINT" => "DOUBAO_ENDPOINT",
        _ => &name,
    };
    let allowed = matches!(
        name,
        "SERVICE_ID"
            | "LONGDOC_SERVICE_ID"
            | "OPENAI_TEMPERATURE"
            | "DEEPL_USE_FREE_API"
            | "GITHUB_MODELS_TOKEN"
            | "OLLAMA_HOST"
            | "OPENAI_BASE_URL"
            | "OPENAI_API_BASE"
            | "CUSTOM_OPENAI_BASE_URL"
            | "CUSTOM_OPENAI_API_BASE"
            | "OLLAMA_BASE_URL"
    ) || name.starts_with("EASYDICT_LONGDOC_")
        || matches!(
            name,
            "EASYDICT_SERVICE_ID"
                | "EASYDICT_PROXY_URI"
                | "EASYDICT_PROXY_ENABLED"
                | "EASYDICT_PROXY_BYPASS_LOCAL"
                | "EASYDICT_PROXY_BYPASS_CHINA"
                | "EASYDICT_DOCUMENT_OUTPUT_MODE"
                | "EASYDICT_LAYOUT_DETECTION_MODE"
                | "EASYDICT_ENABLE_TRANSLATION_CACHE"
        )
        || [
            "OPENAI",
            "CUSTOM_OPENAI",
            "OLLAMA",
            "GEMINI",
            "DEEPSEEK",
            "GROQ",
            "ZHIPU",
            "KIMI",
            "OPENROUTER",
            "ORCAROUTER",
            "DOUBAO",
            "GITHUB_MODELS",
            "DEEPL",
        ]
        .into_iter()
        .any(|p| {
            matches!(
                name.strip_prefix(p),
                Some("_API_KEY" | "_MODEL" | "_ENDPOINT")
            )
        });
    (allowed && !name.contains(['=', '\0']) && !value.contains('\0'))
        .then(|| (name.to_owned(), value))
}

// Windows CLI startup only, before constructing any provider or worker.
pub fn load_env(path: &Path) -> Result<(), String> {
    let text =
        std::fs::read_to_string(path).map_err(|e| format!("Cannot read environment file: {e}"))?;
    for (name, value) in text.lines().filter_map(entry) {
        unsafe { std::env::set_var(name, value) }
    }
    Ok(())
}

#[test]
fn env_values_are_data_not_commands() {
    assert_eq!(
        entry(" export openai_model='model #1' ").unwrap(),
        ("OPENAI_MODEL".into(), "model #1".into())
    );
    assert_eq!(
        entry("ARK_API_KEY=a=b # comment").unwrap(),
        ("DOUBAO_API_KEY".into(), "a=b".into())
    );
    assert!(entry("PATH=x").is_none());
    assert!(entry("LOCALAPPDATA=other").is_none());
}
