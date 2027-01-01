//! Isolate PDF parsing, layout analysis and WinRT rasterization from the UI.
//! The parent keeps ownership of the shared warm PP-OCR model.
use super::vision;
use crate::{
    ocr_worker,
    worker_pipe::{Worker, receive, send},
};
use easydict_core::AppSettings;
use easydict_document::{self as document, Format, Imported, pdf::Origin};
use easydict_windows::ocr::{Capture, PdfReader};
use serde::{Deserialize, Serialize};
use std::{
    cell::RefCell,
    io::{self, Read, Write},
    path::{Path, PathBuf},
    sync::{
        atomic::{AtomicBool, Ordering},
        mpsc,
    },
    time::{Duration, Instant},
};

mod layout;
pub mod render;
pub mod translation;
pub const FLAG: &str = "--rust-pdf-import";
const CONTROL: usize = 1024 * 1024;
const PAGE_TEXT: usize = 16 * 1024 * 1024;

#[derive(Serialize, Deserialize)]
struct Request {
    path: PathBuf,
    pages: String,
    // None requests raw pixels for the local Paddle worker. No credentials,
    // provider configuration or remote vision endpoints enter this process.
    windows_language: Option<String>,
    #[serde(default)]
    layout_mode: String,
    #[serde(default)]
    tatr: bool,
    #[serde(default)]
    formula_font: String,
    #[serde(default)]
    formula_char: String,
}
#[derive(Serialize, Deserialize)]
enum Event {
    Page(u32),
    Capture { width: u32, height: u32 },
    Vision { width: u32, height: u32 },
    Finished { origin: Origin, bytes: u64 },
    Error(String),
}

fn emit(output: &mut impl Write, event: Event) -> io::Result<()> {
    send(output, &event, CONTROL)?;
    output.flush()
}

