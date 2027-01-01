mod batch;
pub(super) mod cli;
mod context;
mod history;
mod legacy;
mod models;
mod vision;
pub(super) mod worker;
use super::*;
use document::export::Mode;
use easydict_document::{self as document, Format};
use slint::ComponentHandle;
use std::{path::PathBuf, rc::Rc};

slint::slint! {
    #[edition = "1.19"]
    import { ListView, HorizontalBox, VerticalBox, TextEdit, Button, LineEdit, SpinBox, ComboBox, CheckBox } from "std-widgets.slint";
    export component DocumentWindow inherits Window {
        title: "Easydict · 长文档翻译";
        width: 940px; height: 680px;
        in-out property <string> source;
        in-out property <string> translation;
        in-out property <string> filename: "粘贴文本或打开 TXT、Markdown、PDF";
        in-out property <string> pages;
        in-out property <string> imported-pages;
        callback pages-edited(string);
        callback flush-pages();
        in-out property <string> service;
        in-out property <string> status: "选择文件后可先检查原文，点击翻译才会发送文字。";
        in-out property <bool> busy;
        in-out property <bool> markdown;
        callback load();
        in-out property <bool> model-panel;
        in-out property <bool> model-working;
        in-out property <bool> model-downloading;
        in-out property <bool> model-confirm;
        in-out property <bool> model-present;
        in-out property <bool> model-ready;
        in-out property <string> model-status;
        in-out property <int> model-kind;
        in-out property <bool> tatr-enabled;
        callback toggle-tatr(bool);
        callback manage-model(int);
        callback stop-download();
        in-out property <[string]> queue;
        in-out property <string> folder;
        in-out property <bool> batch-layout:true;
        private property <bool> batching:root.queue.length>0;
        callback remove-file(int);
        callback choose-folder();
        in-out property <int> concurrency: 4;
        in-out property <int> pdf-mode;
        in-out property <int> layout-mode;
        in-out property <int> vision-index;
        in-out property <[string]> vision-labels;
        in-out property <string> vision-target;
        in-out property <bool> vision-consent;
        callback choose-vision(int);
        callback choose-layout(int);
        in-out property <bool> has-layout;
        in-out property <bool> keep-layout;
        in-out property <bool> retryable;
        in-out property <bool> persistent;
        in-out property <bool> has-jobs;
        in-out property <[string]> job-labels;
        in-out property <int> job-index;
        in-out property <int> pending-action;
        in-out property <bool> reuse:true;
        in-out property <bool> context-enabled;
        in-out property <bool> can-prompt;
        in-out property <string> custom-prompt;
        private property <bool> guided:root.can-prompt && (root.context-enabled || root.custom-prompt!="");
        callback clear-cache();
        in-out property <bool> has-legacy;
        in-out property <bool> legacy-reuse;
        callback switch-store(bool);
        callback job-action(bool);
        callback start(bool);
        callback cancel();
        callback save();
        callback changed();
        callback present();
        VerticalBox {
            padding: 18px; spacing: 12px;
            HorizontalBox {
                Text { text: "长文档翻译"; font-size: 23px; font-weight: 700; color:#155e75; horizontal-stretch:1; }
                ComboBox { model:["PDF 版面 · 自动","PDF 版面 · 规则","PDF 版面 · 本地模型","PDF 版面 · 视觉服务"];current-index <=> root.layout-mode;enabled:!root.busy; selected(v)=>{root.choose-layout(self.current-index);} }
                Button {text:"版面模型"; clicked=>{root.model-panel=!root.model-panel; root.model-confirm=false; if(root.model-panel && !root.model-working){root.manage-model(0);}}}
                Text { text: root.service; vertical-alignment:center; }
            }
            if root.layout-mode==3: HorizontalBox {
                ComboBox {model:root.vision-labels;current-index <=> root.vision-index;enabled:!root.busy;selected(v)=>{root.choose-vision(self.current-index);}}
                Text {text:root.vision-target;horizontal-stretch:1;vertical-alignment:center;wrap:word-wrap;}
                CheckBox {text:"允许本次发送 PDF 文字页预览";checked <=> root.vision-consent;enabled:!root.busy && root.vision-index>=0;}
            }
            if root.model-panel: HorizontalBox {
                ComboBox {model:["版面定位","表格结构"];current-index <=> root.model-kind;enabled:!root.model-working;selected(v)=>{root.model-confirm=false;root.manage-model(0);}}
                if root.model-kind==1: CheckBox {text:"启用";checked <=> root.tatr-enabled;enabled:!root.busy;toggled=>{root.toggle-tatr(self.checked);}}
                Text {text: root.model-confirm?(root.model-kind==1?"将删除与原版共用的 TATR 表格模型，保留版面定位模型。":"将删除与原版共用的 DocLayout-YOLO 和运行库，原版也将无法使用。"):root.model-status; horizontal-stretch:1; vertical-alignment:center; wrap:word-wrap; }
                if root.model-downloading: Button {text:"取消下载";clicked=>{root.stop-download();}}
                if root.model-confirm: Button {text:"取消"; clicked=>{root.model-confirm=false;}}
                if !root.model-working && !root.model-confirm && !root.model-ready: Button {text:"下载缺失文件"; enabled:!root.busy; clicked=>{root.manage-model(1);}}
                if !root.model-working && root.model-present: Button {text:root.model-confirm?"确认删除":"删除";enabled:!root.busy; clicked=>{if(root.model-confirm){root.manage-model(2);}else{root.model-confirm=true;}}}
            }
            HorizontalBox {
                Button {text:"打开文档（可多选）"; enabled:!root.busy && !root.model-working; clicked=>{root.load();}}
                LineEdit { placeholder-text:"PDF 页码，如 1-3,5 或 all（打开前填写）"; text<=>root.pages; edited=>{root.pages-edited(self.text);} enabled:!root.busy; horizontal-stretch:1; }
                if root.batching: CheckBox {text:"保留 PDF 版面";checked <=> root.batch-layout;enabled:!root.busy;}
                if !root.batching && root.has-layout: CheckBox {text:"保留 PDF 版面";checked <=> root.keep-layout;enabled:!root.busy;}
                if !root.batching: Button {text:root.markdown?"格式 · Markdown":"格式 · 纯文本"; enabled:!root.busy; clicked=>{root.markdown=!root.markdown;root.changed();}}
            }
            HorizontalBox {
                CheckBox {text:"保存到本机";checked <=> root.persistent;enabled:!root.busy;toggled=>{root.switch-store(self.checked);}}
                ComboBox { model:root.job-labels;current-index <=> root.job-index; horizontal-stretch:1; enabled:!root.busy && !root.batching && root.has-jobs; selected(value)=>{root.pending-action=0;} }
                Button {text:root.pending-action==1?"确认恢复":"恢复任务"; enabled:!root.busy && !root.batching && root.has-jobs;clicked=>{root.job-action(false);}}
                Button {text:root.pending-action==2?"确认删除":"删除任务"; enabled:!root.busy && !root.batching && root.has-jobs;clicked=>{root.job-action(true);}}
            }
            if root.can-prompt: HorizontalBox {
                CheckBox {text:"文档上下文（额外模型请求）";checked <=> root.context-enabled;enabled:!root.busy;}
                LineEdit {placeholder-text:"自定义翻译提示（可选）";text <=> root.custom-prompt;enabled:!root.busy;horizontal-stretch:1;}
            }
            HorizontalBox {
                Text {text:root.batching ? "待处理文件 · "+root.queue.length : root.filename; overflow:elide; color:#64748b; horizontal-stretch:1;vertical-alignment:center;}
                CheckBox {text:"复用已译片段";checked <=> root.reuse;enabled:!root.busy;}
                if !root.guided && root.has-legacy && root.reuse: CheckBox {text:"查询原版缓存";checked <=> root.legacy-reuse;enabled:!root.busy;}
                Button {text:"清空缓存";enabled:!root.busy;clicked=>{root.clear-cache();}}
            }
            if root.batching: VerticalBox {
                HorizontalBox {
                    Text {text:"PDF 输出目录";vertical-alignment:center;}
                    LineEdit {text <=> root.folder;enabled:!root.busy;horizontal-stretch:1;}
                    Button {text:"浏览";enabled:!root.busy;clicked=>{root.choose-folder();}}
                    Button {text:"退出批量";enabled:!root.busy;clicked=>{root.remove-file(-1);}}
                }
                ListView {
                    vertical-stretch:1;
                    for item[i] in root.queue: HorizontalBox {
                        Text {text:item;vertical-alignment:center;horizontal-stretch:1;overflow:elide;}
                        Button {text:"移除";enabled:!root.busy;clicked=>{root.remove-file(i);}}
                    }
                }
            }
            if !root.batching: HorizontalBox {
                spacing:12px;
                VerticalBox {
                    if root.reuse && root.legacy-reuse: Text {text:"原版缓存仅核对服务、语言和原文，模型或术语表可能不同。";wrap:word-wrap;font-size:12px;}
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
                Button {text:root.batching ? "批量翻译" : "开始翻译";primary:true; enabled:!root.busy && (root.batching || root.source!=""); clicked=>{root.start(false);}}
                if !root.batching && root.retryable: Button {text:"续译未完成片段";enabled:!root.busy;clicked=>{root.start(true);}}
                Button {text:"取消";enabled:root.busy;clicked=>{root.cancel();}}
                ComboBox {model:["PDF · 译文","PDF · 双语","PDF · 两份"];current-index <=> root.pdf-mode;enabled:!root.busy;}
                Button {text:"导出文件"; enabled:!root.busy && !root.batching && root.translation!="";clicked=>{root.save();}}
            }
        }
    }
}

fn owner(ui: &DocumentWindow) -> Option<isize> {
    let handle = ui.window().window_handle();
    match HasWindowHandle::window_handle(&handle).ok()?.as_raw() {
        RawWindowHandle::Win32(win) => Some(win.hwnd.get()),
        _ => None,
    }
}
pub(super) fn choose(ui: &DocumentWindow, save: bool) -> Vec<PathBuf> {
    let Some(owner) = owner(ui) else {
        return vec![];
    };
    let result = if save {
        easydict_windows::files::choose_document(owner, true).map(|p| p.into_iter().collect())
    } else {
        easydict_windows::files::choose_documents(owner)
    };
    match result {
        Ok(choice) => choice,
        Err(error) => {
            ui.set_status(error.into());
            vec![]
        }
    }
}

pub(super) fn install(
    providers: Providers,
    engine: Arc<AtomicU8>,
    from: Arc<AtomicU8>,
    to: Arc<AtomicU8>,
    settings: Arc<Mutex<SettingsFile>>,
    journal_path: PathBuf,
    choose: impl Fn(&DocumentWindow, bool) -> Vec<PathBuf> + Clone + 'static,
) -> Result<DocumentWindow, slint::PlatformError> {
    let window = DocumentWindow::new()?;
    if let Ok(file) = settings.lock() {
        vision::refresh(&window, &file);
        window.set_reuse(file.settings().enable_translation_cache);
        window.set_context_enabled(file.settings().long_doc_enable_document_context_pass);
        window.set_pages(
            file.raw_string("LongDocPageRange")
                .unwrap_or("")
                .trim()
                .into(),
        );
        window.set_custom_prompt(file.settings().long_doc_custom_prompt.clone().into());
        window.set_concurrency(file.settings().long_doc_max_concurrency.clamp(1, 16));
        window.set_tatr_enabled(file.settings().enable_tatr_table_structure);
        window.set_layout_mode(match file.settings().layout_detection_mode.as_str() {
            "Heuristic" => 1,
            "VisionLLM" => 3,
            "OnnxLocal" => 2,
            _ => 0,
        });
        window.set_pdf_mode(match Mode::parse(&file.settings().document_output_mode) {
            Mode::Monolingual => 0,
            Mode::Bilingual => 1,
            Mode::Both => 2,
        });
    }

    // Only user edits update the default. Restoring a job can also change
    // the displayed range and must not overwrite a pending preference.
    let pending = Rc::new(std::cell::RefCell::new(None::<String>));
    window.on_pages_edited({
        let timer = slint::Timer::default();
        let pending = pending.clone();
        let weak = window.as_weak();
        move |pages| {
            pending.replace(Some(pages.trim().to_owned()));
            let weak = weak.clone();
            timer.start(
                slint::TimerMode::SingleShot,
                std::time::Duration::from_millis(400),
                move || {
                    if let Some(ui) = weak.upgrade() {
                        ui.invoke_flush_pages();
                    }
                },
            );
        }
    });
    window.on_flush_pages({
        let settings = settings.clone();
        let weak = window.as_weak();
        move || {
            let Some(pages) = pending.take() else { return };
            let Ok(mut file) = settings.lock() else {
                return;
            };
            if file.raw_string("LongDocPageRange").unwrap_or("") == pages {
                return;
            }
            let mut updated = file.clone();
            updated.set_raw_string("LongDocPageRange", pages.clone());
            match updated.save() {
                Ok(()) => *file = updated,
                Err(e) => {
                    pending.replace(Some(pages));
                    if let Some(ui) = weak.upgrade() {
                        ui.set_status(format!("无法保存 PDF 页码设置：{e}").into());
                    }
                }
            }
        }
    });
    vision::bind(&window, settings.clone());
    models::bind(&window);
    window.on_toggle_tatr({
        let weak = window.as_weak();
        let settings = settings.clone();
        move |enabled| {
            let Some(ui) = weak.upgrade() else { return };
            let Ok(mut file) = settings.lock() else {
                return;
            };
            file.settings_mut().enable_tatr_table_structure = enabled;
            ui.set_status(
                if file.save().is_err() {
                    "仅本次生效，设置未保存"
                } else {
                    "表格设置将在下次导入时生效"
                }
                .into(),
            );
        }
    });
    window.on_choose_layout({
        let weak = window.as_weak();
        let settings = settings.clone();
        move |index| {
            let Some(ui) = weak.upgrade() else { return };
            let Ok(mut file) = settings.lock() else {
                return;
            };
            vision::refresh(&ui, &file);
            file.settings_mut().layout_detection_mode = match index {
                1 => "Heuristic",
                2 => "OnnxLocal",
                3 => "VisionLLM",
                _ => "Auto",
            }
            .into();
            let notice = if file.save().is_err() {
                "仅本次生效，设置未保存"
            } else if index == 3 {
                "导入时会将支持的文字页图片发送给所选视觉服务，可能计费。扫描页仍使用本地 OCR。"
            } else if index == 2
                && !easydict_ppocr::layout::directory()
                    .is_some_and(|p| p.join("doclayout_yolo.onnx").is_file())
            {
                "本机未安装 DocLayout-YOLO，将按规则分析 PDF"
            } else {
                "版面设置将在下次导入 PDF 时生效"
            };
            ui.set_status(notice.into());
        }
    });
    let path = Arc::new(Mutex::new(None::<PathBuf>));
    let origin = Arc::new(Mutex::new(None::<document::pdf::Origin>));
    let legacy_path = journal_path.with_file_name("translation_cache.db");
    window.set_has_legacy(legacy_path.is_file());
    let history = history::install(&window, journal_path, path.clone(), origin.clone())?;
    window.on_clear_cache({
        let weak = window.as_weak();
        let history = history.clone();
        move || {
            let Some(ui) = weak.upgrade() else { return };
            if ui.get_busy() {
                return;
            }
            ui.set_legacy_reuse(false);
            ui.set_busy(true);
            let weak = weak.clone();
            let history = history.clone();
            std::thread::spawn(move || {
                let result = history.lock().unwrap().store().clear_cache();
                let _ = weak.upgrade_in_event_loop(move |ui| {
                    ui.set_busy(false);
                    ui.set_status(match result {
                        Ok(_) => "已清空当前存储的翻译缓存，历史任务仍可恢复。".into(),
                        Err(e) => format!("清空缓存失败：{e}").into(),
                    });
                });
            });
        }
    });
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
    window.on_present({
        let weak = window.as_weak();
        let current = current.clone();
        let settings = settings.clone();
        move || {
            if let Some(ui) = weak.upgrade() {
                if !ui.get_busy() {
                    if let Ok(file) = settings.lock() {
                        vision::refresh(&ui, &file);
                    }
                    let choice = current();
                    ui.set_can_prompt(
                        context::supported(choice.0)
                            && !(choice.0 == LOCAL_AI
                                && settings.lock().is_ok_and(|s| {
                                    s.raw_string("LocalAIProvider")
                                        .is_some_and(|mode| mode.eq_ignore_ascii_case("OpenVINO"))
                                })),
                    );
                    ui.set_service(label(choice).into());
                }
                let _ = ui.show();
            }
        }
    });
    window.on_changed({
        let origin = origin.clone();
        let history = history.clone();
        let weak = window.as_weak();
        move || {
            if let Some(ui) = weak.upgrade() {
                history.lock().unwrap().active = None;
                *origin.lock().unwrap() = None;
                ui.set_has_layout(false);
                ui.set_keep_layout(false);
                ui.set_pending_action(0);
                ui.set_retryable(false);
                ui.set_translation("".into());
                ui.set_status("原文或格式已更新，请重新翻译。".into());
            }
        }
    });
    let queue = batch::install(&window);
    window.on_load({
        let queue = queue.clone();
        let settings = settings.clone();
        let choose = choose.clone();
        let weak = window.as_weak();
        let path = path.clone();
        let origin = origin.clone();
        let cancel = cancel.clone();
        move || {
            let Some(ui) = weak.upgrade() else { return };
            if ui.get_busy() {
                return;
            }
            ui.invoke_flush_pages();
            let mut files = choose(&ui, false);
            if files.is_empty() {
                return;
            }
            if files.len() > 1 {
                ui.set_folder(
                    files[0]
                        .parent()
                        .unwrap_or(std::path::Path::new(""))
                        .to_string_lossy()
                        .as_ref()
                        .into(),
                );
                *queue.borrow_mut() = files;
                batch::refresh(&ui, &queue.borrow());
                return;
            }
            ui.invoke_remove_file(-1);
            let file = files.pop().unwrap();
            let pages = ui.get_pages().trim().to_owned();
            let (options, vision) = {
                let Ok(f) = settings.lock() else { return };
                let selected = if file
                    .extension()
                    .is_some_and(|v| v.eq_ignore_ascii_case("pdf"))
                {
                    match vision::take(&ui, &f) {
                        Ok(c) => c,
                        Err(e) => {
                            ui.set_status(e.into());
                            return;
                        }
                    }
                } else {
                    None
                };
                (f.settings().clone(), selected)
            };
            ui.set_busy(true);
            ui.set_status("正在读取文档…".into());
            cancel.store(false, Ordering::Release);
            let cancel = cancel.clone();
            let weak = weak.clone();
            // Remember the source only after a successful import via the UI callback.
            let source_path = path.clone();
            let origin = origin.clone();

            std::thread::spawn(move || {
                let result = std::panic::catch_unwind(std::panic::AssertUnwindSafe(|| {
                    worker::import_with_vision(
                        &file,
                        &pages,
                        &options,
                        vision.as_ref(),
                        &cancel,
                        |page| {
                            let _ = weak.upgrade_in_event_loop(move |ui| {
                                ui.set_status(
                                    format!("正在读取 PDF 第 {page} 页，无文字层时使用本地 OCR…")
                                        .into(),
                                )
                            });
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
                        Ok(document::Imported {
                            text: source,
                            format,
                            origin: metadata,
                        }) => {
                            ui.set_filename(file.display().to_string().into());
                            ui.set_markdown(format == Format::Markdown);
                            ui.set_source(source.into());
                            ui.invoke_changed();
                            ui.set_imported_pages(if format == Format::Pdf {
                                pages.into()
                            } else {
                                Default::default()
                            });
                            ui.set_has_layout(metadata.is_some());
                            ui.set_keep_layout(metadata.is_some());
                            *origin.lock().unwrap() = metadata;
                            ui.set_status(
                                if vision
                                    .as_ref()
                                    .is_some_and(|c| c.failed.load(Ordering::Relaxed))
                                {
                                    "视觉分析失败，已改用规则。请检查原文后再翻译。"
                                } else {
                                    "请检查原文及主窗口所选引擎，开始后将向该引擎发送文字。"
                                }
                                .into(),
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
        let settings = settings.clone();
        let history = history.clone();
        let path = path.clone();
        let origin = origin.clone();
        let weak = window.as_weak();
        let cancel = cancel.clone();
        move |retry| {
            let Some(ui) = weak.upgrade() else { return };
            ui.invoke_flush_pages();
            let files = queue.borrow().clone();
            let source = if files.is_empty() {
                ui.get_source().to_string()
            } else {
                String::new()
            };
            if ui.get_busy() || (files.is_empty() && source.trim().is_empty()) {
                return;
            }
            let selection = current();
            let (index, from, to) = selection;
            let service = label(selection);
            if ui.get_service().as_str() != service {
                ui.set_can_prompt(context::supported(index));
                ui.set_service(service.into());
                ui.set_status("主窗口的引擎或语言已更改，请核对后再次点击翻译。".into());
                return;
            }
            if !engine_supports_language(index, from) || !engine_supports_language(index, to) {
                ui.set_status("请在主窗口切换到支持此语言组合的引擎。".into());
                return;
            }
            let mode = pdf_mode(&ui);
            let concurrency = ui.get_concurrency().clamp(1, 16);
            if let Ok(mut file) = settings.lock() {
                if !file.settings().enable_international_services && international_only(index) {
                    ui.set_status("国际服务已关闭，请在主窗口切换引擎。".into());
                    return;
                }
                let current = file.settings();
                if (!files.is_empty() && Mode::parse(&current.document_output_mode) != mode)
                    || current.long_doc_max_concurrency != concurrency
                    || current.enable_translation_cache != ui.get_reuse()
                    || current.long_doc_enable_document_context_pass != ui.get_context_enabled()
                    || current.long_doc_custom_prompt != ui.get_custom_prompt().as_str()
                {
                    let mut updated = file.clone();
                    let s = updated.settings_mut();
                    if !files.is_empty() {
                        s.document_output_mode = mode.setting().into();
                    }
                    s.enable_translation_cache = ui.get_reuse();
                    s.long_doc_max_concurrency = concurrency;
                    s.long_doc_enable_document_context_pass = ui.get_context_enabled();
                    s.long_doc_custom_prompt = ui.get_custom_prompt().into();
                    if let Err(e) = updated.save() {
                        ui.set_status(format!("保存文档设置失败：{e}").into());
                        return;
                    }
                    *file = updated;
                }
            }
            let translator = providers.snapshot(index);
            let legacy_service = engine_id(index);
            let reuse = ui.get_reuse() && translator.allow_cache();
            let base = format!("{}:{}:{}", translator.cache_scope(), from.code(), to.code());
            let format = if ui.get_markdown() {
                Format::Markdown
            } else {
                Format::Text
            };
            let supported = context::supported(index)
                && !(index == LOCAL_AI
                    && translator
                        .keys
                        .foundry
                        .mode
                        .eq_ignore_ascii_case("OpenVINO"));
            let enabled = supported && ui.get_context_enabled();
            let custom = if supported {
                ui.get_custom_prompt().trim().to_owned()
            } else {
                String::new()
            };
            let pass = context::Pass {
                enabled,
                key: document::context::scope(&base, &custom, enabled, format),
                custom,
                from,
                to,
            };
            let legacy_path =
                (!pass.active() && reuse && ui.get_legacy_reuse() && ui.get_has_legacy())
                    .then(|| legacy_path.clone());
            let run = Run {
                translator,
                pass,
                base,
                reuse,
                legacy_service,
                legacy_path,
                concurrency,
                history: history.clone(),
                cancel: cancel.clone(),
                weak: Some(weak.clone()),
            };
            if !files.is_empty() {
                let (options, vision) = {
                    let Ok(f) = settings.lock() else { return };
                    let selected = if files
                        .iter()
                        .any(|p| p.extension().is_some_and(|v| v.eq_ignore_ascii_case("pdf")))
                    {
                        match vision::take(&ui, &f) {
                            Ok(c) => c,
                            Err(e) => {
                                ui.set_status(e.into());
                                return;
                            }
                        }
                    } else {
                        None
                    };
                    (f.settings().clone(), selected)
                };
                batch::start(&ui, files, run, service, options, vision, mode);
                return;
            }
            let pass = &run.pass;
            let (job_id, completed) = {
                let mut journal = history.lock().unwrap();
                if retry {
                    if let Some(id) = journal.active {
                        let metadata = origin.lock().unwrap();
                        let filtered = metadata.as_ref().map(|o| o.protected.context(&source));
                        let compatible = journal.store().guide_matches(
                            id,
                            &pass.key,
                            filtered.as_deref().unwrap_or(&source),
                        );
                        if !matches!(
                            (compatible, pass.active()),
                            (Ok(Some(true)), true) | (Ok(None), false)
                        ) {
                            ui.set_status(
                                "文档上下文、提示或引擎配置已变化，请恢复原设置或重新开始翻译。"
                                    .into(),
                            );
                            return;
                        }
                    }
                    match journal.resume(&service, &source, format) {
                        Ok(done) => (journal.active.unwrap(), done),
                        Err(e) => {
                            ui.set_status(e.into());
                            return;
                        }
                    }
                } else {
                    let file = path.lock().unwrap();
                    let metadata = origin.lock().unwrap();
                    match journal.store().begin_with_origin(
                        &source,
                        format,
                        file.as_deref(),
                        &ui.get_imported_pages(),
                        &service,
                        metadata.as_ref(),
                    ) {
                        Ok(id) => {
                            journal.active = Some(id);
                            ui.set_translation("".into());
                            ui.set_retryable(false);
                            (id, document::Completed::for_import(metadata.as_ref()))
                        }
                        Err(e) => {
                            ui.set_status(format!("创建任务失败：{e}").into());
                            return;
                        }
                    }
                }
            };
            ui.set_pending_action(0);
            let history = history.clone();
            ui.set_busy(true);
            ui.set_status("正在分析段落…".into());
            cancel.store(false, Ordering::Release);
            let cancel = cancel.clone();
            let weak = weak.clone();
            std::thread::spawn(move || {
                let Outcome {
                    report,
                    save_error,
                    hits,
                    legacy_summary,
                    guide,
                } = run.translate(job_id, &source, format, completed);
                let _ = weak.upgrade_in_event_loop(move |ui| {
                    ui.set_busy(false);
                    if cancel.load(Ordering::Acquire) {
                        ui.set_retryable(true);
                        ui.set_status("已取消，可续译未完成的片段。".into());
                    } else if let Ok(result) = report {
                        ui.set_retryable(result.progress.failed > 0);
                        let status = if let Some(error) = result.first_error {
                            format!(
                                "{} 个片段失败，已保留原文。首个错误：{}",
                                result.progress.failed, error
                            )
                        } else {
                            format!(
                                "完成 · {} 个不重复片段，可导出 TXT、Markdown、双语 HTML 或 PDF",
                                result.progress.total
                            )
                        };
                        let count = hits.into_inner();
                        let status = if count > 0 {
                            format!("{status} · 复用 {count} 个片段")
                        } else {
                            status
                        };
                        ui.set_translation(result.text.into());
                        let note = if guide.failed > 0 {
                            format!(
                                " · {} 次上下文分析未成功，已使用可用信息继续翻译",
                                guide.failed
                            )
                        } else {
                            String::new()
                        };
                        ui.set_status((status + &legacy_summary + &note).into());
                    } else if let Err(error) = report {
                        ui.set_retryable(true);
                        ui.set_status(format!("翻译中断，可从已保存片段续译。{error}").into());
                    }
                    history.lock().unwrap().refresh(&ui);
                    if let Some(error) = save_error {
                        ui.set_retryable(true);
                        ui.set_status(
                            format!("部分翻译进度未保存，请导出当前译文。{error}").into(),
                        );
                    }
                });
            });
        }
    });
    window.on_cancel({
        let cancel = cancel.clone();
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
                ui.invoke_flush_pages();
                ui.set_model_confirm(false);
                ui.set_vision_consent(false);
                ui.invoke_stop_download();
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
            let Some(file) = choose(&ui, true).into_iter().next() else {
                return;
            };
            if path.lock().unwrap().as_ref().is_some_and(|p| {
                p == &file || matches!((p.canonicalize(),file.canonicalize()),(Ok(a),Ok(b)) if a==b)
            }) {
                ui.set_status("请另存为新文件，避免覆盖原文。".into());
                return;
            }
            let mode = pdf_mode(&ui);
            if file
                .extension()
                .is_some_and(|s| s.eq_ignore_ascii_case("pdf"))
            {
                if let Ok(mut settings) = settings.lock() {
                    if Mode::parse(&settings.settings().document_output_mode) != mode {
                        let previous = std::mem::replace(
                            &mut settings.settings_mut().document_output_mode,
                            mode.setting().to_owned(),
                        );
                        if let Err(e) = settings.save() {
                            settings.settings_mut().document_output_mode = previous;
                            ui.set_status(format!("保存 PDF 设置失败：{e}").into());
                            return;
                        }
                    }
                }
            }
            let source = ui.get_source().to_string();
            let translation = ui.get_translation().to_string();
            let layout = if ui.get_keep_layout() {
                path.lock()
                    .unwrap()
                    .clone()
                    .zip(origin.lock().unwrap().clone())
            } else {
                None
            };
            ui.set_busy(true);
            ui.set_status("正在导出…".into());
            cancel.store(false, Ordering::Release);
            let cancel = cancel.clone();
            let weak = weak.clone();
            let history = history.clone();
            std::thread::spawn(move || {
                let result = std::panic::catch_unwind(|| {
                    worker::render::save(
                        &file,
                        &source,
                        &translation,
                        mode,
                        &cancel,
                        layout.as_ref().map(|(p, o)| (p.as_path(), o)),
                        true,
                    )
                })
                .unwrap_or_else(|_| Err("无法生成文档".into()));
                let _ = weak.upgrade_in_event_loop(move |ui| {
                    ui.set_busy(false);
                    ui.set_status(
                        match result {
                            Ok((second, reflowed)) => {
                                let mut history = history.lock().unwrap();
                                if let Some(id) = history.active {
                                    if let Err(e) = history.store().exported(id, &file) {
                                        ui.set_status(
                                            format!("已导出，但任务记录更新失败：{e}").into(),
                                        );
                                        return;
                                    }
                                    history.refresh(&ui);
                                }
                                let saved = match second {
                                    Some(path) => {
                                        format!("已导出 {} 和 {}", file.display(), path.display())
                                    }
                                    None => format!("已导出到 {}", file.display()),
                                };
                                if reflowed.is_empty() {
                                    saved
                                } else {
                                    format!("译文重新排版的原页码 {reflowed:?} · {saved}")
                                }
                            }
                            Err(e) => format!("导出未完成：{e}"),
                        }
                        .into(),
                    );
                });
            });
        }
    });
    Ok(window)
}

#[cfg(test)]
mod tests;

fn pdf_mode(ui: &DocumentWindow) -> Mode {
    match ui.get_pdf_mode() {
        1 => Mode::Bilingual,
        2 => Mode::Both,
        _ => Mode::Monolingual,
    }
}

struct Run {
    translator: Translator,
    pass: context::Pass,
    base: String,
    reuse: bool,
    legacy_service: String,
    legacy_path: Option<PathBuf>,
    concurrency: i32,
    history: Arc<Mutex<history::History>>,
    cancel: Arc<AtomicBool>,
    weak: Option<slint::Weak<DocumentWindow>>,
}
struct Outcome {
    report: Result<worker::translation::Translation, String>,
    save_error: Option<String>,
    hits: std::sync::atomic::AtomicUsize,
    legacy_summary: String,
    guide: document::context::Guide,
}
impl Run {
    fn translate(
        &self,
        job_id: i64,
        source: &str,
        format: Format,
        completed: document::Completed,
    ) -> Outcome {
        let Self {
            translator,
            pass,
            legacy_path,
            history,
            cancel,
            weak,
            ..
        } = self;
        let (from, to) = (pass.from, pass.to);
        let reuse = self.reuse;
        let base = self.base.clone();
        let legacy_service = self.legacy_service.clone();
        let concurrency = self.concurrency;
        let mut last = std::time::Instant::now();
        let mut save_error = None;
        let mut initial = true;
        let hits = std::sync::atomic::AtomicUsize::new(0);
        let legacy = legacy::Legacy::new(legacy_path.as_deref(), legacy_service, from, to);
        let mut guide = document::context::Guide::default();
        let mut scope = reuse.then_some(base);
        if pass.active() {
            let filtered = completed.protected.context(source);
            let source = filtered.as_ref();
            let prior = history
                .lock()
                .unwrap()
                .store()
                .guide(job_id, &pass.key, source, reuse)
                .ok()
                .flatten()
                .and_then(|s| serde_json::from_str(&s).ok());
            let fresh = prior.is_none();
            guide = match prior.map(Ok).unwrap_or_else(|| {
                pass.prepare(
                    source,
                    format,
                    concurrency as usize,
                    cancel,
                    translator,
                    weak.as_ref(),
                )
            }) {
                Ok(value) => value,
                Err(e) => {
                    return Outcome {
                        report: Err(e),
                        save_error,
                        hits,
                        legacy_summary: legacy.summary(),
                        guide,
                    };
                }
            };
            let data = if fresh && cancel.load(Ordering::Acquire) {
                "null".to_owned()
            } else {
                serde_json::to_string(&guide).unwrap()
            };
            scope = reuse.then(|| document::context::scope(&pass.key, &data, pass.enabled, format));
            if let Err(e) = history.lock().unwrap().store().save_guide(
                job_id,
                &pass.key,
                source,
                &data,
                reuse && guide.failed == 0 && !cancel.load(Ordering::Acquire),
            ) {
                save_error = Some(e.to_string());
            }
        }
        let mut completed = completed;
        completed.disable_retry = translator
            .keys
            .registry
            .plugins
            .get(&translator.selected_engine)
            .is_some_and(|p| !p.retry);
        let report = worker::translation::translate(
            source,
            format,
            cancel,
            concurrency as usize,
            completed,
            |part| {
                if let Some(scope) = scope.as_deref() {
                    let cached = history
                        .lock()
                        .unwrap()
                        .store()
                        .lookup(scope, part)
                        .map_err(|e| format!("读取缓存失败：{e}"))?;
                    if let Some(text) = cached {
                        hits.fetch_add(1, Ordering::Relaxed);
                        return Ok(text);
                    }
                }
                if let Some(text) = legacy.lookup(part) {
                    return Ok(text);
                }
                if guide.preserves(part) {
                    return Ok(part.to_owned());
                }
                let request = pass.translate(&guide, part);
                translator
                    .translate_span(request, &|| cancel.load(Ordering::Acquire))
                    .map(|r| r.text)
                    .map_err(|e| e.to_string())
            },
            |state, span| {
                let saved = if initial {
                    initial = false;
                    history
                        .lock()
                        .unwrap()
                        .store()
                        .set_total(job_id, state.total)
                } else if let Some((part, translation)) = span {
                    history.lock().unwrap().store().save_scoped_span(
                        job_id,
                        part,
                        translation,
                        scope.as_deref().filter(|_| !legacy.contains(part)),
                    )
                } else {
                    Ok(())
                };
                if let Err(e) = saved {
                    save_error.get_or_insert(e.to_string());
                }
                if cancel.load(Ordering::Acquire) {
                    return;
                }
                if state.done != 0 && last.elapsed().as_millis() < 100 {
                    return;
                }
                last = std::time::Instant::now();
                let Some(weak) = weak else {
                    println!(
                        "Progress: {}/{} ({} failed)",
                        state.done, state.total, state.failed
                    );
                    return;
                };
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
        let legacy_summary = legacy.summary();
        drop(legacy);

        Outcome {
            report,
            save_error,
            hits,
            legacy_summary,
            guide,
        }
    }
}
