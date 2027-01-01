//! Interactive translations share two slots. A slow provider can finish in
//! the background while the newest input starts. Only one input waits.
use super::{HistoryKind, PromptStyle, Translator};
use sha2::{Digest, Sha256};
use std::sync::{Arc, Mutex};

type Work = Box<dyn FnOnce() + Send>;
#[derive(Default)]
struct State {
    active: Option<(String, Ticket, HistoryKind)>,
    workers: usize,
    pending: std::collections::VecDeque<Work>,
}
#[derive(Clone, Default)]
pub struct Requests(Arc<Mutex<State>>);

#[derive(Clone, Default)]
pub struct Ticket(Arc<()>);

impl Requests {
    pub fn invalidate(&self) -> bool {
        let mut s = self.0.lock().unwrap();
        s.pending.clear();
        s.active.take().is_some()
    }

    pub fn begin(&self, key: &str, kind: HistoryKind) -> Option<Ticket> {
        let mut s = self.0.lock().unwrap();
        if let Some((current, _, origin)) = &mut s.active {
            if current == key {
                *origin = kind;
                return None;
            }
        }
        s.pending.clear();
        let ticket = Ticket::default();
        s.active = Some((key.to_owned(), ticket.clone(), kind));
        Some(ticket)
    }

    pub fn current(&self, ticket: &Ticket) -> bool {
        self.0
            .lock()
            .unwrap()
            .active
            .as_ref()
            .is_some_and(|(_, t, _)| Arc::ptr_eq(&t.0, &ticket.0))
    }

    // Called on the UI thread, including for cache hits. Check again here
    // because input may have changed after the worker posted its callback.
    pub fn finish(&self, ticket: &Ticket) -> Option<HistoryKind> {
        let mut s = self.0.lock().unwrap();
        if !Arc::ptr_eq(&s.active.as_ref()?.1.0, &ticket.0) {
            return None;
        }
        s.active.take().map(|(_, _, kind)| kind)
    }

    pub fn submit(&self, work: impl FnOnce() + Send + 'static) {
        self.schedule(work, false);
    }
    // Profile rows belong to the same query and must not replace one another.
    pub fn submit_row(&self, work: impl FnOnce() + Send + 'static) {
        self.schedule(work, true);
    }
    fn schedule(&self, work: impl FnOnce() + Send + 'static, append: bool) {
        let mut work: Work = Box::new(work);
        let mut state = self.0.lock().unwrap();
        if state.workers >= 2 {
            if !append {
                state.pending.clear();
            }
            state.pending.push_back(work);
            return;
        }
        state.workers += 1;
        drop(state);
        let queue = self.clone();
        std::thread::spawn(move || {
            loop {
                work();
                let mut s = queue.0.lock().unwrap();
                if let Some(next) = s.pending.pop_front() {
                    work = next;
                } else {
                    s.workers -= 1;
                    break;
                }
            }
        });
    }
}

