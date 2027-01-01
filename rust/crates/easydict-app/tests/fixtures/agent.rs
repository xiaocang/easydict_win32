//! Offline protocol fixture. Compiled directly by the CLI integration test.
use std::{
    env,
    io::{self, Read, Write},
    process::Command,
    thread,
    time::Duration,
};
fn main() {
    let args: Vec<_> = env::args().skip(1).collect();
    let has = |arg: &str| args.iter().any(|a| a == arg);
    assert!(!args.join(" ").contains("BANANA"));
    if has("--stdio") {
        assert!(has("--headless") && has("--no-auto-login") && has("--no-auto-update"));
        if env::current_exe().unwrap().file_name().unwrap() == "device.exe" {
            return device();
        }
        return copilot();
    }
    if has("stall") {
        if !has("child") {
            let mut child = Command::new(env::current_exe().unwrap())
                .args(["stall", "child"])
                .spawn()
                .unwrap();
            println!("{}", child.id());
            io::stdout().flush().unwrap();
            child.wait().unwrap();
        } else {
            thread::sleep(Duration::from_secs(15));
        }
        return;
    }
    if has("debug") && has("models") {
        println!(
            "{}",
            r#"{"models":[{"slug":"fixture-codex"},{"slug":"private","visibility":"hide"}]}"#
        );
        return;
    }
    if has("--help") && !has("exec") {
        println!("  --model <model> Choose 'fixture-claude' or 'sonnet'");
        return;
    }
    if has("--help") {
        println!(
            "--json --skip-git-repo-check --ephemeral --ignore-user-config --ignore-rules --sandbox --cd --config --disable --strict-config"
        );
        return;
    }
    if has("features") {
        println!("shell_tool stable true\nplugins stable true\nbrowser_use stable true");
        return;
    }
    let mut input = String::new();
    io::stdin().read_to_string(&mut input).unwrap();
    assert!(
        input.contains("Hello. Please translate this sentence into Chinese.")
            || input.to_lowercase().contains("banana")
    );
    if has("exec") {
        let instructions = std::fs::read_to_string("instructions.txt").unwrap();
        assert!(!instructions.contains("BANANA"));
        assert!(
            has("read-only")
                && has("--ephemeral")
                && has("--strict-config")
                && has("shell_tool")
                && has("browser_use")
                && has("plugins")
        );
        assert_eq!(args.last().unwrap(), "-");
        if has("fixture-high") {
            assert!(has("model_reasoning_effort=high"));
            println!(
                "{}",
                r#"{"type":"item.completed","item":{"type":"agent_message","text":"香蕉（高）"}}"#
            );
            return;
        }
        println!(
            "{}",
            r#"{"type":"item.completed","item":{"type":"reasoning","text":"hidden"}}"#
        );
        println!(
            "{}",
            if instructions.starts_with("Correct grammar") {
                r#"{"type":"item.completed","item":{"type":"agent_message","text":"Banana.\n---\nCapitalized."}}"#
            } else {
                r#"{"type":"item.completed","item":{"type":"agent_message","text":"香蕉"}}"#
            }
        );
    } else {
        assert!(
            has("-p")
                && has("--safe-mode")
                && has("--no-session-persistence")
                && has("--strict-mcp-config")
        );
        assert!(
            args.windows(2)
                .any(|p| p[0] == "--tools" && p[1].is_empty())
        );
        assert_eq!(env::var("MAX_THINKING_TOKENS").unwrap(), "0");
        println!(
            "{}",
            r#"{"type":"stream_event","event":{"type":"content_block_delta","delta":{"type":"text_delta","text":"香"}}}"#
        );
        println!(
            "{}",
            r#"{"type":"stream_event","event":{"type":"content_block_delta","delta":{"type":"text_delta","text":"蕉"}}}"#
        );
        println!(
            "{}",
            r#"{"type":"result","is_error":false,"result":"香蕉"}"#
        );
    }
}

