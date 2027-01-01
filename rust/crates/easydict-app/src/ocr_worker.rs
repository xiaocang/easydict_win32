//! Private pipes carry one bounded header, raw BGRA and a bounded JSON result.
//! No screenshots on disk or in argv. Dispatch before desktop instance activation.
use easydict_core::AppSettings;
use easydict_windows::ocr::{self, Capture};
use serde::{Deserialize, Serialize};
use std::{
    io::{self, Read, Write},
    os::windows::process::CommandExt,
    process::{Child, Command, Stdio},
    sync::{Mutex, mpsc},
    time::{Duration, Instant},
};

pub const FLAG: &str = "--rust-ocr-worker";
const HEADER: usize = 4096;
const OUTPUT: usize = 16 * 1024 * 1024;

type Answer = Result<String, String>;

#[derive(Clone, Debug, PartialEq, Eq, Serialize, Deserialize)]
enum Engine {
    Windows {
        language: String,
    },
    Paddle {
        model: String,
        threads: usize,
        gpu: bool,
    },
}
impl Engine {
    fn idle_limit(&self) -> Duration {
        Duration::from_secs(match self {
            Self::Windows { .. } => 60,
            Self::Paddle { .. } => 300,
        })
    }
}
#[derive(Serialize, Deserialize)]
struct Header {
    width: u32,
    height: u32,
    engine: Engine,
}

fn byte_count(w: u32, h: u32) -> io::Result<usize> {
    if !(1..=8192).contains(&w) || !(1..=8192).contains(&h) || w * h > 16_777_216 {
        return Err(io::Error::other("invalid screenshot dimensions"));
    }
    Ok((w * h * 4) as usize)
}
fn send(out: &mut impl Write, value: &impl Serialize, limit: usize) -> io::Result<()> {
    let bytes = serde_json::to_vec(value)?;
    if bytes.len() > limit {
        return Err(io::Error::other("oversized OCR frame"));
    }
    out.write_all(&(bytes.len() as u32).to_le_bytes())?;
    out.write_all(&bytes)
}
fn receive<T: serde::de::DeserializeOwned>(input: &mut impl Read, limit: usize) -> io::Result<T> {
    let mut len = [0; 4];
    input.read_exact(&mut len)?;
    let len = u32::from_le_bytes(len) as usize;
    if len == 0 || len > limit {
        return Err(io::Error::other("invalid OCR frame"));
    }
    let mut bytes = vec![0; len];
    input.read_exact(&mut bytes)?;
    Ok(serde_json::from_slice(&bytes)?)
}

fn execute(
    engine: &Engine,
    image: &Capture,
    session: &mut Option<(String, ocr::RecognitionSession)>,
) -> Answer {
    match engine {
        Engine::Windows { language } => {
            if let Some((tag, recognizer)) = session
                && tag == language
            {
                return recognizer.recognize(image);
            }
            let recognizer = ocr::RecognitionSession::new(language)?;
            let answer = recognizer.recognize(image);
            *session = Some((language.clone(), recognizer));
            answer
        }
        Engine::Paddle {
            model,
            threads,
            gpu,
        } => {
            let options = easydict_ppocr::Options {
                root: easydict_ppocr::models::root()?,
                model: model.clone(),
                threads: (*threads).clamp(1, 16),
                gpu: *gpu,
            };
            easydict_ppocr::recognize_page(&options, &image.bgra, image.width, image.height, || {
                false
            })
        }
    }
}
fn serve(mut input: impl io::BufRead, mut output: impl Write) -> io::Result<()> {
    let mut session = None;
    while !input.fill_buf()?.is_empty() {
        let Header {
            width,
            height,
            engine,
        } = receive(&mut input, HEADER)?;
        let mut image = Capture {
            width,
            height,
            bgra: vec![0; byte_count(width, height)?],
        };
        input.read_exact(&mut image.bgra)?;
        let result = execute(&engine, &image, &mut session);
        drop(image);
        send(&mut output, &result, OUTPUT)?;
        output.flush()?;
        if result.is_err() {
            break;
        }
    }
    Ok(())
}
pub fn run() -> io::Result<()> {
    serve(io::stdin().lock(), io::stdout().lock())
}

