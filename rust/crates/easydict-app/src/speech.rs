//! Share one speech worker across manual playback, automatic playback and settings.
use super::*;
use easydict_core::AppSettings;
use slint::Model;
use std::sync::OnceLock;

#[derive(Default, Clone)]
pub(super) struct Speech {
    engine: Arc<OnceLock<Result<tts::SpeechEngine, String>>>,
    options: Arc<Mutex<(String, f64)>>,
    latest: Arc<AtomicUsize>,
    preview: Arc<AtomicUsize>,
    recording: Arc<AtomicUsize>,
}
impl Speech {
    fn engine(&self) -> Result<&tts::SpeechEngine, String> {
        self.engine
            .get_or_init(|| tts::SpeechEngine::new().map_err(|e| e.to_string()))
            .as_ref()
            .map_err(Clone::clone)
    }
    pub fn configure(&self, s: &AppSettings) {
        *self.options.lock().unwrap() = (s.selected_tts_voice_id.clone(), s.tts_speed);
    }
    pub fn stop(&self) {
        self.latest.fetch_add(1, Ordering::SeqCst);
        if let Some(Ok(engine)) = self.engine.get() {
            engine.stop()
        }
    }
    pub fn stop_recording(&self, ui: &AppWindow) {
        let ticket = self.recording.swap(0, Ordering::SeqCst);
        if ticket != 0 && self.latest.load(Ordering::SeqCst) == ticket {
            self.stop()
        }
        ui.set_recording_row(-1);
        ui.set_recording_index(-1);
    }

    pub fn recording(&self, ui: &AppWindow, row: i32, index: i32, load: tts::RecordingLoader) {
        let engine = match self.engine() {
            Ok(v) => v,
            Err(e) => return ui.set_status_text(format!("词典发音失败：{e}").into()),
        };
        let ticket = self.latest.fetch_add(1, Ordering::SeqCst) + 1;
        self.recording.store(ticket, Ordering::SeqCst);
        ui.set_recording_row(row);
        ui.set_recording_index(index);
        let weak = ui.as_weak();
        let speech = self.clone();
        engine.recording(
            load,
            Box::new(move |result| {
                let _ = weak.upgrade_in_event_loop(move |ui| {
                    if speech
                        .recording
                        .compare_exchange(ticket, 0, Ordering::SeqCst, Ordering::SeqCst)
                        .is_err()
                    {
                        return;
                    }
                    ui.set_recording_row(-1);
                    ui.set_recording_index(-1);
                    if let Err(e) = result
                        && speech.latest.load(Ordering::SeqCst) == ticket
                    {
                        ui.set_status_text(format!("词典发音失败：{e}").into());
                    }
                });
            }),
        );
    }