pub fn run() -> io::Result<()> {
    let mut input = io::stdin().lock();
    let output = RefCell::new(io::stdout().lock());
    let req: Request = receive(&mut input, CONTROL)?;
    if !is_pdf(&req.path) {
        return Err(io::Error::other("expected PDF"));
    }
    let input = RefCell::new(input);
    let layout = RefCell::new(layout::Layout::new(&req.layout_mode, req.tatr));
    let reader = RefCell::new(None);
    let capture = |page, native| -> Result<Capture, String> {
        let mut reader = reader.borrow_mut();
        if reader.is_none() {
            *reader = Some(PdfReader::open_for_capture(&req.path)?);
        }
        let pdf = reader.as_ref().unwrap();
        if native {
            pdf.layout_capture(page)
        } else {
            pdf.page_capture(page)
        }
    };
    let local = matches!(req.layout_mode.as_str(), "" | "Auto" | "OnnxLocal")
        && easydict_ppocr::layout::directory()
            .is_some_and(|p| p.join("doclayout_yolo.onnx").is_file());
    let mut windows = None;
    let mut scans = document::pdf::ScanMap::default();
    let rules = match document::FormulaRules::new(&req.formula_font, &req.formula_char) {
        Ok(r) => r,
        Err(e) => return emit(&mut *output.borrow_mut(), Event::Error(e.into())),
    };
    let result = document::import_with_rules(
        &req.path,
        &req.pages,
        |page| emit(&mut *output.borrow_mut(), Event::Page(page)).is_ok(),
        |page| {
            if windows.is_none()
                && let Some(language) = &req.windows_language
            {
                windows = Some(easydict_windows::ocr::RecognitionSession::new(language)?);
            }
            let image = capture(page, false)?;
            let recognize = |image: &Capture| -> Result<String, String> {
                if let Some(engine) = &windows {
                    return engine.recognize(image);
                }
                let Capture {
                    width,
                    height,
                    ref bgra,
                } = *image;
                let mut out = output.borrow_mut();
                send(&mut *out, &Event::Capture { width, height }, CONTROL)
                    .and_then(|_| out.write_all(bgra))
                    .and_then(|_| out.flush())
                    .map_err(|e| e.to_string())?;
                receive::<Result<String, String>>(&mut *input.borrow_mut(), PAGE_TEXT)
                    .map_err(|e| e.to_string())?
            };
            if let Some(text) = scans.recognize_table(
                page,
                image.width,
                image.height,
                &image.bgra,
                |width, height, bgra| {
                    recognize(&Capture {
                        width,
                        height,
                        bgra,
                    })
                },
            )? {
                return Ok(text);
            }
            if let Some(regions) = layout.borrow_mut().regions(&image)
                && let Some(text) = scans.recognize_regions(
                    page,
                    image.width,
                    image.height,
                    &image.bgra,
                    regions,
                    |width, height, bgra| {
                        recognize(&Capture {
                            width,
                            height,
                            bgra,
                        })
                    },
                )?
            {
                return Ok(text);
            }
            let mut text = recognize(&image)?;
            scans.record(page, image.width, image.height, &image.bgra, &mut text);
            Ok(text)
        },
        |page, multi| {
            if req.layout_mode == "VisionLLM" {
                let image = capture(page, true).ok()?;
                let (width, height) = (image.width, image.height);
                let mut out = output.borrow_mut();
                send(&mut *out, &Event::Vision { width, height }, CONTROL).ok()?;
                out.write_all(&image.bgra).and_then(|_| out.flush()).ok()?;
                let boxes: vision::Boxes = receive(&mut *input.borrow_mut(), CONTROL).ok()?;
                return Some(document::pdf::TextLayout {
                    width,
                    height,
                    regions: boxes
                        .into_iter()
                        .map(|(preserve, bounds)| document::pdf::Region {
                            bounds,
                            preserve,
                            cells: None,
                        })
                        .collect(),
                });
            }
            if !local
                || (!multi && req.layout_mode != "OnnxLocal")
                || matches!(*layout.borrow(), layout::Layout::Off)
            {
                return None;
            }
            let image = capture(page, true).ok()?;
            Some(document::pdf::TextLayout {
                width: image.width,
                height: image.height,
                regions: layout.borrow_mut().regions(&image)?,
            })
        },
        &rules,
    );
    let mut out = output.into_inner();
    match result {
        Ok(Imported {
            text,
            origin: Some(mut origin),
            ..
        }) => {
            origin.scans = scans;
            send(
                &mut out,
                &Event::Finished {
                    origin,
                    bytes: text.len() as u64,
                },
                CONTROL,
            )?;
            out.write_all(text.as_bytes())?;
            out.flush()
        }
        Err(e) => emit(&mut out, Event::Error(e)),
        _ => Err(io::Error::other("missing PDF page map")),
    }
}

fn is_pdf(path: &Path) -> bool {
    path.extension()
        .is_some_and(|s| s.eq_ignore_ascii_case("pdf"))
}

fn pixels(width: u32, height: u32) -> io::Result<usize> {
    if !(1..=3200).contains(&width) || !(1..=3200).contains(&height) {
        return Err(io::Error::other("invalid PDF page dimensions"));
    }
    Ok((width * height * 4) as usize)
}

