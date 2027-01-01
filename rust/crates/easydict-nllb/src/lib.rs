//! Native NLLB-200 translation with an optional OpenVINO encoder and ORT CPU decoder.
pub mod models;
pub mod runtime;
use easydict_core::{Language, TranslationRequest, TranslationResult};
use ort::{
    environment::Environment,
    session::{OutputSelector, RunOptions, Session},
    value::{DynValue, Tensor, TensorRef},
};
use sentencepiece_rs::SentencePieceProcessor;
use std::{
    collections::HashMap,
    fs,
    path::{Path, PathBuf},
    sync::{Mutex, MutexGuard, OnceLock, TryLockError},
    time::{Duration, Instant},
};

fn msg(e: impl std::fmt::Display) -> String {
    format!("NLLB：{e}")
}

fn flores(language: Language) -> &'static str {
    use Language::*;
    match language {
        English | Auto => "eng_Latn",
        SimplifiedChinese | ClassicalChinese => "zho_Hans",
        TraditionalChinese => "zho_Hant",
        Japanese => "jpn_Jpan",
        Korean => "kor_Hang",
        German => "deu_Latn",
        Dutch => "nld_Latn",
        Swedish => "swe_Latn",
        Norwegian => "nob_Latn",
        Danish => "dan_Latn",
        French => "fra_Latn",
        Spanish => "spa_Latn",
        Portuguese => "por_Latn",
        Italian => "ita_Latn",
        Romanian => "ron_Latn",
        Russian => "rus_Cyrl",
        Polish => "pol_Latn",
        Czech => "ces_Latn",
        Ukrainian => "ukr_Cyrl",
        Bulgarian => "bul_Cyrl",
        Slovak => "slk_Latn",
        Slovenian => "slv_Latn",
        Estonian => "est_Latn",
        Latvian => "lvs_Latn",
        Lithuanian => "lit_Latn",
        Greek => "ell_Grek",
        Hungarian => "hun_Latn",
        Finnish => "fin_Latn",
        Turkish => "tur_Latn",
        Arabic => "arb_Arab",
        Persian => "pes_Arab",
        Hebrew => "heb_Hebr",
        Hindi => "hin_Deva",
        Bengali => "ben_Beng",
        Tamil => "tam_Taml",
        Telugu => "tel_Telu",
        Urdu => "urd_Arab",
        Vietnamese => "vie_Latn",
        Thai => "tha_Thai",
        Indonesian => "ind_Latn",
        Malay => "zsm_Latn",
        Filipino => "tgl_Latn",
    }
}

#[derive(serde::Deserialize)]
struct Special {
    id: i64,
    content: String,
}
#[derive(serde::Deserialize)]
struct Tokens {
    added_tokens: Vec<Special>,
}

struct Tokenizer {
    sp: SentencePieceProcessor,
    ids: HashMap<String, i64>,
}
impl Tokenizer {
    fn open(dir: &Path) -> Result<Self, String> {
        let sp = SentencePieceProcessor::open(dir.join("sentencepiece.bpe.model")).map_err(msg)?;
        let data = fs::read(dir.join("tokenizer.json")).map_err(msg)?;
        let tokens: Tokens = serde_json::from_slice(&data).map_err(msg)?;
        let ids = tokens
            .added_tokens
            .into_iter()
            .map(|t| (t.content, t.id))
            .collect();
        Ok(Self { sp, ids })
    }
    fn lang(&self, l: Language) -> Result<i64, String> {
        self.ids
            .get(flores(l))
            .copied()
            .ok_or_else(|| format!("无法识别语言 {}", l.code()))
    }
    fn encode(&self, text: &str, lang: Language) -> Result<Vec<i64>, String> {
        if text.len() > 65536 {
            return Err("NLLB 输入过长，请分段翻译".into());
        }
        let mut ids = vec![self.lang(lang)?];
        let pieces = self.sp.encode_to_ids(text).map_err(msg)?;
        // Fairseq reserves a padding slot before the SentencePiece content IDs.
        ids.extend(pieces.into_iter().map(|id| {
            if id == 0 {
                3
            } else if id >= 3 {
                id as i64 + 1
            } else {
                id as i64
            }
        }));
        ids.push(2);
        if ids.len() > 1024 {
            return Err("NLLB 单段最多支持 1024 个词元，请分段翻译".into());
        }
        Ok(ids)
    }
}

