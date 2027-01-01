use super::*;
use document::jobs::{Job, Store};

/// Keep transient and durable journals separate. Merely opening the window
/// never writes document text or creates a database on disk.
pub(super) struct History {
    session: Store,
    disk: Option<Store>,
    file: PathBuf,
    persistent: bool,
    ids: Vec<i64>,
    pub active: Option<i64>,
}

type Shared = Arc<Mutex<History>>;

impl History {
    pub fn session(file: PathBuf) -> Result<Self, String> {
        Ok(Self {
            session: Store::session().map_err(|e| e.to_string())?,
            disk: None,
            file,
            persistent: false,
            ids: vec![],
            active: None,
        })
    }
    pub fn store(&mut self) -> &mut Store {
        if self.persistent {
            self.disk.as_mut().unwrap()
        } else {
            &mut self.session
        }
    }

    fn switch(&mut self, disk: bool) -> Result<(), String> {
        if disk && self.disk.is_none() {
            if let Some(parent) = self.file.parent() {
                std::fs::create_dir_all(parent).map_err(|e| e.to_string())?;
            }
            self.disk = Some(Store::open(&self.file).map_err(|e| e.to_string())?);
        }
        self.persistent = disk;
        self.active = None;
        Ok(())
    }

    pub fn refresh(&mut self, ui: &DocumentWindow) {
        ui.set_pending_action(0);
        self.ids.clear();
        let mut labels = Vec::<slint::SharedString>::new();
        match self.store().list() {
            Ok(rows) => {
                for row in rows {
                    self.ids.push(row.id);
                    let state = match row.total {
                        Some(total) if total == row.saved => "完成".to_owned(),
                        Some(total) => format!("待续译 {}/{total}", row.saved),
                        None => "未完成".into(),
                    };
                    labels.push(
                        format!(
                            "{} UTC · {} · {} · {state}",
                            row.updated, row.filename, row.service
                        )
                        .into(),
                    );
                }
            }
            Err(e) => ui.set_status(format!("读取任务列表失败：{e}").into()),
        }
        let selected = self
            .ids
            .iter()
            .position(|id| Some(*id) == self.active)
            .unwrap_or_default();
        ui.set_has_jobs(!labels.is_empty());
        if labels.is_empty() {
            labels.push("暂无任务".into());
        }
        ui.set_job_labels(Rc::new(slint::VecModel::from(labels)).into());
        ui.set_job_index(selected as i32);
    }

    pub fn resume(
        &mut self,
        service: &str,
        source: &str,
        format: Format,
    ) -> Result<document::Completed, String> {
        let id = self.active.ok_or("请先恢复一个任务")?;
        let job = self.store().load(id).map_err(|e| e.to_string())?;
        if job.service != service || job.source != source || job.format != format {
            return Err(format!(
                "原文、格式或翻译设置不匹配。该任务使用 {}",
                job.service
            ));
        }
        Ok(job.completed)
    }
}

fn restore(
    ui: &DocumentWindow,
    job: Job,
    path: &Mutex<Option<PathBuf>>,
    origin: &Mutex<Option<document::pdf::Origin>>,
) {
    let (draft, remaining) = job.completed.preview(&job.source, job.format);
    ui.set_markdown(job.format == Format::Markdown);
    ui.set_imported_pages(job.pages.as_str().into());
    if job.origin.is_some() {
        ui.set_pages(job.pages.into());
    }
    ui.set_filename(
        job.path
            .as_ref()
            .map(|p| p.display().to_string())
            .unwrap_or_else(|| "粘贴文本".into())
            .into(),
    );
    *path.lock().unwrap() = job.path;
    ui.set_has_layout(job.origin.is_some());
    ui.set_keep_layout(job.origin.is_some());
    *origin.lock().unwrap() = job.origin;
    ui.set_source(job.source.into());
    ui.set_translation(draft.into());
    ui.set_retryable(remaining > 0);
    let output = job
        .output
        .map(|p| format!(" · 上次导出 {}", p.display()))
        .unwrap_or_default();
    ui.set_status(format!("已恢复 · {} · 剩余 {remaining} 个片段{output}", job.service).into());
}

pub(super) fn install(
    window: &DocumentWindow,
    file: PathBuf,
    path: Arc<Mutex<Option<PathBuf>>>,
    origin: Arc<Mutex<Option<document::pdf::Origin>>>,
) -> Result<Shared, slint::PlatformError> {
    let history = Arc::new(Mutex::new(
        History::session(file).map_err(slint::PlatformError::Other)?,
    ));
    history.lock().unwrap().refresh(window);
    window.on_switch_store({
        let history = history.clone();
        let weak = window.as_weak();
        move |disk| {
            let Some(ui) = weak.upgrade() else {
                return;
            };
            if ui.get_busy() {
                return;
            }
            let mut history = history.lock().unwrap();
            if let Err(e) = history.switch(disk) {
                ui.set_persistent(history.persistent);
                ui.set_status(format!("无法打开本机任务：{e}").into());
                return;
            }
            ui.set_persistent(disk);
            ui.set_retryable(false);
            ui.set_status(
                if disk {
                    "之后的任务会将原文、译文和文件路径明文保存到本机，保留最近 50 条。"
                } else {
                    "新任务仅保留在当前会话，本机已有的记录不变。"
                }
                .into(),
            );
            history.refresh(&ui);
        }
    });
    window.on_job_action({
        let history = history.clone();
        let weak = window.as_weak();
        move |delete| {
            let Some(ui) = weak.upgrade() else {
                return;
            };
            if ui.get_busy() {
                return;
            }
            let mut history = history.lock().unwrap();
            let Some(&id) = history.ids.get(ui.get_job_index() as usize) else {
                return;
            };
            let action = if delete { 2 } else { 1 };
            if ui.get_pending_action() != action && (delete || !ui.get_source().is_empty()) {
                ui.set_pending_action(action);
                ui.set_status(
                    if delete {
                        "再次点击确认删除任务。原始文件和已导出的文件不会删除。"
                    } else {
                        "恢复将替换窗口中的内容。请先导出需要保留的译文，再次点击确认恢复。"
                    }
                    .into(),
                );
                return;
            }
            ui.set_pending_action(0);
            if delete {
                match history.store().remove(id) {
                    Ok(()) => {
                        if history.active == Some(id) {
                            history.active = None;
                            ui.set_retryable(false);
                        }
                        ui.set_status("已删除任务".into());
                        history.refresh(&ui);
                    }
                    Err(e) => ui.set_status(format!("删除失败：{e}").into()),
                }
            } else {
                match history.store().load(id) {
                    Ok(job) => {
                        history.active = Some(id);
                        drop(history);
                        restore(&ui, job, &path, &origin);
                    }
                    Err(e) => ui.set_status(format!("恢复失败：{e}").into()),
                }
            }
        }
    });
    Ok(history)
}