impl Translator {
    // Length framing disambiguates adjacent fields. Keep credentials out of
    // the cache and avoid writing endpoints or private prompts in the key.
    pub fn allow_cache(&self) -> bool {
        self.keys
            .registry
            .plugins
            .get(&self.selected_engine)
            .is_none_or(|p| p.cache)
    }
    pub fn cache_scope(&self) -> String {
        let mut hash = Sha256::new();
        let mut field = |value: &str| {
            hash.update((value.len() as u64).to_le_bytes());
            hash.update(value.as_bytes());
        };
        if let Some(p) = self.keys.registry.plugins.get(&self.selected_engine) {
            field("bob-v1");
            field(&p.scope);
        } else if let Some(account) = self.keys.registry.get(self.selected_engine) {
            field("winui-account-v1");
            field(account.scope());
        } else {
            if let Some(preset) = &self.preset {
                field(&preset.model);
                field(&preset.endpoint);
            }
            match self.selected_engine {
                crate::CLAUDE | crate::CODEX | crate::COPILOT => {
                    let config = &self.keys.cli[(self.selected_engine - crate::CLAUDE) as usize];
                    field(if config.enabled { "cli-v1" } else { "disabled" });
                    field(&config.path);
                    field(&config.model);
                    field(&config.effort);
                }
                0 if self.keys.youdao.active() => field("youdao-openapi-v3"),
                crate::BING => field(if self.keys.international {
                    "www.bing.com"
                } else {
                    "cn.bing.com"
                }),
                crate::LOCAL_AI => {
                    field(&self.keys.foundry.mode);
                    if self.keys.foundry.mode.eq_ignore_ascii_case("Auto")
                        && easydict_windows::phi::packaged()
                    {
                        field("phi-silica-auto");
                    }
                    field(&self.keys.foundry.device);
                    field("nllb-261c31d1");
                    field(&self.keys.foundry.endpoint);
                    field(&self.keys.foundry.model);
                }
                crate::MAGPIE => {
                    field(&self.keys.magpie.endpoint);
                    field(&self.keys.magpie.model);
                    field(if self.keys.magpie.configured() {
                        "enabled"
                    } else {
                        "disabled"
                    });
                }
                8 => {
                    field(if self.deepl_use_free_api {
                        "free"
                    } else {
                        "paid"
                    });
                    field(if self.deepl_use_quality_optimized {
                        "quality"
                    } else {
                        "default"
                    });
                }
                9 => field(&self.gemini_model),
                10 => {
                    let config = &self.ollama_config;
                    field(&config.endpoint);
                    field(&config.model);
                    field(super::prompt_style_name(&config.prompt_style));
                    if let PromptStyle::Custom(prompt) = &config.prompt_style {
                        field(prompt);
                    }
                }
                12 => {
                    field(&self.custom_openai_config.endpoint);
                    field(&self.custom_openai_config.model);
                }
                13 => {
                    field(&self.openai_config.endpoint);
                    field(&self.openai_config.model);
                    field(self.openai_config.format.name());
                    field(&self.openai_config.temperature.to_string());
                }
                _ => {}
            }
        }
        if !self.glossary_terms.is_empty() {
            hash.update(b"glossary-v2");
            hash.update(self.glossary_terms.fingerprint());
        }
        format!(
            "{}:{}",
            self.keys.registry.get(self.selected_engine).map_or_else(
                || self
                    .keys
                    .registry
                    .plugins
                    .get(&self.selected_engine)
                    .map_or_else(
                        || crate::builtin_name(self.selected_engine),
                        |p| p.id.as_str()
                    ),
                |a| a.label.as_str()
            ),
            base64::Engine::encode(
                &base64::engine::general_purpose::URL_SAFE_NO_PAD,
                hash.finalize()
            )
        )
    }
}

#[cfg(test)]
pub(crate) mod tests {
    use super::*;
    use HistoryKind::{ScreenshotTranslation, Translation};
    pub(crate) fn test_translator() -> Translator {
        let settings = easydict_core::AppSettings::default();
        Translator {
            preset: None,
            selected_engine: 10,
            keys: Default::default(),
            deepl_use_free_api: false,
            deepl_use_quality_optimized: false,
            gemini_model: String::new(),
            ollama_config: crate::configured_ollama_config(&settings),
            openai_config: crate::configured_openai_config(&settings),
            custom_openai_config: crate::configured_custom_openai_config(&settings),
            glossary_terms: Default::default(),
        }
    }
    #[test]
    fn openai_pinned_format_and_temperature_reach_both_translation_paths() {
        use easydict_openai::ApiFormat;
        use std::{
            io::{BufRead, BufReader, Read, Write},
            net::TcpListener,
            time::Duration,
        };
        let mut t = test_translator();
        t.keys.registry = Default::default();
        t.selected_engine = 13;
        assert!(t.keys.set(13, "fixture-key".into()));
        let listener = TcpListener::bind("127.0.0.1:0").unwrap();
        let url = format!("http://{}/gateway", listener.local_addr().unwrap());
        let server = std::thread::spawn(move || {
            for responses in [true, false] {
                let (socket, _) = listener.accept().unwrap();
                socket
                    .set_read_timeout(Some(Duration::from_secs(5)))
                    .unwrap();
                let mut reader = BufReader::new(socket);
                let mut headers = reader.by_ref().lines().map(Result::unwrap);
                assert_eq!(headers.next().unwrap(), "POST /gateway HTTP/1.1");
                let mut size = None;
                for header in headers.take_while(|h| !h.is_empty()) {
                    if let Some(n) = header.to_lowercase().strip_prefix("content-length: ") {
                        size = Some(n.parse::<usize>().unwrap());
                    }
                }
                let mut body = vec![0; size.unwrap()];
                reader.read_exact(&mut body).unwrap();
                let json: serde_json::Value = serde_json::from_slice(&body).unwrap();
                assert_eq!(json["model"], "fixture");
                assert_eq!(json["temperature"], 0.75);
                assert_eq!(json["stream"], true);
                assert_eq!(json["input"].is_string(), responses);
                assert_eq!(json["messages"].is_array(), !responses);
                let reply = if responses {
                    "data: {\"type\":\"response.output_text.delta\",\"delta\":\"ok\"}\n\n"
                } else {
                    "data: {\"choices\":[{\"delta\":{\"content\":\"ok\"}}]}\n\ndata: [DONE]\n\n"
                };
                write!(reader.get_mut(),"HTTP/1.1 200 OK\r\nConnection: close\r\nContent-Type: text/event-stream\r\nContent-Length: {}\r\n\r\n{reply}",reply.len()).unwrap();
            }
        });
        let settings = easydict_core::AppSettings {
            open_ai_api_format_override: "Responses".into(),
            open_ai_temperature: 0.75,
            ..Default::default()
        };
        let mut c = crate::configured_openai_config(&settings);
        assert_eq!(c.format, ApiFormat::Responses);
        // Never contact endpoints from the environment.
        c.endpoint = url;
        c.model = "fixture".into();
        c.temperature = 0.75;
        t.openai_config = c;
        let request = || easydict_core::TranslationRequest::new("hello there", "en", "zh");
        let key = t.lookup_key("en", "zh", "hello there");
        let mut streamed = String::new();
        assert_eq!(
            t.run(request(), |s| streamed.push_str(s), &|| false)
                .unwrap()
                .text,
            "ok"
        );
        assert_eq!(streamed, "ok");
        t.openai_config.format = ApiFormat::ChatCompletions;
        assert_ne!(key, t.lookup_key("en", "zh", "hello there"));
        assert_eq!(t.translate_span(request(), &|| false).unwrap().text, "ok");
        server.join().unwrap();
        let scope = t.cache_scope();
        t.openai_config.temperature = 0.1;
        assert_ne!(scope, t.cache_scope());
    }