struct Worker(Child);
impl Drop for Worker {
    fn drop(&mut self) {
        let _ = self.0.kill();
        let _ = self.0.wait();
    }
}
impl Worker {
    fn spawn() -> io::Result<Self> {
        let exe = std::env::current_exe()?;
        #[cfg(test)]
        let exe = std::env::var_os("EASYDICT_TEST_BINARY")
            .map(std::path::PathBuf::from)
            .unwrap_or(exe);
        Command::new(exe)
            .arg(FLAG)
            .creation_flags(0x08000000) // CREATE_NO_WINDOW
            .stdin(Stdio::piped())
            .stdout(Stdio::piped())
            .stderr(Stdio::null())
            .spawn()
            .map(Self)
    }

    // A child may stall even while reading a large request. Supervise both
    // directions, draining the response before waiting for process exit.
    fn query(
        &mut self,
        header: &Header,
        image: &Capture,
        timeout: Duration,
        cancelled: &impl Fn() -> bool,
    ) -> Result<Answer, String> {
        let mut input = self.0.stdin.take().ok_or("OCR 进程输入不可用")?;
        let mut output = self.0.stdout.take().ok_or("OCR 进程输出不可用")?;
        let start = Instant::now();
        let reply = std::thread::scope(|scope| {
            let (tx, rx) = mpsc::sync_channel(1);
            let input = &mut input;
            let output = &mut output;
            scope.spawn(move || {
                let mut exchange = || -> io::Result<Answer> {
                    send(input, header, HEADER)?;
                    input.write_all(&image.bgra)?;
                    input.flush()?;
                    receive(output, OUTPUT)
                };
                let _ = tx.send(exchange());
            });
            loop {
                if cancelled() || start.elapsed() >= timeout {
                    let _ = self.0.kill();
                    return Err(if start.elapsed() >= timeout {
                        "本地 OCR 识别超时"
                    } else {
                        "已取消识别"
                    }
                    .to_owned());
                }
                match rx.recv_timeout(Duration::from_millis(25)) {
                    Ok(Ok(reply)) => return Ok(reply),
                    Err(mpsc::RecvTimeoutError::Timeout) => continue,
                    _ => return Err("本地 OCR 进程通信失败".into()),
                }
            }
        });
        self.0.stdin = Some(input);
        self.0.stdout = Some(output);
        reply
    }
}

// Both backends share one idle slot. Closing the parent
// also closes stdin, so the worker exits even after an abrupt app shutdown.
// Hold across checkout, recognition and return so removal cannot race a live session.
static PADDLE: Mutex<()> = Mutex::new(());
pub fn remove_model(id: &str) -> Result<(), String> {
    let _guard = PADDLE
        .try_lock()
        .map_err(|_| "正在识别，请稍后再移除模型")?;
    let mut slot = WARM.lock().map_err(|_| "无法释放模型")?;
    if matches!(slot.as_ref(),Some((Engine::Paddle{model,..},_,_)) if model.eq_ignore_ascii_case(id))
    {
        drop(slot.take());
    }
    drop(slot);
    use easydict_ppocr::models;
    models::remove(&models::root()?, id)
}

static WARM: Mutex<Option<(Engine, Worker, Instant)>> = Mutex::new(None);
static TIMER: std::sync::OnceLock<std::thread::Thread> = std::sync::OnceLock::new();
fn retain(engine: Engine, worker: Worker) {
    let Ok(mut slot) = WARM.lock() else { return };

    *slot = Some((engine, worker, Instant::now()));
    drop(slot);
    TIMER
        .get_or_init(|| {
            std::thread::spawn(|| {
                let mut delay = None;
                loop {
                    if let Some(d) = delay {
                        std::thread::park_timeout(d)
                    } else {
                        std::thread::park()
                    }
                    let Ok(mut slot) = WARM.lock() else { return };
                    delay = slot
                        .as_ref()
                        .map(|(key, _, since)| key.idle_limit().saturating_sub(since.elapsed()));
                    if delay == Some(Duration::ZERO) {
                        let old = slot.take();
                        drop(slot);
                        drop(old);
                        delay = None;
                    }
                }
            })
            .thread()
            .clone()
        })
        .unpark();
}

