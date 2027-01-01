//! One-shot long-document translation. Enter before creating Slint, taking
//! the single-instance lock or installing desktop hooks.
use super::*;
use std::{path::Path, sync::OnceLock};
use windows_sys::Win32::System::Console::*;
mod options;
use options::Options;

pub fn command(s: &str) -> bool {
    s.eq_ignore_ascii_case("--translate-long-doc") || s.eq_ignore_ascii_case("translate-long-doc")
}
static CANCEL: OnceLock<Arc<AtomicBool>> = OnceLock::new();
unsafe extern "system" fn interrupt(event: u32) -> i32 {
    if matches!(event, CTRL_C_EVENT | CTRL_BREAK_EVENT)
        && let Some(flag) = CANCEL.get()
    {
        flag.store(true, Ordering::Release);
        return 1;
    }
    0
}

pub fn run(root: PathBuf) -> i32 {
    let cancel = CANCEL
        .get_or_init(|| Arc::new(AtomicBool::new(false)))
        .clone();
    unsafe {
        // Keep inherited pipes when called by a script.
        if GetStdHandle(STD_OUTPUT_HANDLE).is_null() {
            AttachConsole(ATTACH_PARENT_PROCESS);
        }
        SetConsoleCtrlHandler(Some(interrupt), 1);
    }
    let args = std::env::args_os()
        .skip(2)
        .map(|v| v.to_string_lossy().into_owned())
        .collect::<Vec<_>>();
    if args.is_empty() || args.iter().any(|a| matches!(a.as_str(), "-h" | "--help")) {
        println!("{}", options::HELP);
        return 0;
    }
    let result = Options::parse(args).and_then(|o| execute(o, &root, cancel.clone()));
    match result {
        _ if cancel.load(Ordering::Acquire) => {
            eprintln!("Cancelled");
            130
        }
        Ok(code) => code,
        Err(e) => {
            eprintln!("Error: {e}");
            1
        }
    }
}

fn services(keys: &ProviderKeys, s: &easydict_core::AppSettings) -> Vec<(u8, bool)> {
    let mut rows = vec![];
    for slot in 0..accounts::count() {
        let profile = keys.registry.get(slot);
        let base = profile.map_or(slot, |a| a.base);
        if !matches!(base,2..=7|9..=14|MAGPIE|LOCAL_AI|CLAUDE|CODEX)
            && !keys.registry.plugins.contains_key(&slot)
        {
            continue;
        }
        let configured = keys.registry.available(slot)
            && (keys.international || !international_only(base))
            && match base {
                LOCAL_AI => {
                    keys.foundry.configured() || keys.foundry.mode.eq_ignore_ascii_case("OpenVINO")
                }
                CLAUDE | CODEX => profile
                    .and_then(|a| a.cli())
                    .map_or(keys.cli[(base - CLAUDE) as usize].enabled, |c| c.enabled),
                MAGPIE => profile.map_or_else(
                    || keys.magpie.configured(),
                    |a| a.gateway(keys.get(slot)).configured(),
                ),
                10 => true,
                12 => {
                    let url = profile
                        .map(|a| a.value("endpoint", "").to_owned())
                        .unwrap_or_else(|| configured_custom_openai_config(s).endpoint);
                    reqwest::Url::parse(&url)
                        .is_ok_and(|u| matches!(u.scheme(), "https" | "http") && u.has_host())
                }
                _ if keys.registry.plugins.contains_key(&slot) => {
                    keys.bob_options.contains_key(&slot)
                }
                _ => !keys.get(slot).trim().is_empty(),
            };
        rows.push((slot, configured))
    }
    rows.sort_by_cached_key(|(slot, _)| engine_name(*slot).to_lowercase());
    rows
}

fn translator(file: &SettingsFile, root: &Path, keys: ProviderKeys, index: u8) -> Translator {
    let s = file.settings();
    let mut text = s.custom_glossary_terms.clone();
    if s.domain_glossary_enabled
        && let Ok(extra) = std::fs::read_to_string(root.join("glossary.txt"))
    {
        text.push('\n');
        text.push_str(&extra);
    }
    Translator {
        preset: presets::load(file).get(index as usize).cloned().flatten(),
        selected_engine: index,
        keys,
        deepl_use_free_api: s.deep_l_use_free_api,
        deepl_use_quality_optimized: s.deep_l_use_quality_optimized,
        gemini_model: configured_gemini_model(s),
        ollama_config: configured_ollama_config(s),
        custom_openai_config: configured_custom_openai_config(s),
        openai_config: configured_openai_config(s),
        glossary_terms: Arc::new(easydict_glossary::Glossary::configured(
            s.domain_glossary_enabled,
            &text,
        )),
    }
}

