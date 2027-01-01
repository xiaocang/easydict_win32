//! Native Windows platform services for the Rust rewrite.
//!
//! The clipboard module uses Win32 user32/kernel32 directly (no console tools
//! and no .NET helper). More platform modules are added as migration proceeds.

#[cfg(windows)]
pub mod activation;
#[cfg(windows)]
pub mod files;
#[cfg(windows)]
pub mod integration;
#[cfg(windows)]
pub mod language;
#[cfg(windows)]
pub mod ocr;
#[cfg(windows)]
pub mod panel_caption;
#[cfg(windows)]
pub mod phi;
#[cfg(windows)]
pub mod region;
#[cfg(windows)]
pub mod shell_menu;
#[cfg(windows)]
pub mod window;
pub mod window_icons;
#[cfg(windows)]
pub mod clipboard {
    use std::ptr::{self, null_mut};
    use std::time::Duration;
    use thiserror::Error;
    use windows_sys::Win32::Foundation::GlobalFree;
    use windows_sys::Win32::System::DataExchange::{
        CloseClipboard, CountClipboardFormats, EmptyClipboard, GetClipboardData,
        GetClipboardSequenceNumber, OpenClipboard, SetClipboardData,
    };
    use windows_sys::Win32::System::Memory::{
        GMEM_MOVEABLE, GlobalAlloc, GlobalLock, GlobalSize, GlobalUnlock,
    };

    const CF_UNICODETEXT: u32 = 13;

    /// Monotonic clipboard change counter maintained by Windows. Reading the
    /// counter is cheap and does not require opening the clipboard.
    pub fn sequence_number() -> u32 {
        unsafe { GetClipboardSequenceNumber() }
    }

    /// Number of formats currently available on the Windows clipboard. Zero
    /// means the clipboard is empty (or the count could not be read).
    pub fn format_count() -> usize {
        unsafe { CountClipboardFormats().max(0) as usize }
    }

    #[derive(Debug, Error)]
    pub enum ClipboardError {
        #[error("Windows clipboard is busy")]
        Busy,
        #[error("Windows clipboard API failed (error {0})")]
        Windows(u32),
        #[error("clipboard memory is unavailable")]
        Memory,
        #[error("clipboard text is not valid UTF-16")]
        InvalidUtf16,
    }

    struct ClipboardGuard;
    impl Drop for ClipboardGuard {
        fn drop(&mut self) {
            unsafe { CloseClipboard() };
        }
    }

    fn open_retry() -> Result<ClipboardGuard, ClipboardError> {
        for attempt in 0..12 {
            if unsafe { OpenClipboard(null_mut()) } != 0 {
                return Ok(ClipboardGuard);
            }
            if attempt < 11 {
                std::thread::sleep(Duration::from_millis(10));
            }
        }
        Err(ClipboardError::Busy)
    }

    /// Reads Unicode clipboard text. Returns `Ok(None)` when the clipboard has
    /// no Unicode text representation.
    pub fn read_text() -> Result<Option<String>, ClipboardError> {
        let _guard = open_retry()?;
        read_open_text()
    }

    /// A delayed OpenClipboard must never read a newer copy on behalf of an
    /// earlier (possibly non-excluded) application.
    pub fn read_text_at(sequence: u32) -> Result<Option<String>, ClipboardError> {
        let _guard = open_retry()?;
        if sequence == 0 || sequence_number() != sequence {
            return Ok(None);
        }
        let text = read_open_text()?;
        Ok(if sequence_number() == sequence {
            text
        } else {
            None
        })
    }

    fn read_open_text() -> Result<Option<String>, ClipboardError> {
        let handle = unsafe { GetClipboardData(CF_UNICODETEXT) };
        if handle.is_null() {
            return Ok(None);
        }
        let pointer = unsafe { GlobalLock(handle) };
        if pointer.is_null() {
            return Err(ClipboardError::Memory);
        }
        let bytes = unsafe { GlobalSize(handle) };
        let units = bytes / size_of::<u16>();
        if units == 0 {
            unsafe { GlobalUnlock(handle) };
            return Ok(Some(String::new()));
        }
        let slice = unsafe { std::slice::from_raw_parts(pointer.cast::<u16>(), units) };
        let decoded = decode_utf16z(slice);
        unsafe { GlobalUnlock(handle) };
        decoded.map(Some)
    }

    /// Replaces the clipboard with Unicode text.
    pub fn write_text(text: &str) -> Result<(), ClipboardError> {
        let wide = encode_utf16z(text);
        let bytes = wide.len() * size_of::<u16>();
        let handle = unsafe { GlobalAlloc(GMEM_MOVEABLE, bytes) };
        if handle.is_null() {
            return Err(ClipboardError::Memory);
        }
        let pointer = unsafe { GlobalLock(handle) };
        if pointer.is_null() {
            unsafe { GlobalFree(handle) };
            return Err(ClipboardError::Memory);
        }
        unsafe {
            ptr::copy_nonoverlapping(wide.as_ptr().cast::<u8>(), pointer.cast::<u8>(), bytes);
            GlobalUnlock(handle);
        }
        let _guard = match open_retry() {
            Ok(guard) => guard,
            Err(error) => {
                unsafe { GlobalFree(handle) };
                return Err(error);
            }
        };
        if unsafe { EmptyClipboard() } == 0 {
            unsafe { GlobalFree(handle) };
            return Err(last_error());
        }
        if unsafe { SetClipboardData(CF_UNICODETEXT, handle) }.is_null() {
            unsafe { GlobalFree(handle) };
            return Err(last_error());
        }
        // Ownership transferred to Windows on success; do not GlobalFree.
        Ok(())
    }

    /// Empties the clipboard while preserving its empty, format-free state.
    pub fn clear() -> Result<(), ClipboardError> {
        let _guard = open_retry()?;
        if unsafe { EmptyClipboard() } == 0 {
            return Err(last_error());
        }
        Ok(())
    }

    fn last_error() -> ClipboardError {
        ClipboardError::Windows(std::io::Error::last_os_error().raw_os_error().unwrap_or(0) as u32)
    }

    pub fn encode_utf16z(text: &str) -> Vec<u16> {
        text.encode_utf16().chain(std::iter::once(0)).collect()
    }