fn environment() -> Result<Environment, String> {
    static ENV: OnceLock<Environment> = OnceLock::new();
    if let Some(env) = ENV.get() {
        return Ok(env.clone());
    }
    let local = PathBuf::from(std::env::var_os("LOCALAPPDATA").unwrap_or_default());
    let mut candidates = vec![];
    if runtime::installed() {
        candidates.push(runtime::directory()?.join("onnxruntime.dll"))
    }
    if let Ok(exe) = std::env::current_exe() {
        candidates.push(exe.with_file_name("onnxruntime.dll"))
    }
    candidates.push(local.join("Programs/Easydict/workers/ocr/onnxruntime.dll"));
    candidates.push(local.join("Easydict/Models/onnxruntime.dll"));
    for path in candidates
        .into_iter()
        .filter(|p| p.is_absolute() && p.is_file())
    {
        if let Ok(builder) = ort::init_from(&path) {
            let env = builder.build().map_err(msg)?;
            return Ok(ENV.get_or_init(|| env).clone());
        }
    }
    Err("请在设置中下载 NLLB 模型和运行库，或将 ONNX Runtime 1.21 x64 的 onnxruntime.dll 放在程序目录".into())
}

fn session(path: &Path, device: &str) -> Result<Session, String> {
    let threads = std::thread::available_parallelism().map_or(4, |n| n.get().clamp(1, 6));
    let mut b = Session::builder(&environment()?)
        .map_err(msg)?
        .with_intra_threads(threads)
        .map_err(msg)?
        .with_inter_threads(1)
        .map_err(msg)?
        .with_parallel_execution(false)
        .map_err(msg)?;
    if device != "CPU" {
        let device = match device {
            "NPU" | "GPU" => device,
            _ => "AUTO:NPU,GPU,CPU",
        };
        b = b
            .with_execution_providers([ort::ep::OpenVINO::default()
                .with_device_type(device)
                .build()
                .error_on_failure()])
            .map_err(msg)?;
    }
    b.commit_from_file(path).map_err(msg)
}

struct Engine {
    tokenizer: Tokenizer,
    encoder: Session,
    decoder: Session,
    accelerated: bool,
    encoder_path: PathBuf,
    device: String,
    last_use: Instant,
}

fn encode(
    encoder: &mut Session,
    ids: &Tensor<i64>,
    mask: &Tensor<i64>,
) -> Result<DynValue, String> {
    encoder
        .run(ort::inputs!["input_ids"=>ids,"attention_mask"=>mask])
        .map_err(msg)?
        .remove("last_hidden_state")
        .ok_or("编码器未返回隐藏状态".into())
}

fn best_token(logits: &[f32]) -> Result<i64, String> {
    let mut best = None;
    let mut score = f32::NEG_INFINITY;
    for (i, &x) in logits.iter().enumerate() {
        if x > score {
            score = x;
            best = Some(i as i64)
        }
    }
    best.ok_or("NLLB 解码器未返回有效分数".into())
}

impl Engine {
    fn load(dir: &Path, device: &str) -> Result<Self, String> {
        models::verify(dir)?;
        let tokenizer = Tokenizer::open(dir)?;
        let encoder_path = dir.join("encoder_model_quantized.onnx");
        let mut accelerated = device != "CPU";
        let encoder = session(&encoder_path, device).or_else(|e| {
            if !accelerated {
                return Err(e);
            }
            accelerated = false;
            session(&encoder_path, "CPU")
        })?;
        let decoder = session(&dir.join("decoder_model_quantized.onnx"), "CPU")?;
        Ok(Self {
            tokenizer,
            encoder,
            decoder,
            accelerated,
            encoder_path,
            device: device.into(),
            last_use: Instant::now(),
        })
    }

