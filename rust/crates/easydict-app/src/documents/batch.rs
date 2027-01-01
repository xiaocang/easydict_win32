use super::*;
use sha2::{Digest, Sha256};
use slint::Model;
use std::{cell::RefCell, io::Read, path::Path};

pub(super) fn install(window: &DocumentWindow) -> Rc<RefCell<Vec<PathBuf>>> {
    let files = Rc::new(RefCell::new(Vec::new()));
    window.on_remove_file({
        let files = files.clone();
        let weak = window.as_weak();
        move |index| {
            let Some(ui) = weak.upgrade() else { return };
            if ui.get_busy() {
                return;
            }
            let mut files = files.borrow_mut();
            if index < 0 {
                files.clear()
            } else if (index as usize) < files.len() {
                files.remove(index as usize);
            }
            refresh(&ui, &files);
        }
    });
    window.on_choose_folder({
        let weak = window.as_weak();
        move || {
            let Some(ui) = weak.upgrade() else { return };
            let Some(owner) = owner(&ui) else { return };
            match easydict_windows::files::choose_folder(owner) {
                Ok(Some(path)) => ui.set_folder(path.to_string_lossy().as_ref().into()),
                Err(e) => ui.set_status(e.into()),
                Ok(None) => (),
            }
        }
    });
    files
}

pub(super) fn refresh(ui: &DocumentWindow, files: &[PathBuf]) {
    let labels: Vec<slint::SharedString> = files
        .iter()
        .map(|p| {
            p.file_name()
                .unwrap_or_default()
                .to_string_lossy()
                .as_ref()
                .into()
        })
        .collect();
    ui.set_queue(slint::ModelRc::new(slint::VecModel::from(labels)));
    ui.set_pending_action(0);
    ui.set_status(if files.is_empty(){"已返回单文档编辑。"}else{"开始后将逐份向所选引擎发送文字并自动导出 PDF。同名文件会保留，开启复用可跳过已导出的任务。"}.into());
}

struct Batch {
    run: Run,
    service: String,
    options: easydict_core::AppSettings,
    vision: Option<vision::Client>,
    mode: Mode,
    folder: PathBuf,
    pages: String,
    layout: bool,
}

pub(super) fn start(
    ui: &DocumentWindow,
    files: Vec<PathBuf>,
    run: Run,
    service: String,
    options: easydict_core::AppSettings,
    vision: Option<vision::Client>,
    mode: Mode,
) {
    let folder = PathBuf::from(ui.get_folder().trim());
    if !folder.is_absolute() {
        ui.set_status("请填写输出文件夹的完整路径。".into());
        return;
    }
    refresh(ui, &files);
    let mut batch = Batch {
        run,
        service,
        options,
        vision,
        mode,
        folder,
        pages: ui.get_pages().trim().to_owned(),
        layout: ui.get_batch_layout(),
    };
    batch.run.cancel.store(false, Ordering::Release);
    ui.set_busy(true);
    ui.set_status("正在准备批量翻译…".into());
    std::thread::spawn(move || {
        let summary = if batch.folder.is_dir() {
            batch.process(files)
        } else {
            "输出文件夹不存在或无法访问。".to_owned()
        };
        let Run {
            weak: Some(weak),
            history,
            ..
        } = batch.run
        else {
            return;
        };
        let _ = weak.upgrade_in_event_loop(move |ui| {
            ui.set_busy(false);
            history.lock().unwrap().refresh(&ui);
            ui.set_status(summary.into());
        });
    });
}

fn sibling(path: &Path) -> PathBuf {
    let mut stem = path.file_stem().unwrap_or_default().to_owned();
    stem.push("-bilingual.pdf");
    path.with_file_name(stem)
}

impl Batch {
    fn cancelled(&self) -> bool {
        self.run.cancel.load(Ordering::Acquire)
    }
    fn row(&self, i: usize, label: String) {
        let Some(weak) = &self.run.weak else { return };
        let _ = weak.upgrade_in_event_loop(move |ui| ui.get_queue().set_row_data(i, label.into()));
    }
    fn process(&mut self, files: Vec<PathBuf>) -> String {
        let (mut done, mut skipped, mut failed) = (0, 0, 0);
        for (i, path) in files.iter().enumerate() {
            if self.cancelled() {
                break;
            }
            let name = path.file_name().unwrap_or_default().to_string_lossy();
            self.row(i, format!("处理中 · {name}"));
            let result = std::panic::catch_unwind(std::panic::AssertUnwindSafe(|| self.one(path)))
                .unwrap_or_else(|_| Err("无法处理此文档".into()));
            let status = match result {
                Ok((true, out)) => {
                    skipped += 1;
                    format!(
                        "已跳过 · {name} → {}",
                        out.file_name().unwrap_or_default().to_string_lossy()
                    )
                }
                Ok((false, out)) => {
                    done += 1;
                    format!(
                        "完成 · {name} → {}",
                        out.file_name().unwrap_or_default().to_string_lossy()
                    )
                }
                Err(_) if self.cancelled() => {
                    self.row(i, format!("已取消 · {name}"));
                    break;
                }
                Err(e) => {
                    failed += 1;
                    format!("失败 · {name} · {e}")
                }
            };
            self.row(i, status);
        }
        let state = if self.cancelled() {
            "已取消"
        } else {
            "批量处理结束"
        };
        let warning = if self
            .vision
            .as_ref()
            .is_some_and(|v| v.failed.load(Ordering::Relaxed))
        {
            "视觉分析失败，已改用规则。"
        } else {
            ""
        };
        format!(
            "{warning}{state} · 完成 {done} · 跳过 {skipped} · 失败 {failed} · 未处理 {}。退出批量后可恢复已记录的任务。",
            files.len() - done - skipped - failed
        )
    }

