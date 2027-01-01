//! WinUI's adaptive pause is shared by shortcut and automatic selection.
//! Store process names and counts only. No clipboard contents are retained.
use super::*;
use std::{
    collections::HashMap,
    sync::{LazyLock, Mutex},
};

const WINDOW: Duration = Duration::from_secs(5 * 60);
const THRESHOLD: u8 = 2;
static STATS: LazyLock<Mutex<Stats>> = LazyLock::new(Default::default);
#[derive(Default)]
struct Stats(HashMap<String, (u8, Instant)>);
impl Stats {
    fn paused(&self, app: &ForegroundApp, now: Instant) -> bool {
        !app.exempt()
            && self
                .0
                .get(&app.normalized_name)
                .is_some_and(|&(count, last)| {
                    count >= THRESHOLD && now.saturating_duration_since(last) < WINDOW
                })
    }
    fn record(&mut self, app: &ForegroundApp, outcome: Outcome, now: Instant) {
        if app.exempt() {
            return;
        }
        match outcome {
            Outcome::Text => {
                self.0.remove(&app.normalized_name);
            }
            Outcome::NonText => {
                let entry = self
                    .0
                    .entry(app.normalized_name.clone())
                    .or_insert((0, now));
                entry.0 = entry.0.saturating_add(1);
                entry.1 = now;
            }
            Outcome::Timeout => (),
        }
    }
}
#[derive(Copy, Clone)]
pub(super) enum Outcome {
    Text,
    NonText,
    Timeout,
}
impl ForegroundApp {
    fn exempt(&self) -> bool {
        self.normalized_name.is_empty()
            || is_electron_process_name(&self.raw_name)
            || TERMINAL_PROCESS_NAMES.contains(&self.normalized_name.as_str())
    }
    pub(super) fn paused(&self) -> bool {
        STATS
            .lock()
            .is_ok_and(|stats| stats.paused(self, Instant::now()))
    }
    pub(super) fn record(&self, outcome: Outcome) {
        if let Ok(mut stats) = STATS.lock() {
            stats.record(self, outcome, Instant::now());
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    fn app(name: &str) -> ForegroundApp {
        ForegroundApp {
            normalized_name: normalize_process_name(name),
            raw_name: name.into(),
            process_id: 42,
        }
    }
    #[test]
    fn pause_is_per_normalized_app_and_only_confirmed_non_text_counts() {
        let mut stats = Stats::default();
        let first = app("Canvas-1.2");
        let next = app("canvas-2.0");
        let now = Instant::now();
        for _ in 0..3 {
            stats.record(&first, Outcome::Timeout, now)
        }
        stats.record(&first, Outcome::NonText, now);
        stats.record(&first, Outcome::Timeout, now);
        assert!(!stats.paused(&first, now));
        stats.record(&next, Outcome::NonText, now);
        assert!(stats.paused(&first, now));
        assert!(!stats.paused(&app("other"), now));
        assert!(stats.paused(&next, now + WINDOW - Duration::from_millis(1)));
        assert!(!stats.paused(&next, now + WINDOW));
        stats.record(&first, Outcome::Text, now);
        assert!(!stats.paused(&next, now));
        stats.record(&first, Outcome::NonText, now);
        assert!(!stats.paused(&first, now));
    }
    #[test]
    fn exempt_apps_do_not_accumulate_failures() {
        let mut stats = Stats::default();
        for name in ["", "Code", "MobaXterm_Personal_26.2", "cmd", "slack"] {
            let target = app(name);
            for _ in 0..3 {
                stats.record(&target, Outcome::NonText, Instant::now());
            }
            assert!(!stats.paused(&target, Instant::now()));
        }
        assert!(stats.0.is_empty());
    }
}
