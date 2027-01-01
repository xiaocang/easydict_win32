//! Device authorization stays inside a single Copilot SDK connection.
//! Never request a token, persist a device code, or accept plaintext storage.
use super::{INVALID, Result, Rpc, WorkDir, model_ids, transport};
use crate::{COPILOT, CopilotAccess, SettingsWindow, agent_cli};
use serde_json::{Value, json};
use slint::{ComponentHandle, Model, ModelRc, VecModel};
use std::{
    cell::RefCell,
    io::{BufRead, Write},
    rc::Rc,
    sync::{
        Arc,
        atomic::{AtomicBool, Ordering},
        mpsc,
    },
    time::{Duration, Instant},
};

const DEVICE: &str = "https://github.com/login/device";
const STOP: &str = "已取消登录";
const TIMEOUT: &str = "设备码已过期，请重新登录";
const NO_PLAIN: &str = "Copilot 要求明文保存凭据，已取消。请检查系统凭据存储。";
enum Prompt {
    Code(String),
    Choice(Vec<String>),
    Waiting,
}
struct Status {
    login: Option<String>,
    models: Result<Vec<String>>,
}

fn identity(v: &Value) -> Result<Option<String>> {
    match v["isAuthenticated"].as_bool().ok_or(INVALID)? {
        false => Ok(None),
        true => Ok(Some(
            v["login"]
                .as_str()
                .filter(|s| safe(s))
                .unwrap_or("")
                .to_owned(),
        )),
    }
}
fn safe(s: &str) -> bool {
    !s.is_empty()
        && s.len() <= 128
        && s.bytes()
            .all(|c| c.is_ascii_alphanumeric() || b"._-".contains(&c))
}
fn code(v: &Value) -> Result<&str> {
    if v["verificationUri"]
        .as_str()
        .map(|s| s.trim_end_matches('/'))
        != Some(DEVICE)
    {
        return Err("已拒绝非 GitHub 验证页面");
    }
    v["userCode"]
        .as_str()
        .filter(|s| {
            (6..=20).contains(&s.len())
                && s.bytes()
                    .all(|c| c.is_ascii_uppercase() || c.is_ascii_digit() || c == b'-')
        })
        .ok_or(INVALID)
}
struct Flow {
    cancelled: Arc<AtomicBool>,
    choices: mpsc::Receiver<usize>,
    notify: Box<dyn Fn(Prompt) + Send>,
}
impl Flow {
    fn wait(&self, duration: Duration, deadline: Instant, select: bool) -> Result<Option<usize>> {
        let start = Instant::now();
        loop {
            if self.cancelled.load(Ordering::Acquire) {
                return Err(STOP);
            }
            if Instant::now() >= deadline {
                return Err(TIMEOUT);
            }
            if !select && start.elapsed() >= duration {
                return Ok(None);
            }
            match self.choices.recv_timeout(Duration::from_millis(75)) {
                Ok(i) if select => return Ok(Some(i)),
                Err(mpsc::RecvTimeoutError::Disconnected) => return Err(STOP),
                _ => {}
            }
        }
    }
    fn authorize<R: BufRead, W: Write>(&self, rpc: &mut Rpc<R, W>, id: &str) -> Result<()> {
        if self.cancelled.load(Ordering::Acquire) {
            return Err(STOP);
        }
        let begun = rpc.call(
            "session.accounts.login.begin",
            json!({"sessionId":id,"kind":"gitHub","method":"device-code"}),
        )?;
        let flow = begun["flowId"]
            .as_str()
            .filter(|s| !s.is_empty() && s.len() <= 512)
            .ok_or(INVALID)?;
        let args = json!({"sessionId":id,"flowId":flow});
        let result = (|| {
            let mut step = begun["step"].clone();
            let mut interval = Duration::from_secs(5);
            let mut deadline = Instant::now() + Duration::from_secs(900);
            loop {
                let mut params = args.clone();
                match step["kind"].as_str() {
                    Some("device-code") => {
                        let value = code(&step)?;
                        interval =
                            Duration::from_secs(step["interval"].as_u64().unwrap_or(5).max(1));
                        let ttl = step["expiresIn"].as_u64().unwrap_or(900).min(900);
                        deadline = deadline.min(Instant::now() + Duration::from_secs(ttl));
                        (self.notify)(Prompt::Code(value.into()));
                        self.wait(interval, deadline, false)?;
                    }
                    Some("awaiting") => {
                        self.wait(interval, deadline, false)?;
                    }
                    Some("completed") => {
                        let result = &step["result"];
                        match result["status"].as_str() {
                            Some("completed") => return Ok(()),
                            Some("needs-account-selection") => {
                                let accounts = result["accounts"]
                                    .as_array()
                                    .filter(|a| !a.is_empty() && a.len() <= 128)
                                    .ok_or(INVALID)?;
                                let labels = accounts
                                    .iter()
                                    .map(|a| {
                                        let name = a["login"]
                                            .as_str()
                                            .filter(|s| safe(s))
                                            .ok_or(INVALID)?;
                                        let host = a["host"]
                                            .as_str()
                                            .filter(|s| safe(s))
                                            .ok_or(INVALID)?;
                                        Ok(format!("{name} · {host}"))
                                    })
                                    .collect::<Result<Vec<_>>>()?;
                                (self.notify)(Prompt::Choice(labels));
                                let index =
                                    self.wait(Duration::ZERO, deadline, true)?.ok_or(INVALID)?;
                                params["input"] = accounts
                                    .get(index)
                                    .and_then(|a| a["accountId"].as_str())
                                    .filter(|s| !s.is_empty() && s.len() <= 512)
                                    .ok_or(INVALID)?
                                    .into();
                                (self.notify)(Prompt::Waiting);
                            }
                            Some("needs-plaintext-consent") => return Err(NO_PLAIN),
                            _ => return Err(STOP),
                        }
                    }
                    Some("error") => return Err("GitHub 授权失败或已过期"),
                    _ => return Err("Copilot 请求了其他登录方式，请在 CLI 中完成登录"),
                }
                if self.cancelled.load(Ordering::Acquire) {
                    return Err(STOP);
                }
                step = rpc.call("session.accounts.login.advance", params)?;
            }
        })();
        if result.is_err() {
            let _ = rpc.call("session.accounts.login.cancel", args);
        }
        result
    }

