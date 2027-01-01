use super::*;
use easydict_core::AppSettings;
use ocr::hover::{self as native, Position, popup::Popup};
use slint::ComponentHandle;
use std::{
    cell::RefCell,
    rc::Rc,
    sync::mpsc,
    time::{Duration, Instant},
};

const KEYS: [&str; 4] = ["Ctrl", "Shift", "Alt", "None"];

pub fn load(window: &SettingsWindow, s: &AppSettings) {
    window.set_mouse_enabled(s.mouse_selection_translate);
    window.set_mouse_delay(s.mouse_selection_pop_delay_ms.clamp(0, 600));
    window.set_mouse_excluded(s.mouse_selection_excluded_apps.join(", ").into());
    window.set_mouse_copy_apps(s.mouse_selection_copy_allowed_apps.join(", ").into());
    window.set_hover_enabled(s.hover_word_lookup_enabled);
    window.set_hover_delay(s.hover_word_lookup_delay_ms.clamp(10, 600));
    window.set_hover_key(
        KEYS.iter()
            .position(|&k| k == s.hover_word_lookup_modifier)
            .unwrap_or(0) as i32,
    );
    window.set_hover_ocr(s.hover_word_lookup_use_ocr_fallback);
    let mut labels = vec![slint::SharedString::from("自动")];
    labels.extend((0..accounts::count()).map(|n| slint::SharedString::from(engine_name(n))));
    let index = if s.hover_word_lookup_service_id.is_empty() {
        0
    } else if let Some(n) = engine_index_for_service(&s.hover_word_lookup_service_id) {
        n as i32 + 1
    } else {
        labels.push("原服务（暂未支持）".into());
        labels.len() as i32 - 1
    };
    window.set_hover_services(Rc::new(slint::VecModel::from(labels)).into());
    window.set_hover_service(index);
}
pub fn save(window: &SettingsWindow, s: &mut AppSettings) {
    let apps = |v: &str| {
        v.split([',', '，', ';', '；'])
            .map(str::trim)
            .filter(|s| !s.is_empty())
            .map(str::to_owned)
            .collect()
    };
    s.mouse_selection_translate = window.get_mouse_enabled();
    s.mouse_selection_pop_delay_ms = window.get_mouse_delay().clamp(0, 600);
    s.mouse_selection_excluded_apps = apps(&window.get_mouse_excluded());
    s.mouse_selection_copy_allowed_apps = apps(&window.get_mouse_copy_apps());
    s.hover_word_lookup_enabled = window.get_hover_enabled();
    s.hover_word_lookup_delay_ms = window.get_hover_delay().clamp(10, 600);
    s.hover_word_lookup_modifier = KEYS
        .get(window.get_hover_key() as usize)
        .unwrap_or(&"Ctrl")
        .to_string();
    s.hover_word_lookup_use_ocr_fallback = window.get_hover_ocr();
    match window.get_hover_service() {
        0 => s.hover_word_lookup_service_id.clear(),
        n if (1..=accounts::count() as i32).contains(&n) => {
            s.hover_word_lookup_service_id = engine_id((n - 1) as u8).into()
        }
        _ => {}
    }
}

fn engines(s: &AppSettings) -> Vec<u8> {
    if !s.hover_word_lookup_service_id.trim().is_empty() {
        return engine_index_for_service(s.hover_word_lookup_service_id.trim())
            .filter(|&id| s.enable_international_services || !international_only(id))
            .into_iter()
            .collect();
    }
    let mut out = vec![];
    for id in s
        .mini_window_enabled_services
        .iter()
        .chain(&s.main_window_enabled_services)
    {
        if let Some(i) = engine_index_for_service(id) {
            if (s.enable_international_services || !international_only(i)) && !out.contains(&i) {
                out.push(i);
            }
        }
    }
    out.sort_by_key(|&i| match i {
        0 => 0,
        GOOGLE_DICT => 1,
        _ => 2,
    });
    out
}
fn target(word: &str, first: Language, second: Language) -> Language {
    languages::direction(word, first, second).1
}

