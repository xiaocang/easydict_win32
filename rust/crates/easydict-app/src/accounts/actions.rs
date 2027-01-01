//! Test only the selected draft. No persistence, query history or translation cache.
use super::*;
use easydict_openai::catalog::Source;
use slint::{ComponentHandle, Model, VecModel};
use std::{cell::RefCell, rc::Rc, time::Instant};

struct DraftRequest {
    account: Account,
    key: String,
}
enum Outcome {
    Models(Vec<String>),
    Test(u128),
}
type Result<T> = std::result::Result<T, &'static str>;

fn prepare(file: &SettingsFile, mut row: AccountDraft, refresh: bool) -> Result<DraftRequest> {
    if row.deleted {
        return Err("请先取消删除");
    }
    let base = builtin_index(&row.provider)
        .filter(|&i| supported(i))
        .ok_or("未知账户类型")?;
    let mut staged = file.clone();
    let mut value = if row.fresh {
        serde_json::json!({"ProfileId":row.id.as_str(),"ProviderType":row.provider.as_str(),"ServiceId":format!("ai-profile:{}",row.id),"Name":row.label.as_str(),"Configuration":{}})
    } else {
        file.ai_profiles()?
            .iter()
            .find(|p| {
                p["ProfileId"] == row.id.as_str() && p["ProviderType"] == row.provider.as_str()
            })
            .cloned()
            .ok_or("账户已更改，请重新打开设置")?
    };
    // Validate the submitted fields even when they equal the persisted values.
    // Listing models must work before the first model is chosen.
    row.fresh = true;
    let cli = matches!(base, CLAUDE | CODEX | COPILOT);
    if cli && !row.consent {
        return Err("请先确认允许该账户调用命令行程序");
    }
    row.active = !refresh || cli;
    if refresh && cli && row.model.trim().is_empty() {
        row.model = "catalog".into();
    }
    editor::update(&mut staged, &mut value, &row, base)?;
    let mut profile: Profile = serde_json::from_value(value).map_err(|_| "账户配置无效")?;
    profile.is_enabled = true;
    let secret_field = format!("AiProfileSecret:{}:apiKey", profile.profile_id);
    let key = if matches!(base, 10 | CLAUDE | CODEX | COPILOT) || refresh && base == 6 {
        String::new()
    } else {
        credentials::unprotect_or_plaintext(staged.raw_string(&secret_field).unwrap_or_default())
            .map_err(|_| "无法读取密钥，请重新填写")?
    };
    if !refresh
        && !matches!(base, 10 | 12 | MAGPIE | CLAUDE | CODEX | COPILOT)
        && key.trim().is_empty()
    {
        return Err("请先填写账户密钥");
    }
    let account = Account {
        label: profile.name.clone(),
        profile,
        base,
        secret_field,
        scope: String::new(),
    };
    Ok(DraftRequest { account, key })
}

impl DraftRequest {
    fn run(&self, refresh: bool, cancel: &AtomicBool) -> Result<Outcome> {
        if cancel.load(Ordering::Acquire) {
            return Err("已取消");
        }
        let a = &self.account;
        if refresh {
            let endpoint = a.value("endpoint", "");
            let models = match a.base {
                CLAUDE | CODEX | COPILOT => a
                    .cli()
                    .unwrap()
                    .models(a.base, &|| cancel.load(Ordering::Acquire))?,
                MAGPIE => a.gateway(&self.key).models(cancel)?,
                base => {
                    let source = match base {
                        2 => Source::DeepSeek,
                        4 => Source::Zhipu,
                        5 => Source::Kimi,
                        6 => Source::OpenRouter,
                        10 => Source::Ollama(endpoint),
                        11 => Source::OrcaRouter,
                        13 => Source::OpenAi(endpoint),
                        _ => return Err("该账户不支持模型列表"),
                    };
                    source.fetch(&self.key, cancel)?
                }
            };
            if models.is_empty() {
                return Err("没有可用模型，请手动填写模型 ID");
            }
            return Ok(Outcome::Models(models));
        }
        let start = Instant::now();
        let request = TranslationRequest::new(
            "Hello. Please translate this sentence into Chinese.",
            "en",
            "zh",
        );
        let cancelled = || cancel.load(Ordering::Acquire);
        let result = if let Some(cli) = a.cli() {
            cli.query(a.base, &request, |_| {}, &cancelled)?
        } else {
            a.translate(&self.key, &request, |_| {}, &cancelled)
                .map_err(|_| "测试失败，请检查端点、密钥、模型和网络")?
        };
        if result.text.trim().is_empty() {
            return Err("服务未返回译文");
        }
        Ok(Outcome::Test(start.elapsed().as_millis()))
    }
}

