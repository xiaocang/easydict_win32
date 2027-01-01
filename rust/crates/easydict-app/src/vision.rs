//! Screenshot recognition via Ollama Generate, Responses or Chat Completions.
use super::{SettingsFile, SettingsWindow, credentials, ocr};
use base64::{Engine as _, engine::general_purpose::STANDARD};
use easydict_core::AppSettings;
use reqwest::{Url, blocking::Client, redirect::Policy};
use serde_json::{Value, json};
use std::{io::Read, time::Duration};

// Keep the most recent incompatible endpoint/model in memory for subsequent captures.
static REJECTED: std::sync::Mutex<Option<(String, String)>> = std::sync::Mutex::new(None);
pub fn populate(ui: &SettingsWindow, s: &AppSettings) {
    if ui.get_model_busy() {
        return;
    }
    ui.set_pp_model(easydict_ppocr::models::index(&s.pp_ocr_v6_model_id).unwrap_or(1) as i32);
    ui.set_pp_threads(s.pp_ocr_v6_thread_count.clamp(1, 16));
    ui.set_pp_gpu(s.pp_ocr_v6_use_gpu);
    ui.set_pp_fallback(s.pp_ocr_v6_allow_fallback);
    inspect_model(ui);
    ui.set_vision_engine(s.ocr_engine.clamp(0, 3));
    ui.set_vision_endpoint(s.ocr_endpoint.clone().into());
    ui.set_vision_model(s.ocr_model.clone().into());
    ui.set_vision_prompt(s.ocr_system_prompt.clone().into());
    ui.set_vision_think(s.ocr_enable_thinking);
    ui.set_vision_key("".into());
    ui.set_forget_key(false);
    ui.set_allow_image(allowed(s));
}

fn selected_model(ui: &SettingsWindow) -> &'static str {
    easydict_ppocr::models::IDS[ui.get_pp_model().clamp(0, 2) as usize]
}
fn inspect_model(ui: &SettingsWindow) {
    use easydict_ppocr::models;
    ui.set_confirm_remove(false);
    ui.set_test_output(Default::default());
    let installed = models::root()
        .and_then(|p| models::installed(&p, selected_model(ui)))
        .is_ok();
    ui.set_pp_installed(installed);
    ui.set_pp_status(
        if installed {
            "已安装，可离线使用。"
        } else {
            "需要下载一次，之后可离线使用。"
        }
        .into(),
    );
}
fn probe_options(ui: &SettingsWindow) -> AppSettings {
    AppSettings {
        ocr_engine: 3,
        pp_ocr_v6_model_id: selected_model(ui).to_owned(),
        pp_ocr_v6_thread_count: ui.get_pp_threads().clamp(1, 16),
        pp_ocr_v6_use_gpu: ui.get_pp_gpu(),
        pp_ocr_v6_allow_fallback: false,
        ..Default::default()
    }
}

#[cfg(test)]
pub fn verify_probe(ui: &SettingsWindow) {
    ui.set_pp_model(2);
    ui.set_pp_threads(7);
    ui.set_pp_gpu(true);
    ui.set_pp_fallback(true);
    let options = probe_options(ui);
    assert_eq!(options.pp_ocr_v6_model_id, "PP-OCRv6_medium");
    assert_eq!(options.pp_ocr_v6_thread_count, 7);
    assert!(options.pp_ocr_v6_use_gpu && !options.pp_ocr_v6_allow_fallback);
    assert_eq!(options.ocr_engine, 3);
    assert!(!allowed(&options));
    install(ui);
    ui.set_pp_installed(true);
    ui.invoke_remove_model();
    assert!(!ui.get_model_busy());
    ui.set_confirm_remove(true);
    ui.set_test_output("old".into());
    ui.invoke_inspect_model();
    assert!(!ui.get_confirm_remove() && ui.get_test_output().is_empty());
}

static CAPTURE: std::sync::Mutex<()> = std::sync::Mutex::new(());
fn region() -> Result<Option<ocr::Capture>, String> {
    let _guard = CAPTURE
        .try_lock()
        .map_err(|_| "正在框选，请先完成当前截图")?;
    ocr::capture_image()
}