    fn perform<R: BufRead, W: Write>(
        &self,
        rpc: &mut Rpc<R, W>,
        action: i32,
        expected: &str,
    ) -> Result<Status> {
        let mut login = identity(&rpc.call("auth.getStatus", json!({}))?)?;
        if self.cancelled.load(Ordering::Acquire) {
            return Err(STOP);
        }
        if action == 1 && login.is_none() {
            let id = rpc.create(agent_cli::DEFAULT_COPILOT, "Authentication only")?;
            let outcome = self.authorize(rpc, &id);
            let _ = rpc.call("session.delete", json!({"sessionId":id}));
            outcome?;
            (self.notify)(Prompt::Waiting);
            login = identity(&rpc.call("auth.getStatus", json!({}))?)?;
            if login.is_none() {
                return Err("未确认登录，请重新检查登录状态");
            }
        } else if action == 2 && login.is_some() {
            if login.as_deref() != Some(expected) || expected.is_empty() {
                return Err("账户已变化或无法确认身份，请重新检查登录状态");
            }
            if self.cancelled.load(Ordering::Acquire) {
                return Err(STOP);
            }
            let removed = rpc
                .call("account.logoutCurrent", json!({}))
                .is_ok_and(|v| v == true);
            login = identity(&rpc.call("auth.getStatus", json!({}))?)?;
            if !removed && login.as_deref() == Some(expected) {
                return Ok(Status {
                    login,
                    models: Err("未退出，请检查是否使用了外部凭据"),
                });
            }
        }
        let models = if login.is_some() {
            rpc.call("models.list", json!({})).and_then(model_ids)
        } else {
            Ok(vec![])
        };
        Ok(Status { login, models })
    }
}

