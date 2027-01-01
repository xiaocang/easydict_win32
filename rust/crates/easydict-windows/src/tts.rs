//! Native SAPI text-to-speech on a dedicated apartment-threaded worker.

use std::sync::Mutex;
use std::sync::mpsc::{self, Receiver, Sender, SyncSender};
use std::thread::{self, JoinHandle};
use std::time::Duration;
use thiserror::Error;
use windows::Win32::Media::Speech::{
    ISpeechObjectToken, ISpeechVoice, SVSFPurgeBeforeSpeak, SVSFlagsAsync, SpVoice,
    SpeechVoiceSpeakFlags,
};
use windows::Win32::System::Com::{
    CLSCTX_ALL, COINIT_APARTMENTTHREADED, CoCreateInstance, CoInitializeEx, CoUninitialize,
};
use windows::core::BSTR;

#[derive(Debug, Error)]
pub enum SpeechError {
    #[error("Windows speech initialization failed: {0}")]
    Initialization(String),
    #[error("Windows speech worker is not running")]
    WorkerStopped,
}

enum SpeechCommand {
    Speak { text: String, language: String },
    Stop,
    Shutdown,
}

struct VoiceInfo {
    token: ISpeechObjectToken,
    language_attribute: String,
}

pub struct SpeechEngine {
    sender: Sender<SpeechCommand>,
    worker: Mutex<Option<JoinHandle<()>>>,
}

impl SpeechEngine {
    pub fn new() -> Result<Self, SpeechError> {
        let (sender, receiver) = mpsc::channel();
        let (ready_sender, ready_receiver) = mpsc::sync_channel(1);
        let worker = thread::Builder::new()
            .name("easydict-tts".into())
            .spawn(move || speech_worker(receiver, ready_sender))
            .map_err(|error| SpeechError::Initialization(error.to_string()))?;
        match ready_receiver.recv_timeout(Duration::from_secs(3)) {
            Ok(Ok(())) => Ok(Self {
                sender,
                worker: Mutex::new(Some(worker)),
            }),
            Ok(Err(error)) => {
                let _ = worker.join();
                Err(error)
            }
            Err(_) => {
                let _ = sender.send(SpeechCommand::Shutdown);
                Err(SpeechError::Initialization(
                    "timed out creating the SAPI voice".into(),
                ))
            }
        }
    }

    /// Schedules asynchronous speech on the SAPI worker, replacing any
    /// previous utterance. `bcp47` is a language tag such as `zh-CN` or `ja-JP`.
    pub fn speak(&self, text: &str, bcp47: &str) -> Result<(), SpeechError> {
        if text.trim().is_empty() {
            return Ok(());
        }
        self.sender
            .send(SpeechCommand::Speak {
                text: text.to_owned(),
                language: bcp47.to_owned(),
            })
            .map_err(|_| SpeechError::WorkerStopped)
    }

    pub fn stop(&self) {
        let _ = self.sender.send(SpeechCommand::Stop);
    }
}

impl Drop for SpeechEngine {
    fn drop(&mut self) {
        let _ = self.sender.send(SpeechCommand::Shutdown);
        if let Ok(mut worker) = self.worker.lock() {
            if let Some(worker) = worker.take() {
                let _ = worker.join();
            }
        }
    }
}

fn speech_worker(receiver: Receiver<SpeechCommand>, ready: SyncSender<Result<(), SpeechError>>) {
    let initialized = unsafe { CoInitializeEx(None, COINIT_APARTMENTTHREADED) };
    if initialized.is_err() {
        let _ = ready.send(Err(SpeechError::Initialization(
            "COM apartment initialization failed".into(),
        )));
        return;
    }
    let (voice, voices) = match unsafe { initialize_speech() } {
        Ok(value) => {
            let _ = ready.send(Ok(()));
            value
        }
        Err(error) => {
            let _ = ready.send(Err(error));
            unsafe {
                CoUninitialize();
            }
            return;
        }
    };
    let mut current_voice: Option<usize> = None;
    while let Ok(command) = receiver.recv() {
        match command {
            SpeechCommand::Speak { text, language } => {
                let selected = select_voice(&voices, &language).unwrap_or(0);
                if current_voice != Some(selected) {
                    unsafe {
                        let _ = voice.putref_Voice(&voices[selected].token);
                    }
                    current_voice = Some(selected);
                }
                unsafe {
                    let _ = voice.SetRate(0);
                    let _ = voice.Speak(
                        &BSTR::from(text),
                        SpeechVoiceSpeakFlags(SVSFlagsAsync.0 | SVSFPurgeBeforeSpeak.0),
                    );
                }
            }
            SpeechCommand::Stop => unsafe {
                let _ = voice.Speak(&BSTR::from(""), SVSFPurgeBeforeSpeak);
            },
            SpeechCommand::Shutdown => {
                unsafe {
                    let _ = voice.Speak(&BSTR::from(""), SVSFPurgeBeforeSpeak);
                }
                break;
            }
        }
    }
    drop(voice);
    drop(voices);
    unsafe {
        CoUninitialize();
    }
}

