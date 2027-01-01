//! WinRT and SAPI objects stay on a single, lazily started MTA worker.
use std::{
    sync::{
        Arc,
        atomic::{AtomicUsize, Ordering},
        mpsc,
    },
    thread,
    time::Duration,
};
use windows::{
    Foundation::TypedEventHandler,
    Media::{
        Playback::MediaPlayer,
        SpeechSynthesis::{SpeechSynthesizer, VoiceInformation},
    },
    Win32::{
        Globalization::LCIDToLocaleName,
        Media::Speech::{
            ISpeechObjectToken, ISpeechVoice, SVSFIsNotXML, SVSFPurgeBeforeSpeak, SVSFlagsAsync,
            SpVoice, SpeechVoiceSpeakFlags,
        },
        System::{
            Com::{CLSCTX_ALL, CoCreateInstance},
            WinRT::{RO_INIT_MULTITHREADED, RoInitialize, RoUninitialize},
        },
    },
    core::{BSTR, HSTRING, Result},
};
use windows_future::AsyncStatus;

#[derive(Clone, Debug)]
pub struct Voice {
    pub id: String,
    pub name: String,
    pub language: String,
    pub sapi: bool,
}
enum Source {
    Windows(VoiceInformation),
    Legacy(ISpeechObjectToken),
}
struct Catalog {
    voices: Vec<Voice>,
    sources: Vec<Source>,
    default_id: String,
    sapi: Option<ISpeechVoice>,
}

fn locale(attribute: &str) -> String {
    attribute
        .split(';')
        .find_map(|hex| {
            let id = u32::from_str_radix(hex.trim().trim_start_matches("0x"), 16).ok()?;
            let mut buf = [0; 85];
            let n = unsafe { LCIDToLocaleName(id, Some(&mut buf), 0) };
            (n > 1).then(|| String::from_utf16_lossy(&buf[..n as usize - 1]))
        })
        .unwrap_or_default()
}
fn matching(voices: &[Voice], id: &str, tag: &str, default: &str) -> usize {
    let tag = tag.to_ascii_lowercase().replace('_', "-");
    let region = match tag.as_str() {
        "zh-hant" | "zh-cht" => "zh-tw",
        "zh-hans" | "zh-chs" => "zh-cn",
        _ => &tag,
    };
    let primary = region.split('-').next();
    voices
        .iter()
        .position(|v| !id.is_empty() && v.id.eq_ignore_ascii_case(id))
        .or_else(|| {
            voices
                .iter()
                .position(|v| !id.is_empty() && v.name.eq_ignore_ascii_case(id))
        })
        .or_else(|| {
            voices
                .iter()
                .position(|v| v.language.eq_ignore_ascii_case(region))
        })
        .or_else(|| {
            voices
                .iter()
                .position(|v| v.language.to_ascii_lowercase().split('-').next() == primary)
        })
        .or_else(|| voices.iter().position(|v| v.id == default))
        .unwrap_or(0)
}
impl Catalog {
    fn load() -> Self {
        #[cfg(test)]
        let legacy_only = std::env::var_os("EASYDICT_TEST_SAPI_ONLY").is_some();
        #[cfg(not(test))]
        let legacy_only = false;
        let mut catalog = Self {
            voices: vec![],
            sources: vec![],
            default_id: SpeechSynthesizer::DefaultVoice()
                .and_then(|v| v.Id())
                .map(|s| s.to_string())
                .unwrap_or_default(),
            sapi: unsafe { CoCreateInstance(&SpVoice, None, CLSCTX_ALL) }.ok(),
        };
        if !legacy_only && let Ok(all) = SpeechSynthesizer::AllVoices() {
            for i in 0..all.Size().unwrap_or(0) {
                let Ok(v) = all.GetAt(i) else { continue };
                let (Ok(id), Ok(name), Ok(lang)) = (v.Id(), v.DisplayName(), v.Language()) else {
                    continue;
                };
                catalog.voices.push(Voice {
                    id: id.to_string(),
                    name: name.to_string(),
                    language: lang.to_string(),
                    sapi: false,
                });
                catalog.sources.push(Source::Windows(v));
            }
        }
        if let Some(voice) = &catalog.sapi {
            unsafe {
                if let Ok(tokens) = voice.GetVoices(&BSTR::new(), &BSTR::new()) {
                    for i in 0..tokens.Count().unwrap_or(0) {
                        let Ok(token) = tokens.Item(i) else { continue };
                        let Ok(name) = token
                            .GetAttribute(&BSTR::from("Name"))
                            .or_else(|_| token.GetDescription(0))
                        else {
                            continue;
                        };
                        let name = name.to_string();
                        if catalog
                            .voices
                            .iter()
                            .any(|v| v.name.eq_ignore_ascii_case(&name))
                        {
                            continue;
                        }
                        let language = token
                            .GetAttribute(&BSTR::from("Language"))
                            .map(|s| locale(&s.to_string()))
                            .unwrap_or_default();
                        catalog.voices.push(Voice {
                            id: name.clone(),
                            name,
                            language,
                            sapi: true,
                        });
                        catalog.sources.push(Source::Legacy(token));
                    }
                }
            }
        }
        catalog
    }
    fn play(&self, request: &Request, cancel: &dyn Fn() -> bool) -> Result<()> {
        let i = matching(
            &self.voices,
            &request.id,
            &request.language,
            &self.default_id,
        );
        match &self.sources[i] {
            Source::Windows(info) => {
                play_windows(info, &request.text, request.speed, cancel, cfg!(test))
            }
            Source::Legacy(token) => unsafe {
                let voice = self.sapi.as_ref().unwrap();
                voice.putref_Voice(token)?;
                #[cfg(test)]
                voice.SetVolume(0)?;
                voice.SetRate(sapi_rate(request.speed))?;
                voice.Speak(
                    &BSTR::from(&request.text),
                    SpeechVoiceSpeakFlags(
                        SVSFlagsAsync.0 | SVSFPurgeBeforeSpeak.0 | SVSFIsNotXML.0,
                    ),
                )?;
                while !voice.WaitUntilDone(25)?.as_bool() {
                    if cancel() {
                        voice.Speak(&BSTR::new(), SVSFPurgeBeforeSpeak)?;
                        break;
                    }
                }
                Ok(())
            },
        }
    }
}
fn sapi_rate(speed: f64) -> i32 {
    ((speed.clamp(0.5, 3.) - 1.) * 5.).round_ties_even() as i32
}

