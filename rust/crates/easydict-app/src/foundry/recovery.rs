//! Offer an explicit, cancellable retry only for the CLI-managed local model.
use super::{Config, Runtime, Target, catalog};
use crate::{AppWindow, LOCAL_AI, ProviderKeys};
use easydict_core::ProviderError;
use slint::{ComponentHandle, Model};
use std::{
    cell::RefCell,
    rc::Rc,
    sync::{
        Arc, Mutex,
        atomic::{AtomicBool, Ordering},
    },
};

const DOCS: &str =
    "https://learn.microsoft.com/en-us/azure/foundry-local/how-to/how-to-use-foundry-local-cli";

fn managed(config: &Config) -> bool {
    config.endpoint.is_empty()
        && (config.mode.eq_ignore_ascii_case("Auto")
            || config.mode.eq_ignore_ascii_case("FoundryLocal"))
}

pub(crate) fn offer(
    ui: &AppWindow,
    row: i32,
    config: &Config,
    error: &ProviderError,
) -> &'static str {
    if !managed(config)
        || !matches!(
            error,
            ProviderError::FoundryMissing(_) | ProviderError::FoundryUnavailable(_)
        )
    {
        return "请检查 Windows 本地 AI 的模型和服务设置";
    }
    let missing = matches!(error, ProviderError::FoundryMissing(_));
    ui.set_recovery_missing(missing);
    ui.set_recovery_model(config.model.as_str().into());
    ui.set_recovery_row(row);
    if missing {
        "未找到 Foundry Local，可查看安装指南"
    } else {
        "本地模型尚未就绪，可启动后重试"
    }
}

fn ready(
    config: &Config,
    stop: &AtomicBool,
    progress: impl Fn(&'static str),
) -> Result<(), &'static str> {
    let runtime = Runtime::find()?;
    let address = runtime.prepare(&config.model, stop, &progress)?;
    let ids = catalog(&address, &config.model, true, stop, progress)?;
    let model = easydict_openai::foundry::resolve(&ids, &config.model)
        .ok_or("服务已启动，但尚未列出所选模型。请检查 Windows 本地 AI 设置。")?
        .to_owned();
    // Publish the actual port and device-specific model ID before retrying.
    let mut current = config
        .resolved
        .lock()
        .map_err(|_| "读取 Foundry 服务状态失败")?;
    if stop.load(Ordering::Acquire) {
        return Err("已取消");
    }
    *current = Some(Target { address, model });
    Ok(())
}

fn visible(ui: &AppWindow, row: i32) -> bool {
    if row == -1 {
        return ui.get_results().row_count() == 0
            && !ui.get_working()
            && !ui.get_result_text().is_empty();
    }
    row >= 0
        && ui
            .get_results()
            .row_data(row as usize)
            .is_some_and(|r| r.engine == i32::from(LOCAL_AI) && !r.busy && !r.success)
}

fn retry(ui: &AppWindow, row: i32) {
    if row == ui.get_recovery_row() && visible(ui, row) && !ui.get_ocr_active() {
        ui.invoke_query_service(LOCAL_AI.into(), row, ui.get_screenshot_query());
    }
}

