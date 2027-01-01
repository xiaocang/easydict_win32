//! Copilot SDK v4 over stdio. A process owns one isolated, tool-free session.
#[path = "access.rs"]
pub(super) mod access;
use super::{WorkDir, runner, valid};
use serde_json::{Value, json};
use std::{
    io::{BufRead, BufReader, Read, Write},
    os::windows::process::CommandExt,
    path::Path,
    process::{Command, Stdio},
    sync::mpsc,
    thread,
    time::{Duration, Instant},
};
use windows_sys::Win32::System::Threading::{CREATE_NO_WINDOW, CREATE_SUSPENDED};
type Result<T> = std::result::Result<T, &'static str>;
const FAILED: &str = "Copilot 请求失败，请检查登录状态、模型和运行时版本";
const INVALID: &str = "Copilot 返回了无效的协议数据";

fn frame(input: &mut impl BufRead) -> Result<Value> {
    let mut headers = input.take(4096);
    let mut len = None;
    loop {
        let mut line = String::new();
        if headers.read_line(&mut line).map_err(|_| INVALID)? == 0 {
            return Err(FAILED);
        }
        if line == "\r\n" {
            break;
        }
        let (key, value) = line.split_once(':').ok_or(INVALID)?;
        if key.eq_ignore_ascii_case("content-length") {
            if len.is_some() {
                return Err(INVALID);
            }
            len = Some(value.trim().parse::<usize>().map_err(|_| INVALID)?);
        }
    }
    let mut bytes = vec![0; len.filter(|n| *n <= 8 * 1024 * 1024).ok_or(INVALID)?];
    input.read_exact(&mut bytes).map_err(|_| INVALID)?;
    serde_json::from_slice(&bytes).map_err(|_| INVALID)
}
struct Rpc<R, W> {
    input: R,
    output: W,
    id: u32,
}
impl<R: BufRead, W: Write> Rpc<R, W> {
    fn call(&mut self, method: &str, params: Value) -> Result<Value> {
        self.id += 1;
        let msg = json!({"jsonrpc":"2.0","method":method,"id":self.id,"params":params}).to_string();
        write!(self.output, "Content-Length: {}\r\n\r\n{}", msg.len(), msg)
            .and_then(|_| self.output.flush())
            .map_err(|_| FAILED)?;
        loop {
            let mut v = frame(&mut self.input)?;
            if v["jsonrpc"] != "2.0" {
                return Err(INVALID);
            }
            if v.get("method").is_some() {
                // Ignore notifications. Never authorize a server-initiated tool or permission request.
                if v.get("id").is_some() {
                    return Err("已拒绝 Copilot 的额外操作请求");
                }
                continue;
            }
            if v["id"] != self.id {
                return Err(INVALID);
            }
            if v.get("error").is_some() {
                return Err(FAILED);
            }
            return v.get_mut("result").map(Value::take).ok_or(INVALID);
        }
    }
    fn create(&mut self, model: &str, system: &str) -> Result<String> {
        let id = uuid::Uuid::new_v4().to_string();
        let session = self.call(
            "session.create",
            json!({
               "sessionId":id,"model":model,"enableConfigDiscovery":false,
               "systemMessage":{"mode":"replace","content":system},
               "tools":{"availableTools":[]},"permissions":{"request":true},
               "skills":{"enabled":false},"hooks":{"enableRepositoryHooks":false},
               "instructions":{"onDemandDiscovery":false},"github":{"telemetryEnabled":false},
               "mcp":{"oauthTokenStorage":"in-memory"},"git":{"enableHostGitOperations":false},
               "state":{"skipEmbeddingRetrieval":true,"embeddingCacheStorage":"in-memory",
               "enableCrossSessionStore":false,"memory":{"enabled":false}}
            }),
        )?;
        if session["sessionId"] != id {
            return Err(INVALID);
        }
        Ok(id)
    }

    fn session(&mut self, model: String, system: String, user: String) -> Result<String> {
        let id = self.create(&model, &system)?;
        let result = (|| {
            let opts=self.call("session.options.update",json!({
                "sessionId":id,"plugins":{"installed":[]},"skills":{"includedBuiltinSkills":[]},
                "instructions":{"skipCustomInstructions":true},"agents":{"localDiscoveryOnly":true},
                "git":{"coauthorEnabled":false},"tools":{"manageScheduleEnabled":false}
            }))?;
            if opts["success"] != true {
                return Err(FAILED);
            }
            let reply = self.call("session.sendAndWait", json!({"sessionId":id,"prompt":user}))?;
            let message = &reply["response"];
            if message["type"] != "assistant.message" || !message["agentId"].is_null() {
                return Err(FAILED);
            }
            message["data"]["content"]
                .as_str()
                .map(str::to_owned)
                .ok_or(FAILED)
        })();
        let _ = self.call("session.delete", json!({"sessionId":id}));
        result
    }
}