fn checkout(engine: &Engine) -> Option<Worker> {
    // Leave the Windows fallback available while an unavailable Paddle model
    // is being tried. Replacing a model must release its old ONNX session first.
    WARM.lock()
        .ok()
        .and_then(|mut slot| {
            if matches!(slot.as_ref(), Some((Engine::Windows { .. }, _, _)))
                && matches!(engine, Engine::Paddle { .. })
            {
                return None;
            }
            slot.take()
        })
        .and_then(|(key, mut worker, when)| {
            (&key == engine
                && when.elapsed() < key.idle_limit()
                && matches!(worker.0.try_wait(), Ok(None)))
            .then_some(worker)
        })
}

fn acquire_model<'a>(
    lock: &'a Mutex<()>,
    cancelled: &impl Fn() -> bool,
) -> Result<std::sync::MutexGuard<'a, ()>, String> {
    loop {
        if cancelled() {
            return Err("已取消识别".into());
        }
        match lock.try_lock() {
            Ok(guard) => return Ok(guard),
            Err(std::sync::TryLockError::WouldBlock) => {
                std::thread::sleep(Duration::from_millis(20))
            }
            Err(_) => return Err("无法访问本地模型".into()),
        }
    }
}

fn isolated(engine: Engine, image: &Capture, cancelled: &impl Fn() -> bool) -> Answer {
    if cancelled() {
        return Err("已取消识别".into());
    }
    let paddle = matches!(engine, Engine::Paddle { .. });
    let _guard = if paddle {
        Some(acquire_model(&PADDLE, cancelled)?)
    } else {
        None
    };
    if cancelled() {
        return Err("已取消识别".into());
    }
    let cached = checkout(&engine);
    let mut worker = match cached {
        Some(w) => w,
        None => Worker::spawn().map_err(|e| format!("无法启动本地 OCR 进程：{e}"))?,
    };
    let header = Header {
        width: image.width,
        height: image.height,
        engine,
    };
    let result = worker.query(
        &header,
        image,
        Duration::from_secs(if paddle { 120 } else { 60 }),
        cancelled,
    )?;
    if result.is_ok() && !cancelled() {
        retain(header.engine, worker)
    }
    result
}

fn disabled(value: &str) -> bool {
    matches!(
        value.to_ascii_lowercase().as_str(),
        "1" | "true" | "yes" | "on"
    )
}

// A dead child (including one that exited after checkout) should not cost the
// user a second selection. Retry the same pixels once, without starting a
// second sidecar. Cancellation and blank successful results never retry.
fn windows_attempt(
    worker: impl FnOnce() -> Answer,
    direct: impl FnOnce() -> Answer,
    cancelled: &impl Fn() -> bool,
) -> Answer {
    if cancelled() {
        return Err("已取消识别".into());
    }
    match worker() {
        Err(e) if !cancelled() => {
            direct().map_err(|other| format!("{e}，进程内 Windows OCR 重试失败：{other}"))
        }
        result => result,
    }
}

pub fn recognize(s: &AppSettings, image: &Capture, cancelled: impl Fn() -> bool) -> Answer {
    let text = recognize_page(s, image, cancelled)?;
    if text.trim().is_empty() {
        return Err("未识别到文字，请重新框选".into());
    }
    Ok(text)
}

// A uniform RGB image cannot contain text. Ignore the unused alpha byte.
// Check before IPC: PP-OCR can hallucinate labels on a white PDF page.
fn uniform(image: &Capture) -> bool {
    image
        .bgra
        .chunks_exact(4)
        .all(|p| p[..3] == image.bgra[..3])
}