pub(crate) fn model_choices(mut list: Vec<String>) -> ModelRc<slint::SharedString> {
    list.insert(0, "选择可用模型…".into());
    strings(list)
}
fn strings(items: Vec<String>) -> ModelRc<slint::SharedString> {
    ModelRc::new(VecModel::from(
        items.into_iter().map(Into::into).collect::<Vec<_>>(),
    ))
}
fn prompt(ui: &SettingsWindow, event: Prompt) {
    let view = ui.global::<CopilotAccess>();
    view.set_code(Default::default());
    view.set_choices(Default::default());
    match event {
        Prompt::Code(c) => {
            view.set_code(c.into());
            view.set_status(
                "仅在 github.com/login/device 输入下方设备码，完成后会自动刷新。".into(),
            );
        }
        Prompt::Choice(names) => {
            view.set_choices(strings(names));
            view.set_status("选择要使用的 GitHub 账户".into());
        }
        Prompt::Waiting => view.set_status("正在确认账户…".into()),
    }
}
fn finish(ui: &SettingsWindow, result: Result<Status>) {
    let v = ui.global::<CopilotAccess>();
    v.set_busy(false);
    v.set_code(Default::default());
    v.set_choices(Default::default());
    match result {
        Err(error) => v.set_status(error.into()),
        Ok(Status { login: None, .. }) => v.set_status("尚未登录 GitHub Copilot".into()),
        Ok(Status {
            login: Some(login),
            models,
        }) => {
            v.set_authenticated(true);
            v.set_login(login.as_str().into());
            let info = match models {
                Ok(list) => {
                    let count = list.len();
                    let picker = model_choices(list);
                    if v.get_scope() == -1 {
                        v.set_models(picker)
                    } else {
                        ui.set_account_models(picker)
                    }
                    format!("{count} 个可用模型")
                }
                Err(e) => e.to_owned(),
            };
            v.set_status(format!("已登录 {login} · {info}").into());
        }
    }
}
fn path(ui: &SettingsWindow, scope: i32) -> Option<String> {
    if scope == -1 {
        return (ui.get_copilot_enabled() && ui.get_copilot_consent())
            .then(|| ui.get_copilot_path().to_string());
    }
    if ui.get_account_index() != scope || ui.get_account_task() != 0 {
        return None;
    }
    let row = ui.get_accounts().row_data(usize::try_from(scope).ok()?)?;
    (row.provider == "copilot" && row.consent && !row.deleted).then(|| row.executable.to_string())
}
struct Active {
    cancel: Arc<AtomicBool>,
    tx: mpsc::Sender<usize>,
}
pub(crate) fn install(ui: &SettingsWindow) {
    let active = Rc::new(RefCell::new(None::<Active>));
    let view = ui.global::<CopilotAccess>();
    let state = active.clone();
    let weak = ui.as_weak();
    view.on_reset(move || {
        if let Some(old) = state.borrow_mut().take() {
            old.cancel.store(true, Ordering::Release)
        }
        if let Some(ui) = weak.upgrade() {
            let v = ui.global::<CopilotAccess>();
            v.set_scope(-2);
            v.set_busy(false);
            v.set_authenticated(false);
            v.set_status(Default::default());
            v.set_login(Default::default());
            v.set_code(Default::default());
            v.set_choices(Default::default());
            v.set_models(Default::default());
        }
    });
    let weak = ui.as_weak();
    view.on_open(move || {
        if let Some(ui) = weak.upgrade() {
            let v = ui.global::<CopilotAccess>();
            if !v.get_code().is_empty() && !easydict_windows::activation::open_web_url(DEVICE) {
                v.set_status("请手动打开 https://github.com/login/device".into());
            }
        }
    });
    let state = active.clone();
    let weak = ui.as_weak();
    view.on_choose(move |index| {
        if let Some(ui) = weak.upgrade()
            && let Some(current) = state.borrow().as_ref()
        {
            let v = ui.global::<CopilotAccess>();
            if (index as usize) < v.get_choices().row_count() {
                v.set_choices(Default::default());
                let _ = current.tx.send(index as usize);
            }
        }
    });
    let weak = ui.as_weak();
    view.on_request(move |scope, action| {
        let Some(ui) = weak.upgrade() else { return };
        let v = ui.global::<CopilotAccess>();
        if v.get_busy() || !(0..=2).contains(&action) {
            return;
        }
        if action == 2 && (v.get_scope() != scope || !v.get_authenticated()) {
            return;
        }
        let Some(custom) = path(&ui, scope) else {
            return;
        };
        let expected = v.get_login().to_string();
        v.invoke_reset();
        v.set_scope(scope);
        if scope >= 0
            || ui
                .get_accounts()
                .row_data(ui.get_account_index() as usize)
                .is_some_and(|row| row.provider == "copilot")
        {
            ui.set_account_models(Default::default());
            ui.set_account_status(Default::default());
        }
        v.set_busy(true);
        v.set_status("正在连接 Copilot CLI…".into());
        let (tx, rx) = mpsc::channel();
        let cancel = Arc::new(AtomicBool::new(false));
        *active.borrow_mut() = Some(Active {
            cancel: cancel.clone(),
            tx,
        });
        let weak = weak.clone();
        std::thread::spawn(move || {
            let result = (|| {
                if cancel.load(Ordering::Acquire) {
                    return Err(STOP);
                }
                let exe = agent_cli::locate(COPILOT, custom.trim())?;
                let observer = weak.clone();
                let flag = cancel.clone();
                let flow = Flow {
                    cancelled: cancel.clone(),
                    choices: rx,
                    notify: Box::new(move |event| {
                        let flag = flag.clone();
                        let _ = observer.upgrade_in_event_loop(move |ui| {
                            if !flag.load(Ordering::Acquire) {
                                prompt(&ui, event)
                            }
                        });
                    }),
                };
                let timeout = Duration::from_secs(if action == 1 { 930 } else { 35 });
                // Let the SDK send login.cancel and delete its session on normal
                // cancellation. A blocked RPC is still bounded by the job teardown.
                let stopping = std::cell::Cell::new(None::<Instant>);
                transport(
                    &exe,
                    &WorkDir::new()?,
                    &|| {
                        if !cancel.load(Ordering::Acquire) {
                            return false;
                        }
                        if action != 1 {
                            return true;
                        }
                        if let Some(at) = stopping.get() {
                            return at.elapsed() >= Duration::from_millis(350);
                        }
                        stopping.set(Some(Instant::now()));
                        false
                    },
                    timeout,
                    move |rpc| flow.perform(rpc, action, &expected),
                )
            })();
            let _ = weak.upgrade_in_event_loop(move |ui| {
                if !cancel.load(Ordering::Acquire) {
                    finish(&ui, result)
                }
            });
        });
    });
}