fn extension(p: &Path) -> String {
    p.extension()
        .unwrap_or_default()
        .to_string_lossy()
        .to_ascii_lowercase()
}
fn paths(o: &Options, mode: Mode) -> Result<(PathBuf, PathBuf), String> {
    let input =
        std::path::absolute(o.input.as_ref().ok_or("Missing input")?).map_err(|e| e.to_string())?;
    if !input.is_file() {
        return Err(format!("Input file not found: {}", input.display()));
    }
    let ext = extension(&input);
    let suffix = match ext.as_str() {
        "markdown" | "md" => "md",
        "txt" => "txt",
        "pdf" => "pdf",
        _ => return Err("Supported input types: PDF, TXT, Markdown".into()),
    };
    let out = if let Some(p) = &o.output {
        std::path::absolute(p).map_err(|e| e.to_string())?
    } else {
        let mut stem = input.file_stem().ok_or("Invalid input path")?.to_owned();
        stem.push(format!("_translated.{suffix}"));
        input.with_file_name(stem)
    };
    if !matches!(extension(&out).as_str(), "pdf" | "txt" | "md" | "markdown") {
        return Err("Unsupported output type".into());
    }
    if out.exists() && (o.output.is_none() || out.canonicalize().ok() == input.canonicalize().ok())
    {
        return Err("Output already exists. Choose a different --output path".into());
    }
    if mode != Mode::Monolingual
        && sibling(&out).exists()
        && (mode == Mode::Both || extension(&out) != "pdf")
    {
        return Err("Bilingual output already exists".into());
    }
    std::fs::create_dir_all(out.parent().ok_or("Invalid output path")?)
        .map_err(|e| e.to_string())?;
    Ok((input, out))
}
fn sibling(path: &Path) -> PathBuf {
    let mut stem = path.file_stem().unwrap_or_default().to_owned();
    stem.push("-bilingual.");
    stem.push(path.extension().unwrap_or_default());
    path.with_file_name(stem)
}