fn exchange(
    mut input: impl Write,
    mut output: impl Read,
    request: &Request,
    mut progress: impl FnMut(u32),
    mut recognize: impl FnMut(&Capture) -> Result<String, String>,
    vision: Option<(&vision::Client, &AtomicBool)>,
) -> io::Result<Result<Imported, String>> {
    send(&mut input, request, CONTROL)?;
    input.flush()?;
    loop {
        match receive(&mut output, CONTROL)? {
            Event::Page(n) => progress(n),
            Event::Error(e) => return Ok(Err(e)),
            Event::Vision { width, height } => {
                let Some((client, cancel)) = vision.filter(|_| {
                    request.layout_mode == "VisionLLM" && width <= 1024 && height <= 1024
                }) else {
                    return Err(io::Error::other("unexpected vision frame"));
                };
                let mut bgra = vec![0; pixels(width, height)?];
                output.read_exact(&mut bgra)?;
                let boxes = client.detect(
                    Capture {
                        width,
                        height,
                        bgra,
                    },
                    cancel,
                );
                send(&mut input, &boxes, CONTROL)?;
                input.flush()?;
            }
            Event::Capture { width, height } => {
                if request.windows_language.is_some() {
                    return Err(io::Error::other("unexpected PDF pixels"));
                }
                let mut bgra = vec![0; pixels(width, height)?];
                output.read_exact(&mut bgra)?;
                let result = recognize(&Capture {
                    width,
                    height,
                    bgra,
                });
                send(&mut input, &result, PAGE_TEXT)?;
                input.flush()?;
            }
            Event::Finished { origin, bytes } => {
                // Read only bytes actually delivered, without preallocating
                // based on an untrusted length or making a second JSON copy.
                let mut text = String::new();
                output.take(bytes).read_to_string(&mut text)?;
                if text.len() as u64 != bytes || text.is_empty() {
                    return Err(io::Error::other("truncated PDF text"));
                }
                return Ok(Ok(Imported {
                    text,
                    format: Format::Pdf,
                    origin: Some(origin),
                }));
            }
        }
    }
}

#[cfg(test)]
pub(super) fn import(
    path: &Path,
    pages: &str,
    options: &AppSettings,
    cancel: &AtomicBool,
    progress: impl FnMut(u32),
) -> Result<Imported, String> {
    import_with_vision(path, pages, options, None, cancel, progress)
}

pub(super) fn import_with_vision(
    path: &Path,
    pages: &str,
    options: &AppSettings,
    vision: Option<&vision::Client>,
    cancel: &AtomicBool,
    mut progress: impl FnMut(u32),
) -> Result<Imported, String> {
    let cancelled = || cancel.load(Ordering::Acquire);
    if cancelled() {
        return Err("已取消读取".into());
    }
    if !is_pdf(path) {
        return document::import(
            path,
            pages,
            |_| !cancelled(),
            |_| Err("仅 PDF 支持 OCR".into()),
        );
    }
    if options.layout_detection_mode == "VisionLLM" && vision.is_none() {
        return Err("未授权发送 PDF 预览".into());
    }
    let request = Request {
        path: path.to_owned(),
        pages: pages.to_owned(),
        tatr: options.enable_tatr_table_structure,
        formula_font: options.formula_font_pattern.clone(),
        formula_char: options.formula_char_pattern.clone(),
        layout_mode: options.layout_detection_mode.clone(),
        windows_language: (options.ocr_engine != 3).then(|| options.ocr_language.clone()),
    };
    supervised(FLAG, "读取", cancel, |input, output, tx| {
        exchange(
            input,
            output,
            &request,
            |page| {
                let _ = tx.try_send(());
                progress(page);
            },
            |image| ocr_worker::recognize_page(options, image, cancelled),
            vision.map(|v| (v, cancel)),
        )
        .map_err(|e| format!("PDF 读取进程通信失败：{e}"))?
    })
}