    fn generate(
        &mut self,
        req: &TranslationRequest,
        cancelled: &dyn Fn() -> bool,
        mut delta: impl FnMut(&str),
    ) -> Result<String, String> {
        check(cancelled)?;
        let input = self
            .tokenizer
            .encode(&req.text, Language::from_code(&req.from))?;
        let target = self.tokenizer.lang(Language::from_code(&req.to))?;
        let n = input.len();
        let ids = Tensor::from_array(([1, n], input)).map_err(msg)?;
        let mask = Tensor::from_array(([1, n], vec![1i64; n])).map_err(msg)?;
        check(cancelled)?;
        let hidden = match encode(&mut self.encoder, &ids, &mask) {
            Err(_) if self.accelerated => {
                check(cancelled)?;
                self.encoder = session(&self.encoder_path, "CPU")?;
                self.accelerated = false;
                check(cancelled)?;
                encode(&mut self.encoder, &ids, &mask)?
            }
            result => result?,
        };
        let opts = RunOptions::new()
            .map_err(msg)?
            .with_outputs(OutputSelector::no_default().with("logits"));
        let mut prefix = vec![2, target];
        let mut pieces = Vec::new();
        let mut text = String::new();
        for _ in 0..256 {
            check(cancelled)?;
            let next = {
                let input = TensorRef::from_array_view(([1, prefix.len()], prefix.as_slice()))
                    .map_err(msg)?;
                let outputs=self.decoder.run_with_options(ort::inputs![
                    "input_ids"=>input,"encoder_attention_mask"=>&mask,"encoder_hidden_states"=>&hidden
                ],&opts).map_err(msg)?;
                check(cancelled)?;
                let (shape, values) = outputs[0].try_extract_tensor::<f32>().map_err(msg)?;
                if shape.len() != 3 || shape[2] <= 0 || values.len() < shape[2] as usize {
                    return Err("NLLB 解码器输出形状异常".into());
                }
                best_token(&values[values.len() - shape[2] as usize..])?
            };
            if matches!(next, 1 | 2) {
                break;
            }
            prefix.push(next);
            if !(4..256001).contains(&next) {
                continue;
            }
            pieces.push((next - 1) as usize);
            let decoded = self.tokenizer.sp.decode_ids(&pieces).map_err(msg)?;
            if let Some(chunk) = decoded.strip_prefix(&text).filter(|s| !s.is_empty()) {
                check(cancelled)?;
                delta(chunk)
            }
            text = decoded;
        }
        check(cancelled)?;
        if text.trim().is_empty() {
            return Err("NLLB 未返回译文".into());
        }
        Ok(text)
    }
}

static ENGINE: Mutex<Option<Engine>> = Mutex::new(None);

fn check(cancelled: &dyn Fn() -> bool) -> Result<(), String> {
    if cancelled() {
        Err("翻译已取消".into())
    } else {
        Ok(())
    }
}

// A superseded request must be able to leave the worker queue even during a cold start.
fn acquire(cancelled: &dyn Fn() -> bool) -> Result<MutexGuard<'static, Option<Engine>>, String> {
    loop {
        check(cancelled)?;
        match ENGINE.try_lock() {
            Ok(guard) => return Ok(guard),
            Err(TryLockError::Poisoned(_)) => return Err("NLLB 会话已失效".into()),
            Err(TryLockError::WouldBlock) => std::thread::sleep(Duration::from_millis(15)),
        }
    }
}