#[cfg(test)]
pub(crate) fn verify_transport(exe: &std::path::Path) {
    let (choose, choices) = mpsc::channel();
    let (tx, rx) = mpsc::channel();
    let flow = Flow {
        cancelled: Arc::new(AtomicBool::new(false)),
        choices,
        notify: Box::new(move |event| match event {
            Prompt::Code(value) => tx.send(value).unwrap(),
            Prompt::Choice(names) => {
                assert_eq!(names, ["first · github.com", "second · github.com"]);
                choose.send(1).unwrap();
            }
            Prompt::Waiting => {}
        }),
    };
    let result = transport(
        exe,
        &WorkDir::new().unwrap(),
        &|| false,
        Duration::from_secs(8),
        move |rpc| flow.perform(rpc, 1, ""),
    )
    .unwrap();
    assert_eq!(rx.try_recv().unwrap(), "TEST-ONLY");
    assert_eq!(result.login.as_deref(), Some("second"));
    assert_eq!(result.models.unwrap(), ["allowed"]);
}

#[cfg(test)]
pub(crate) fn verify_ui(ui: &SettingsWindow) {
    install(ui);
    let v = ui.global::<CopilotAccess>();
    ui.set_copilot_enabled(true);
    ui.set_copilot_consent(false);
    v.invoke_request(-1, 1);
    assert!(!v.get_busy());
    ui.set_copilot_consent(true);
    assert!(path(ui, -1).is_some());
    v.set_scope(-1);
    v.set_busy(true);
    prompt(ui, Prompt::Code("TEST-ONLY".into()));
    assert_eq!(v.get_code(), "TEST-ONLY");
    prompt(ui, Prompt::Choice(vec!["first".into(), "second".into()]));
    assert!(v.get_code().is_empty());
    assert_eq!(v.get_choices().row_count(), 2);
    finish(
        ui,
        Ok(Status {
            login: Some("second".into()),
            models: Ok(vec!["one".into()]),
        }),
    );
    assert!(v.get_authenticated() && !v.get_busy());
    assert_eq!(v.get_models().row_count(), 2);
    assert_eq!(v.get_models().row_data(1).unwrap(), "one");
    v.invoke_reset();
    assert!(v.get_login().is_empty() && !v.get_authenticated());
    assert_eq!(v.get_models().row_count(), 0);
    ui.set_copilot_enabled(false);
    ui.set_copilot_consent(false);
}