    pub fn decode_utf16z(units: &[u16]) -> Result<String, ClipboardError> {
        let end = units
            .iter()
            .position(|unit| *unit == 0)
            .unwrap_or(units.len());
        String::from_utf16(&units[..end]).map_err(|_| ClipboardError::InvalidUtf16)
    }

    #[cfg(test)]
    mod tests {
        use super::*;

        #[test]
        fn unicode_round_trip_is_nul_terminated() {
            let input = "你好 Easydict 🚀\nline";
            let encoded = encode_utf16z(input);
            assert_eq!(encoded.last(), Some(&0));
            assert_eq!(decode_utf16z(&encoded).unwrap(), input);
        }

        #[test]
        fn decodes_buffer_without_terminator_and_stops_at_first_nul() {
            let units: Vec<u16> = "abc\0ignored".encode_utf16().collect();
            assert_eq!(decode_utf16z(&units).unwrap(), "abc");
            assert_eq!(decode_utf16z(&[]).unwrap(), "");
        }

        #[test]
        fn rejects_unpaired_surrogate() {
            assert!(matches!(
                decode_utf16z(&[0xD800, 0]),
                Err(ClipboardError::InvalidUtf16)
            ));
        }

        #[test]
        #[ignore = "temporarily writes and clears the Windows clipboard"]
        fn clipboard_write_read_clear_probe_restores_original_state() {
            let original_text = read_text().expect("read clipboard before probing");
            let original_was_empty = format_count() == 0;
            if original_text.is_none() && !original_was_empty {
                println!("skipped: clipboard currently contains non-text formats");
                return;
            }

            let sentinel = "Easydict Rust 剪贴板往返 🚀";
            let mut outcome = Ok(());
            if let Err(error) = write_text(sentinel) {
                outcome = Err(format!("write failed: {error}"));
            } else if read_text().ok().flatten().as_deref() != Some(sentinel) {
                outcome = Err("written text did not read back".into());
            } else if format_count() == 0 {
                outcome = Err("format count stayed empty after writing text".into());
            } else if let Err(error) = clear() {
                outcome = Err(format!("clear failed: {error}"));
            } else if format_count() != 0 {
                outcome = Err("format count stayed non-zero after clearing".into());
            } else {
                match read_text() {
                    Ok(Some(_)) => outcome = Err("cleared clipboard still returned text".into()),
                    Ok(None) => {}
                    Err(error) => outcome = Err(format!("read after clear failed: {error}")),
                }
            }

            if let Some(text) = original_text {
                if let Err(error) = write_text(&text) {
                    println!("warning: could not restore original clipboard text: {error}");
                }
            } else if let Err(error) = clear() {
                println!("warning: could not restore original empty clipboard: {error}");
            }

            assert!(outcome.is_ok(), "{}", outcome.unwrap_err());
            println!("clipboard write/read/clear round trip passed");
        }
    }
}

#[cfg(windows)]
pub mod hotkey {
    mod win_space;
    use super::selection::Source;
    use std::ptr::null_mut;
    use std::{cell::RefCell, collections::VecDeque};
    use thiserror::Error;
    use windows_sys::Win32::UI::Input::KeyboardAndMouse::{
        MOD_ALT, MOD_CONTROL, MOD_NOREPEAT, MOD_SHIFT, MOD_WIN, RegisterHotKey, UnregisterHotKey,
    };
    use windows_sys::Win32::{
        Foundation::{HWND, LPARAM, LRESULT, WPARAM},
        UI::{
            Shell::{DefSubclassProc, RemoveWindowSubclass, SetWindowSubclass},
            WindowsAndMessaging::{CreateWindowExW, DestroyWindow, HWND_MESSAGE, WM_HOTKEY},
        },
    };

    #[derive(Debug, Clone, Copy, PartialEq, Eq)]
    pub struct HotkeySpec {
        pub modifiers: u32,
        pub virtual_key: u32,
    }

    #[derive(Debug, Error, PartialEq, Eq)]
    pub enum HotkeyError {
        #[error("use F1–F24 or include a modifier (Ctrl, Alt, Shift or Win)")]
        MissingModifier,
        #[error("hotkey needs exactly one key other than modifiers")]
        InvalidKey,
        #[error("unsupported hotkey key: {0}")]
        UnsupportedKey(String),
        #[error("Windows could not register the hotkey (error {0}); it may be in use")]
        RegistrationFailed(u32),
    }

