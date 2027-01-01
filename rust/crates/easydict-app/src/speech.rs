//! Initialize SAPI on demand without waiting for the COM apartment on the UI thread.
use super::*;
use std::sync::OnceLock;

#[derive(Default, Clone)]
pub(super) struct Speech {
    engine: Arc<OnceLock<Result<tts::SpeechEngine, tts::SpeechError>>>,
    latest: Arc<AtomicUsize>,
}

impl Speech {
    pub fn stop(&self) {
        self.latest.fetch_add(1, Ordering::SeqCst);
        if let Some(Ok(engine)) = self.engine.get() {
            engine.stop()
        }
    }
    pub fn play(&self, ui: &AppWindow, text: &str, language: Language) {
        let ticket = self.latest.fetch_add(1, Ordering::SeqCst) + 1;
        let tag = language.bcp47();
        if let Some(Ok(engine)) = self.engine.get() {
            if let Err(error) = engine.speak(text, tag) {
                ui.set_status_text(format!("朗读失败：{error}").into());
            }
            return;
        }
        let pending = self.clone();
        let weak = ui.as_weak();
        let text = text.to_owned();
        std::thread::spawn(move || {
            let _ = pending.engine.get_or_init(tts::SpeechEngine::new);
            let _ = weak.upgrade_in_event_loop(move |ui| {
                if pending.latest.load(Ordering::SeqCst) != ticket {
                    return;
                }
                let result = match pending.engine.get().unwrap() {
                    Ok(engine) => engine.speak(&text, tag).map_err(|e| e.to_string()),
                    Err(error) => Err(error.to_string()),
                };
                if let Err(error) = result {
                    ui.set_status_text(format!("朗读失败：{error}").into());
                }
            });
        });
    }
}