enum Update {
    Found(String),
    Ready(String, String, String, String),
}
struct Session {
    anchor: Position,
    since: Instant,
    started: Option<Instant>,
    inbox: Option<mpsc::Receiver<Update>>,
    cancelled: Arc<AtomicBool>,
    popup: Option<Popup>,
}
impl Drop for Session {
    fn drop(&mut self) {
        self.cancelled.store(true, Ordering::Release);
    }
}
impl Session {
    fn new(anchor: Position, now: Instant) -> Self {
        Self {
            anchor,
            since: now,
            started: None,
            inbox: None,
            cancelled: Default::default(),
            popup: None,
        }
    }
    fn contains(&self, p: Position) -> bool {
        let tolerance = if self.started.is_none() {
            3
        } else if self.popup.is_some() {
            8
        } else if self.inbox.is_some() {
            16
        } else {
            24
        };
        self.anchor.near(p, tolerance) || self.popup.as_ref().is_some_and(|w| w.contains(p))
    }
    fn ready(&self, now: Instant, delay: Duration) -> bool {
        self.started.is_none() && now.duration_since(self.since) >= delay
    }
    fn poll(&mut self, now: Instant) {
        let Some(rx) = &self.inbox else { return };
        if self
            .started
            .is_some_and(|t| now.duration_since(t) > Duration::from_secs(6))
        {
            self.cancelled.store(true, Ordering::Release);
            self.inbox = None;
            self.popup = None;
            return;
        }
        match rx.try_recv() {
            Ok(Update::Found(word)) => {
                self.popup = Popup::show(self.anchor, &word, "", "正在查询…", "Easydict")
            }
            Ok(Update::Ready(word, readings, body, name)) => {
                self.inbox = None;
                self.popup = Popup::show(self.anchor, &word, &readings, &body, &name);
            }
            Err(mpsc::TryRecvError::Disconnected) => {
                self.inbox = None;
                self.popup = None;
            }
            _ => {}
        }
    }
}