    const OEM: &[(&str, u32, char)] = &[
        ("OemSemicolon", 0xba, ';'),
        ("OemPlus", 0xbb, '='),
        ("OemComma", 0xbc, ','),
        ("OemMinus", 0xbd, '-'),
        ("OemPeriod", 0xbe, '.'),
        ("OemQuestion", 0xbf, '/'),
        ("OemTilde", 0xc0, '\u{60}'),
        ("OemOpenBrackets", 0xdb, '['),
        ("OemPipe", 0xdc, '\\'),
        ("OemCloseBrackets", 0xdd, ']'),
        ("OemQuotes", 0xde, '\''),
        ("Oem8", 0xdf, '\0'),
        ("Oem102", 0xe2, '\0'),
    ];
    fn parts(sequence: &str) -> impl Iterator<Item = &str> {
        sequence
            .split(|c: char| c == '+' || c == '＋' || c.is_whitespace())
            .filter(|s| !s.is_empty())
    }
    fn oem(token: &str) -> Option<&'static (&'static str, u32, char)> {
        OEM.iter().find(|(name, _, alias)| {
            token.eq_ignore_ascii_case(name)
                || (*alias != '\0' && token.len() == 1 && token.starts_with(*alias))
        })
    }
    pub fn display(sequence: &str) -> String {
        use windows_sys::Win32::UI::Input::KeyboardAndMouse::{
            GetKeyboardLayout, MAPVK_VK_TO_CHAR, MapVirtualKeyExW,
        };
        parts(sequence)
            .map(|s| {
                let Some(&(name, vk, alias)) = oem(s) else {
                    return s.to_owned();
                };
                let mapped =
                    unsafe { MapVirtualKeyExW(vk, MAPVK_VK_TO_CHAR, GetKeyboardLayout(0)) };
                if mapped != 0 && mapped == alias as u32 {
                    alias.to_string()
                } else {
                    name.to_owned()
                }
            })
            .collect::<Vec<_>>()
            .join("+")
    }

    impl HotkeySpec {
        pub fn is_win_space(self) -> bool {
            self.modifiers == MOD_WIN && self.virtual_key == 0x20
        }
        pub fn has_shift(self) -> bool {
            self.modifiers & MOD_SHIFT != 0
        }

        /// Parses the WinUI settings format, for example `Ctrl+Alt+T` or
        /// `Ctrl+Shift+F9`. Matching is case-insensitive and modifiers may be
        /// placed in any order.
        pub fn parse(sequence: &str) -> Result<Self, HotkeyError> {
            let mut modifiers = 0u32;
            let mut key: Option<u32> = None;
            for raw in parts(sequence) {
                let lower = raw.to_ascii_lowercase();
                let modifier = match lower.as_str() {
                    "ctrl" | "control" => Some(MOD_CONTROL),
                    "alt" => Some(MOD_ALT),
                    "shift" => Some(MOD_SHIFT),
                    "win" | "windows" | "super" => Some(MOD_WIN),
                    _ => None,
                };
                if let Some(bit) = modifier {
                    modifiers |= bit;
                    continue;
                }
                let vk = virtual_key(raw).ok_or_else(|| HotkeyError::UnsupportedKey(raw.into()))?;
                if key.replace(vk).is_some() {
                    return Err(HotkeyError::InvalidKey);
                }
            }
            if modifiers == 0 && !matches!(key, Some(0x70..=0x87)) {
                return Err(HotkeyError::MissingModifier);
            }
            Ok(Self {
                modifiers,
                virtual_key: key.ok_or(HotkeyError::InvalidKey)?,
            })
        }
    }

    fn virtual_key(raw: &str) -> Option<u32> {
        if let Some((_, vk, _)) = oem(raw) {
            return Some(*vk);
        }
        let upper = raw.to_ascii_uppercase();
        if let Some([digit @ b'0'..=b'9']) = upper.strip_prefix("NUMPAD").map(str::as_bytes) {
            return Some(0x60 + u32::from(*digit - b'0'));
        }
        let bytes = upper.as_bytes();
        if bytes.len() == 1 && (bytes[0].is_ascii_alphanumeric()) {
            return Some(bytes[0] as u32);
        }
        if let Some(number) = upper.strip_prefix('F').and_then(|n| n.parse::<u32>().ok()) {
            if (1..=24).contains(&number) {
                return Some(0x6F + number);
            }
        }
        match upper.as_str() {
            "MULTIPLY" => Some(0x6a),
            "ADD" => Some(0x6b),
            "SUBTRACT" => Some(0x6d),
            "DECIMAL" => Some(0x6e),
            "DIVIDE" => Some(0x6f),
            "PRINTSCREEN" | "PRTSC" => Some(0x2c),
            "SCROLLLOCK" => Some(0x91),
            "PAUSE" => Some(0x13),
            "CAPSLOCK" => Some(0x14),
            "NUMLOCK" => Some(0x90),
            "SPACE" => Some(0x20),
            "TAB" => Some(0x09),
            "ENTER" | "RETURN" => Some(0x0D),
            "ESC" | "ESCAPE" => Some(0x1B),
            "BACKSPACE" => Some(0x08),
            "INSERT" | "INS" => Some(0x2D),
            "DELETE" | "DEL" => Some(0x2E),
            "HOME" => Some(0x24),
            "END" => Some(0x23),
            "PAGEUP" | "PGUP" => Some(0x21),
            "PAGEDOWN" | "PGDN" => Some(0x22),
            "UP" => Some(0x26),
            "DOWN" => Some(0x28),
            "LEFT" => Some(0x25),
            "RIGHT" => Some(0x27),
            _ => None,
        }
    }

    // A thread-level WM_HOTKEY can be consumed by the Slint/winit event
    // loop before our timer sees it. Address a message-only window instead.
    thread_local! {static PRESSES:RefCell<VecDeque<(i32,Source)>>=const{RefCell::new(VecDeque::new())};}

    unsafe extern "system" fn on_message(
        hwnd: HWND,
        msg: u32,
        w: WPARAM,
        l: LPARAM,
        id: usize,
        _data: usize,
    ) -> LRESULT {
        if msg == WM_HOTKEY && w == id {
            PRESSES.with_borrow_mut(|queue| queue.push_back((id as i32, Source::foreground())));
            return 0;
        }
        unsafe { DefSubclassProc(hwnd, msg, w, l) }
    }

    pub struct HotkeyRegistration {
        id: i32,
        hwnd: HWND,
        win_space: Option<win_space::Binding>,
    }

    impl HotkeyRegistration {
        pub fn register(id: i32, sequence: &str) -> Result<Self, HotkeyError> {
            let spec = HotkeySpec::parse(sequence)?;
            if spec.is_win_space() {
                return Ok(Self {
                    id,
                    hwnd: null_mut(),
                    win_space: Some(win_space::Binding::install(id)?),
                });
            }
            unsafe {
                let hwnd = CreateWindowExW(
                    0,
                    windows_sys::w!("STATIC"),
                    windows_sys::w!("EasydictRustHotkey"),
                    0,
                    0,
                    0,
                    0,
                    0,
                    HWND_MESSAGE,
                    null_mut(),
                    null_mut(),
                    std::ptr::null(),
                );
                if hwnd.is_null()
                    || SetWindowSubclass(hwnd, Some(on_message), id as usize, 0) == 0
                    || RegisterHotKey(hwnd, id, spec.modifiers | MOD_NOREPEAT, spec.virtual_key)
                        == 0
                {
                    let error = std::io::Error::last_os_error()
                        .raw_os_error()
                        .unwrap_or_default();
                    if !hwnd.is_null() {
                        RemoveWindowSubclass(hwnd, Some(on_message), id as usize);
                        DestroyWindow(hwnd);
                    }
                    return Err(HotkeyError::RegistrationFailed(error as u32));
                }
                Ok(Self {
                    id,
                    hwnd,
                    win_space: None,
                })
            }
        }
        pub fn is_win_space(&self) -> bool {
            self.win_space.is_some()
        }
        pub fn id(&self) -> i32 {
            self.id
        }
    }

    impl Drop for HotkeyRegistration {
        fn drop(&mut self) {
            if self.win_space.take().is_none() {
                unsafe {
                    UnregisterHotKey(self.hwnd, self.id);
                    RemoveWindowSubclass(self.hwnd, Some(on_message), self.id as usize);
                    DestroyWindow(self.hwnd);
                }
            }
            PRESSES.with_borrow_mut(|queue| queue.retain(|&(id, _)| id != self.id));
        }
    }

    pub fn poll_pressed() -> Option<i32> {
        poll_with_source().map(|(id, _)| id)
    }

    pub fn poll_with_source() -> Option<(i32, Source)> {
        PRESSES.with_borrow_mut(VecDeque::pop_front)
    }

    #[test]
    #[ignore = "temporarily registers Ctrl+Alt+Shift+F24"]
    fn dispatch_survives_normal_message_pump() {
        use windows_sys::Win32::UI::WindowsAndMessaging::{
            DispatchMessageW, PM_REMOVE, PeekMessageW, PostMessageW,
        };
        let key = HotkeyRegistration::register(4, "Ctrl+Alt+Shift+F24").unwrap();
        unsafe {
            assert_ne!(PostMessageW(key.hwnd, WM_HOTKEY, 4, 0), 0);
            let mut msg = std::mem::zeroed();
            assert_ne!(
                PeekMessageW(&mut msg, key.hwnd, WM_HOTKEY, WM_HOTKEY, PM_REMOVE),
                0
            );
            DispatchMessageW(&msg);
        }
        assert_eq!(poll_pressed(), Some(4));
        assert_eq!(poll_pressed(), None);
    }

    #[cfg(test)]
    mod tests {
        use super::*;

        #[test]
        fn parses_default_show_and_selection_sequences() {
            for (name, key, alias) in OEM {
                let spec = HotkeySpec::parse(&format!("Ctrl＋{name}")).unwrap();
                assert_eq!(spec.virtual_key, *key);
                assert_eq!(
                    HotkeySpec::parse(&display(&format!("Ctrl {name}"))).unwrap(),
                    spec
                );
                if *alias != '\0' {
                    assert_eq!(HotkeySpec::parse(&format!("Ctrl+{alias}")).unwrap(), spec)
                }
            }
            for (token, vk) in [
                ("F1", 0x70),
                ("F24", 0x87),
                ("Ctrl＋Alt　PrtSc", 0x2c),
                ("Win NumPad9", 0x69),
                ("Alt+Add", 0x6b),
                ("Ctrl+Pause", 0x13),
            ] {
                assert_eq!(HotkeySpec::parse(token).unwrap().virtual_key, vk);
            }
            for token in ["F25", "Oem8", "1", "Alt+Numpad10", "Ctrl+X Y"] {
                assert!(HotkeySpec::parse(token).is_err())
            }
            let show = HotkeySpec::parse("Ctrl+Alt+T").unwrap();
            assert_eq!(show.modifiers, MOD_CONTROL | MOD_ALT);
            assert_eq!(show.virtual_key, b'T' as u32);
            let selection = HotkeySpec::parse("ctrl + shift + D").unwrap();
            assert_eq!(selection.modifiers, MOD_CONTROL | MOD_SHIFT);
            assert_eq!(selection.virtual_key, b'D' as u32);
        }

        #[test]
        fn parses_function_and_special_keys() {
            assert_eq!(HotkeySpec::parse("Ctrl+F9").unwrap().virtual_key, 0x78);
            assert_eq!(HotkeySpec::parse("Alt+Space").unwrap().virtual_key, 0x20);
            assert_eq!(
                HotkeySpec::parse("Win+PageDown").unwrap().modifiers,
                MOD_WIN
            );
        }

        #[test]
        fn rejects_missing_modifier_conflicts_and_unknown_keys() {
            assert_eq!(HotkeySpec::parse("T"), Err(HotkeyError::MissingModifier));
            assert_eq!(HotkeySpec::parse("Ctrl+A+B"), Err(HotkeyError::InvalidKey));
            assert_eq!(
                HotkeySpec::parse("Ctrl+Nope"),
                Err(HotkeyError::UnsupportedKey("Nope".into()))
            );
        }
    }
}