fn copilot() {
    use std::io::BufRead;
    let mut input = io::stdin().lock();
    let mut session = String::new();
    let mut grammar = false;
    for (index, method) in [
        "connect",
        "auth.getStatus",
        "session.create",
        "session.options.update",
        "session.sendAndWait",
        "session.delete",
    ]
    .iter()
    .enumerate()
    {
        let mut header = String::new();
        input.read_line(&mut header).unwrap();
        let n = header
            .trim()
            .strip_prefix("Content-Length: ")
            .unwrap()
            .parse()
            .unwrap();
        let mut sep = String::new();
        input.read_line(&mut sep).unwrap();
        assert_eq!(sep, "\r\n");
        let mut data = vec![0; n];
        input.read_exact(&mut data).unwrap();
        let msg = String::from_utf8(data).unwrap();
        let listing = index == 2 && msg.contains("\"models.list\"");
        assert!(listing || msg.contains(&format!("\"method\":\"{method}\"")));
        let result = match index {
            0 => r#"{"protocolVersion":4}"#,
            1 => r#"{"isAuthenticated":true}"#,
            2 if listing => {
                r#"{"models":[{"id":"fixture-copilot"},{"id":"private","policy":{"state":"disabled"}}]}"#
            }
            2 => {
                assert!(
                    msg.contains("\"availableTools\":[]")
                        && msg.contains("\"enableConfigDiscovery\":false")
                );
                grammar = msg.contains("Correct grammar");
                let id = msg
                    .split("\"sessionId\":\"")
                    .nth(1)
                    .unwrap()
                    .split('"')
                    .next()
                    .unwrap();
                session = format!("{{\"sessionId\":\"{id}\"}}");
                &session
            }
            3 => {
                assert!(msg.contains("\"skipCustomInstructions\":true"));
                r#"{"success":true}"#
            }
            4 => {
                assert!(msg.contains("BANANA & % ! 中文"));
                send_frame(r#"{"jsonrpc":"2.0","method":"session.event","params":{}}"#);
                if grammar {
                    r#"{"response":{"type":"assistant.message","data":{"content":"Banana.\n---\nCapitalized."}}}"#
                } else {
                    r#"{"response":{"type":"assistant.message","data":{"content":"香蕉"}}}"#
                }
            }
            _ => {
                assert!(msg.contains(&session));
                r#"{"success":true}"#
            }
        };
        send_frame(&format!(
            r#"{{"jsonrpc":"2.0","id":{},"result":{result}}}"#,
            index + 1
        ));
        if listing {
            return;
        }
    }
}
fn send_frame(msg: &str) {
    print!("Content-Length: {}\r\n\r\n{}", msg.len(), msg);
    io::stdout().flush().unwrap();
}

fn device() {
    use std::io::BufRead;
    let mut input = io::stdin().lock();
    let mut session = String::new();
    for (index, method) in [
        "connect",
        "auth.getStatus",
        "session.create",
        "session.accounts.login.begin",
        "session.accounts.login.advance",
        "session.accounts.login.advance",
        "session.delete",
        "auth.getStatus",
        "models.list",
    ]
    .iter()
    .enumerate()
    {
        let mut header = String::new();
        input.read_line(&mut header).unwrap();
        let size = header
            .trim()
            .strip_prefix("Content-Length: ")
            .unwrap()
            .parse()
            .unwrap();
        header.clear();
        input.read_line(&mut header).unwrap();
        let mut data = vec![0; size];
        input.read_exact(&mut data).unwrap();
        let msg = String::from_utf8(data).unwrap();
        assert!(msg.contains(&format!("\"method\":\"{method}\"")));
        if (3..=6).contains(&index) {
            assert!(msg.contains(&session));
        }
        let created;
        let result = match index {
            0 => r#"{"protocolVersion":4}"#,
            1 => r#"{"isAuthenticated":false}"#,
            2 => {
                assert!(
                    msg.contains("\"availableTools\":[]")
                        && msg.contains("\"enableConfigDiscovery\":false")
                );
                session = msg
                    .split("\"sessionId\":\"")
                    .nth(1)
                    .unwrap()
                    .split('"')
                    .next()
                    .unwrap()
                    .to_owned();
                created = format!("{{\"sessionId\":\"{session}\"}}");
                &created
            }
            3 => {
                assert!(
                    msg.contains("\"kind\":\"gitHub\"")
                        && msg.contains("\"method\":\"device-code\"")
                );
                r#"{"flowId":"flow","step":{"kind":"device-code","userCode":"TEST-ONLY","verificationUri":"https://github.com/login/device","interval":1,"expiresIn":15}}"#
            }
            4 => {
                assert!(msg.contains("\"flowId\":\"flow\"") && !msg.contains("\"input\""));
                r#"{"kind":"completed","result":{"status":"needs-account-selection","accounts":[{"login":"first","accountId":"id1","host":"github.com"},{"login":"second","accountId":"id2","host":"github.com"}]}}"#
            }
            5 => {
                assert!(msg.contains("\"input\":\"id2\""));
                r#"{"kind":"completed","result":{"status":"completed"}}"#
            }
            6 => r#"{"success":true}"#,
            7 => r#"{"isAuthenticated":true,"login":"second"}"#,
            _ => r#"{"models":[{"id":"allowed"},{"id":"private","policy":{"state":"disabled"}}]}"#,
        };
        send_frame(&format!(
            r#"{{"jsonrpc":"2.0","id":{},"result":{result}}}"#,
            index + 1
        ));
    }
}
