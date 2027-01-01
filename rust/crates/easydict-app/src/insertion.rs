//! Explicit paste into the window that launched translation.
use super::*;
use selection::InsertionTarget;
use std::{cell::Cell, rc::Rc, time::Duration};

pub(super) fn answer(ui: &AppWindow, answers: &saved::Current, row: i32) -> Option<String> {
    let answers = answers.lock().ok()?;
    let entry = answers.get(&row)?;
    // Corrected text only, never append explanations or dictionary details.
    (saved::visible(ui, row, entry)
        && !entry.translation.trim().is_empty()
        && !entry.translation.contains('\0'))
    .then(|| entry.translation.clone())
}

fn feedback(ui: &AppWindow, row: i32, result: Result<(), &'static str>, timer: &slint::Timer) {
    ui.set_inserting(false);
    ui.set_insert_failed(result.is_err());
    ui.set_inserted_row(row);
    ui.set_status_text(result.err().unwrap_or("已向来源窗口发送粘贴").into());
    let weak = ui.as_weak();
    timer.start(
        slint::TimerMode::SingleShot,
        Duration::from_millis(1500),
        move || {
            if let Some(ui) = weak.upgrade() {
                ui.set_inserted_row(-2);
            }
        },
    );
}

pub(super) fn install(
    ui: &AppWindow,
    answers: Arc<saved::Current>,
    sequence: Arc<AtomicU32>,
    busy: Arc<AtomicBool>,
) {
    let target = Rc::new(Cell::new(None));
    let weak = ui.as_weak();
    let capture = target.clone();
    ui.on_capture_return(move || {
        if let Some(ui) = weak.upgrade() {
            capture.set(InsertionTarget::foreground());
            ui.set_can_insert(capture.get().is_some());
            ui.set_inserted_row(-2);
        }
    });
    let timer = Rc::new(slint::Timer::default());
    let weak = ui.as_weak();
    ui.on_insert_result(move |row| {
        let Some(ui) = weak.upgrade() else { return };
        if !ui.get_can_insert()
            || ui.get_inserting()
            || ui.get_ocr_active()
            || ui.global::<Saved>().get_opened()
        {
            return;
        }
        let Some(dest) = target.get().filter(|t| t.alive()) else {
            ui.set_can_insert(false);
            ui.set_status_text("来源窗口已关闭".into());
            return;
        };
        let Some(text) = answer(&ui, &answers, row) else {
            return;
        };
        if !main_handle(&ui).is_some_and(tray::is_foreground) || busy.load(Ordering::Acquire) {
            return feedback(&ui, row, Err("窗口未激活或正在取词，请重试"), &timer);
        }
        ui.set_inserting(true);
        let Ok(()) = clipboard::write_text(&text) else {
            return feedback(&ui, row, Err("无法写入剪贴板"), &timer);
        };
        // Closing the clipboard can publish additional synthesized formats.
        // Take the stamp after close and verify it still represents our text.
        let stamp = clipboard::sequence_number();
        if stamp == 0
            || clipboard::read_text().ok().flatten().as_deref() != Some(text.as_str())
            || clipboard::sequence_number() != stamp
        {
            return feedback(&ui, row, Err("无法确认剪贴板内容，已取消回填"), &timer);
        }
        sequence.store(stamp, Ordering::Relaxed);
        if !main_handle(&ui).is_some_and(tray::is_foreground) || !dest.activate() {
            return feedback(&ui, row, Err("无法切回来源窗口，译文已复制"), &timer);
        }
        let weak = weak.clone();
        let target = target.clone();
        let answers = answers.clone();
        let timer = timer.clone();
        slint::Timer::single_shot(Duration::from_millis(100), move || {
            let Some(ui) = weak.upgrade() else { return };
            if !ui.get_can_insert()
                || target.get() != Some(dest)
                || ui.get_ocr_active()
                || answer(&ui, &answers, row) != Some(text)
            {
                ui.set_inserting(false);
                return;
            }
            feedback(&ui, row, dest.paste(stamp), &timer);
        });
    });
}