    // A PDF selection never affects TXT or Markdown, including their cache keys.
    fn pages_for(&self, path: &Path) -> &str {
        if path
            .extension()
            .is_some_and(|ext| ext.eq_ignore_ascii_case("pdf"))
        {
            &self.pages
        } else {
            ""
        }
    }

    fn digest(&self, path: &Path) -> Result<Vec<u8>, String> {
        let mut hash = Sha256::new();
        let options = &self.options;
        hash.update(
            serde_json::to_vec(&(
                "batch-v2",
                (
                    &options.layout_detection_mode,
                    options.enable_tatr_table_structure,
                    &options.formula_font_pattern,
                    &options.formula_char_pattern,
                    self.vision.as_ref().map(|v| v.target()),
                ),
                path,
                &self.folder,
                self.pages_for(path),
                self.layout,
                self.mode.setting(),
                &self.run.base,
                &self.run.pass.custom,
                self.run.pass.enabled,
                self.run.legacy_path.is_some(),
                options.ocr_engine,
                &options.ocr_language,
                &options.pp_ocr_v6_model_id,
                options.pp_ocr_v6_allow_fallback,
            ))
            .map_err(|e| e.to_string())?,
        );
        let mut input = std::fs::File::open(path).map_err(|e| e.to_string())?;
        let mut buf = vec![0; 65536];
        while !self.cancelled() {
            let n = input.read(&mut buf).map_err(|e| e.to_string())?;
            if n == 0 {
                return Ok(hash.finalize().to_vec());
            }
            hash.update(&buf[..n]);
        }
        Err("已取消".into())
    }

    fn destination(&self, path: &Path) -> Result<PathBuf, String> {
        let stem = path.file_stem().ok_or("无效文件名")?.to_string_lossy();
        for n in 1..=10000 {
            if self.cancelled() {
                return Err("已取消".into());
            }
            let suffix = if n == 1 {
                String::new()
            } else {
                format!("-{n}")
            };
            let out = self.folder.join(format!("{stem}_translated{suffix}.pdf"));
            if !out.try_exists().map_err(|e| e.to_string())?
                && (self.mode != Mode::Both
                    || !sibling(&out).try_exists().map_err(|e| e.to_string())?)
            {
                return Ok(out);
            }
        }
        Err("同名文件太多，请更换目录".into())
    }

    fn one(&mut self, path: &Path) -> Result<(bool, PathBuf), String> {
        let digest = self.run.reuse.then(|| self.digest(path)).transpose()?;
        if let Some(key) = &digest {
            let previous = self
                .run
                .history
                .lock()
                .unwrap()
                .store()
                .batch_output(key)
                .map_err(|e| e.to_string())?;
            if let Some(out) = previous
                .filter(|p| p.is_file() && (self.mode != Mode::Both || sibling(p).is_file()))
            {
                return Ok((true, out));
            }
        }
        let out = self.destination(path)?;
        let pages = self.pages_for(path).to_owned();
        let document::Imported {
            text,
            format,
            origin,
        } = worker::import_with_vision(
            path,
            &pages,
            &self.options,
            self.vision.as_ref(),
            &self.run.cancel,
            |_| {},
        )?;
        if self.cancelled() {
            return Err("已取消".into());
        }
        let format = if format == Format::Markdown {
            format
        } else {
            Format::Text
        };
        let run = &mut self.run;
        run.pass.key =
            document::context::scope(&run.base, &run.pass.custom, run.pass.enabled, format);
        let id = run
            .history
            .lock()
            .unwrap()
            .store()
            .begin_with_origin(
                &text,
                format,
                Some(path),
                &pages,
                &self.service,
                origin.as_ref(),
            )
            .map_err(|e| e.to_string())?;
        let outcome = run.translate(
            id,
            &text,
            format,
            document::Completed::for_import(origin.as_ref()),
        );
        if let Some(e) = outcome.save_error {
            return Err(e);
        }
        let report = outcome.report?;
        if report.progress.failed > 0 {
            return Err(report
                .first_error
                .unwrap_or_else(|| "部分片段翻译失败".into()));
        }
        let layout = origin.as_ref().filter(|_| self.layout).map(|o| (path, o));
        worker::render::save(
            &out,
            &text,
            &report.text,
            self.mode,
            &run.cancel,
            layout,
            false,
        )?;
        let mut history = run.history.lock().unwrap();
        let store = history.store();
        let saved = if let Some(key) = digest.filter(|_| {
            outcome.guide.failed == 0
                && !self
                    .vision
                    .as_ref()
                    .is_some_and(|v| v.failed.load(Ordering::Relaxed))
        }) {
            store.record_batch(id, &key, &out)
        } else {
            store.exported(id, &out)
        };
        saved.map_err(|e| format!("已导出 {}，记录失败：{e}", out.display()))?;
        Ok((false, out))
    }
}