pub fn translate(
    device: &str,
    req: &TranslationRequest,
    cancelled: &dyn Fn() -> bool,
    delta: impl FnMut(&str),
) -> Result<TranslationResult, String> {
    if req.grammar.is_some()
        || Language::from_code(&req.to) == Language::Auto
        || req.text.trim().is_empty()
    {
        return Err("NLLB 需要原文和明确的目标语言，不支持语法纠错".into());
    }
    let mut state = acquire(cancelled)?;
    if !state.as_ref().is_some_and(|e| e.device == device) {
        let first = state.take().is_none();
        *state = Some(Engine::load(&models::root()?, device)?);
        if first {
            std::thread::spawn(|| {
                loop {
                    std::thread::sleep(Duration::from_secs(60));
                    let Ok(mut slot) = ENGINE.lock() else { break };
                    if slot
                        .as_ref()
                        .is_none_or(|e| e.last_use.elapsed() >= Duration::from_secs(120))
                    {
                        slot.take();
                        break;
                    }
                }
            });
        }
    }
    let engine = state.as_mut().unwrap();
    let result = engine.generate(req, cancelled, delta);
    engine.last_use = Instant::now();
    Ok(TranslationResult {
        service: "OpenVINO NLLB".into(),
        text: result?,
        from: req.from.clone(),
        to: req.to.clone(),
        dictionary: None,
        explanation: None,
    })
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn cancelled_waiter_leaves_busy_session() {
        let _busy = ENGINE.lock().unwrap();
        let polls = std::cell::Cell::new(0);
        let cancelled = || {
            polls.set(polls.get() + 1);
            polls.get() > 1
        };
        assert_eq!(acquire(&cancelled).err().as_deref(), Some("翻译已取消"));
        assert_eq!(polls.get(), 2);
    }

    #[test]
    #[ignore = "requires pinned NLLB-200 bundle and ONNX Runtime"]
    fn installed_model_superseded_request() {
        let req = TranslationRequest::new(
            "This long sentence should stop after the first translated fragment.",
            "en",
            "zh",
        );
        let stopped = std::cell::Cell::new(None);
        let mut chunks = 0;
        let result = translate("CPU", &req, &|| stopped.get().is_some(), |_| {
            chunks += 1;
            stopped.set(Some(Instant::now()));
        });
        assert_eq!(result.unwrap_err(), "翻译已取消");
        assert_eq!(chunks, 1);
        let start = stopped.get().unwrap();
        eprintln!("Stopped after {:?}", start.elapsed());
        let next = translate(
            "CPU",
            &TranslationRequest::new("Hello world!", "en", "zh"),
            &|| false,
            |_| {},
        )
        .unwrap();
        eprintln!("Next translation {} in {:?}", next.text, start.elapsed());
        assert!(next.text.contains("世界"));
    }

    #[test]
    fn greedy_and_language_boundaries() {
        assert_eq!(best_token(&[-1., 3., f32::NAN, 3.]).unwrap(), 1);
        assert!(best_token(&[f32::NAN]).is_err());
        assert_eq!(flores(Language::Auto), "eng_Latn");
        assert_eq!(flores(Language::ClassicalChinese), "zho_Hans");
        assert_eq!(flores(Language::TraditionalChinese), "zho_Hant");
    }

    #[test]
    #[ignore = "requires pinned NLLB-200 bundle and ONNX Runtime"]
    fn installed_model() {
        let mut engine = Engine::load(
            &models::root().unwrap(),
            &std::env::var("EASYDICT_NLLB_TEST_DEVICE").unwrap_or_else(|_| "CPU".into()),
        )
        .unwrap();
        for l in Language::ALL {
            engine.tokenizer.lang(l).unwrap();
        }
        for (source, from, to) in [("Hello world!", "en", "zh"), ("今天天气很好。", "zh", "en")]
        {
            let mut streamed = String::new();
            let start = Instant::now();
            let text = engine
                .generate(&TranslationRequest::new(source, from, to), &|| false, |s| {
                    streamed.push_str(s)
                })
                .unwrap();
            eprintln!("{source} -> {text} {:?}", start.elapsed());
            assert_eq!(text, streamed);
            assert_ne!(source, text);
            assert!(if to == "zh" {
                text.chars().any(|c| ('\u{4e00}'..='\u{9fff}').contains(&c))
            } else {
                text.to_lowercase().contains("weather")
            });
        }
    }
}