    #[test]
    fn superseded_screenshot_skips_provider() {
        let mut translator = test_translator();
        translator.selected_engine = crate::LOCAL_AI;
        let requests = Requests::default();
        let old = requests.begin("old", ScreenshotTranslation).unwrap();
        let latest = requests.begin("latest", ScreenshotTranslation).unwrap();
        let err = translator
            .run(
                easydict_core::TranslationRequest::new("old", "en", "zh"),
                |_| panic!("obsolete stream"),
                &|| !requests.current(&old),
            )
            .unwrap_err();
        assert!(err.to_string().contains("翻译已取消"));
        assert!(requests.current(&latest));
    }
    #[test]
    fn scope_follows_effective_settings_without_storing_private_fields() {
        let mut translator = test_translator();
        let mut scopes = std::collections::HashSet::new();
        translator.keys.international = false;
        translator.selected_engine = crate::GOOGLE_DICT;
        assert!(
            translator
                .run(
                    easydict_core::TranslationRequest::new("world", "en", "zh"),
                    |_| {},
                    &|| false
                )
                .unwrap_err()
                .to_string()
                .contains("国际服务")
        );
        translator.selected_engine = crate::BING;
        let domestic = translator.cache_scope();
        assert!(!crate::international_only(crate::BING));
        translator.keys.international = true;
        assert_ne!(domestic, translator.cache_scope());
        for engine in [1, crate::GOOGLE_DICT] {
            translator.selected_engine = engine;
            assert!(scopes.insert(translator.lookup_key("en", "zh", "world")));
            assert!(scopes.insert(translator.lookup_key("en", "zh", "hello world")));
        }
        for engine in [crate::CAIYUN, crate::NIUTRANS, crate::VOLCANO] {
            translator.selected_engine = engine;
            let request = || easydict_core::TranslationRequest::new("hello", "en", "zh");
            for err in [
                translator.run(request(), |_| {}, &|| false).unwrap_err(),
                translator.translate_span(request(), &|| false).unwrap_err(),
            ] {
                assert!(err.to_string().contains(&crate::engine_name(engine)));
                assert!(err.to_string().contains("密钥"));
            }
            assert!(scopes.insert(translator.lookup_key("en", "zh", "hello")));
        }
        translator.selected_engine = crate::LOCAL_AI;
        let old = translator.cache_scope();
        translator.keys.foundry.model = "test".into();
        assert_ne!(old, translator.cache_scope());
        let old = translator.cache_scope();
        translator.keys.foundry.endpoint = "http://localhost:1222".into();
        assert_ne!(old, translator.cache_scope());
        translator.selected_engine = crate::MAGPIE;
        assert!(
            translator
                .translate_span(
                    easydict_core::TranslationRequest::new("hello", "en", "zh"),
                    &|| false
                )
                .unwrap_err()
                .to_string()
                .contains("Magpie")
        );
        translator.keys.magpie.model = "one".into();
        let first = translator.cache_scope();
        translator.keys.magpie.model = "two".into();
        assert_ne!(first, translator.cache_scope());
        translator.selected_engine = crate::DOUBAO;
        translator.preset = Some(Arc::new(crate::presets::Preset {
            model: "seed".into(),
            endpoint: "private".into(),
        }));
        let first = translator.cache_scope();
        assert!(!first.contains("private"));
        Arc::get_mut(translator.preset.as_mut().unwrap())
            .unwrap()
            .model
            .push('2');
        assert_ne!(first, translator.cache_scope());
        translator.preset = None;
        translator.selected_engine = 10;
        let initial = translator.cache_scope();
        translator.gemini_model = "unrelated".into();
        assert_eq!(initial, translator.cache_scope());
        translator.ollama_config.model.push('2');
        let second = translator.cache_scope();
        assert_ne!(initial, second);
        translator.ollama_config.endpoint = "https://private.local".into();
        let third = translator.cache_scope();
        assert_ne!(second, third);
        translator.ollama_config.prompt_style = PromptStyle::Custom("private prompt".into());
        let fourth = translator.cache_scope();
        assert_ne!(third, fourth);
        assert!(!fourth.contains("private"));
        translator.glossary_terms = Arc::new(vec![("a".into(), "b".into())].into());
        assert_ne!(fourth, translator.cache_scope());
    }