pub fn install(ui: &SettingsWindow) {
    use slint::ComponentHandle;
    let weak = ui.as_weak();
    ui.on_inspect_model(move || {
        if let Some(ui) = weak.upgrade() {
            inspect_model(&ui);
        }
    });
    let weak = ui.as_weak();
    ui.on_test_model(move || {
        let Some(ui) = weak.upgrade() else { return };
        if ui.get_model_busy() || !ui.get_pp_installed() {
            return;
        }
        let options = probe_options(&ui);
        ui.set_model_busy(true);
        ui.set_test_output(Default::default());
        ui.set_pp_status("请框选要识别的区域，按 Esc 取消。".into());
        let weak = weak.clone();
        std::thread::spawn(move || {
            let result = region().and_then(|image| {
                let Some(image) = image else { return Ok(None) };
                let device = if options.pp_ocr_v6_use_gpu {
                    "DirectML"
                } else {
                    "CPU"
                };
                let _ = weak.upgrade_in_event_loop(move |ui| {
                    ui.set_pp_status(format!("正在使用 {device} 识别…").into())
                });
                super::ocr_worker::recognize(&options, &image, || false).map(Some)
            });
            let _ = weak.upgrade_in_event_loop(move |ui| {
                ui.set_model_busy(false);
                let status = match result {
                    Ok(Some(text)) => {
                        if ui.window().is_visible() {
                            ui.set_test_output(text.into());
                        }
                        "测试完成，仅使用所选模型。".to_owned()
                    }
                    Ok(None) => "已取消测试".to_owned(),
                    Err(e) => format!("测试失败：{e}"),
                };
                ui.set_pp_status(status.into());
            });
        });
    });
    let weak = ui.as_weak();
    ui.on_remove_model(move || {
        let Some(ui) = weak.upgrade() else { return };
        if !ui.get_confirm_remove() || ui.get_model_busy() || !ui.get_pp_installed() {
            return;
        }
        ui.set_confirm_remove(false);
        ui.set_model_busy(true);
        ui.set_pp_status("正在释放并移除模型…".into());
        let id = selected_model(&ui);
        let weak = weak.clone();
        std::thread::spawn(move || {
            let result = super::ocr_worker::remove_model(id);
            let _ = weak.upgrade_in_event_loop(move |ui| {
                ui.set_model_busy(false);
                inspect_model(&ui);
                ui.set_pp_status(
                    match result {
                        Ok(()) => format!("已移除 {id}，可重新下载。"),
                        Err(e) => e,
                    }
                    .into(),
                );
            });
        });
    });
    let weak = ui.as_weak();
    use std::sync::{
        Arc,
        atomic::{AtomicBool, Ordering},
    };
    let stop = Arc::new(AtomicBool::new(false));
    ui.on_download(move || {
        let Some(ui) = weak.upgrade() else { return };
        if ui.get_pp_installed() {
            return;
        }
        if ui.get_model_busy() {
            stop.store(true, Ordering::Release);
            ui.set_cancelling(true);
            return;
        }
        stop.store(false, Ordering::Release);
        let stop = stop.clone();
        ui.set_download_ratio(0.);
        ui.set_model_busy(true);
        let id = selected_model(&ui);
        let weak = weak.clone();
        std::thread::spawn(move || {
            use easydict_ppocr::models;
            let result = models::root().and_then(|dir| {
                models::download(&dir, id, &stop, |file, done, total| {
                    let text = format!(
                        "{file}  ·  {:.1} / {:.1} MB",
                        done as f64 / 1e6,
                        total as f64 / 1e6
                    );
                    let _ = weak.upgrade_in_event_loop(move |ui| {
                        ui.set_download_ratio(done as f32 / total as f32);
                        ui.set_pp_status(text.into());
                    });
                })
            });
            let _ = weak.upgrade_in_event_loop(move |ui| {
                ui.set_model_busy(false);
                inspect_model(&ui);
                ui.set_cancelling(false);
                if let Err(e) = result {
                    ui.set_pp_status(e.into());
                }
            });
        });
    });
}

fn allowed(s: &AppSettings) -> bool {
    matches!(s.ocr_engine, 1 | 2)
        && !s.ocr_endpoint.is_empty()
        && s.rust_ocr_allowed_endpoint == s.ocr_endpoint
}

fn local(url: &Url) -> bool {
    matches!(url.host_str(), Some("localhost" | "127.0.0.1" | "[::1]"))
}
fn endpoint(value: &str) -> Result<Url, String> {
    let url = Url::parse(value).map_err(|_| "请填写完整的 OCR 端点")?;
    if !(url.scheme() == "https" || (url.scheme() == "http" && local(&url)))
        || !url.username().is_empty()
        || url.password().is_some()
        || url.fragment().is_some()
    {
        return Err("OCR 端点需使用 HTTPS 或本机 HTTP，不能包含账号密码或片段".into());
    }
    Ok(url)
}

