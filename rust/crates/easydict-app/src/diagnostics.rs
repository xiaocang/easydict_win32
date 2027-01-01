//! Per-slot timings only. Neither provider payloads nor errors enter the report.
use super::{AppWindow, TimingRow, clipboard};
use easydict_http::timing::Event;
use slint::{ComponentHandle, VecModel};
use std::{
    cell::RefCell,
    collections::BTreeMap,
    fmt::Write,
    rc::Rc,
    sync::{
        Arc, Mutex,
        atomic::{AtomicU32, Ordering},
    },
    time::Instant,
};

#[derive(Clone, Copy, PartialEq, Eq)]
pub enum Stage {
    Routing,
    Preparation,
    Memory,
    Queue,
    Cache,
    Provider,
    Headers,
    Output,
    Streaming,
    Store,
    Publish,
    Dictionary,
}
impl Stage {
    fn label(self) -> &'static str {
        match self {
            Self::Routing => "语言路由",
            Self::Preparation => "准备查询",
            Self::Memory => "内存缓存",
            Self::Queue => "等待执行",
            Self::Cache => "读取缓存",
            Self::Provider => "准备请求或本地推理",
            Self::Headers => "等待响应头",
            Self::Output => "读取响应至首次输出",
            Self::Streaming => "流式输出",
            Self::Store => "保存缓存",
            Self::Publish => "返回界面",
            Self::Dictionary => "本地词典查询",
        }
    }
}
struct State {
    stages: Vec<(Stage, Instant)>,
    end: Option<(Instant, bool)>,
}
#[derive(Clone)]
pub struct Trace(Arc<Mutex<State>>);
impl Trace {
    pub fn start(stage: Stage) -> Self {
        Self(Arc::new(Mutex::new(State {
            stages: vec![(stage, Instant::now())],
            end: None,
        })))
    }
    pub fn mark(&self, stage: Stage) {
        if let Ok(mut state) = self.0.lock()
            && state.end.is_none()
            && state.stages.last().is_none_or(|s| s.0 != stage)
        {
            state.stages.push((stage, Instant::now()));
        }
    }
    pub fn http(&self, event: Event) {
        self.mark(match event {
            Event::Sending => Stage::Headers,
            Event::Headers => Stage::Output,
        });
    }
    pub fn finish(&self, success: bool) -> std::time::Duration {
        let mut state = self.0.lock().unwrap_or_else(|e| e.into_inner());
        let start = state.stages[0].1;
        let end = state.end.get_or_insert_with(|| (Instant::now(), success)).0;
        end.duration_since(start)
    }
}

impl State {
    fn snapshot(&self, now: Instant) -> (String, Vec<TimingRow>, String) {
        let (end, status) = match self.end {
            Some((end, true)) => (end, "已完成"),
            Some((end, false)) => (end, "失败"),
            None => (now, "进行中"),
        };
        let start = self.stages[0].1;
        let total = end.duration_since(start).as_secs_f64() * 1000.;
        let summary = format!("{status} · 总耗时 {total:.1} ms");
        let mut text = format!("{summary}\r\n阶段 · 开始时间 / 耗时\r\n");
        let mut rows = Vec::with_capacity(self.stages.len());
        for (i, &(stage, at)) in self.stages.iter().enumerate() {
            let next = self.stages.get(i + 1);
            let running = next.is_none() && self.end.is_none();
            let offset = at.duration_since(start).as_secs_f64() * 1000.;
            let duration = next.map_or(end, |s| s.1).duration_since(at).as_secs_f64() * 1000.;
            let label = stage.label();
            let numbers = format!("{offset:.1} / {duration:.1} ms");
            let _ = write!(
                text,
                "{label}  {numbers}{}\r\n",
                if running { "（进行中）" } else { "" }
            );
            rows.push(TimingRow {
                label: label.into(),
                numbers: numbers.into(),
                running,
                offset: (offset / total.max(0.001)) as f32,
                span: (duration / total.max(0.001)) as f32,
            });
        }
        (summary, rows, text)
    }
}