    pub fn play(&self, ui: &AppWindow, text: &str, language: Language) {
        if text.trim().is_empty() {
            return;
        }
        let ticket = self.latest.fetch_add(1, Ordering::SeqCst) + 1;
        let (id, speed) = self.options.lock().unwrap().clone();
        let weak = ui.as_weak();
        let latest = self.latest.clone();
        match self.engine() {
            Ok(engine) => engine.speak(
                text.into(),
                language.bcp47().into(),
                id,
                speed,
                Box::new(move |result| {
                    if let Err(e) = result {
                        let _ = weak.upgrade_in_event_loop(move |ui| {
                            if latest.load(Ordering::SeqCst) == ticket {
                                ui.set_status_text(format!("朗读失败：{e}").into());
                            }
                        });
                    }
                }),
            ),
            Err(e) => ui.set_status_text(format!("朗读失败：{e}").into()),
        }
    }
    pub fn install(&self, ui: &SettingsWindow) {
        let weak = ui.as_weak();
        let speech = self.clone();
        ui.on_refresh_voices(move || {
            let Some(ui) = weak.upgrade() else { return };
            if ui.get_voice_loading() {
                return;
            }
            ui.set_speech_error("".into());
            let engine = match speech.engine() {
                Ok(v) => v,
                Err(e) => return ui.set_speech_error(e.into()),
            };
            ui.set_voice_loading(true);
            let weak = weak.clone();
            engine.refresh(Box::new(move |result| {
                let _ = weak.upgrade_in_event_loop(move |ui| {
                    ui.set_voice_loading(false);
                    match result {
                        Ok(voices) => show(&ui, voices, &selected(&ui)),
                        Err(e) => ui.set_speech_error(e.into()),
                    }
                });
            }));
        });
        let weak = ui.as_weak();
        let speech = self.clone();
        ui.on_stop_preview(move || {
            if let Some(ui) = weak.upgrade() {
                if ui.get_previewing()
                    && speech.preview.load(Ordering::SeqCst) == speech.latest.load(Ordering::SeqCst)
                {
                    speech.stop()
                }
                ui.set_previewing(false);
            }
        });
        let weak = ui.as_weak();
        let speech = self.clone();
        ui.on_preview_voice(move || {
            let Some(ui) = weak.upgrade() else { return };
            if ui.get_previewing() {
                return ui.invoke_stop_preview();
            }
            let engine = match speech.engine() {
                Ok(v) => v,
                Err(e) => return ui.set_speech_error(e.into()),
            };
            let ticket = speech.latest.fetch_add(1, Ordering::SeqCst) + 1;
            speech.preview.store(ticket, Ordering::SeqCst);
            ui.set_previewing(true);
            ui.set_speech_error("".into());
            let weak = weak.clone();
            let speech = speech.clone();
            engine.speak(
                "This is a text-to-speech preview.".into(),
                "en-US".into(),
                selected(&ui),
                speed(&ui),
                Box::new(move |result| {
                    let _ = weak.upgrade_in_event_loop(move |ui| {
                        if speech.preview.load(Ordering::SeqCst) == ticket {
                            ui.set_previewing(false);
                            if speech.latest.load(Ordering::SeqCst) == ticket {
                                if let Err(e) = result {
                                    ui.set_speech_error(e.into())
                                }
                            }
                        }
                    });
                }),
            );
        });
    }
}
fn selected(ui: &SettingsWindow) -> String {
    ui.get_voice_ids()
        .row_data(ui.get_voice_index().max(0) as usize)
        .unwrap_or_default()
        .to_string()
}
fn speed(ui: &SettingsWindow) -> f64 {
    (ui.get_speed_index().clamp(0, 5) + 1) as f64 * 0.5
}
fn show(ui: &SettingsWindow, mut voices: Vec<tts::Voice>, id: &str) {
    voices.sort_by(|a, b| (&a.language, &a.name).cmp(&(&b.language, &b.name)));
    let mut labels = vec![slint::SharedString::from("自动选择声音")];
    let mut ids = vec![slint::SharedString::default()];
    for v in voices {
        labels.push(
            format!(
                "{} - {}{}",
                v.name,
                v.language,
                if v.sapi { " [SAPI]" } else { "" }
            )
            .into(),
        );
        ids.push(v.id.into());
    }
    let index = ids
        .iter()
        .position(|v| v.as_str() == id)
        .unwrap_or_else(|| {
            labels.push(format!("已保存 · {id}").into());
            ids.push(id.into());
            ids.len() - 1
        });
    ui.set_voice_labels(slint::ModelRc::new(slint::VecModel::from(labels)));
    ui.set_voice_ids(slint::ModelRc::new(slint::VecModel::from(ids)));
    ui.set_voice_index(index as i32);
}
pub(super) fn populate(ui: &SettingsWindow, s: &AppSettings) {
    ui.set_speed_index((s.tts_speed.clamp(0.5, 3.) * 2.).round() as i32 - 1);
    show(ui, vec![], &s.selected_tts_voice_id);
    ui.invoke_refresh_voices();
}
pub(super) fn save(ui: &SettingsWindow, s: &mut AppSettings) {
    s.selected_tts_voice_id = selected(ui);
    s.tts_speed = speed(ui);
}
#[cfg(test)]
pub(super) fn verify(ui: &SettingsWindow) {
    let mut s = AppSettings::default();
    s.tts_speed = 2.5;
    s.selected_tts_voice_id = "saved".into();
    populate(ui, &s);
    assert_eq!(selected(ui), "saved");
    show(
        ui,
        vec![tts::Voice {
            id: "saved".into(),
            name: "Test".into(),
            language: "en-US".into(),
            sapi: true,
        }],
        &selected(ui),
    );
    save(ui, &mut s);
    assert_eq!(s.selected_tts_voice_id, "saved");
    assert_eq!(s.tts_speed, 2.5);
    ui.set_voice_index(0);
    ui.set_speed_index(0);
    save(ui, &mut s);
    assert_eq!(s.tts_speed, 0.5);
    assert_eq!(s.selected_tts_voice_id, "");
}