fn play_windows(
    info: &VoiceInformation,
    text: &str,
    speed: f64,
    cancel: &dyn Fn() -> bool,
    muted: bool,
) -> Result<()> {
    let synth = SpeechSynthesizer::new()?;
    synth.SetVoice(info)?;
    synth.Options()?.SetSpeakingRate(speed.clamp(0.5, 3.))?;
    let op = synth.SynthesizeTextToStreamAsync(&HSTRING::from(text))?;
    while op.Status()? == AsyncStatus::Started {
        if cancel() {
            let _ = op.Cancel();
            return Ok(());
        }
        thread::sleep(Duration::from_millis(10));
    }
    let stream = op.GetResults()?;
    let result = play_stream(cancel, muted, |player| player.SetStreamSource(&stream));
    let _ = stream.Close();
    result
}

fn play_stream(
    cancel: &dyn Fn() -> bool,
    muted: bool,
    source: impl FnOnce(&MediaPlayer) -> Result<()>,
) -> Result<()> {
    let player = MediaPlayer::new()?;
    let result = (|| {
        if muted {
            player.SetIsMuted(true)?;
        }
        let (tx, rx) = mpsc::channel();
        let ended = tx.clone();
        player.MediaEnded(&TypedEventHandler::new(move |_, _| {
            let _ = ended.send(true);
            Ok(())
        }))?;
        player.MediaFailed(&TypedEventHandler::new(move |_, _| {
            let _ = tx.send(false);
            Ok(())
        }))?;
        player.SetAutoPlay(false)?;
        source(&player)?;
        if cancel() {
            return Ok(());
        }
        player.Play()?;
        while !cancel() {
            match rx.recv_timeout(Duration::from_millis(25)) {
                Ok(true) => break,
                Err(mpsc::RecvTimeoutError::Timeout) => continue,
                _ => {
                    return Err(windows::core::Error::new(
                        windows::Win32::Foundation::E_FAIL,
                        "Windows media playback failed",
                    ));
                }
            }
        }
        Ok(())
    })();
    let _ = player.Close();
    result
}