#[cfg(windows)]
mod tray_art;
pub mod tray {
    use super::tray_art::{self, Icon};
    pub use super::tray_art::{IDS as ICON_IDS, index as icon_index, preview};
    use std::cell::{Cell, RefCell};
    use windows_sys::Win32::UI::{
        Shell::NIM_MODIFY,
        WindowsAndMessaging::{
            RegisterWindowMessageW, WM_DISPLAYCHANGE, WM_SETTINGCHANGE, WM_THEMECHANGED,
        },
    };
    thread_local! {
        static LABELS: RefCell<[String;3]>=RefCell::new(Default::default());
        static STYLE: Cell<usize>=const{Cell::new(0)};
        static DIRTY: Cell<bool>=const{Cell::new(false)};
        static RESTART: Cell<bool>=const{Cell::new(false)};
        static TASKBAR_CREATED:u32=unsafe{RegisterWindowMessageW(windows_sys::w!("TaskbarCreated"))};
    }

    pub fn configure(style: &str, keys: [Option<&str>; 3]) {
        let index = icon_index(style);
        if STYLE.replace(index) != index {
            DIRTY.set(true);
        }
        LABELS.replace(keys.map(|key| {
            key.map(str::trim)
                .filter(|s| !s.is_empty())
                .unwrap_or("未启用")
                .replace('&', "&&")
        }));
    }
    use std::mem::zeroed;
    use std::ptr::null_mut;
    use std::sync::atomic::{AtomicU8, AtomicU32, Ordering};
    use thiserror::Error;
    use windows_sys::Win32::Foundation::{HWND, LPARAM, LRESULT, POINT, WPARAM};
    use windows_sys::Win32::UI::Shell::{
        DefSubclassProc, NIF_ICON, NIF_MESSAGE, NIF_TIP, NIM_ADD, NIM_DELETE, NOTIFYICONDATAW,
        RemoveWindowSubclass, SetWindowSubclass, Shell_NotifyIconW,
    };
    use windows_sys::Win32::UI::WindowsAndMessaging::{
        AppendMenuW, CreatePopupMenu, DestroyMenu, GetCursorPos, GetForegroundWindow, IsIconic,
        LoadIconW, MF_SEPARATOR, MF_STRING, PostMessageW, SW_RESTORE, SW_SHOW, SetForegroundWindow,
        ShowWindow, TPM_NONOTIFY, TPM_RETURNCMD, TPM_RIGHTBUTTON, TrackPopupMenu, WM_LBUTTONDBLCLK,
        WM_LBUTTONUP, WM_NULL, WM_RBUTTONUP,
    };