pub fn apply(ui: &SettingsWindow, file: &mut SettingsFile) -> Result<(), String> {
    let engine = ui.get_vision_engine();
    let target = ui.get_vision_endpoint().trim().to_owned();
    let model = ui.get_vision_model().trim().to_owned();
    let allow = matches!(engine, 1 | 2) && ui.get_allow_image();
    if allow {
        endpoint(&target)?;
        if model.is_empty() {
            return Err("请填写 OCR 模型名称".into());
        }
    }
    let key = ui.get_vision_key();
    if engine == 2 && !key.trim().is_empty() && !ui.get_forget_key() {
        endpoint(&target)?;
        file.set_raw_string(
            "OcrApiKey",
            credentials::protect(key.trim()).map_err(|_| "OCR 密钥保护失败")?,
        );
    } else if ui.get_forget_key() || file.settings().ocr_endpoint != target {
        file.set_raw_string("OcrApiKey", "");
    }
    let s = file.settings_mut();
    s.pp_ocr_v6_model_id = selected_model(ui).to_owned();
    s.pp_ocr_v6_thread_count = ui.get_pp_threads().clamp(1, 16);
    s.pp_ocr_v6_use_gpu = ui.get_pp_gpu();
    s.pp_ocr_v6_allow_fallback = ui.get_pp_fallback();
    s.ocr_engine = engine;
    s.ocr_model = model;
    s.ocr_endpoint = target;
    s.ocr_system_prompt = ui.get_vision_prompt().trim().to_owned();
    s.ocr_enable_thinking = ui.get_vision_think();
    s.rust_ocr_allowed_endpoint = if allow {
        s.ocr_endpoint.clone()
    } else {
        String::new()
    };
    Ok(())
}

pub fn capture(
    file: &SettingsFile,
    ready: impl FnOnce(),
    cancelled: impl Fn() -> bool,
) -> Result<Option<String>, String> {
    let s = file.settings();
    let service = allowed(s).then(|| Service::new(file)).transpose()?;
    let Some(image) = region()? else {
        return Ok(None);
    };
    ready();
    match service {
        Some(service) => service.recognize(image, cancelled),
        None => super::ocr_worker::recognize(s, &image, cancelled),
    }
    .map(Some)
}

fn encode(mut image: ocr::Capture) -> Result<String, String> {
    for pixel in image.bgra.chunks_exact_mut(4) {
        pixel.swap(0, 2);
    }
    let mut bytes = vec![];
    let mut encoder = png::Encoder::new(&mut bytes, image.width, image.height);
    encoder.set_color(png::ColorType::Rgba);
    encoder.set_depth(png::BitDepth::Eight);
    encoder.set_compression(png::Compression::Fast);
    let mut writer = encoder.write_header().map_err(|_| "截图编码失败")?;
    writer
        .write_image_data(&image.bgra)
        .map_err(|_| "截图编码失败")?;
    writer.finish().map_err(|_| "截图编码失败")?;
    Ok(STANDARD.encode(bytes))
}