// Windows does not always ship a Vorbis decoder. Convert short clips in
// memory on the speech worker and honor stop requests between packets.
fn vorbis_wave(data: &[u8], cancel: &dyn Fn() -> bool) -> Option<Vec<u8>> {
    let mut reader = lewton::inside_ogg::OggStreamReader::new(std::io::Cursor::new(data)).ok()?;
    let channels = reader.ident_hdr.audio_channels;
    let rate = reader.ident_hdr.audio_sample_rate;
    if !(1..=2).contains(&channels) || !(8000..=96000).contains(&rate) {
        return None;
    }
    let align = u16::from(channels) * 2;
    let per_second = rate * u32::from(align);
    let limit = (per_second as usize * 90).min(16 * 1024 * 1024);
    let mut wav = vec![0; 44];
    while !cancel() {
        let Some(packet) = reader.read_dec_packet_itl().ok()? else {
            break;
        };
        if reader.ident_hdr.audio_channels != channels
            || reader.ident_hdr.audio_sample_rate != rate
            || wav.len() - 44 + packet.len() * 2 > limit
        {
            return None;
        }
        wav.extend(packet.into_iter().flat_map(i16::to_le_bytes));
    }
    let size = wav.len() as u32 - 44;
    if size == 0 || cancel() {
        return None;
    }
    let mut header = &mut wav[..44];
    use std::io::Write;
    for field in [
        b"RIFF".as_slice(),
        &(size + 36).to_le_bytes(),
        b"WAVEfmt ",
        &16u32.to_le_bytes(),
        &1u16.to_le_bytes(),
        &u16::from(channels).to_le_bytes(),
        &rate.to_le_bytes(),
        &per_second.to_le_bytes(),
        &align.to_le_bytes(),
        &16u16.to_le_bytes(),
        b"data",
        &size.to_le_bytes(),
    ] {
        header.write_all(field).ok()?;
    }
    Some(wav)
}

// Keep dictionary recordings in memory. The player never receives a URL or a file path.
fn play_recording(data: &[u8], cancel: &dyn Fn() -> bool) -> Result<()> {
    use windows::{
        Media::Core::MediaSource,
        Storage::Streams::{DataWriter, InMemoryRandomAccessStream},
    };
    let decoded;
    let first_packet = data
        .get(26)
        .and_then(|&segments| data.get(27 + usize::from(segments)..));
    let data = if data.starts_with(b"OggS")
        && first_packet.is_some_and(|packet| packet.starts_with(b"\x01vorbis"))
    {
        let wave = vorbis_wave(data, cancel);
        if cancel() {
            return Ok(());
        }
        decoded = wave.ok_or_else(|| {
            windows::core::Error::new(
                windows::Win32::Foundation::E_INVALIDARG,
                "无法解码词典 Vorbis 音频",
            )
        })?;
        decoded.as_slice()
    } else {
        data
    };
    let mime = match data {
        _ if data.starts_with(b"RIFF") && data.get(8..12) == Some(b"WAVE") => "audio/wav",
        [b'O', b'g', b'g', b'S', ..] => "audio/ogg",
        [b'I', b'D', b'3', ..] | [0xff, 0xe0..=0xff, ..] => "audio/mpeg",
        _ => {
            return Err(windows::core::Error::new(
                windows::Win32::Foundation::E_INVALIDARG,
                "不支持的词典音频格式",
            ));
        }
    };
    let writer = DataWriter::new()?;
    writer.WriteBytes(data)?;
    let stream = InMemoryRandomAccessStream::new()?;
    stream.WriteAsync(&writer.DetachBuffer()?)?.join()?;
    stream.Seek(0)?;
    let source = MediaSource::CreateFromStream(&stream, &HSTRING::from(mime))?;
    let start = std::time::Instant::now();
    let result = play_stream(
        &|| cancel() || start.elapsed() > Duration::from_secs(90),
        cfg!(test),
        |player| player.SetSource(&source),
    );
    let _ = source.Close();
    let _ = stream.Close();
    result
}