pub fn recognize_page(s: &AppSettings, image: &Capture, cancelled: impl Fn() -> bool) -> Answer {
    if cancelled() {
        return Err("已取消识别".into());
    }
    if byte_count(image.width, image.height).ok() != Some(image.bgra.len()) {
        return Err("截图尺寸或像素数据无效".into());
    }
    if uniform(image) {
        return Ok(String::new());
    }
    let windows = || {
        let direct = || ocr::recognize_image(image, &s.ocr_language);
        if std::env::var("EASYDICT_DISABLE_OCR_WORKER").is_ok_and(|v| disabled(&v)) {
            direct()
        } else {
            windows_attempt(
                || {
                    isolated(
                        Engine::Windows {
                            language: s.ocr_language.clone(),
                        },
                        image,
                        &cancelled,
                    )
                },
                direct,
                &cancelled,
            )
        }
    };
    let text = if s.ocr_engine == 3 {
        let engine = Engine::Paddle {
            model: s.pp_ocr_v6_model_id.clone(),
            threads: s.pp_ocr_v6_thread_count.clamp(1, 16) as usize,
            gpu: s.pp_ocr_v6_use_gpu,
        };
        match isolated(engine, image, &cancelled) {
            Ok(text) if text.trim().is_empty() && s.pp_ocr_v6_allow_fallback && !cancelled() => {
                windows()
            }
            Err(e) if s.pp_ocr_v6_allow_fallback && !cancelled() => {
                windows().map_err(|other| format!("{e}，Windows OCR 也失败了：{other}"))
            }
            result => result,
        }
    } else {
        windows()
    }?;
    if cancelled() {
        Err("已取消识别".into())
    } else {
        Ok(text)
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn local_retry_respects_cancellation_and_empty_success() {
        let cancel = std::cell::Cell::new(false);
        let stopped = || cancel.get();
        assert_eq!(
            windows_attempt(|| Ok(String::new()), || panic!(), &stopped).unwrap(),
            ""
        );
        let err = windows_attempt(|| Err("pipe".into()), || Err("language".into()), &stopped)
            .unwrap_err();
        assert!(err.contains("pipe") && err.contains("language"));
        assert_eq!(
            windows_attempt(|| Err("exit".into()), || Ok("recovered".into()), &stopped).unwrap(),
            "recovered"
        );
        assert!(
            windows_attempt(
                || {
                    cancel.set(true);
                    Err("已取消识别".into())
                },
                || panic!(),
                &stopped
            )
            .is_err()
        );
        assert!(windows_attempt(|| panic!(), || panic!(), &stopped).is_err());
        let bad = Capture {
            width: 20,
            height: 20,
            bgra: vec![0; 4],
        };
        assert!(
            recognize(&AppSettings::default(), &bad, || false)
                .unwrap_err()
                .contains("像素")
        );
    }

    #[test]
    #[ignore = "requires English Windows OCR"]
    fn recover_native_pixels_after_worker_exit() {
        let image = Capture {
            width: 600,
            height: 120,
            bgra: vec![255; 600 * 120 * 4],
        };
        let header = Header {
            width: image.width,
            height: image.height,
            engine: Engine::Windows {
                language: "en-US".into(),
            },
        };
        let mut worker = Worker(
            Command::new(std::env::current_exe().unwrap())
                .args(["--exact", "ocr_worker::tests::blocked_reader_fixture"])
                .stdin(Stdio::piped())
                .stdout(Stdio::piped())
                .spawn()
                .unwrap(),
        );
        worker.0.wait().unwrap();
        let result = windows_attempt(
            || worker.query(&header, &image, Duration::from_secs(1), &|| false)?,
            || ocr::recognize_image(&image, "en-US"),
            &|| false,
        )
        .unwrap();
        assert!(result.trim().is_empty());
    }
    #[test]
    fn only_solid_frames_skip_inference() {
        let mut image = Capture {
            width: 3,
            height: 1,
            bgra: vec![255; 12],
        };
        image.bgra[3] = 0;
        assert!(uniform(&image));
        let options = AppSettings {
            ocr_engine: 3,
            pp_ocr_v6_allow_fallback: false,
            ..Default::default()
        };
        assert_eq!(recognize_page(&options, &image, || false).unwrap(), "");
        assert!(recognize(&options, &image, || false).is_err());
        assert!(recognize_page(&options, &image, || true).is_err());
        image.bgra[10] = 254;
        assert!(!uniform(&image));
    }

    #[test]
    fn cancelling_while_another_document_owns_model_does_not_wait_for_inference() {
        let lock = Mutex::new(());
        let _held = lock.lock().unwrap();
        let tries = std::cell::Cell::new(0);
        let result = acquire_model(&lock, &|| {
            tries.set(tries.get() + 1);
            tries.get() > 1
        });
        assert_eq!(result.unwrap_err(), "已取消识别");
    }

    #[test]
    fn validates_frames_before_loading_models() {
        assert!(byte_count(0, 5).is_err());
        assert!(byte_count(u32::MAX, 2).is_err());
        assert!(byte_count(8192, 8192).is_err());
        assert_eq!(byte_count(4096, 4096).unwrap(), 64 * 1024 * 1024);
        let h = Header {
            width: 10,
            height: 10,
            engine: Engine::Windows {
                language: "en-US".into(),
            },
        };
        let mut data = vec![];
        send(&mut data, &h, HEADER).unwrap();
        assert!(serve(data.as_slice(), io::sink()).is_err());
        assert!(serve(&u32::MAX.to_le_bytes()[..], io::sink()).is_err());
        assert!(serve(&[][..], io::sink()).is_ok());
        for v in ["1", "True", "ON", "yes"] {
            assert!(disabled(v))
        }
        for v in ["0", "off", "false", ""] {
            assert!(!disabled(v))
        }
    }
    #[test]
    fn blocked_reader_fixture() {
        if std::env::var_os("RUST_OCR_TEST_CHILD").is_some() {
            std::thread::sleep(Duration::from_secs(10))
        }
    }
    #[test]
    fn warm_worker_obeys_language_liveness_and_idle_limit() {
        fn fixture() -> Worker {
            Worker(
                Command::new(std::env::current_exe().unwrap())
                    .args(["--exact", "ocr_worker::tests::blocked_reader_fixture"])
                    .env("RUST_OCR_TEST_CHILD", "1")
                    .stdin(Stdio::piped())
                    .stdout(Stdio::null())
                    .spawn()
                    .unwrap(),
            )
        }
        let en = Engine::Windows {
            language: "en-US".into(),
        };
        let other = Engine::Windows {
            language: "ja".into(),
        };
        let pp = Engine::Paddle {
            model: "tiny".into(),
            threads: 4,
            gpu: false,
        };
        assert_eq!(en.idle_limit(), Duration::from_secs(60));
        assert_eq!(pp.idle_limit(), Duration::from_secs(300));
        let child = fixture();
        let id = child.0.id();
        retain(en.clone(), child);
        assert!(checkout(&pp).is_none());
        let child = checkout(&en).unwrap();
        assert_eq!(child.0.id(), id);
        retain(en.clone(), child);
        assert!(checkout(&other).is_none());
        assert!(checkout(&en).is_none());
        let mut dead = fixture();
        dead.0.kill().unwrap();
        dead.0.wait().unwrap();
        retain(en.clone(), dead);
        assert!(checkout(&en).is_none());
        retain(en.clone(), fixture());
        // Advance the cached timestamp instead of sleeping for a minute.
        WARM.lock().unwrap().as_mut().unwrap().2 = Instant::now() - en.idle_limit();
        TIMER.get().unwrap().unpark();
        let start = Instant::now();
        while WARM.lock().unwrap().is_some() {
            assert!(
                start.elapsed() < Duration::from_secs(3),
                "idle worker still retained"
            );
            std::thread::sleep(Duration::from_millis(10));
        }
    }
    #[test]
    fn timeout_and_cancel_interrupt_a_blocked_pipe() {
        for cancel in [true, false] {
            let mut worker = Worker(
                Command::new(std::env::current_exe().unwrap())
                    .args(["--exact", "ocr_worker::tests::blocked_reader_fixture"])
                    .env("RUST_OCR_TEST_CHILD", "1")
                    .stdin(Stdio::piped())
                    .stdout(Stdio::piped())
                    .spawn()
                    .unwrap(),
            );
            let image = Capture {
                width: 512,
                height: 512,
                bgra: vec![0; 1024 * 1024],
            };
            let h = Header {
                width: 512,
                height: 512,
                engine: Engine::Windows {
                    language: "auto".into(),
                },
            };
            let start = Instant::now();
            let err = worker
                .query(&h, &image, Duration::from_millis(200), &|| {
                    cancel && start.elapsed() >= Duration::from_millis(30)
                })
                .unwrap_err();
            assert!(err.contains(if cancel { "取消" } else { "超时" }));
            assert!(!worker.0.wait().unwrap().success());
            assert!(start.elapsed() < Duration::from_secs(5));
        }
    }
}