pub fn install(
    ui: &AppWindow,
    providers: Providers,
    settings: Arc<Mutex<SettingsFile>>,
    selecting: Arc<AtomicBool>,
) {
    let weak = ui.as_weak();
    let timer = RefCell::new(slint::Timer::default());
    let queue = requests::Requests::default();
    ui.on_reload_hover(move || {
        // Drop the timer closure (and pending preview) on every settings change.
        *timer.borrow_mut() = slint::Timer::default();
        let Ok(file) = settings.lock() else { return };
        let s = file.settings();
        if !s.hover_word_lookup_enabled {
            return;
        }
        let delay = Duration::from_millis(s.hover_word_lookup_delay_ms.clamp(10, 600) as u64);
        let modifier = s.hover_word_lookup_modifier.clone();
        let tag = s.ocr_language.clone();
        let fallback = s.hover_word_lookup_use_ocr_fallback;
        let ids = engines(s);

        let weak = weak.clone();
        let providers = providers.clone();
        let settings = settings.clone();
        let selecting = selecting.clone();
        let queue = queue.clone();
        let cache = Arc::new(TranslationCache::in_memory(128, 3600));
        let mut trigger = native::Trigger::default();
        let mut current: Option<Session> = None;
        timer.borrow().start(
            slint::TimerMode::Repeated,
            Duration::from_millis(50),
            move || {
                let Some(ui) = weak.upgrade() else { return };
                if let Some(word) = current
                    .as_ref()
                    .and_then(|s| s.popup.as_ref())
                    .and_then(Popup::take_open)
                {
                    if let Some(state) = current.as_mut() {
                        state.cancelled.store(true, Ordering::Release);
                        state.inbox = None;
                        state.popup = None;
                    }
                    if !ui.get_ocr_active() {
                        ui.invoke_open_profile(1, word.into());
                    }
                    return;
                }
                let p = trigger
                    .pointer(&modifier)
                    .filter(|_| !ui.get_ocr_active() && !selecting.load(Ordering::Acquire));
                let Some(p) = p else {
                    current = None;
                    return;
                };
                let now = Instant::now();
                if !current.as_ref().is_some_and(|state| state.contains(p)) {
                    current = Some(Session::new(p, now));
                }
                let state = current.as_mut().unwrap();
                state.poll(now);
                if !state.ready(now, delay) {
                    return;
                }
                state.started = Some(now);

                if !p.external() {
                    return;
                }
                let Ok(file) = settings.lock() else { return };
                let first = Language::from_code(&file.settings().first_language);
                let second = Language::from_code(&file.settings().second_language);
                let (tx, rx) = mpsc::channel();
                state.inbox = Some(rx);
                let cancel = state.cancelled.clone();
                let tag = tag.clone();
                let providers = providers.clone();
                let ids = ids.clone();
                let registry = accounts::current();
                let cache = cache.clone();
                queue.submit(move || {
                    let active = || {
                        !cancel.load(Ordering::Acquire) && now.elapsed() < Duration::from_secs(6)
                    };
                    if !active() {
                        return;
                    }

                    let Some(word) = native::lookup(p, fallback, &tag) else {
                        return;
                    };
                    if !active() || tx.send(Update::Found(word.clone())).is_err() {
                        return;
                    }

                    let to = target(&word, first, second);
                    for index in ids {
                        if !active() {
                            return;
                        }
                        if !engine_supports_language(index, to) {
                            continue;
                        }
                        let translator = providers.snapshot(index);
                        if !Arc::ptr_eq(&translator.keys.registry, &registry) {
                            return;
                        }
                        let key = translator.lookup_key("auto", to.code(), &word);
                        let result = if let Some(hit) = cache.get(&key) {
                            hit
                        } else {
                            let request = TranslationRequest::new(&word, "auto", to.code());
                            let Ok(result) = translator.run(request, |_| {}, &|| !active()) else {
                                continue;
                            };
                            if result.text.trim().is_empty() {
                                continue;
                            }
                            if !active() {
                                return;
                            }
                            let _ = cache.put(key, result.clone());
                            result
                        };
                        let (readings, body) = if let Some(entry) = result.dictionary {
                            (entry.phonetics(2), entry.body(&result.text, true))
                        } else {
                            (String::new(), result.text)
                        };
                        let _ = tx.send(Update::Ready(word, readings, body, engine_name(index)));
                        return;
                    }
                    let _ = tx.send(Update::Ready(
                        word,
                        String::new(),
                        "暂无释义，请检查取词服务设置".into(),
                        "Easydict".into(),
                    ));
                });
            },
        );
    });
    ui.invoke_reload_hover();
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn dwell_miss_and_cancel() {
        let now = Instant::now();
        let mut session = Session::new(Position(-30, 20), now);
        let delay = Duration::from_millis(350);
        assert!(!session.ready(now + delay - Duration::from_millis(1), delay));
        assert!(session.ready(now + delay, delay));
        assert!(session.contains(Position(-27, 20)));
        assert!(!session.contains(Position(-26, 20)));
        session.started = Some(now);
        session.inbox = Some(mpsc::channel().1);
        assert!(!session.contains(Position(-10, 20)));
        session.poll(now);
        assert!(session.contains(Position(-10, 20)));
        assert!(!session.ready(now + delay, delay));
        let token = session.cancelled.clone();
        drop(session);
        assert!(token.load(Ordering::Acquire));
    }
    #[test]
    fn timeout_disconnects_late_callbacks() {
        let now = Instant::now();
        let mut state = Session::new(Position(30, 40), now);
        let (send, rx) = mpsc::channel();
        state.started = Some(now);
        state.inbox = Some(rx);
        state.poll(now + Duration::from_secs(7));
        assert!(state.cancelled.load(Ordering::Acquire));
        assert!(send.send(Update::Found("late".into())).is_err());
    }
    #[test]
    fn chooses_dictionary_and_opposite_language() {
        use Language::*;
        let mut s = AppSettings::default();
        assert!(!s.hover_word_lookup_enabled);
        s.mini_window_enabled_services = vec!["ollama".into(), "google".into()];
        assert_eq!(engines(&s), [0, 10, 1]);
        s.mini_window_enabled_services.push("google_web".into());
        assert_eq!(engines(&s), [0, GOOGLE_DICT, 10, 1]);
        s.enable_international_services = false;
        assert_eq!(engines(&s), [0, 10]);
        s.hover_word_lookup_service_id = "google_web".into();
        assert!(engines(&s).is_empty());
        s.hover_word_lookup_service_id = "ollama".into();
        assert_eq!(engines(&s), [10]);
        s.hover_word_lookup_service_id = "mdx::only-local".into();
        assert!(engines(&s).is_empty());
        assert_eq!(
            target("hello", English, SimplifiedChinese),
            SimplifiedChinese
        );
        assert_eq!(
            target("你好", SimplifiedChinese, SimplifiedChinese),
            English
        );
        assert_eq!(target("Haus", German, SimplifiedChinese), SimplifiedChinese);
        assert_eq!(target("Привіт", Ukrainian, English), English);
        assert_eq!(target("こんにちは", Japanese, English), English);
    }
}