    const CALLBACK_MESSAGE: u32 = 0x8000 + 0x311; // WM_APP + stable TrayIcon id
    const SUBCLASS_ID: usize = 0x4544;
    const ICON_ID: u32 = 1;
    const LEFT_CLICKED: u8 = 1;
    const MENU_SHOW: u32 = 1;
    const MENU_TRANSLATE_CLIPBOARD: u32 = 2;
    const MENU_SETTINGS: u32 = 3;
    const MENU_OCR: u32 = 5;
    const MENU_CHROME: u32 = 9;
    const MENU_FIREFOX: u32 = 10;
    const MENU_GUIDE: u32 = 8;
    const MENU_MINI: u32 = 6;
    const MENU_FIXED: u32 = 7;
    const MENU_EXIT: u32 = 4;
    static PENDING_CLICKS: AtomicU8 = AtomicU8::new(0);
    static PENDING_COMMAND: AtomicU32 = AtomicU32::new(0);

    #[derive(Debug, Clone, Copy, PartialEq, Eq)]
    pub enum TrayCommand {
        ShowWindow,
        TranslateClipboard,
        OcrTranslate,
        QuickStart,
        Chrome,
        Firefox,
        MiniWindow,
        FixedWindow,
        OpenSettings,
        Exit,
    }

    impl TrayCommand {
        fn id(self) -> u32 {
            match self {
                Self::ShowWindow => MENU_SHOW,
                Self::OcrTranslate => MENU_OCR,
                Self::QuickStart => MENU_GUIDE,
                Self::Chrome => MENU_CHROME,
                Self::Firefox => MENU_FIREFOX,
                Self::MiniWindow => MENU_MINI,
                Self::FixedWindow => MENU_FIXED,
                Self::TranslateClipboard => MENU_TRANSLATE_CLIPBOARD,
                Self::OpenSettings => MENU_SETTINGS,
                Self::Exit => MENU_EXIT,
            }
        }

        fn from_id(id: u32) -> Option<Self> {
            match id {
                MENU_SHOW => Some(Self::ShowWindow),
                MENU_OCR => Some(Self::OcrTranslate),
                MENU_GUIDE => Some(Self::QuickStart),
                MENU_CHROME => Some(Self::Chrome),
                MENU_FIREFOX => Some(Self::Firefox),
                MENU_MINI => Some(Self::MiniWindow),
                MENU_FIXED => Some(Self::FixedWindow),
                MENU_TRANSLATE_CLIPBOARD => Some(Self::TranslateClipboard),
                MENU_SETTINGS => Some(Self::OpenSettings),
                MENU_EXIT => Some(Self::Exit),
                _ => None,
            }
        }
    }

    #[derive(Debug, Error)]
    pub enum TrayError {
        #[error("Windows could not create the tray callback window (error {0})")]
        Window(u32),
        #[error("Windows could not add the notification-area icon (error {0})")]
        ShellNotify(u32),
        #[error("Windows could not subclass the window for tray callbacks (error {0})")]
        Subclass(u32),
    }

    pub struct TrayIcon {
        data: NOTIFYICONDATAW,
        owned: Option<Icon>,
    }

    impl TrayIcon {
        /// Independent of the Slint window, which may not exist during
        /// tray-only startup and may be recreated after being hidden.
        pub fn new(tooltip: &str) -> Result<Self, TrayError> {
            use windows_sys::Win32::UI::WindowsAndMessaging::{
                CreateWindowExW, DestroyWindow, WS_EX_TOOLWINDOW, WS_POPUP,
            };
            let hwnd = unsafe {
                CreateWindowExW(
                    WS_EX_TOOLWINDOW,
                    windows_sys::w!("STATIC"),
                    windows_sys::w!("EasydictRustTray"),
                    WS_POPUP,
                    0,
                    0,
                    0,
                    0,
                    null_mut(),
                    null_mut(),
                    null_mut(),
                    std::ptr::null(),
                )
            };
            if hwnd.is_null() {
                return Err(TrayError::Window(last_error()));
            }
            let result = Self::attach(hwnd, tooltip);
            if result.is_err() {
                unsafe {
                    DestroyWindow(hwnd);
                }
            }
            result
        }

        fn attach(hwnd: HWND, tooltip: &str) -> Result<Self, TrayError> {
            let subclassed =
                unsafe { SetWindowSubclass(hwnd, Some(subclass_proc), SUBCLASS_ID, 0) };
            if subclassed == 0 {
                return Err(TrayError::Subclass(last_error()));
            }
            let mut data: NOTIFYICONDATAW = unsafe { zeroed() };
            data.cbSize = size_of::<NOTIFYICONDATAW>() as u32;
            data.hWnd = hwnd;
            data.uID = ICON_ID;
            data.uFlags = NIF_MESSAGE | NIF_ICON | NIF_TIP;
            data.uCallbackMessage = CALLBACK_MESSAGE;
            let owned = Icon::load(STYLE.get(), tray_art::dark());
            data.hIcon = owned
                .as_ref()
                .map(|icon| icon.0)
                .unwrap_or_else(|| unsafe { LoadIconW(null_mut(), 32512 as *const u16) });
            DIRTY.set(false);
            RESTART.set(false);
            copy_wide(&mut data.szTip, tooltip);
            let added = unsafe {
                windows_sys::Win32::Foundation::SetLastError(0);
                Shell_NotifyIconW(NIM_ADD, &data)
            };
            if added == 0 {
                let code = last_error();
                unsafe {
                    RemoveWindowSubclass(hwnd, Some(subclass_proc), SUBCLASS_ID);
                }
                return Err(TrayError::ShellNotify(code));
            }
            Ok(Self { data, owned })
        }
        // Called from the desktop timer, outside the shell callback.
        pub fn refresh(&mut self) -> Result<(), TrayError> {
            let restart = RESTART.replace(false);
            if !DIRTY.replace(false) && !restart {
                return Ok(());
            }
            let next = Icon::load(STYLE.get(), tray_art::dark());
            let mut data = self.data;
            if let Some(icon) = &next {
                data.hIcon = icon.0
            }
            let ok = unsafe {
                (restart && Shell_NotifyIconW(NIM_ADD, &data) != 0)
                    || Shell_NotifyIconW(NIM_MODIFY, &data) != 0
            };
            if !ok {
                return Err(TrayError::ShellNotify(last_error()));
            }
            if next.is_some() {
                self.data = data;
                self.owned = next;
            }
            Ok(())
        }
    }

