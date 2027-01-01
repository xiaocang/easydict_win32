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