type Callback<T> = Box<dyn FnOnce(std::result::Result<T, String>) + Send>;
struct Request {
    text: String,
    language: String,
    id: String,
    speed: f64,
    ticket: usize,
    done: Callback<()>,
}
pub type RecordingLoader = Box<dyn FnOnce() -> std::result::Result<Vec<u8>, String> + Send>;
enum Command {
    Recording(usize, RecordingLoader, Callback<()>),
    Speak(Request),
    Refresh(Callback<Vec<Voice>>),
}
pub struct SpeechEngine {
    sender: mpsc::Sender<Command>,
    generation: Arc<AtomicUsize>,
}
impl SpeechEngine {
    pub fn new() -> std::io::Result<Self> {
        let (sender, rx) = mpsc::channel();
        let generation = Arc::new(AtomicUsize::new(0));
        let current = generation.clone();
        thread::Builder::new()
            .name("easydict-tts".into())
            .spawn(move || {
                let initialized = unsafe { RoInitialize(RO_INIT_MULTITHREADED) };
                let mut catalog = None;
                for command in rx {
                    // Only enumerate voices for a live speech request or explicit refresh.
                    // Recording playback needs COM but no voice catalog.
                    fn available<'a>(
                        catalog: &'a mut Option<Catalog>,
                        initialized: &Result<()>,
                    ) -> std::result::Result<&'a Catalog, String> {
                        initialized.as_ref().map_err(ToString::to_string)?;
                        let voices = catalog.get_or_insert_with(Catalog::load);
                        if voices.voices.is_empty() {
                            return Err("No installed voices".to_string());
                        }
                        Ok(voices)
                    }
                    match command {
                        Command::Recording(ticket, load, done) => {
                            let cancelled = || current.load(Ordering::SeqCst) != ticket;
                            let result = if cancelled() {
                                Ok(())
                            } else {
                                initialized
                                    .as_ref()
                                    .map_err(ToString::to_string)
                                    .and_then(|_| load())
                                    .and_then(|bytes| {
                                        if cancelled() {
                                            Ok(())
                                        } else {
                                            play_recording(&bytes, &cancelled)
                                                .map_err(|e| e.to_string())
                                        }
                                    })
                            };
                            done(result);
                        }
                        Command::Refresh(done) => {
                            catalog = None;
                            done(available(&mut catalog, &initialized).map(|c| c.voices.clone()))
                        }
                        Command::Speak(request) => {
                            let cancelled = || current.load(Ordering::SeqCst) != request.ticket;
                            let result = if cancelled() {
                                Ok(())
                            } else {
                                available(&mut catalog, &initialized).and_then(|c| {
                                    if cancelled() {
                                        return Ok(());
                                    }
                                    c.play(&request, &cancelled).map_err(|e| e.to_string())
                                })
                            };
                            (request.done)(result)
                        }
                    }
                }
                drop(catalog);
                if initialized.is_ok() {
                    unsafe { RoUninitialize() }
                }
            })?;
        Ok(Self { sender, generation })
    }
    pub fn stop(&self) {
        self.generation.fetch_add(1, Ordering::SeqCst);
    }
    pub fn refresh(&self, done: Callback<Vec<Voice>>) {
        if let Err(mpsc::SendError(Command::Refresh(done))) =
            self.sender.send(Command::Refresh(done))
        {
            done(Err("Speech worker stopped".into()))
        }
    }
    pub fn recording(&self, load: RecordingLoader, done: Callback<()>) {
        let ticket = self.generation.fetch_add(1, Ordering::SeqCst) + 1;
        if let Err(mpsc::SendError(Command::Recording(_, _, done))) =
            self.sender.send(Command::Recording(ticket, load, done))
        {
            done(Err("Speech worker stopped".into()))
        }
    }
    pub fn speak(
        &self,
        text: String,
        language: String,
        id: String,
        speed: f64,
        done: Callback<()>,
    ) {
        let ticket = self.generation.fetch_add(1, Ordering::SeqCst) + 1;
        if let Err(mpsc::SendError(Command::Speak(req))) =
            self.sender.send(Command::Speak(Request {
                text,
                language,
                id,
                speed,
                ticket,
                done,
            }))
        {
            (req.done)(Err("Speech worker stopped".into()))
        }
    }
}
impl Drop for SpeechEngine {
    fn drop(&mut self) {
        self.stop()
    }
}
#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    #[ignore = "Exercises muted Windows MediaPlayer with an in-memory PCM recording"]
    fn muted_recording() {
        let engine = SpeechEngine::new().unwrap();
        let mut wav = b"RIFF".to_vec();
        wav.extend(4836u32.to_le_bytes());
        wav.extend(b"WAVEfmt ");
        wav.extend(16u32.to_le_bytes());
        wav.extend([1, 0, 1, 0]);
        wav.extend(16000u32.to_le_bytes());
        wav.extend(32000u32.to_le_bytes());
        wav.extend([2, 0, 16, 0]);
        wav.extend(b"data");
        wav.extend(4800u32.to_le_bytes());
        wav.resize(4844, 0);
        for (bytes, ok) in [
            (b"https://invalid.example".to_vec(), false),
            (wav, true),
            (include_bytes!("tts/silence.ogg").to_vec(), true),
        ] {
            let (tx, rx) = mpsc::channel();
            engine.recording(
                Box::new(move || Ok(bytes)),
                Box::new(move |r| tx.send(r).unwrap()),
            );
            let result = rx.recv_timeout(Duration::from_secs(10)).unwrap();
            assert_eq!(result.is_ok(), ok, "{result:?}");
        }
    }

    #[test]
    fn vorbis_clip_limits_and_cancellation() {
        // 1.75 s of mono digital silence, encoded at 44.1 kHz.
        let data = include_bytes!("tts/silence.ogg");
        let wav = vorbis_wave(data, &|| false).unwrap();
        assert_eq!(&wav[..4], b"RIFF");
        assert_eq!(&wav[8..12], b"WAVE");
        assert_eq!(u32::from_le_bytes(wav[24..28].try_into().unwrap()), 44100);
        assert!((150000..160000).contains(&wav.len()));
        assert!(vorbis_wave(data, &|| true).is_none());
        assert!(vorbis_wave(&data[..40], &|| false).is_none());
    }
    #[test]
    fn stopping_during_load_skips_the_decoder() {
        let engine = SpeechEngine::new().unwrap();
        let (started, ready) = mpsc::channel();
        let (resume, wait) = mpsc::channel();
        let (tx, rx) = mpsc::channel();
        engine.recording(
            Box::new(move || {
                started.send(()).unwrap();
                wait.recv_timeout(Duration::from_secs(5)).unwrap();
                Ok(b"invalid audio".to_vec())
            }),
            Box::new(move |r| tx.send(r).unwrap()),
        );
        ready.recv_timeout(Duration::from_secs(5)).unwrap();
        engine.stop();
        resume.send(()).unwrap();
        rx.recv_timeout(Duration::from_secs(5)).unwrap().unwrap();
    }
    #[test]
    fn voice_selection() {
        let voices = ["en-US", "zh-CN", "zh-TW", "en-GB"].map(|s| Voice {
            id: format!("id-{s}"),
            name: s.into(),
            language: s.into(),
            sapi: false,
        });
        assert_eq!(matching(&voices, "id-en-US", "zh-CN", ""), 0);
        assert_eq!(matching(&voices, "zh-TW", "en-US", ""), 2);
        assert_eq!(matching(&voices, "missing", "zh-Hant", ""), 2);
        assert_eq!(matching(&voices, "", "zh-Hans", ""), 1);
        assert_eq!(matching(&voices, "", "en_GB", ""), 3);
        assert_eq!(matching(&voices, "", "en-AU", ""), 0);
        assert_eq!(matching(&voices, "", "fr", "id-zh-CN"), 1);
        assert_eq!(locale("invalid;0x416"), "pt-BR");
        assert_eq!(locale("411"), "ja-JP");
        assert_eq!([0., 1., 1.5, 2., 4.].map(sapi_rate), [-2, 0, 2, 5, 10]);
    }
    #[test]
    #[ignore = "Checks installed Windows voices and muted playback"]
    fn installed_speech() {
        let engine = SpeechEngine::new().unwrap();
        let (tx, rx) = mpsc::channel();
        engine.refresh(Box::new(move |result| tx.send(result).unwrap()));
        let voices = rx.recv_timeout(Duration::from_secs(10)).unwrap().unwrap();
        let voice = voices.first().unwrap();
        eprintln!("Testing {voice:?}");
        let (tx, rx) = mpsc::channel();
        engine.speak(
            "Speech preview".into(),
            "en-US".into(),
            voice.id.clone(),
            1.5,
            Box::new(move |result| tx.send(result).unwrap()),
        );
        rx.recv_timeout(Duration::from_secs(15)).unwrap().unwrap();
        engine.stop();
    }
}