pub(crate) fn install(ui: &AppWindow, keys: Arc<Mutex<ProviderKeys>>) {
    let active = Rc::new(RefCell::new(None::<Arc<AtomicBool>>));
    let weak = ui.as_weak();
    ui.on_foundry_docs(move || {
        if let Some(ui) = weak.upgrade()
            && !easydict_windows::activation::open_web_url(DOCS)
        {
            ui.set_recovery_message(format!("无法打开浏览器，请访问 {DOCS}").into());
        }
    });
    let weak = ui.as_weak();
    let pending = active.clone();
    ui.on_reset_recovery(move || {
        if let Some(stop) = pending.borrow_mut().take() {
            stop.store(true, Ordering::Release);
        }
        if let Some(ui) = weak.upgrade() {
            ui.set_recovery_row(-2);
            ui.set_recovery_busy(false);
            ui.set_recovery_missing(false);
            ui.set_recovery_model(Default::default());
            ui.set_recovery_message(Default::default());
        }
    });
    let weak = ui.as_weak();
    ui.on_recover_foundry(move || {
        let Some(ui) = weak.upgrade() else { return };
        if let Some(stop) = active.borrow_mut().take() {
            stop.store(true, Ordering::Release);
        }
        if ui.get_recovery_busy() {
            ui.set_recovery_busy(false);
            ui.set_recovery_message("已取消准备，已加载的模型会保留。".into());
            return;
        }
        let row = ui.get_recovery_row();
        if !visible(&ui, row) || ui.get_ocr_active() {
            return;
        }
        if ui.get_recovery_missing() {
            return retry(&ui, row);
        }
        let Ok(config) = keys.lock().map(|k| k.foundry.clone()) else {
            return;
        };
        if !managed(&config) || config.model != ui.get_recovery_model().as_str() {
            ui.invoke_reset_recovery();
            ui.set_status_text("本地 AI 设置已变化，请重新翻译".into());
            return;
        }
        let stop = Arc::new(AtomicBool::new(false));
        active.replace(Some(stop.clone()));
        ui.set_recovery_busy(true);
        ui.set_recovery_message("正在检查 Foundry Local…".into());
        let source = ui.get_source_text().to_string();
        let weak = weak.clone();
        std::thread::spawn(move || {
            let result = ready(&config, &stop, |stage| {
                let flag = stop.clone();
                let _ = weak.upgrade_in_event_loop(move |ui| {
                    if !flag.load(Ordering::Acquire) {
                        ui.set_recovery_message(stage.into());
                    }
                });
            });
            let _ = weak.upgrade_in_event_loop(move |ui| {
                if stop.load(Ordering::Acquire) {
                    return;
                }
                ui.set_recovery_busy(false);
                if source != ui.get_source_text().as_str() || ui.get_recovery_row() != row {
                    ui.invoke_reset_recovery();
                    return;
                }
                match result {
                    Ok(()) => {
                        ui.set_recovery_message("模型已就绪".into());
                        retry(&ui, row);
                    }
                    Err(error) => ui.set_recovery_message(error.into()),
                }
            });
        });
    });
}

#[cfg(test)]
pub(crate) fn verify() {
    use crate::ServiceRow;
    use std::cell::Cell;
    let ui = AppWindow::new().unwrap();
    let mut config = Config {
        mode: "FoundryLocal".into(),
        model: "fixture".into(),
        ..Default::default()
    };
    let keys = Arc::new(Mutex::new(ProviderKeys {
        foundry: config.clone(),
        ..Default::default()
    }));
    install(&ui, keys.clone());
    let count = Rc::new(Cell::new(0));
    let seen = count.clone();
    let weak = ui.as_weak();
    ui.on_query_service(move |engine, row, ocr| {
        assert_eq!(engine, i32::from(LOCAL_AI));
        assert_eq!(row, if seen.get() == 0 { -1 } else { 1 });
        assert!(ocr);
        let ui = weak.unwrap();
        assert!(ui.get_grammar_mode());
        ui.invoke_reset_recovery();
        seen.set(seen.get() + 1);
    });
    let missing = ProviderError::FoundryMissing("missing".into());
    let unavailable = ProviderError::FoundryUnavailable("offline".into());
    ui.set_screenshot_query(true);
    ui.set_grammar_mode(true);
    ui.set_result_text("offline".into());
    offer(&ui, -1, &config, &missing);
    assert!(ui.get_recovery_missing());
    ui.invoke_recover_foundry();
    assert_eq!(count.get(), 1);
    assert_eq!(ui.get_recovery_row(), -2);
    ui.set_results(slint::ModelRc::new(slint::VecModel::from(vec![
        ServiceRow {
            success: true,
            answer: "other".into(),
            ..Default::default()
        },
        ServiceRow {
            engine: i32::from(LOCAL_AI),
            answer: "offline".into(),
            ..Default::default()
        },
    ])));
    offer(&ui, 1, &config, &unavailable);
    assert!(!ui.get_recovery_missing());
    retry(&ui, 0);
    assert_eq!(count.get(), 1);
    retry(&ui, 1);
    assert_eq!(count.get(), 2);
    assert_eq!(ui.get_results().row_data(0).unwrap().answer, "other");
    offer(&ui, 1, &config, &unavailable);
    ui.invoke_reset_recovery();
    retry(&ui, 1);
    assert_eq!(count.get(), 2);
    offer(&ui, 1, &config, &unavailable);
    keys.lock().unwrap().foundry.model = "another".into();
    ui.invoke_recover_foundry();
    assert_eq!(ui.get_recovery_row(), -2);
    config.endpoint = "http://localhost:9100".into();
    offer(&ui, 1, &config, &unavailable);
    assert_eq!(ui.get_recovery_row(), -2);
    config.endpoint.clear();
    config.mode = "OpenVINO".into();
    offer(&ui, 1, &config, &missing);
    assert_eq!(ui.get_recovery_row(), -2);
}