#[derive(Clone, Copy, PartialEq, Eq)]
enum Protocol {
    Ollama,
    Chat,
    Responses,
}
struct Service<'a> {
    s: &'a AppSettings,
    url: Url,
    protocol: Protocol,
    key: Option<String>,
}
impl<'a> Service<'a> {
    fn new(file: &'a SettingsFile) -> Result<Self, String> {
        let s = file.settings();
        if !allowed(s) {
            return Err("未启用截图发送".into());
        }
        let url = endpoint(&s.ocr_endpoint)?;
        let protocol = if s.ocr_engine == 1 {
            Protocol::Ollama
        } else if url.path().trim_end_matches('/').ends_with("/responses") {
            Protocol::Responses
        } else {
            Protocol::Chat
        };
        let key = if protocol == Protocol::Ollama {
            None
        } else {
            file.raw_string("OcrApiKey")
                .filter(|k| !k.trim().is_empty())
                .map(credentials::unprotect_or_plaintext)
                .transpose()
                .map_err(|_| "无法读取 OCR 密钥，请重新保存")?
        };
        Ok(Self {
            s,
            url,
            protocol,
            key,
        })
    }
    fn recognize(
        &self,
        image: ocr::Capture,
        cancelled: impl Fn() -> bool,
    ) -> Result<String, String> {
        let encoded = encode(image)?;
        let mut body = match self.protocol {
            Protocol::Ollama => {
                json!({"model":self.s.ocr_model,"prompt":self.s.ocr_system_prompt,"images":[encoded],"stream":false})
            }
            Protocol::Chat => {
                json!({"model":self.s.ocr_model,"messages":[{"role":"system","content":self.s.ocr_system_prompt},{"role":"user","content":[{"type":"image_url","image_url":{"url":format!("data:image/png;base64,{encoded}")}}]}]})
            }
            Protocol::Responses => {
                json!({"model":self.s.ocr_model,"store":false,"input":[{"role":"user","content":[{"type":"input_text","text":self.s.ocr_system_prompt},{"type":"input_image","image_url":format!("data:image/png;base64,{encoded}")}]}]})
            }
        };
        let effort = easydict_openai::responses_reasoning_effort(&self.s.ocr_model);
        let identity = (self.s.ocr_endpoint.clone(), self.s.ocr_model.clone());
        let incompatible = REJECTED
            .lock()
            .is_ok_and(|last| last.as_ref() == Some(&identity));
        let mut control = if self.s.ocr_enable_thinking || incompatible {
            None
        } else {
            match (self.protocol, effort) {
                (Protocol::Ollama, _) => Some(("think", json!(false))),
                (Protocol::Chat, Some(value)) => Some(("reasoning_effort", json!(value))),
                (Protocol::Chat, None) => Some(("thinking", json!({"type":"disabled"}))),
                (Protocol::Responses, Some(value)) => Some(("reasoning", json!({"effort":value}))),
                _ => None,
            }
        };
        if let Some((field, value)) = &control {
            body[*field] = value.clone();
        }
        let mut tokens = if self.s.ocr_enable_thinking {
            2048
        } else {
            512
        };
        let builder = Client::builder();
        let client = if local(&self.url) {
            builder.no_proxy()
        } else {
            builder
        }
        .timeout(Duration::from_secs(120))
        .connect_timeout(Duration::from_secs(10))
        .redirect(Policy::none())
        .build()
        .map_err(|_| "OCR 网络初始化失败")?;
        loop {
            if cancelled() {
                return Err("已停止等待".into());
            }
            match self.protocol {
                Protocol::Chat => body["max_tokens"] = json!(tokens),
                Protocol::Responses => body["max_output_tokens"] = json!(tokens),
                Protocol::Ollama => (),
            }
            let mut request = client.post(self.url.clone()).json(&body);
            if let Some(key) = &self.key {
                request = request.bearer_auth(key);
            }
            let response = request.send().map_err(|e| {
                if e.is_timeout() {
                    "OCR 请求超时"
                } else {
                    "OCR 请求失败，请检查服务与端点"
                }
            })?;
            let status = response.status();
            let mut bytes = Vec::new();
            response
                .take(4_194_305)
                .read_to_end(&mut bytes)
                .map_err(|_| "OCR 响应读取失败")?;
            if bytes.len() > 4_194_304 {
                return Err("OCR 响应过大".into());
            }
            if !status.is_success() {
                if let Some((field, _)) = control.take() {
                    if matches!(status.as_u16(), 400 | 422) && rejected(&bytes, field) {
                        if let Ok(mut last) = REJECTED.lock() {
                            *last = Some(identity.clone());
                        }
                        body.as_object_mut().unwrap().remove(field);
                        continue;
                    }
                }
                return Err(format!("OCR 服务返回 HTTP {}", status.as_u16()));
            }
            let v: Value = serde_json::from_slice(&bytes).map_err(|_| "OCR 响应不是有效 JSON")?;
            let (text, truncated) = parse(self.protocol, &v, tokens, control.is_none())?;
            if self.protocol != Protocol::Ollama && tokens < 4096 && truncated {
                tokens *= 2;
                continue;
            }
            if truncated {
                return Err("OCR 结果被截断，请缩小选区".into());
            }
            if text.is_empty() {
                return Err("未识别到文字，请重新框选".into());
            }
            return Ok(text);
        }
    }
}
fn rejected(bytes: &[u8], field: &str) -> bool {
    if let Ok(v) = serde_json::from_slice::<Value>(bytes) {
        if v["error"]["param"] == field {
            return true;
        }
    }
    let text = String::from_utf8_lossy(bytes).to_lowercase();
    if field == "think" && text.contains("does not support thinking") {
        return true;
    }
    let names_field = text
        .split(|c: char| !c.is_ascii_alphanumeric() && c != '_')
        .any(|s| s == field);
    names_field
        && [
            "unsupported",
            "not supported",
            "unknown",
            "unrecognized",
            "not permitted",
            "does not support",
            "invalid parameter",
        ]
        .iter()
        .any(|msg| text.contains(msg))
}
fn parse(
    protocol: Protocol,
    v: &Value,
    tokens: u64,
    may_reason: bool,
) -> Result<(String, bool), String> {
    let inferred = |count: &str, empty: bool| {
        v["usage"][count]
            .as_u64()
            .map(|used| used >= tokens)
            .unwrap_or(tokens < if empty && may_reason { 4096 } else { 2048 })
    };
    let (text, truncated) = match protocol {
        Protocol::Ollama => (
            v["response"]
                .as_str()
                .ok_or("Ollama 缺少识别结果")?
                .to_owned(),
            v["done_reason"] == "length",
        ),
        Protocol::Chat => {
            let c = &v["choices"][0];
            if c["finish_reason"] == "content_filter" || !c["message"]["refusal"].is_null() {
                return Err("OCR 请求被服务拒绝".into());
            }
            if !c.is_object() {
                return Err("OCR 响应缺少消息".into());
            }
            let text = c["message"]["content"].as_str().unwrap_or_default().trim();
            let truncated = match c["finish_reason"].as_str() {
                Some("length" | "max_tokens") => true,
                Some("stop") => false,
                None => inferred("completion_tokens", text.is_empty()),
                _ => return Err("视觉模型返回未完成的回答".into()),
            };
            (text.to_owned(), truncated)
        }
        Protocol::Responses => {
            if v["status"] == "failed" || !v["error"].is_null() {
                return Err("视觉模型识别失败".into());
            }
            let mut parts = vec![];
            for item in v["output"].as_array().into_iter().flatten() {
                if !item["type"].is_null() && item["type"] != "message" {
                    continue;
                }
                for part in item["content"].as_array().into_iter().flatten() {
                    if part["type"] == "refusal" {
                        return Err("OCR 请求被服务拒绝".into());
                    }
                    if part["type"].is_null() || part["type"] == "output_text" {
                        if let Some(t) = part["text"].as_str() {
                            parts.push(t);
                        }
                    }
                }
            }
            let text = v["output_text"]
                .as_str()
                .map(str::to_owned)
                .unwrap_or_else(|| parts.concat());
            let truncated = match v["status"].as_str() {
                Some("completed") => false,
                Some("incomplete") if v["incomplete_details"]["reason"] == "max_output_tokens" => {
                    true
                }
                None => inferred("output_tokens", text.trim().is_empty()),
                _ => return Err("视觉模型返回未完成的回答".into()),
            };
            (text, truncated)
        }
    };
    Ok((text.trim().to_owned(), truncated))
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn legacy_settings_alone_do_not_send_images() {
        let mut file = SettingsFile::defaults(std::path::Path::new("unused"));
        file.settings_mut().ocr_engine = 2;
        assert!(Service::new(&file).is_err());
        file.settings_mut().rust_ocr_allowed_endpoint = file.settings().ocr_endpoint.clone();
        assert!(Service::new(&file).is_ok());
        file.settings_mut().ocr_endpoint = "https://example.org/vision".into();
        assert!(Service::new(&file).is_err());
        assert!(endpoint("http://example.org/vision").is_err());
        assert!(endpoint("https://user:secret@example.org").is_err());
    }
    #[test]
    fn image_channels_and_alpha() {
        let bytes = STANDARD
            .decode(
                encode(ocr::Capture {
                    width: 1,
                    height: 1,
                    bgra: vec![11, 22, 33, 255],
                })
                .unwrap(),
            )
            .unwrap();
        let mut reader = png::Decoder::new(std::io::Cursor::new(bytes))
            .read_info()
            .unwrap();
        let mut rgba = [0; 4];
        reader.next_frame(&mut rgba).unwrap();
        assert_eq!(rgba, [33, 22, 11, 255]);
    }
    #[test]
    fn incomplete_messages_never_become_translation_inputs() {
        use Protocol::*;
        for reason in ["length", "max_tokens"] {
            assert!(
                parse(
                    Chat,
                    &json!({"choices":[{"finish_reason":reason}]}),
                    512,
                    false
                )
                .unwrap()
                .1
            );
        }
        let partial = json!({"output_text":"cut","usage":{"output_tokens":512}});
        assert!(parse(Responses, &partial, 512, false).unwrap().1);
        assert!(!parse(Responses, &partial, 1024, false).unwrap().1);
        assert!(
            parse(
                Responses,
                &json!({"status":"incomplete","incomplete_details":{"reason":"content_filter"}}),
                512,
                false
            )
            .is_err()
        );
        assert!(
            parse(
                Chat,
                &json!({"choices":[{"message":{"refusal":"no"}}]}),
                512,
                false
            )
            .is_err()
        );
        assert!(rejected(
            br#"{"error":{"param":"reasoning_effort"}}"#,
            "reasoning_effort"
        ));
        assert!(!rejected(b"unsupported reasoning_effort", "reasoning"));
    }
}