fn finish(ui: &SettingsWindow, ticket: i32, result: Result<Outcome>) {
    if ticket != ui.get_account_ticket() {
        return;
    }
    ui.set_account_task(0);
    let message = match result {
        Ok(Outcome::Models(models)) => {
            let count = models.len();
            ui.set_account_models(
                Rc::new(VecModel::from(
                    models
                        .into_iter()
                        .map(slint::SharedString::from)
                        .collect::<Vec<_>>(),
                ))
                .into(),
            );
            format!("已加载 {count} 个模型。选择后保存设置。")
        }
        Ok(Outcome::Test(ms)) => format!("测试成功 · {ms} ms"),
        Err(e) => e.into(),
    };
    ui.set_account_status(message.into());
}

pub(crate) fn install_actions(ui: &SettingsWindow, file: Arc<Mutex<SettingsFile>>) {
    let current = Rc::new(RefCell::new(None::<Arc<AtomicBool>>));
    let weak = ui.as_weak();
    let active = current.clone();
    ui.on_reset_account_action(move || {
        if let Some(flag) = active.borrow_mut().take() {
            flag.store(true, Ordering::Release)
        }
        if let Some(ui) = weak.upgrade() {
            ui.set_account_ticket(ui.get_account_ticket().wrapping_add(1));
            ui.set_account_task(0);
            ui.set_account_status(Default::default());
            ui.set_account_models(Default::default());
        }
    });
    let weak = ui.as_weak();
    let workers = Arc::new(AtomicUsize::new(0));
    ui.on_account_action(move |refresh| {
        let Some(ui) = weak.upgrade() else { return };
        if ui.get_account_task() != 0 {
            return;
        }
        let Some(row) = ui.get_accounts().row_data(ui.get_account_index() as usize) else {
            return;
        };
        let ticket = ui.get_account_ticket().wrapping_add(1);
        ui.set_account_ticket(ticket);
        if workers.load(Ordering::Acquire) >= 2 {
            return finish(&ui, ticket, Err("请稍候，前面的请求仍在结束"));
        }
        let prepared = file
            .lock()
            .map_err(|_| "无法读取设置")
            .and_then(|f| prepare(&f, row, refresh));
        let request = match prepared {
            Ok(req) => req,
            Err(e) => return finish(&ui, ticket, Err(e)),
        };
        let flag = Arc::new(AtomicBool::new(false));
        current.replace(Some(flag.clone()));
        ui.set_account_task(if refresh { 2 } else { 1 });
        ui.set_account_status(
            if refresh {
                "正在刷新模型…"
            } else {
                "正在测试账户…"
            }
            .into(),
        );
        let weak = weak.clone();
        let workers = workers.clone();
        workers.fetch_add(1, Ordering::AcqRel);
        std::thread::spawn(move || {
            let result = request.run(refresh, &flag);
            workers.fetch_sub(1, Ordering::AcqRel);
            if !flag.load(Ordering::Acquire) {
                let _ = weak.upgrade_in_event_loop(move |ui| finish(&ui, ticket, result));
            }
        });
    });
}

