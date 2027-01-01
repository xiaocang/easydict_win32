//! Local PP-OCRv6 detection and recognition, independent of the .NET worker.
pub mod layout;
pub mod layout_models;
pub mod models;
mod pixels;
pub mod tatr;
use ort::{session::Session, value::Tensor};
use pixels::{Image, Input};
use std::{
    fs,
    path::{Path, PathBuf},
    sync::{Mutex, OnceLock},
};

#[derive(Clone, PartialEq, Eq)]
pub struct Options {
    pub root: PathBuf,
    pub model: String,
    pub threads: usize,
    pub gpu: bool,
}

struct Pipeline {
    detector: Session,
    recognizer: Session,
    chars: Vec<String>,
}

fn runtime(preferred: Option<PathBuf>) -> Result<ort::environment::Environment, String> {
    static READY: OnceLock<Result<ort::environment::Environment, String>> = OnceLock::new();
    READY
        .get_or_init(|| {
            // Use explicit absolute DLL paths, never the current working directory.
            let mut candidates: Vec<_> = preferred.into_iter().collect();
            if let Ok(exe) = std::env::current_exe() {
                candidates.push(exe.with_file_name("onnxruntime.dll"));
            }
            if let Some(local) = std::env::var_os("LOCALAPPDATA") {
                candidates.push(
                    PathBuf::from(local).join("Programs/Easydict/workers/ocr/onnxruntime.dll"),
                );
            }
            if let Some(windows) = std::env::var_os("SystemRoot") {
                candidates.push(PathBuf::from(windows).join("System32/onnxruntime.dll"));
            }
            let mut error = "未找到 ONNX Runtime，请在程序目录安装 onnxruntime.dll".to_owned();
            for path in candidates
                .into_iter()
                .filter(|p| p.is_absolute() && p.is_file())
            {
                match ort::init_from(&path) {
                    Ok(builder) => {
                        return builder.build().map_err(message);
                    }
                    Err(e) => error = format!("无法加载 ONNX Runtime：{e}"),
                }
            }
            Err(error)
        })
        .clone()
}
fn message(e: impl std::fmt::Display) -> String {
    format!("PP-OCRv6 推理失败：{e}")
}
fn session(file: &Path, opt: &Options) -> Result<Session, String> {
    let mut builder = Session::builder(&runtime(None)?)
        .map_err(message)?
        .with_intra_threads(opt.threads.clamp(1, 16))
        .map_err(message)?
        .with_inter_threads(1)
        .map_err(message)?
        .with_parallel_execution(false)
        .map_err(message)?;
    if opt.gpu {
        builder = builder
            .with_memory_pattern(false)
            .map_err(message)?
            .with_execution_providers([ort::ep::DirectML::default().build().error_on_failure()])
            .map_err(|e| format!("DirectML 不可用：{e}"))?;
    }
    let session = builder.commit_from_file(file).map_err(message)?;
    if session.inputs().len() != 1 || session.outputs().is_empty() {
        return Err("PP-OCRv6 模型输入输出异常".into());
    }
    Ok(session)
}

fn infer<T>(
    session: &mut Session,
    input: Input,
    decode: impl FnOnce(&mut [f32], &[i64]) -> Result<T, String>,
) -> Result<T, String> {
    let tensor = Tensor::from_array((input.shape, input.data)).map_err(message)?;
    let mut outputs = session.run(ort::inputs![tensor]).map_err(message)?;
    let (shape, data) = outputs[0]
        .try_extract_tensor_mut::<f32>()
        .map_err(message)?;
    decode(data, shape)
}

impl Pipeline {
    fn load(opt: &Options) -> Result<Self, String> {
        let dir = models::installed(&opt.root, &opt.model)?;
        let chars = pixels::dictionary(&fs::read_to_string(dir.join("rec.yml")).map_err(message)?)?;
        Ok(Self {
            detector: session(&dir.join("det.onnx"), opt)?,
            recognizer: session(&dir.join("rec.onnx"), opt)?,
            chars,
        })
    }
    fn run(&mut self, image: Image<'_>, cancelled: impl Fn() -> bool) -> Result<String, String> {
        if cancelled() {
            return Err("已停止识别".into());
        }
        let boxes = infer(&mut self.detector, image.input(None), |data, shape| {
            image.boxes(data, shape)
        })?;
        let mut lines = vec![];
        for area in boxes {
            if cancelled() {
                return Err("已停止识别".into());
            }
            let line = infer(
                &mut self.recognizer,
                image.input(Some(area)),
                |data, shape| pixels::decode(data, shape, &self.chars),
            )?;
            if !line.trim().is_empty() {
                lines.push(line);
            }
        }
        Ok(lines.join("\n"))
    }
}

struct Cached {
    options: Options,
    pipeline: Pipeline,
    last_use: std::time::Instant,
}
static CACHE: Mutex<Option<Cached>> = Mutex::new(None);

// Keep repeated captures fast without reserving model memory indefinitely.
// Only the first use of a cold cache starts the expiry thread.
fn expire_idle() {
    let idle = std::time::Duration::from_secs(300);
    let mut delay = idle;
    loop {
        std::thread::sleep(delay);
        let Ok(mut cache) = CACHE.lock() else { return };
        let Some(active) = cache.as_ref() else { return };
        delay = idle.saturating_sub(active.last_use.elapsed());
        if delay.is_zero() {
            let unused = cache.take();
            drop(cache);
            drop(unused);
            return;
        }
    }
}

pub fn recognize(
    opt: &Options,
    bgra: &[u8],
    width: u32,
    height: u32,
    cancelled: impl Fn() -> bool,
) -> Result<String, String> {
    let text = recognize_page(opt, bgra, width, height, cancelled)?;
    if text.is_empty() {
        return Err("PP-OCRv6 未识别到文字".into());
    }
    Ok(text)
}

/// An empty page is a valid result in a multi-page document.
pub fn recognize_page(
    opt: &Options,
    bgra: &[u8],
    width: u32,
    height: u32,
    cancelled: impl Fn() -> bool,
) -> Result<String, String> {
    if width == 0
        || height == 0
        || width > 8192
        || height > 8192
        || width * height > 16_777_216
        || bgra.len() != (width * height * 4) as usize
    {
        return Err("无效的 PP-OCRv6 图像尺寸".into());
    }
    let mut cache = CACHE.lock().map_err(|_| "请重启应用以恢复 PP-OCRv6")?;
    if cancelled() {
        return Err("已停止识别".into());
    }
    if cache.as_ref().is_none_or(|current| current.options != *opt) {
        let cold = cache.is_none();
        *cache = None;
        *cache = Some(Cached {
            options: opt.clone(),
            pipeline: Pipeline::load(opt)?,
            last_use: std::time::Instant::now(),
        });
        if cold {
            std::thread::spawn(expire_idle);
        }
    }
    let current = cache.as_mut().unwrap();
    let result = current.pipeline.run(
        Image {
            bgra,
            w: width as usize,
            h: height as usize,
        },
        cancelled,
    );
    current.last_use = std::time::Instant::now();
    result
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    #[ignore = "requires an installed PP-OCRv6 Medium model"]
    fn medium_detects_blank_image() {
        let options = Options {
            root: models::root().unwrap(),
            model: models::IDS[2].into(),
            threads: 4,
            gpu: false,
        };
        let result = recognize(&options, &vec![255; 320 * 96 * 4], 320, 96, || false);
        assert_eq!(result.unwrap_err(), "PP-OCRv6 未识别到文字");
    }
}

#[cfg(test)]
mod bench;