#[cfg(test)]
mod tests {
    use super::*;
    fn mock(replies: Vec<Value>) -> Rpc<std::io::Cursor<Vec<u8>>, Vec<u8>> {
        let mut bytes = Vec::new();
        for (i, result) in replies.into_iter().enumerate() {
            let data = json!({"jsonrpc":"2.0","id":i+1,"result":result}).to_string();
            write!(bytes, "Content-Length: {}\r\n\r\n{}", data.len(), data).unwrap();
        }
        Rpc {
            input: std::io::Cursor::new(bytes),
            output: Vec::new(),
            id: 0,
        }
    }
    fn flow() -> Flow {
        Flow {
            cancelled: Arc::new(AtomicBool::new(false)),
            choices: mpsc::channel().1,
            notify: Box::new(|_| {}),
        }
    }
    #[test]
    fn login_rejects_untrusted_url_expiry_and_plaintext_storage() {
        for (step, error) in [
            (
                json!({"kind":"device-code","verificationUri":"https://github.com.invalid/login/device","userCode":"TEST-ONLY"}),
                "已拒绝非 GitHub 验证页面",
            ),
            (
                json!({"kind":"device-code","verificationUri":DEVICE,"userCode":"TEST-ONLY","expiresIn":0}),
                TIMEOUT,
            ),
            (
                json!({"kind":"completed","result":{"status":"needs-plaintext-consent"}}),
                NO_PLAIN,
            ),
            (
                json!({"kind":"device-code","verificationUri":DEVICE,"userCode":"TEST\nONLY"}),
                INVALID,
            ),
        ] {
            let mut rpc = mock(vec![json!({"flowId":"f","step":step}), json!({})]);
            assert_eq!(flow().authorize(&mut rpc, "s"), Err(error));
            let output = String::from_utf8(rpc.output).unwrap();
            assert!(output.contains("session.accounts.login.cancel"));
            assert!(!output.contains("session.accounts.login.advance"));
        }
    }
    #[test]
    fn logout_requires_same_identity_and_rechecks_the_account() {
        let signed = json!({"isAuthenticated":true,"login":"first"});
        let mut changed = mock(vec![signed.clone()]);
        assert!(flow().perform(&mut changed, 2, "someone-else").is_err());
        assert_eq!(changed.id, 1);
        let mut rpc = mock(vec![
            signed.clone(),
            json!(true),
            json!({"isAuthenticated":false}),
        ]);
        assert_eq!(flow().perform(&mut rpc, 2, "first").unwrap().login, None);
        assert!(
            String::from_utf8(rpc.output)
                .unwrap()
                .contains("account.logoutCurrent")
        );
        let mut refused = mock(vec![signed.clone(), json!(false), signed.clone()]);
        let still = flow().perform(&mut refused, 2, "first").unwrap();
        assert_eq!(still.login.as_deref(), Some("first"));
        assert!(still.models.is_err());
        let mut next = mock(vec![
            signed,
            json!(true),
            json!({"isAuthenticated":true,"login":"second"}),
            json!({"models":[]}),
        ]);
        let status = flow().perform(&mut next, 2, "first").unwrap();
        assert_eq!(status.login.as_deref(), Some("second"));
        assert!(status.models.is_err());
    }
    #[test]
    fn cancellation_stops_device_polling() {
        let mut rpc = mock(vec![
            json!({"flowId":"f","step":{"kind":"device-code","verificationUri":DEVICE,"userCode":"TEST-ONLY"}}),
            json!({}),
        ]);
        let mut f = flow();
        let cancel = f.cancelled.clone();
        f.notify = Box::new(move |_| cancel.store(true, Ordering::Release));
        assert_eq!(f.authorize(&mut rpc, "s"), Err(STOP));
        assert!(
            String::from_utf8(rpc.output)
                .unwrap()
                .contains("session.accounts.login.cancel")
        );
    }
}