    /// Keep the callback window and icon alive only while the shell accepts them.
    /// Shell startup can lag behind a logon launch. After a failed add, check
    /// for a new taskbar independently of the (now absent) callback window.
    pub struct TrayMonitor {
        icon: Option<TrayIcon>,
        retry: Option<Retry>,
    }

    struct Retry {
        next: std::time::Instant,
        taskbar: HWND,
        failures: u8,
        denied: bool,
    }

    fn taskbar() -> HWND {
        unsafe {
            windows_sys::Win32::UI::WindowsAndMessaging::FindWindowW(
                windows_sys::w!("Shell_TrayWnd"),
                std::ptr::null(),
            )
        }
    }

    impl Retry {
        fn after(error: &TrayError, failures: u8) -> Self {
            let denied = matches!(
                error,
                TrayError::ShellNotify(windows_sys::Win32::Foundation::ERROR_ACCESS_DENIED)
            );
            let seconds = if denied { 5 } else { 1u64 << failures.min(5) };
            Self {
                next: std::time::Instant::now() + std::time::Duration::from_secs(seconds),
                taskbar: taskbar(),
                failures: failures.saturating_add(1),
                denied,
            }
        }

        fn should_retry(&mut self, now: std::time::Instant, current: HWND) -> bool {
            if self.denied && self.taskbar == current {
                // A denial is not a transient startup error. Wait for Explorer
                // to be replaced rather than repeatedly asking the same shell.
                self.next = now + std::time::Duration::from_secs(5);
                return false;
            }
            true
        }
    }

    impl TrayMonitor {
        pub fn start() -> Self {
            let mut monitor = Self {
                icon: None,
                retry: None,
            };
            if let Err(e) = monitor.poll() {
                eprintln!("[rust-tray] {e}");
            }
            monitor
        }
        pub fn available(&self) -> bool {
            self.icon.is_some()
        }

        pub fn poll(&mut self) -> Result<(), TrayError> {
            if let Some(retry) = &mut self.retry {
                let now = std::time::Instant::now();
                if now < retry.next || !retry.should_retry(now, taskbar()) {
                    return Ok(());
                }
            }
            let result = match self.icon.as_mut() {
                Some(icon) => icon.refresh(),
                None => TrayIcon::new("Easydict").map(|icon| self.icon = Some(icon)),
            };
            match result {
                Ok(()) => {
                    self.retry = None;
                    Ok(())
                }
                Err(error) => {
                    self.icon = None;
                    let failures = self.retry.as_ref().map_or(0, |r| r.failures);
                    self.retry = Some(Retry::after(&error, failures));
                    if failures == 0 { Err(error) } else { Ok(()) }
                }
            }
        }
    }

    #[test]
    fn rejected_shell_waits_for_replacement_and_transient_failures_back_off() {
        use std::time::{Duration, Instant};
        let mut denied = Retry::after(&TrayError::ShellNotify(5), 0);
        let original = denied.taskbar;
        let now = denied.next;
        assert!(!denied.should_retry(now, original));
        assert!(denied.next > now);
        assert!(denied.should_retry(denied.next, original.wrapping_add(1)));
        let start = Instant::now();
        let mut transient = Retry::after(&TrayError::ShellNotify(0), u8::MAX);
        assert!(transient.next >= start + Duration::from_secs(32));
        assert!(transient.should_retry(transient.next, transient.taskbar));
    }

    #[test]
    #[ignore = "needs interactive Windows notification area"]
    fn tray_icon_lifetime() {
        let icon = TrayIcon::new("Easydict tray test").unwrap();
        drop(icon);
    }
    impl Drop for TrayIcon {
        fn drop(&mut self) {
            unsafe {
                Shell_NotifyIconW(NIM_DELETE, &self.data);
                RemoveWindowSubclass(self.data.hWnd, Some(subclass_proc), SUBCLASS_ID);
                windows_sys::Win32::UI::WindowsAndMessaging::DestroyWindow(self.data.hWnd);
            }
        }
    }

    fn copy_wide<const N: usize>(target: &mut [u16; N], text: &str) {
        for (slot, unit) in target.iter_mut().take(N - 1).zip(text.encode_utf16()) {
            *slot = unit;
        }
    }

    fn last_error() -> u32 {
        std::io::Error::last_os_error().raw_os_error().unwrap_or(0) as u32
    }

    /// Returns and clears pending left clicks since the previous poll. The
    /// bitset avoids calling user code from inside the Win32 window procedure.
    pub fn take_clicks() -> u8 {
        PENDING_CLICKS.swap(0, Ordering::AcqRel)
    }

    pub fn left_clicked(events: u8) -> bool {
        events & LEFT_CLICKED != 0
    }

    /// Returns and clears the command selected from the native tray context
    /// menu. Menu labels are handled inside Win32; the UI thread performs the
    /// actual action on its next timer tick.
    pub fn take_command() -> Option<TrayCommand> {
        TrayCommand::from_id(PENDING_COMMAND.swap(0, Ordering::AcqRel))
    }

    pub fn activate_window(hwnd: isize) {
        unsafe {
            let hwnd = hwnd as HWND;
            if IsIconic(hwnd) != 0 {
                ShowWindow(hwnd, SW_RESTORE);
            } else {
                ShowWindow(hwnd, SW_SHOW);
            }
            SetForegroundWindow(hwnd);
        }
    }

    pub fn is_foreground(hwnd: isize) -> bool {
        unsafe { GetForegroundWindow() == hwnd as HWND }
    }

    unsafe fn append_menu_item(menu: *mut core::ffi::c_void, id: u32, label: &str) {
        let wide: Vec<u16> = label.encode_utf16().chain(std::iter::once(0)).collect();
        unsafe {
            AppendMenuW(menu, MF_STRING, id as usize, wide.as_ptr());
        }
    }