    #[test]
    fn coalesce_and_ignore_out_of_order_callbacks() {
        let q = Requests::default();
        let a = q.begin("a", Translation).unwrap();
        assert!(q.begin("a", ScreenshotTranslation).is_none());
        assert_eq!(q.finish(&a), Some(ScreenshotTranslation));
        let b = q.begin("b", Translation).unwrap();
        let c = q.begin("c", Translation).unwrap();
        let again = q.begin("b", Translation).unwrap();
        for old in [a, b, c] {
            assert!(!q.current(&old));
            assert_eq!(q.finish(&old), None);
        }
        assert!(q.current(&again));
        assert!(q.invalidate());
        assert_eq!(q.finish(&again), None);
    }
    #[test]
    fn waiting_rows_run_together_and_invalidation_discards_old_rows() {
        use std::{sync::mpsc, time::Duration};
        let q = Requests::default();
        let (tx, rx) = mpsc::channel();
        let mut resume = Vec::new();
        for _ in 0..2 {
            let (signal, wait) = mpsc::channel::<()>();
            resume.push(signal);
            q.submit_row(move || {
                let _ = wait.recv();
            });
        }
        let stale = tx.clone();
        q.submit_row(move || stale.send(0).unwrap());
        q.invalidate();
        for i in 1..=5 {
            let tx = tx.clone();
            q.submit_row(move || tx.send(i).unwrap());
        }
        drop(tx);
        drop(resume);
        let mut received = (0..5)
            .map(|_| rx.recv_timeout(Duration::from_secs(5)).unwrap())
            .collect::<Vec<_>>();
        received.sort();
        assert_eq!(received, [1, 2, 3, 4, 5]);
        assert!(rx.recv().is_err());
    }

    #[test]
    fn burst_keeps_only_newest_waiting_input() {
        use std::{sync::mpsc, time::Duration};
        let q = Requests::default();
        let (tx, rx) = mpsc::channel();
        let mut release = Vec::new();
        for i in 0..2 {
            let (start, wait) = mpsc::channel::<()>();
            release.push(start);
            let tx = tx.clone();
            q.begin(&i.to_string(), Translation).unwrap();
            q.submit(move || {
                tx.send(i).unwrap();
                let _ = wait.recv();
            });
            assert_eq!(rx.recv_timeout(Duration::from_secs(5)).unwrap(), i);
        }
        for i in 2..100 {
            let tx = tx.clone();
            q.begin(&i.to_string(), Translation).unwrap();
            q.submit(move || tx.send(i).unwrap());
        }
        assert!(rx.try_recv().is_err());
        drop(release);
        drop(tx);
        assert_eq!(rx.recv_timeout(Duration::from_secs(5)).unwrap(), 99);
        assert!(rx.recv().is_err());
    }
}
