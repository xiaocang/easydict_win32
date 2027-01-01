use super::*;
use easydict_ppocr::{layout, layout_models::Package};

pub(super) fn bind(window: &DocumentWindow) {
    let cancel = Arc::new(AtomicBool::new(false));
    window.on_stop_download({
        let cancel = cancel.clone();
        move || cancel.store(true, Ordering::Release)
    });
    let weak = window.as_weak();
    window.on_manage_model(move |action| {
        let Some(ui) = weak.upgrade() else { return };
        if ui.get_model_working()
            || (action != 0 && ui.get_busy())
            || (action == 2 && !ui.get_model_confirm())
        {
            return;
        }
        ui.set_model_confirm(false);
        let Some(dir) = layout::directory() else {
            ui.set_model_status("未找到本地模型目录".into());
            return;
        };
        let table = ui.get_model_kind() == 1;
        let package = if table {
            Package::Table
        } else {
            Package::Layout
        };
        ui.set_model_working(true);
        ui.set_model_downloading(action == 1);
        ui.set_model_status(
            if action == 2 {
                "正在删除共享文件…"
            } else if table {
                "正在校验 TATR 表格模型…"
            } else {
                "正在校验 DocLayout-YOLO 和运行库…"
            }
            .into(),
        );
        let weak = weak.clone();
        let cancel = cancel.clone();
        cancel.store(false, Ordering::Release);
        std::thread::spawn(move || {
            let outcome = match action {
                1 => package
                    .install(&dir, &cancel, |name, n, total| {
                        let msg = format!(
                            "正在下载 {name}  ·  {:.1} / {:.1} MB",
                            n as f64 / 1e6,
                            total as f64 / 1e6
                        );
                        let _ =
                            weak.upgrade_in_event_loop(move |ui| ui.set_model_status(msg.into()));
                    })
                    .map(|_| true),
                2 => package.remove(&dir).map(|_| false),
                _ => package.inspect(&dir),
            };
            let present = package.present(&dir);
            let ready = matches!(outcome, Ok(true));
            let msg = match outcome {
                Ok(true) if table && !dir.join("doclayout_yolo.onnx").is_file() => {
                    "TATR 已校验，请另行下载版面定位模型。".into()
                }
                Ok(true) if table => "TATR 已校验，与版面定位模型配合使用。".into(),
                Ok(false) if table && action == 2 => "已删除共享 TATR 表格模型。".into(),
                Ok(false) if table => "TATR 约 116 MB，需配合版面定位模型使用。".into(),
                Ok(true) => "DocLayout-YOLO 和运行库已校验，可用于扫描 PDF。".to_string(),
                Ok(false) if action == 2 => "已删除共享版面模型和运行库。".into(),
                Ok(false) if present => "缺少部分文件，下载时将保留已校验的文件。".into(),
                Ok(false) => "未安装 DocLayout-YOLO 和运行库，下载约 148 MB，与原版共用。".into(),
                Err(e) => e,
            };
            let _ = weak.upgrade_in_event_loop(move |ui| {
                ui.set_model_status(msg.into());
                ui.set_model_working(false);
                ui.set_model_downloading(false);
                ui.set_model_present(present);
                ui.set_model_ready(ready);
            });
        });
    });
}
