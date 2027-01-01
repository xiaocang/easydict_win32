use super::*;

const KEY: &str = "AcknowledgedHotkeyRegistrationWarnings";

pub(super) struct Notice {
    signature: String,
    message: String,
}

impl Notice {
    pub fn new(keys: Shortcuts<'_>, failures: &[HotkeyFailure]) -> Self {
        let mut signature = std::collections::BTreeSet::new();
        let mut lines = Vec::new();
        for failure in failures {
            let (index, name) = match failure.slot {
                HotkeySlot::Show => (0, "ShowWindow"),
                HotkeySlot::Selection => (1, "TranslateSelection"),
                HotkeySlot::Ocr => (2, "OcrScreenshotTranslate"),
                HotkeySlot::SilentOcr => (3, "SilentOcr"),
                HotkeySlot::Mini | HotkeySlot::ToggleMini => (4, "ShowMiniWindow"),
                HotkeySlot::Fixed | HotkeySlot::ToggleFixed => (5, "ShowFixedWindow"),
            };
            let mut sequence = hotkey::display(keys[index].unwrap_or_default());
            if matches!(
                failure.slot,
                HotkeySlot::ToggleMini | HotkeySlot::ToggleFixed
            ) {
                sequence.push_str("+Shift")
            }
            let code = match &failure.error {
                hotkey::HotkeyError::RegistrationFailed(code) => *code,
                _ => 0,
            };
            if signature.insert(format!("{name}={sequence}:{code}")) {
                let detail = if code == 1409 {
                    "已被占用".to_string()
                } else {
                    hotkey_error_label(&failure.error)
                };
                lines.push(format!("{}  ·  {sequence}\n{detail}", failure.slot.label()));
            }
        }
        Self {
            signature: signature.into_iter().collect::<Vec<_>>().join("|"),
            message: lines.join("\n\n"),
        }
    }
    // Matches WinUI's ordinal, order-independent signature. A clean reload
    // re-arms notifications, including after all shortcuts are disabled.
    pub fn apply(self, file: &Mutex<SettingsFile>) -> String {
        let Ok(mut file) = file.lock() else {
            return self.message;
        };
        if file.raw_string(KEY).unwrap_or_default() == self.signature {
            return String::new();
        }
        let mut updated = file.clone();
        updated.set_raw_string(KEY, self.signature);
        if updated.save().is_ok() {
            *file = updated
        }
        self.message
    }
}

pub(super) fn settings_message(mut conflicts: String, enabled_win_space: bool) -> String {
    if enabled_win_space {
        if !conflicts.is_empty() {
            conflicts.insert_str(0, "\n\n以下快捷键无法使用：\n");
        }
        conflicts.insert_str(
            0,
            concat!(
                "如需恢复 Windows 输入法切换，请更换快捷键或关闭对应功能并保存。",
                "退出 Easydict 也会恢复系统默认行为。"
            ),
        );
    }
    conflicts
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn switcher_warning_keeps_concurrent_conflicts_visible() {
        assert!(settings_message(String::new(), false).is_empty());
        assert_eq!(settings_message("conflict".into(), false), "conflict");
        let text = settings_message("conflict".into(), true);
        assert!(text.contains("输入法切换") && text.ends_with("conflict"));
    }

    #[test]
    fn winui_acknowledgement_survives_restart_and_rearms_on_recovery() {
        let path =
            std::env::temp_dir().join(format!("easydict-hotkey-{}.json", std::process::id()));
        let keys = [
            None,
            None,
            Some("Ctrl＋Alt S"),
            None,
            Some("Ctrl+Alt+M"),
            None,
        ];
        let failed = |slot| HotkeyFailure {
            slot,
            error: hotkey::HotkeyError::RegistrationFailed(1409),
        };
        let notice = Notice::new(
            keys,
            &[
                failed(HotkeySlot::ToggleMini),
                failed(HotkeySlot::Ocr),
                failed(HotkeySlot::Ocr),
            ],
        );
        assert_eq!(
            notice.signature,
            "OcrScreenshotTranslate=Ctrl+Alt+S:1409|ShowMiniWindow=Ctrl+Alt+M+Shift:1409"
        );
        let open = || Mutex::new(SettingsFile::load_or_default(&path).unwrap());
        assert!(notice.apply(&open()).contains("Ctrl+Alt+S"));
        let repeat = || {
            Notice::new(
                keys,
                &[failed(HotkeySlot::Ocr), failed(HotkeySlot::ToggleMini)],
            )
        };
        assert!(repeat().apply(&open()).is_empty());
        assert!(
            !Notice::new(keys, &[failed(HotkeySlot::Ocr)])
                .apply(&open())
                .is_empty()
        );
        assert!(!repeat().apply(&open()).is_empty());
        assert!(Notice::new(keys, &[]).apply(&open()).is_empty());
        assert!(!repeat().apply(&open()).is_empty());
        std::fs::remove_file(path).unwrap();
    }
}