fn supervised<T>(
    flag: &str,
    action: &str,
    cancel: &AtomicBool,
    exchange: impl FnOnce(
        std::process::ChildStdin,
        std::process::ChildStdout,
        &mpsc::SyncSender<()>,
    ) -> Result<T, String>,
) -> Result<T, String> {
    let cancelled = || cancel.load(Ordering::Acquire);
    let mut worker = Worker::spawn(flag).map_err(|e| format!("无法启动文档{action}进程：{e}"))?;
    let input = worker.0.stdin.take().ok_or("文档进程输入不可用")?;
    let output = worker.0.stdout.take().ok_or("文档进程输出不可用")?;
    // Watch both directions, including a stalled parser before the first page.
    // Reset on progress so large documents have no total wall-clock limit.
    std::thread::scope(|scope| {
        let (tx, rx) = mpsc::sync_channel(1);
        let monitor = scope.spawn(move || {
            // Dropping the process kills it and releases both blocked pipes.
            let _worker = worker;
            let mut last = Instant::now();
            loop {
                match rx.recv_timeout(Duration::from_millis(25)) {
                    Err(mpsc::RecvTimeoutError::Disconnected) => return Ok(()),
                    Ok(()) => last = Instant::now(),
                    Err(mpsc::RecvTimeoutError::Timeout) => (),
                }
                if cancelled() {
                    return Err(format!("已取消{action}"));
                }
                if last.elapsed() >= Duration::from_secs(180) {
                    return Err(format!("文档{action}超时"));
                }
            }
        });
        // Keep the process handle in the watchdog until the last byte arrives.
        let result = exchange(input, output, &tx);
        drop(tx);
        monitor.join().map_err(|_| "文档监控线程异常")??;
        if cancelled() {
            return Err(format!("已取消{action}"));
        }
        result
    })
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn rejects_invalid_pixels_and_truncated_results() {
        let mut request = Request {
            path: "sample.pdf".into(),
            pages: String::new(),
            tatr: true,
            formula_font: String::new(),
            formula_char: String::new(),
            layout_mode: "Auto".into(),
            windows_language: None,
        };
        let check = |req: &Request, frame| {
            let mut data = vec![];
            send(&mut data, &frame, CONTROL).unwrap();
            assert!(
                exchange(
                    io::sink(),
                    data.as_slice(),
                    req,
                    |_| {},
                    |_| panic!("invalid frame sent to OCR"),
                    None
                )
                .is_err()
            );
        };
        check(
            &request,
            Event::Vision {
                width: 1,
                height: 1,
            },
        );
        check(
            &request,
            Event::Capture {
                width: 3201,
                height: 1,
            },
        );
        check(
            &request,
            Event::Capture {
                width: 1,
                height: 1,
            },
        );
        check(
            &request,
            Event::Capture {
                width: 0,
                height: u32::MAX,
            },
        );
        let origin =
            serde_json::from_value(serde_json::json!({"digest":vec![0;32],"pages":[1]})).unwrap();
        check(
            &request,
            Event::Finished {
                origin,
                bytes: u64::MAX,
            },
        );
        request.windows_language = Some("en".to_owned());
        check(
            &request,
            Event::Capture {
                width: 1,
                height: 1,
            },
        );
    }

    #[test]
    fn paddle_exchange_preserves_binary_pixels_and_progress() {
        let request = Request {
            path: "中文.pdf".into(),
            pages: "2".into(),
            tatr: true,
            formula_font: String::new(),
            formula_char: String::new(),
            layout_mode: "Auto".into(),
            windows_language: None,
        };
        let mut data = vec![];
        send(&mut data, &Event::Page(2), CONTROL).unwrap();
        send(
            &mut data,
            &Event::Capture {
                width: 1,
                height: 1,
            },
            CONTROL,
        )
        .unwrap();
        data.extend([0, 10, 13, 255]);
        send(&mut data, &Event::Error("已停止".into()), CONTROL).unwrap();
        let mut input = vec![];
        let mut pages = vec![];
        let result = exchange(
            &mut input,
            data.as_slice(),
            &request,
            |page| pages.push(page),
            |image| {
                assert_eq!(image.bgra, [0, 10, 13, 255]);
                Ok("hello".into())
            },
            None,
        )
        .unwrap();
        assert_eq!(result.err().unwrap(), "已停止");
        assert_eq!(pages, [2]);
        let mut stream = input.as_slice();
        assert_eq!(
            receive::<Request>(&mut stream, CONTROL).unwrap().path,
            request.path
        );
        assert_eq!(
            receive::<Result<String, String>>(&mut stream, PAGE_TEXT)
                .unwrap()
                .unwrap(),
            "hello"
        );
    }
}