unsafe fn initialize_speech() -> Result<(ISpeechVoice, Vec<VoiceInfo>), SpeechError> {
    let voice: ISpeechVoice = unsafe { CoCreateInstance(&SpVoice, None, CLSCTX_ALL) }
        .map_err(|error| SpeechError::Initialization(error.to_string()))?;
    let tokens = unsafe { voice.GetVoices(&BSTR::from(""), &BSTR::from("")) }
        .map_err(|error| SpeechError::Initialization(error.to_string()))?;
    let count = unsafe { tokens.Count() }
        .map_err(|error| SpeechError::Initialization(error.to_string()))?;
    let mut voices = Vec::new();
    for index in 0..count {
        let Ok(token) = (unsafe { tokens.Item(index) }) else {
            continue;
        };
        let language_attribute = unsafe { token.GetAttribute(&BSTR::from("Language")) }
            .map(|value| value.to_string())
            .unwrap_or_default();
        voices.push(VoiceInfo {
            token,
            language_attribute,
        });
    }
    if voices.is_empty() {
        return Err(SpeechError::Initialization(
            "no SAPI voices are installed".into(),
        ));
    }
    Ok((voice, voices))
}

fn select_voice(voices: &[VoiceInfo], bcp47: &str) -> Option<usize> {
    voices
        .iter()
        .position(|voice| voice_matches_language(&voice.language_attribute, bcp47))
}

fn voice_matches_language(language_attribute: &str, bcp47: &str) -> bool {
    let tag = bcp47.trim().to_ascii_lowercase();
    let primary = tag.split(['-', '_']).next().unwrap_or_default();
    for lcid_text in language_attribute.split(';') {
        let lcid_text = lcid_text.trim().trim_start_matches("0x");
        let Ok(lcid) = u32::from_str_radix(lcid_text, 16) else {
            continue;
        };
        if primary == "zh" {
            let traditional =
                tag.starts_with("zh-tw") || tag.starts_with("zh-hant") || tag.starts_with("zh-cht");
            let matches = if traditional {
                matches!(lcid, 0x0404 | 0x0c04 | 0x1404)
            } else {
                matches!(lcid, 0x0804 | 0x1004)
            };
            if matches {
                return true;
            }
            continue;
        }
        if let Some(primary_id) = primary_language_id(primary) {
            if lcid & 0x3ff == primary_id {
                return true;
            }
        }
    }
    false
}

fn primary_language_id(primary: &str) -> Option<u32> {
    Some(match primary {
        "ar" => 0x01,
        "bg" => 0x02,
        "cs" => 0x05,
        "da" => 0x06,
        "de" => 0x07,
        "el" => 0x08,
        "en" => 0x09,
        "es" => 0x0a,
        "fi" => 0x0b,
        "fr" => 0x0c,
        "he" => 0x0d,
        "hu" => 0x0e,
        "it" => 0x10,
        "ja" => 0x11,
        "ko" => 0x12,
        "nl" => 0x13,
        "no" | "nb" => 0x14,
        "pl" => 0x15,
        "pt" => 0x16,
        "ro" => 0x18,
        "ru" => 0x19,
        "sk" => 0x1b,
        "sv" => 0x1d,
        "th" => 0x1e,
        "tr" => 0x1f,
        "ur" => 0x20,
        "id" => 0x21,
        "uk" => 0x22,
        "sl" => 0x24,
        "et" => 0x25,
        "lv" => 0x26,
        "lt" => 0x27,
        "fa" => 0x29,
        "vi" => 0x2a,
        "hi" => 0x39,
        "ms" => 0x3e,
        "bn" => 0x45,
        "ta" => 0x49,
        "te" => 0x4a,
        "fil" => 0x64,
        _ => return None,
    })
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn matches_primary_language_ids_and_chinese_sublanguages() {
        assert!(voice_matches_language("409;809", "en-US"));
        assert!(voice_matches_language("411", "ja-JP"));
        assert!(voice_matches_language("0804", "zh-CN"));
        assert!(!voice_matches_language("0404", "zh-CN"));
        assert!(voice_matches_language("0404", "zh-TW"));
        assert!(!voice_matches_language("0804", "zh-TW"));
        assert!(voice_matches_language("0x416", "pt-BR"));
        assert!(!voice_matches_language("invalid", "fr-FR"));
        assert!(!voice_matches_language("409", "unknown"));
    }

    #[test]
    #[ignore = "initializes the Windows SAPI voice engine"]
    fn sapi_engine_initializes() {
        let engine = SpeechEngine::new().expect("SAPI engine should initialize");
        engine.stop();
        drop(engine);
    }
}
