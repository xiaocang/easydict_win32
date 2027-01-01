use super::*;
use easydict_document::{self as document, Format};
use slint::ComponentHandle;
use std::{path::PathBuf, rc::Rc};

slint::slint! {
    #[edition = "1.19"]
    import { HorizontalBox, VerticalBox, TextEdit, Button, LineEdit, SpinBox } from "std-widgets.slint";
    export component DocumentWindow inherits Window {
        title: "Easydict · 长文档翻译";
        width: 940px; height: 680px;
        in-out property <string> source;
        in-out property <string> translation;
        in-out property <string> filename: "粘贴文本或打开 TXT、Markdown、PDF";
        in-out property <string> pages;
        in-out property <string> service;
        in-out property <string> status: "选择文件后可先检查原文，点击翻译才会发送文字。";
        in-out property <bool> busy;
        in-out property <bool> markdown;
        callback load();
        in-out property <int> concurrency: 4;
        in-out property <bool> retryable;
        callback start(bool);
        callback cancel();
        callback save();
        callback changed();
        VerticalBox {
            padding: 18px; spacing: 12px;
            HorizontalBox {
                Text { text: "长文档翻译"; font-size: 23px; font-weight: 700; color:#155e75; horizontal-stretch:1; }
                Text { text: root.service; vertical-alignment:center; }
            }
            HorizontalBox {
                Button {text:"打开文档"; enabled:!root.busy; clicked=>{root.load();}}
                LineEdit { placeholder-text:"PDF 页码，如 1-3,5（打开前填写）"; text<=>root.pages; enabled:!root.busy; horizontal-stretch:1; }
                Button {text:root.markdown?"格式 · Markdown":"格式 · 纯文本"; enabled:!root.busy; clicked=>{root.markdown=!root.markdown;root.changed();}}
            }
            Text {text:root.filename; overflow:elide; color:#64748b;}
            HorizontalBox {
                spacing:12px;
                VerticalBox {
                    Text {text:"原文";font-weight:600;}
                    TextEdit {text<=>root.source;read-only:root.busy;wrap:word-wrap;edited=>{root.changed();} horizontal-stretch:1;vertical-stretch:1;}
                }
                VerticalBox {
                    Text {text:"译文";font-weight:600;}
                    TextEdit {text<=>root.translation;read-only:true;wrap:word-wrap;horizontal-stretch:1;vertical-stretch:1;}
                }
            }
            Text {text:root.status;wrap:word-wrap; font-size:13px;}
            HorizontalBox {
                Text { text:"并发"; vertical-alignment:center; }
                SpinBox {minimum:1;maximum:16;value<=>root.concurrency;enabled:!root.busy;}
                Button {text:"开始翻译";primary:true; enabled:!root.busy && root.source!=""; clicked=>{root.start(false);}}
                if root.retryable: Button {text:"只重试失败片段";enabled:!root.busy;clicked=>{root.start(true);}}
                Button {text:"取消";enabled:root.busy;clicked=>{root.cancel();}}
                Button {text:"导出译文 / 双语 HTML"; enabled:!root.busy && root.translation!="";clicked=>{root.save();}}
            }
        }
    }
}

pub(super) fn choose(ui: &DocumentWindow, save: bool) -> Option<PathBuf> {
    let handle = ui.window().window_handle();
    let owner = match HasWindowHandle::window_handle(&handle).ok()?.as_raw() {
        RawWindowHandle::Win32(win) => win.hwnd.get(),
        _ => return None,
    };
    match easydict_windows::files::choose_document(owner, save) {
        Ok(choice) => choice,
        Err(error) => {
            ui.set_status(error.into());
            None
        }
    }
}

pub(super) fn install(
    main: &AppWindow,
    providers: Providers,
    engine: Arc<AtomicU8>,
    from: Arc<AtomicU8>,
    to: Arc<AtomicU8>,
    settings: Arc<Mutex<SettingsFile>>,
    choose: impl Fn(&DocumentWindow, bool) -> Option<PathBuf> + Clone + 'static,
) -> Result<DocumentWindow, slint::PlatformError> {
    let window = DocumentWindow::new()?;
    if let Ok(file) = settings.lock() {
        window.set_concurrency(file.settings().long_doc_max_concurrency.clamp(1, 16));
    }
    let checkpoint = Arc::new(Mutex::new(None::<(String, document::Completed)>));
    let path = Arc::new(Mutex::new(None::<PathBuf>));
    let cancel = Arc::new(AtomicBool::new(false));
    let current = Rc::new(move || {
        (
            engine.load(Ordering::Relaxed),
            source_language(from.load(Ordering::Relaxed)),
            target_language(to.load(Ordering::Relaxed)),
        )
    });
    let label = |(index, source, target): (u8, Language, Language)| {
        format!(
            "{} · {} → {}",
            engine_name(index),
            source.compact_label(),
            target.compact_label()
        )
    };
    main.on_open_documents({
        let weak = window.as_weak();
        let current = current.clone();
        move || {
            if let Some(ui) = weak.upgrade() {
                if !ui.get_busy() {
                    ui.set_service(label(current()).into());
                }
                let _ = ui.show();
            }
        }
    });
    window.on_changed({
        let checkpoint = checkpoint.clone();
        let weak = window.as_weak();
        move || {
            if let Some(ui) = weak.upgrade() {
                checkpoint.lock().unwrap().take();
                ui.set_retryable(false);
                ui.set_translation("".into());
                ui.set_status("原文或格式已更新，请重新翻译。".into());
            }
        }
    });
    window.on_load({
        let settings = settings.clone();
        let choose = choose.clone();
        let weak = window.as_weak();
        let path = path.clone();
        let cancel = cancel.clone();
        move || {
            let Some(ui) = weak.upgrade() else { return };
            if ui.get_busy() {
                return;
            }
            let Some(file) = choose(&ui, false) else {
                return;
            };
            let pages = ui.get_pages().to_string();
            let language = settings
                .lock()
                .map(|f| f.settings().ocr_language.clone())
                .unwrap_or_default();
            ui.set_busy(true);
            ui.set_status("正在读取文档…".into());
            cancel.store(false, Ordering::Release);
            let cancel = cancel.clone();
            let weak = weak.clone();
            // Remember the source only after a successful import via the UI callback.
            let source_path = path.clone();

            std::thread::spawn(move || {
                let result = std::panic::catch_unwind(std::panic::AssertUnwindSafe(|| {
                    let mut reader = None;
                    document::read_with_ocr(
                        &file,
                        &pages,
                        |page| {
                            if cancel.load(Ordering::Acquire) {
                                return false;
                            }
                            let _ = weak.upgrade_in_event_loop(move |ui| {
                                ui.set_status(
                                    format!("正在读取 PDF 第 {page} 页，无文字层时使用本地 OCR…")
                                        .into(),
                                )
                            });
                            true
                        },
                        |page| {
                            if reader.is_none() {
                                reader = Some(ocr::PdfReader::open(&file, &language)?);
                            }
                            reader.as_ref().unwrap().page_text(page)
                        },
                    )
                }))
                .unwrap_or_else(|_| Err("无法解析文档".into()));
                let _ = weak.upgrade_in_event_loop(move |ui| {
                    ui.set_busy(false);
                    if cancel.load(Ordering::Acquire) {
                        ui.set_status("已取消读取".into());
                        return;
                    }
                    match result {
                        Ok((source, format)) => {
                            ui.set_filename(file.display().to_string().into());
                            ui.set_markdown(format == Format::Markdown);
                            ui.set_source(source.into());
                            ui.invoke_changed();
                            ui.set_status(
                                "请检查原文及主窗口所选引擎，开始后将向该引擎发送文字。".into(),
                            );
                            *source_path.lock().unwrap() = Some(file);
                        }
                        Err(error) => ui.set_status(error.into()),
                    }
                });
            });
        }
    });
    window.on_start({
        let weak = window.as_weak();
        let cancel = cancel.clone();
        move |retry| {
            let Some(ui) = weak.upgrade() else { return };
            let source = ui.get_source().to_string();
            if ui.get_busy() || source.trim().is_empty() {
                return;
            }
            let selection = current();
            let (index, from, to) = selection;
            let service = label(selection);
            if ui.get_service().as_str() != service {
                ui.set_service(service.into());
                ui.set_status("主窗口的引擎或语言已更改，请核对后再次点击翻译。".into());
                return;
            }
            if !engine_supports_language(index, from) || !engine_supports_language(index, to) {
                ui.set_status("请在主窗口切换到支持此语言组合的引擎。".into());
                return;
            }
            let completed = if retry {
                let guard = checkpoint.lock().unwrap();
                match guard.as_ref() {
                    Some((previous, completed)) if *previous == service => completed.clone(),
                    _ => {
                        ui.set_status("引擎或语言已更改，请重新翻译全部内容。".into());
                        return;
                    }
                }
            } else {
                document::Completed::default()
            };
            let checkpoint = checkpoint.clone();
            let concurrency = ui.get_concurrency().clamp(1, 16);
            if let Ok(mut file) = settings.lock() {
                let old = file.settings().long_doc_max_concurrency;
                if old != concurrency {
                    file.settings_mut().long_doc_max_concurrency = concurrency;
                    if let Err(e) = file.save() {
                        file.settings_mut().long_doc_max_concurrency = old;
                        ui.set_status(format!("保存并发设置失败：{e}").into());
                        return;
                    }
                }
            }
            let translator = providers.snapshot(index);
            let format = if ui.get_markdown() {
                Format::Markdown
            } else {
                Format::Text
            };
            ui.set_busy(true);
            ui.set_status("正在分析段落…".into());
            cancel.store(false, Ordering::Release);
            let cancel = cancel.clone();
            let weak = weak.clone();
            std::thread::spawn(move || {
                let mut last = std::time::Instant::now();
                let report = document::translate(
                    &source,
                    format,
                    &cancel,
                    concurrency as usize,
                    completed,
                    |part| {
                        let request = TranslationRequest::new(part, from.code(), to.code());
                        translator
                            .run(request, |_| {})
                            .map(|r| r.text)
                            .map_err(|e| e.to_string())
                    },
                    |state| {
                        if state.done != 0 && last.elapsed().as_millis() < 100 {
                            return;
                        }
                        last = std::time::Instant::now();
                        let _ = weak.upgrade_in_event_loop(move |ui| {
                            ui.set_status(
                                format!(
                                    "已处理 {} / {} 个不重复片段 · 失败 {}",
                                    state.done, state.total, state.failed
                                )
                                .into(),
                            );
                        });
                    },
                );
                let _ = weak.upgrade_in_event_loop(move |ui| {
                    ui.set_busy(false);
                    if let Some(result) = report.filter(|_| !cancel.load(Ordering::Acquire)) {
                        ui.set_retryable(result.progress.failed > 0);
                        *checkpoint.lock().unwrap() = if result.progress.failed > 0 {
                            Some((service, result.completed))
                        } else {
                            None
                        };
                        let status = if let Some(error) = result.first_error {
                            format!(
                                "{} 个片段失败，已保留原文。首个错误：{}",
                                result.progress.failed, error
                            )
                        } else {
                            format!(
                                "完成 · {} 个不重复片段，可导出 TXT、Markdown 或双语 HTML",
                                result.progress.total
                            )
                        };
                        ui.set_translation(result.text.into());
                        ui.set_status(status.into());
                    } else {
                        ui.set_status("已取消翻译".into());
                    }
                });
            });
        }
    });
    window.on_cancel({
        let weak = window.as_weak();
        move || {
            cancel.store(true, Ordering::Release);
            if let Some(ui) = weak.upgrade() {
                ui.set_status("正在取消，等待当前操作结束…".into());
            }
        }
    });
    window.window().on_close_requested({
        let weak = window.as_weak();
        move || {
            if let Some(ui) = weak.upgrade() {
                if ui.get_busy() {
                    ui.invoke_cancel();
                }
            }
            slint::CloseRequestResponse::HideWindow
        }
    });
    window.on_save({
        let weak = window.as_weak();
        move || {
            let Some(ui) = weak.upgrade() else { return };
            let Some(file) = choose(&ui, true) else {
                return;
            };
            if path.lock().unwrap().as_ref().is_some_and(|p| {
                p == &file || matches!((p.canonicalize(),file.canonicalize()),(Ok(a),Ok(b)) if a==b)
            }) {
                ui.set_status("请另存为新文件，避免覆盖原文。".into());
                return;
            }
            let text = match file
                .extension()
                .and_then(|s| s.to_str())
                .unwrap_or_default()
                .to_ascii_lowercase()
                .as_str()
            {
                "html" | "htm" => document::bilingual_html(&ui.get_source(), &ui.get_translation()),
                "txt" | "md" | "markdown" => ui.get_translation().to_string(),
                _ => {
                    ui.set_status("请选择 .txt、.md 或 .html 后缀。".into());
                    return;
                }
            };
            ui.set_status(
                match std::fs::write(&file, text) {
                    Ok(()) => format!("已导出到 {}", file.display()),
                    Err(e) => format!("导出失败：{e}"),
                }
                .into(),
            );
        }
    });
    Ok(window)
}

#[cfg(test)]
mod tests;
