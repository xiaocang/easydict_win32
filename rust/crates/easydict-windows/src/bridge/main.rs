//! Chrome and Firefox Native Messaging host. stdout is exclusively framed JSON.
#![windows_subsystem = "windows"]
mod registration;
use serde_json::{Value, json};
use std::{
    io::{self, Read, Write},
    path::PathBuf,
};

const OCR: &str = "ocr-translate";
const LIMIT: usize = 1024 * 1024;

fn serve(
    mut input: impl Read,
    mut output: impl Write,
    mut request: impl FnMut() -> bool,
) -> io::Result<()> {
    let mut buffer = Vec::new();
    loop {
        let mut header = [0; 4];
        if let Err(e) = input.read_exact(&mut header) {
            if e.kind() == io::ErrorKind::UnexpectedEof {
                return Ok(());
            }
            return Err(e);
        }
        let len = u32::from_le_bytes(header) as usize;
        if !(1..=LIMIT).contains(&len) {
            return Ok(());
        }
        buffer.resize(len, 0);
        input.read_exact(&mut buffer)?;
        let message = serde_json::from_slice::<Value>(&buffer).unwrap_or_default();
        let action = message["action"]
            .as_str()
            .filter(|s| s.len() <= 128)
            .unwrap_or_default();
        let success = action == OCR && request();
        let response = serde_json::to_vec(&json!({"action":action,"success":success}))?;
        output.write_all(&(response.len() as u32).to_le_bytes())?;
        output.write_all(&response)?;
        output.flush()?;
    }
}
fn main() {
    let Some(profile) = std::env::var_os("LOCALAPPDATA")
        .map(PathBuf::from)
        .filter(|p| p.is_absolute())
    else {
        return;
    };
    match std::env::args_os()
        .nth(1)
        .as_deref()
        .and_then(|arg| arg.to_str())
    {
        Some("--manage-chrome") => registration::manage(&profile, registration::Browser::Chrome),
        Some("--shell-status") => std::process::exit(easydict_windows::shell_menu::registrar(None)),
        Some("--shell-enable") => {
            std::process::exit(easydict_windows::shell_menu::registrar(Some(true)))
        }
        Some("--shell-disable") => {
            std::process::exit(easydict_windows::shell_menu::registrar(Some(false)))
        }
        Some("--manage-firefox") => registration::manage(&profile, registration::Browser::Firefox),
        _ => {
            let _ = serve(io::stdin().lock(), io::stdout().lock(), || {
                easydict_windows::activation::signal_ocr(&profile)
            });
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    fn frame(data: &[u8]) -> Vec<u8> {
        [&(data.len() as u32).to_le_bytes()[..], data].concat()
    }
    #[test]
    fn one_trigger_per_explicit_request() {
        let mut triggered = 0;
        let mut output = Vec::new();
        let valid = br#"{"action":"ocr-translate"}"#;
        let input = [
            frame(valid),
            frame(b"{}"),
            frame(b"bad"),
            frame(br#"{"action":"other"}"#),
            frame(valid),
        ]
        .concat();
        serve(input.as_slice(), &mut output, || {
            triggered += 1;
            triggered == 1
        })
        .unwrap();
        assert_eq!(triggered, 2);
        let mut rest = output.as_slice();
        for (success, action) in [
            (true, OCR),
            (false, ""),
            (false, ""),
            (false, "other"),
            (false, OCR),
        ] {
            let len = u32::from_le_bytes(rest[..4].try_into().unwrap()) as usize;
            let reply: Value = serde_json::from_slice(&rest[4..4 + len]).unwrap();
            assert_eq!(reply, json!({"action":action,"success":success}));
            rest = &rest[4 + len..];
        }
        assert!(rest.is_empty());
    }
    #[test]
    fn rejects_truncation_and_out_of_range_lengths() {
        for input in [vec![1, 0], vec![0; 4], vec![255; 4], vec![3, 0, 0, 0, 1]] {
            let mut output = Vec::new();
            let _ = serve(input.as_slice(), &mut output, || panic!());
            assert!(output.is_empty());
        }
    }
}