#[derive(Clone, Default)]
pub struct Queries(Rc<RefCell<BTreeMap<i32, Trace>>>);
impl Queries {
    pub fn track(&self, row: i32, trace: &Trace) {
        self.0.borrow_mut().insert(row, trace.clone());
    }
    pub fn clear(&self, ui: &AppWindow) {
        self.0.borrow_mut().clear();
        ui.set_timing_open(false);
        ui.set_timing_report(Default::default());
        ui.set_timing_rows(Default::default());
    }
    pub fn install(&self, ui: &AppWindow, sequence: Arc<AtomicU32>) {
        let weak = ui.as_weak();
        let queries = self.clone();
        ui.on_refresh_timing(move |slot| {
            let Some(ui) = weak.upgrade() else { return };
            let traces = queries.0.borrow();
            let Some(trace) = traces.get(&slot) else {
                ui.set_timing_open(false);
                return;
            };
            let Ok(state) = trace.0.lock() else { return };
            let (summary, rows, text) = state.snapshot(Instant::now());
            let running = state.end.is_none();
            drop(state);
            ui.set_timing_live(running);
            ui.set_timing_summary(summary.into());
            ui.set_timing_report(text.into());
            ui.set_timing_rows(Rc::new(VecModel::from(rows)).into());
        });
        let weak = ui.as_weak();
        ui.on_copy_timing(move || {
            let Some(ui) = weak.upgrade() else { return };
            let ok = clipboard::write_text(ui.get_timing_report().as_str()).is_ok();
            if ok {
                sequence.store(clipboard::sequence_number(), Ordering::Relaxed);
            }
            ui.set_timing_feedback(if ok { "已复制" } else { "复制失败" }.into());
        });
    }
}

#[cfg(test)]
pub fn verify(ui: &AppWindow) {
    let queries = Queries::default();
    queries.install(ui, Arc::new(AtomicU32::new(0)));
    let pending = Trace::start(Stage::Queue);
    queries.track(1, &pending);
    let failed = Trace::start(Stage::Dictionary);
    queries.track(0, &failed);
    failed.finish(false);
    ui.invoke_inspect_timing(0, "confidential".into());
    assert!(ui.get_timing_open() && !ui.get_timing_live());
    assert!(ui.get_timing_report().contains("失败"));
    assert!(!ui.get_timing_report().contains("confidential"));
    ui.invoke_inspect_timing(1, "service".into());
    assert!(ui.get_timing_live());
    let replacement = Trace::start(Stage::Memory);
    queries.track(1, &replacement);
    pending.finish(false);
    replacement.finish(true);
    ui.invoke_refresh_timing(1);
    assert!(!ui.get_timing_live());
    assert!(ui.get_timing_report().contains("内存缓存"));
    assert!(!ui.get_timing_report().contains("失败"));
    queries.clear(ui);
    ui.invoke_inspect_timing(1, "service".into());
    assert!(!ui.get_timing_open() && ui.get_timing_report().is_empty());
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::time::Duration;
    #[test]
    fn live_waterfall_freezes_and_separates_retried_requests() {
        let t = Instant::now();
        let at = |ms| t + Duration::from_millis(ms);
        let mut state = State {
            stages: vec![
                (Stage::Routing, t),
                (Stage::Headers, at(25)),
                (Stage::Output, at(75)),
            ],
            end: None,
        };
        let (_, rows, report) = state.snapshot(at(100));
        assert_eq!((rows[1].offset, rows[1].span), (0.25, 0.5));
        assert!(rows[2].running && report.contains("进行中"));
        state.end = Some((at(100), false));
        assert_eq!(state.snapshot(at(200)).2, state.snapshot(at(900)).2);
        assert!(state.snapshot(at(900)).2.contains("失败"));
        let trace = Trace::start(Stage::Provider);
        for _ in 0..2 {
            trace.http(Event::Sending);
            trace.http(Event::Headers);
        }
        trace.mark(Stage::Streaming);
        trace.mark(Stage::Streaming);
        trace.finish(true);
        trace.finish(false);
        trace.mark(Stage::Store);
        let (summary, rows, _) = trace.0.lock().unwrap().snapshot(Instant::now());
        assert_eq!(rows.len(), 6);
        assert!(summary.contains("已完成"));
    }
}