fn execute(mut o: Options, root: &Path, cancel: Arc<AtomicBool>) -> Result<i32, String> {
    if let Some(path) = &o.env {
        options::load_env(path)?
    }
    let mut file =
        SettingsFile::load_or_default(&root.join("settings.json")).map_err(|e| e.to_string())?;
    o.apply(file.settings_mut())?;
    easydict_http::init(file.settings());
    accounts::init(&file);
    let keys = ProviderKeys::load(&file);
    let rows = services(&keys, file.settings());
    if o.list {
        for (i, ready) in rows {
            println!(
                "{} | {} | Configured={}",
                engine_id(i),
                engine_name(i),
                if ready { "True" } else { "False" }
            )
        }
        return Ok(0);
    }
    let index = if let Some(id) = &o.service {
        let &(i, ready) = rows
            .iter()
            .find(|(i, _)| engine_id(*i).eq_ignore_ascii_case(id))
            .ok_or("Unknown long-document service. See --list-services")?;
        if !ready {
            return Err(format!("Service {} is not configured", engine_id(i)));
        }
        i
    } else {
        rows.iter()
            .find(|(_, ready)| *ready)
            .ok_or("No configured translation service")?
            .0
    };
    let from = o.from.unwrap_or(Language::Auto);
    let to = o.to.ok_or("Missing target language")?;
    if !engine_supports_language(index, from) || !engine_supports_language(index, to) {
        return Err("Unsupported language pair".into());
    }
    let mut s = file.settings().clone();
    let mode = o
        .mode
        .unwrap_or_else(|| Mode::parse(&s.document_output_mode));
    let (input, out) = paths(&o, mode)?;
    let pdf = extension(&input) == "pdf";
    let pages = o
        .pages
        .as_deref()
        .or_else(|| file.raw_string("LongDocPageRange"))
        .unwrap_or("")
        .trim();
    s.layout_detection_mode = if pdf {
        o.layout.clone().unwrap_or_else(|| {
            if s.layout_detection_mode == "VisionLLM" {
                "Auto".into()
            } else {
                s.layout_detection_mode.clone()
            }
        })
    } else {
        "Heuristic".into()
    };
    let vision = if s.layout_detection_mode == "VisionLLM" {
        Some(vision::cli(
            &file,
            o.endpoint.as_deref(),
            o.key.as_deref(),
            o.model.as_deref(),
        )?)
    } else {
        None
    };
    if pdf && matches!(s.layout_detection_mode.as_str(), "OnnxLocal" | "Auto") {
        use easydict_ppocr::{layout, layout_models::Package};
        let dir = layout::directory();
        let ready = dir.as_ref().is_some_and(|d| Package::Layout.present(d));
        if s.layout_detection_mode == "Auto" {
            s.layout_detection_mode = if ready { "OnnxLocal" } else { "Heuristic" }.into()
        } else if !ready && o.layout.is_some() {
            println!("Downloading ONNX layout model...");
            Package::Layout.install(&dir.ok_or("No model directory")?, &cancel, |_, _, _| {})?;
        }
    }
    let id = engine_id(index);
    println!(
        "Input: {}\nOutput: {}\nService: {id}\nSource language: {}\nTarget language: {}\nLayout detection: {}\nOutput mode: {}",
        input.display(),
        out.display(),
        from.code(),
        to.code(),
        s.layout_detection_mode,
        mode.setting()
    );
    let imported = worker::import_with_vision(&input, pages, &s, vision.as_ref(), &cancel, |p| {
        println!("Page: {p}")
    })?;
    if vision.is_some_and(|v| v.failed.load(Ordering::Acquire)) {
        eprintln!("Vision layout unavailable for some pages. Used local layout.")
    }
    let document::Imported {
        text,
        origin,
        format,
    } = imported;
    let format = if format == Format::Markdown {
        format
    } else {
        Format::Text
    };
    let translator = translator(&file, root, keys, index);
    let reuse = s.enable_translation_cache && translator.allow_cache();
    let base = format!("{}:{}:{}", translator.cache_scope(), from.code(), to.code());
    let supported = context::supported(index)
        && !(index == LOCAL_AI
            && translator
                .keys
                .foundry
                .mode
                .eq_ignore_ascii_case("OpenVINO"));
    let enabled = supported && s.long_doc_enable_document_context_pass;
    let custom = if supported {
        s.long_doc_custom_prompt.trim().to_owned()
    } else {
        String::new()
    };
    let pass = context::Pass {
        key: document::context::scope(&base, &custom, enabled, format),
        custom,
        enabled,
        from,
        to,
    };
    let mut journal = history::History::session(root.join("rust-documents.db"))?;
    let job = journal
        .store()
        .begin_with_origin(
            &text,
            format,
            Some(&input),
            pages,
            &format!("{id} {} → {}", from.code(), to.code()),
            origin.as_ref(),
        )
        .map_err(|e| e.to_string())?;
    let run = Run {
        translator,
        pass,
        base,
        reuse,
        legacy_service: id,
        legacy_path: None,
        concurrency: s.long_doc_max_concurrency.clamp(1, 16),
        history: Arc::new(Mutex::new(journal)),
        cancel: cancel.clone(),
        weak: None,
    };
    let outcome = run.translate(
        job,
        &text,
        format,
        document::Completed::for_import(origin.as_ref()),
    );
    if let Some(e) = outcome.save_error {
        return Err(e);
    }
    let report = outcome.report?;
    let (primary, other) = if extension(&out) == "pdf" {
        let (other, reflowed) = worker::render::save(
            &out,
            &text,
            &report.text,
            mode,
            &cancel,
            origin.as_ref().map(|o| (input.as_path(), o)),
            o.output.is_some(),
        )?;
        if !reflowed.is_empty() {
            println!("Reflowed pages: {reflowed:?}")
        }
        (out, other)
    } else {
        let dual = if mode == Mode::Monolingual {
            None
        } else {
            let saved = run
                .history
                .lock()
                .unwrap()
                .store()
                .load(job)
                .map_err(|e| e.to_string())?;
            Some(saved.completed.interleaved(
                &text,
                format,
                matches!(extension(&out).as_str(), "md" | "markdown"),
            ))
        };
        document::export::save_text(
            &out,
            &report.text,
            dual.as_deref().map(|s| (sibling(&out), s)),
            mode,
            &cancel,
            o.output.is_some(),
        )?
    };
    let partial = report.progress.failed > 0;
    println!(
        "State: {}\nOutput: {}",
        if partial {
            "PartialSuccess"
        } else {
            "Completed"
        },
        primary.display()
    );
    if let Some(other) = other {
        println!("Bilingual output: {}", other.display())
    }
    if partial {
        println!(
            "Failed chunk indexes: {}",
            report
                .failed_indices
                .iter()
                .map(usize::to_string)
                .collect::<Vec<_>>()
                .join(", ")
        );
        return Ok(2);
    }
    Ok(0)
}