    fn create_menu() -> windows_sys::Win32::UI::WindowsAndMessaging::HMENU {
        let menu = unsafe { CreatePopupMenu() };
        if menu.is_null() {
            return menu;
        }
        unsafe {
            append_menu_item(menu, MENU_SHOW, "显示 Easydict");
            append_menu_item(menu, MENU_TRANSLATE_CLIPBOARD, "翻译剪贴板");
            LABELS.with_borrow(|labels| {
                for ((id, name), key) in [
                    (MENU_OCR, "截图翻译"),
                    (MENU_MINI, "迷你窗口"),
                    (MENU_FIXED, "固定窗口"),
                ]
                .into_iter()
                .zip(labels)
                {
                    append_menu_item(menu, id, &format!("{name}\t{key}"));
                }
            });
            AppendMenuW(menu, MF_SEPARATOR, 0, std::ptr::null());
            let browsers = CreatePopupMenu();
            if !browsers.is_null() {
                append_menu_item(browsers, MENU_CHROME, "Chrome…");
                append_menu_item(browsers, MENU_FIREFOX, "Firefox…");
                if AppendMenuW(
                    menu,
                    windows_sys::Win32::UI::WindowsAndMessaging::MF_POPUP,
                    browsers as usize,
                    windows_sys::w!("浏览器截图翻译"),
                ) == 0
                {
                    DestroyMenu(browsers);
                }
            }
            append_menu_item(menu, MENU_GUIDE, "快速上手");
            append_menu_item(menu, MENU_SETTINGS, "设置");
            AppendMenuW(menu, MF_SEPARATOR, 0, std::ptr::null());
            append_menu_item(menu, MENU_EXIT, "退出");
        }
        menu
    }

    unsafe fn show_context_menu(hwnd: HWND) {
        let menu = create_menu();
        if menu.is_null() {
            return;
        }
        let mut point = POINT { x: 0, y: 0 };
        if unsafe { GetCursorPos(&mut point) } == 0 {
            unsafe {
                DestroyMenu(menu);
            }
            return;
        }
        unsafe {
            SetForegroundWindow(hwnd);
        }
        let command = unsafe {
            TrackPopupMenu(
                menu,
                TPM_RIGHTBUTTON | TPM_RETURNCMD | TPM_NONOTIFY,
                point.x,
                point.y,
                0,
                hwnd,
                std::ptr::null(),
            )
        };
        unsafe {
            DestroyMenu(menu);
            PostMessageW(hwnd, WM_NULL, 0, 0);
        }
        if let Some(command) = TrayCommand::from_id(command as u32) {
            PENDING_COMMAND.store(command.id(), Ordering::Release);
        }
    }

    unsafe extern "system" fn subclass_proc(
        hwnd: HWND,
        message: u32,
        wparam: WPARAM,
        lparam: LPARAM,
        _id: usize,
        _data: usize,
    ) -> LRESULT {
        if message != 0 && message == TASKBAR_CREATED.with(|m| *m) {
            RESTART.set(true);
        }
        if matches!(
            message,
            WM_SETTINGCHANGE | WM_THEMECHANGED | WM_DISPLAYCHANGE
        ) {
            crate::window_icons::invalidate();
            DIRTY.set(true);
        }
        if message == CALLBACK_MESSAGE {
            let raw = lparam as u32;
            if raw == WM_LBUTTONUP || raw == WM_LBUTTONDBLCLK {
                PENDING_CLICKS.fetch_or(LEFT_CLICKED, Ordering::AcqRel);
            } else if raw == WM_RBUTTONUP {
                unsafe {
                    show_context_menu(hwnd);
                }
            }
            return 0;
        }
        unsafe { DefSubclassProc(hwnd, message, wparam, lparam) }
    }

    #[cfg(test)]
    mod tests {
        use super::*;

        #[test]
        fn native_menu_uses_current_settings() {
            use windows_sys::Win32::UI::WindowsAndMessaging::{GetMenuStringW, MF_BYCOMMAND};
            for (style, key) in [("wen", "Ctrl+Alt+M"), ("default", "Alt+F8")] {
                configure(style, [Some("Ctrl+Alt+S"), Some(key), None]);
                let menu = create_menu();
                assert!(!menu.is_null());
                let label = |id| {
                    let mut buf = [0u16; 128];
                    let len =
                        unsafe { GetMenuStringW(menu, id, buf.as_mut_ptr(), 128, MF_BYCOMMAND) };
                    String::from_utf16_lossy(&buf[..len as usize])
                };
                assert_eq!(label(MENU_MINI), format!("迷你窗口\t{key}"));
                assert_eq!(label(MENU_FIXED), "固定窗口\t未启用");
                assert_eq!(label(MENU_OCR), "截图翻译\tCtrl+Alt+S");
                assert_eq!(STYLE.get(), icon_index(style));
                unsafe {
                    DestroyMenu(menu);
                }
            }
        }
        #[test]
        fn tray_menu_command_ids_roundtrip() {
            for command in [
                TrayCommand::ShowWindow,
                TrayCommand::TranslateClipboard,
                TrayCommand::OcrTranslate,
                TrayCommand::QuickStart,
                TrayCommand::Chrome,
                TrayCommand::Firefox,
                TrayCommand::MiniWindow,
                TrayCommand::FixedWindow,
                TrayCommand::OpenSettings,
                TrayCommand::Exit,
            ] {
                assert_eq!(TrayCommand::from_id(command.id()), Some(command));
            }
            assert_eq!(TrayCommand::from_id(0), None);
            assert_eq!(TrayCommand::from_id(99), None);
        }

        #[test]
        fn left_click_bitset_is_stable() {
            assert!(left_clicked(LEFT_CLICKED));
            assert!(!left_clicked(0));
        }
    }
}

#[cfg(windows)]
pub mod credentials {
    //! Reads and writes `LocalCredentialProtector` values shared with the WinUI app.
    //! Protected values are `edcred1:user:<base64>` or `machine:`. The DPAPI
    //! optional entropy includes the scope name, so decrypting with the wrong
    //! scope fails. Rust writes the default per-user scope. Errors never contain
    //! the plaintext or DPAPI input.
    use base64::Engine as _;
    use thiserror::Error;
    use windows_sys::Win32::Foundation::LocalFree;
    use windows_sys::Win32::Security::Cryptography::{
        CRYPT_INTEGER_BLOB, CryptProtectData, CryptUnprotectData,
    };

    const PREFIX: &str = "edcred1:";
    const LEGACY_PREFIX: &str = "edloc1:";
    const PURPOSE: &str = "Easydict.WinUI.LocalSettingsCredential.v2";
    const UI_FORBIDDEN: u32 = 1;