type Client = Rpc<BufReader<std::io::Take<std::process::ChildStdout>>, std::process::ChildStdin>;
fn run<T: Send + 'static>(
    path: &Path,
    dir: &WorkDir,
    cancel: &dyn Fn() -> bool,
    timeout: Duration,
    op: impl FnOnce(&mut Client) -> Result<T> + Send + 'static,
) -> Result<T> {
    transport(path, dir, cancel, timeout, move |rpc| {
        if rpc.call("auth.getStatus", json!({}))?["isAuthenticated"] != true {
            return Err("请先登录 GitHub Copilot CLI");
        }
        op(rpc)
    })
}

fn transport<T: Send + 'static>(
    path: &Path,
    dir: &WorkDir,
    cancel: &dyn Fn() -> bool,
    timeout: Duration,
    op: impl FnOnce(&mut Client) -> Result<T> + Send + 'static,
) -> Result<T> {
    if cancel() {
        return Err("查询已取消");
    }
    let mut child = Command::new(path)
        .args([
            "--headless",
            "--no-auto-update",
            "--stdio",
            "--no-auto-login",
        ])
        .current_dir(&dir.0)
        .creation_flags(CREATE_NO_WINDOW | CREATE_SUSPENDED)
        .env_remove("NODE_OPTIONS")
        .env("COPILOT_OTEL_ENABLED", "false")
        .stdin(Stdio::piped())
        .stdout(Stdio::piped())
        .stderr(Stdio::null())
        .spawn()
        .map_err(|_| FAILED)?;
    let job = runner::attach(&child);
    let result = (|| {
        if job.is_none() {
            return Err("无法隔离 Copilot 进程");
        }
        let mut rpc = Rpc {
            input: BufReader::new(child.stdout.take().unwrap().take(32 * 1024 * 1024)),
            output: child.stdin.take().unwrap(),
            id: 0,
        };
        let (tx, rx) = mpsc::channel();
        thread::Builder::new()
            .spawn(move || {
                let _ = tx.send((|| {
                    if rpc.call("connect", json!({}))?["protocolVersion"] != 4 {
                        return Err("需要支持协议版本 4 的 GitHub Copilot");
                    }
                    op(&mut rpc)
                })());
            })
            .map_err(|_| FAILED)?;
        let start = Instant::now();
        loop {
            if cancel() {
                return Err("查询已取消");
            }
            if start.elapsed() >= timeout {
                return Err("Copilot 请求超时");
            }
            match rx.recv_timeout(Duration::from_millis(25)) {
                Ok(v) => return v,
                Err(mpsc::RecvTimeoutError::Timeout) => (),
                Err(_) => return Err(FAILED),
            }
        }
    })();
    drop(job);
    let _ = child.kill();
    let _ = child.wait();
    result
}
pub(super) fn models(path: &Path, cancel: &dyn Fn() -> bool) -> Result<Vec<String>> {
    run(
        path,
        &WorkDir::new()?,
        cancel,
        Duration::from_secs(25),
        |rpc| model_ids(rpc.call("models.list", json!({}))?),
    )
}
fn model_ids(response: Value) -> Result<Vec<String>> {
    let mut models = Vec::new();
    for model in response["models"].as_array().ok_or(INVALID)? {
        if let Some(id) = model["id"].as_str()
            && valid(id)
            && model["policy"]["state"] != "disabled"
            && !models.iter().any(|v| v == id)
        {
            models.push(id.to_owned())
        }
    }
    if models.is_empty() {
        return Err("Copilot 没有可用模型");
    }
    Ok(models)
}
pub(super) fn complete(
    path: &Path,
    dir: &WorkDir,
    model: String,
    system: String,
    user: String,
    cancel: &dyn Fn() -> bool,
) -> Result<String> {
    run(path, dir, cancel, Duration::from_secs(120), move |rpc| {
        rpc.session(model, system, user)
    })
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn malformed_frames_and_server_requests_fail_closed() {
        for s in [
            "Content-Length: 99999999\r\n\r\n",
            "Content-Length: 2\r\nContent-Length: 2\r\n\r\n{}",
            "Content-Length: 3\r\n\r\n{}",
        ] {
            assert!(frame(&mut s.as_bytes()).is_err());
        }
        for msg in [
            r#"{"jsonrpc":"2.0","id":1,"method":"permission.request"}"#,
            r#"{"jsonrpc":"2.0","id":2,"result":true}"#,
            r#"{"jsonrpc":"2.0","id":1,"error":{"message":"private input"}}"#,
        ] {
            let buf = format!("Content-Length: {}\r\n\r\n{}", msg.len(), msg);
            let mut rpc = Rpc {
                input: buf.as_bytes(),
                output: Vec::new(),
                id: 0,
            };
            assert!(
                !rpc.call("connect", json!({}))
                    .unwrap_err()
                    .contains("private")
            );
        }
    }
}
