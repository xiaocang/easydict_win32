//! UI Automation selected-text capture on a short-lived worker thread.

use std::sync::mpsc;
use std::thread;
use std::time::Duration;
use thiserror::Error;
use windows::Win32::System::Com::{
    CLSCTX_ALL, COINIT_MULTITHREADED, CoCreateInstance, CoInitializeEx, CoUninitialize,
};
use windows::Win32::UI::Accessibility::{
    CUIAutomation, IUIAutomation, IUIAutomationTextPattern, UIA_TextPatternId,
};

#[derive(Debug, Error)]
pub enum SelectionError {
    #[error("UI Automation initialization failed: {0}")]
    Initialization(String),
    #[error("UI Automation worker could not start: {0}")]
    Worker(String),
    #[error("timed out while reading the selected text")]
    Timeout,
    #[error("UI Automation could not read the selected text: {0}")]
    Automation(String),
}

/// Reads the focused element's selected text through UI Automation.
/// `Ok(None)` means the provider has no text pattern or an empty selection.
pub fn capture_selected_text(timeout: Duration) -> Result<Option<String>, SelectionError> {
    let (sender, receiver) = mpsc::sync_channel(1);
    thread::Builder::new()
        .name("easydict-uia-selection".into())
        .spawn(move || {
            let result = capture_in_thread();
            let _ = sender.send(result);
        })
        .map_err(|error| SelectionError::Worker(error.to_string()))?;
    match receiver.recv_timeout(timeout) {
        Ok(result) => result,
        Err(mpsc::RecvTimeoutError::Timeout) => Err(SelectionError::Timeout),
        Err(mpsc::RecvTimeoutError::Disconnected) => {
            Err(SelectionError::Worker("capture thread disconnected".into()))
        }
    }
}

fn capture_in_thread() -> Result<Option<String>, SelectionError> {
    let initialized = unsafe { CoInitializeEx(None, COINIT_MULTITHREADED) };
    if initialized.is_err() {
        return Err(SelectionError::Initialization(
            "COM apartment initialization failed".into(),
        ));
    }
    let result = capture_with_automation();
    unsafe {
        CoUninitialize();
    }
    result
}

fn capture_with_automation() -> Result<Option<String>, SelectionError> {
    let automation: IUIAutomation =
        unsafe { CoCreateInstance(&CUIAutomation, None, CLSCTX_ALL) }
            .map_err(|error| SelectionError::Automation(error.to_string()))?;
    let focused = match unsafe { automation.GetFocusedElement() } {
        Ok(element) => element,
        Err(_) => return Ok(None),
    };
    let pattern: Result<IUIAutomationTextPattern, _> =
        unsafe { focused.GetCurrentPatternAs(UIA_TextPatternId) };
    let Ok(pattern) = pattern else {
        return Ok(None);
    };
    let ranges = match unsafe { pattern.GetSelection() } {
        Ok(ranges) => ranges,
        Err(_) => return Ok(None),
    };
    let length = unsafe { ranges.Length() }
        .map_err(|error| SelectionError::Automation(error.to_string()))?;
    for index in 0..length {
        let Ok(range) = (unsafe { ranges.GetElement(index) }) else {
            continue;
        };
        if let Ok(text) = unsafe { range.GetText(-1) } {
            let text = text.to_string();
            if !text.trim().is_empty() {
                return Ok(Some(text));
            }
        }
    }
    Ok(None)
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    #[ignore = "reads the current desktop focus through UI Automation"]
    fn uia_capture_probe_does_not_crash() {
        match capture_selected_text(Duration::from_secs(2)) {
            Ok(Some(text)) => println!("selected character count={}", text.chars().count()),
            Ok(None) => println!("no selected text or no UIA text pattern"),
            Err(error) => println!("selection capture unavailable: {error}"),
        }
    }
}