    #[derive(Debug, Error, PartialEq, Eq)]
    pub enum CredentialError {
        #[error("unsupported credential protection format")]
        UnsupportedFormat,
        #[error("legacy machine-key credential migration is not implemented yet")]
        UnsupportedLegacyFormat,
        #[error("DPAPI could not decrypt this credential")]
        DecryptFailed,
        #[error("DPAPI could not encrypt this credential")]
        EncryptFailed,
        #[error("decrypted credential is not valid UTF-8")]
        InvalidUtf8,
    }

    /// Encrypts a non-empty UTF-8 credential with current-user DPAPI using the
    /// same optional entropy and `edcred1:user:<base64>` envelope as WinUI.
    /// Empty input is stored as an empty string, matching `ProtectSensitiveSetting`.
    pub fn protect(plaintext: &str) -> Result<String, CredentialError> {
        if plaintext.is_empty() {
            return Ok(String::new());
        }
        let mut plain = plaintext.as_bytes().to_vec();
        let mut entropy = format!("{PURPOSE}:user").into_bytes();
        let mut input = CRYPT_INTEGER_BLOB {
            cbData: plain.len() as u32,
            pbData: plain.as_mut_ptr(),
        };
        let mut optional_entropy = CRYPT_INTEGER_BLOB {
            cbData: entropy.len() as u32,
            pbData: entropy.as_mut_ptr(),
        };
        let mut output = CRYPT_INTEGER_BLOB {
            cbData: 0,
            pbData: std::ptr::null_mut(),
        };
        let ok = unsafe {
            CryptProtectData(
                &mut input,
                std::ptr::null(),
                &mut optional_entropy,
                std::ptr::null(),
                std::ptr::null(),
                UI_FORBIDDEN,
                &mut output,
            )
        };
        plain.fill(0);
        entropy.fill(0);
        if ok == 0 {
            return Err(CredentialError::EncryptFailed);
        }
        let bytes = unsafe { std::slice::from_raw_parts(output.pbData, output.cbData as usize) };
        let encoded = base64::engine::general_purpose::STANDARD.encode(bytes);
        unsafe {
            LocalFree(output.pbData as *mut core::ffi::c_void);
        }
        Ok(format!("{PREFIX}user:{encoded}"))
    }

    /// Plaintext legacy values are returned unchanged. `edcred1` DPAPI values
    /// are decrypted for the current user/machine scope. Legacy `edloc1`
    /// AES-GCM machine-key values are reported explicitly, not guessed.
    pub fn unprotect_or_plaintext(stored: &str) -> Result<String, CredentialError> {
        if stored.is_empty() {
            return Ok(String::new());
        }
        if stored.starts_with(LEGACY_PREFIX) {
            return Err(CredentialError::UnsupportedLegacyFormat);
        }
        let Some(rest) = stored.strip_prefix(PREFIX) else {
            return Ok(stored.to_owned());
        };
        let (scope, payload) = rest
            .split_once(':')
            .ok_or(CredentialError::UnsupportedFormat)?;
        if payload.is_empty() || !matches!(scope, "user" | "machine") {
            return Err(CredentialError::UnsupportedFormat);
        }
        let mut encrypted = base64::engine::general_purpose::STANDARD
            .decode(payload)
            .map_err(|_| CredentialError::UnsupportedFormat)?;
        let entropy_text = format!("{PURPOSE}:{scope}");
        let mut entropy = entropy_text.into_bytes();
        let mut input = CRYPT_INTEGER_BLOB {
            cbData: encrypted.len() as u32,
            pbData: encrypted.as_mut_ptr(),
        };
        let mut optional_entropy = CRYPT_INTEGER_BLOB {
            cbData: entropy.len() as u32,
            pbData: entropy.as_mut_ptr(),
        };
        let mut output = CRYPT_INTEGER_BLOB {
            cbData: 0,
            pbData: std::ptr::null_mut(),
        };
        let ok = unsafe {
            CryptUnprotectData(
                &mut input,
                std::ptr::null_mut(),
                &mut optional_entropy,
                std::ptr::null(),
                std::ptr::null(),
                UI_FORBIDDEN,
                &mut output,
            )
        };
        encrypted.fill(0);
        entropy.fill(0);
        if ok == 0 {
            return Err(CredentialError::DecryptFailed);
        }
        let bytes = unsafe { std::slice::from_raw_parts(output.pbData, output.cbData as usize) };
        let decoded = String::from_utf8(bytes.to_vec()).map_err(|_| CredentialError::InvalidUtf8);
        unsafe {
            LocalFree(output.pbData as *mut core::ffi::c_void);
        }
        decoded
    }

    #[cfg(test)]
    mod tests {
        use super::*;

        #[test]
        fn decrypts_current_user_dpapi_value_with_scope_entropy() {
            let stored = protect("sk-unit-test-secret").unwrap();
            assert!(stored.starts_with("edcred1:user:"));
            assert_eq!(
                unprotect_or_plaintext(&stored).unwrap(),
                "sk-unit-test-secret"
            );
        }

        #[test]
        fn roundtrips_unicode_secrets_and_preserves_empty_value() {
            let stored = protect("密钥-🔑-secret").unwrap();
            assert!(!stored.contains("密钥"));
            assert_eq!(unprotect_or_plaintext(&stored).unwrap(), "密钥-🔑-secret");
            assert_eq!(protect("").unwrap(), "");
        }

        #[test]
        fn wrong_scope_and_malformed_values_fail_without_leaking_input() {
            let stored = protect("sk-unit-test-secret")
                .unwrap()
                .replace(":user:", ":machine:");
            let error = unprotect_or_plaintext(&stored).unwrap_err();
            assert_eq!(error, CredentialError::DecryptFailed);
            assert!(!error.to_string().contains("sk-unit-test-secret"));
            assert_eq!(
                unprotect_or_plaintext("edcred1:wat:abc").unwrap_err(),
                CredentialError::UnsupportedFormat
            );
            assert_eq!(
                unprotect_or_plaintext("edloc1:abc").unwrap_err(),
                CredentialError::UnsupportedLegacyFormat
            );
        }

        #[test]
        fn plaintext_and_empty_values_pass_through() {
            assert_eq!(unprotect_or_plaintext("plain-key").unwrap(), "plain-key");
            assert_eq!(unprotect_or_plaintext("").unwrap(), "");
        }
    }
}

#[cfg(windows)]
pub mod tts;

#[cfg(windows)]
pub mod selection;