#[cfg(test)]
pub(super) fn verify(ui: &SettingsWindow) {
    let file = SettingsFile::defaults(std::path::Path::new("fixture"));
    install_actions(ui, Arc::new(Mutex::new(file.clone())));
    editor::populate(ui, &file);
    ui.invoke_add_account(0);
    ui.invoke_account_action(false);
    assert_eq!(ui.get_account_task(), 0);
    assert!(ui.get_account_status().contains("密钥"));
    let ticket = ui.get_account_ticket();
    let mut row = ui.get_accounts().row_data(0).unwrap();
    row.model = "keep-this".into();
    ui.get_accounts().set_row_data(0, row);
    finish(ui, ticket, Ok(Outcome::Models(vec!["new".into()])));
    assert_eq!(ui.get_account_models().row_count(), 1);
    assert_eq!(ui.get_accounts().row_data(0).unwrap().model, "keep-this");
    ui.invoke_add_account(1);
    finish(ui, ticket, Ok(Outcome::Models(vec!["stale".into()])));
    assert_eq!(ui.get_account_models().row_count(), 0);
    assert!(ui.get_account_status().is_empty());
}
#[cfg(test)]
mod tests {
    use super::*;
    use std::{
        io::{BufRead, BufReader, Read, Write},
        net::TcpListener,
    };
    fn row(url: &str) -> AccountDraft {
        AccountDraft {
            provider: "openai".into(),
            id: "one".into(),
            label: "Draft".into(),
            secret: "typed-key".into(),
            model: "draft-model".into(),
            endpoint: url.into(),
            fresh: true,
            active: true,
            temperature: "0.7".into(),
            format: 1,
            ..Default::default()
        }
    }
    #[test]
    fn cli_drafts_require_explicit_consent_even_for_discovery() {
        let file = SettingsFile::defaults(std::path::Path::new("unused"));
        for base in [CLAUDE, CODEX, COPILOT] {
            let mut draft = row("");
            draft.provider = ENGINE_IDS[base as usize].into();
            draft.cli = true;
            draft.effort = "high".into();
            draft.model = "fixture".into();
            for refresh in [true, false] {
                assert!(
                    matches!(prepare(&file,draft.clone(),refresh),Err(e) if e.contains("允许"))
                );
                draft.consent = true;
                let request = prepare(&file, draft.clone(), refresh).unwrap();
                assert!(request.key.is_empty());
                let c = request.account.cli().unwrap();
                assert!(c.enabled);
                assert_eq!(c.effort, if base == CODEX { "high" } else { "none" });
                draft.consent = false;
            }
        }
    }
    #[test]
    fn test_and_refresh_use_only_the_selected_draft() {
        let listener = TcpListener::bind("127.0.0.1:0").unwrap();
        let endpoint = format!(
            "http://{}/custom/v1/chat/completions",
            listener.local_addr().unwrap()
        );
        let file = SettingsFile::defaults(std::path::Path::new("not-written"));
        let server = std::thread::spawn(move || {
            for refresh in [true, false] {
                let (mut stream, _) = listener.accept().unwrap();
                let mut reader = BufReader::new(&stream);
                let mut headers = String::new();
                loop {
                    let mut line = String::new();
                    assert!(reader.read_line(&mut line).unwrap() > 0);
                    if line == "\r\n" {
                        break;
                    }
                    headers.push_str(&line.to_ascii_lowercase());
                }
                assert!(headers.contains("authorization: bearer typed-key"));
                let (kind, body) = if refresh {
                    assert!(headers.starts_with("get /custom/v1/models "));
                    ("application/json", r#"{"data":[{"id":"remote-name"}]}"#)
                } else {
                    assert!(headers.starts_with("post /custom/v1/chat/completions "));
                    let n = headers
                        .lines()
                        .find_map(|l| l.strip_prefix("content-length: "))
                        .unwrap()
                        .parse()
                        .unwrap();
                    let mut buf = vec![0; n];
                    reader.read_exact(&mut buf).unwrap();
                    let payload: serde_json::Value = serde_json::from_slice(&buf).unwrap();
                    assert_eq!(payload["model"], "draft-model");
                    assert_eq!(payload["temperature"], 0.7);
                    assert!(
                        payload["messages"][1]["content"]
                            .as_str()
                            .unwrap()
                            .contains("Hello. Please translate this sentence into Chinese.")
                    );
                    (
                        "text/event-stream",
                        "data: {\"choices\":[{\"delta\":{\"content\":\"你好\"}}]}\n\ndata: [DONE]\n\n",
                    )
                };
                write!(stream,"HTTP/1.1 200 OK\r\nContent-Type: {kind}\r\nContent-Length: {}\r\nConnection: close\r\n\r\n{body}",body.len()).unwrap();
            }
        });
        let cancel = AtomicBool::new(false);
        let mut draft = row(&endpoint);
        draft.model = Default::default();
        let catalog = prepare(&file, draft, true).unwrap();
        assert!(matches!(catalog.run(true,&cancel),Ok(Outcome::Models(m)) if m==["remote-name"]));
        let test = prepare(&file, row(&endpoint), false).unwrap();
        assert!(matches!(test.run(false, &cancel), Ok(Outcome::Test(_))));
        server.join().unwrap();
        assert!(file.ai_profiles().unwrap().is_empty());
        assert!(file.raw_string("AiProfileSecret:one:apiKey").is_none());
    }
    #[test]
    fn saved_key_never_follows_a_draft_endpoint_change() {
        let mut file = SettingsFile::defaults(std::path::Path::new("fixture"));
        let endpoint = "https://first.invalid/v1/responses";
        file.set_ai_profiles(vec![serde_json::json!({"Name":"Draft","ProfileId":"one","ServiceId":"ai-profile:one","ProviderType":"openai","Configuration":{"endpoint":endpoint}})]);
        file.set_raw_string(
            "AiProfileSecret:one:apiKey",
            credentials::protect("existing").unwrap(),
        );
        let mut draft = row(endpoint);
        draft.fresh = false;
        draft.secret = Default::default();
        assert_eq!(
            prepare(&file, draft.clone(), false).unwrap().key,
            "existing"
        );
        draft.endpoint = "https://other.invalid/v1/responses".into();
        for refresh in [true, false] {
            assert!(prepare(&file, draft.clone(), refresh).is_err());
        }
        draft.clear_key = true;
        assert!(prepare(&file, draft.clone(), true).unwrap().key.is_empty());
        assert!(prepare(&file, draft, false).is_err());
    }
}
