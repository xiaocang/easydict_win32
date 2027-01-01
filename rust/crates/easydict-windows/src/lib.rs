//! Native Windows platform services for the Rust rewrite.
//!
//! The clipboard module uses Win32 user32/kernel32 directly (no console tools
//! and no .NET helper). More platform modules are added as migration proceeds.

#[cfg(windows)]
pub mod clipboard {
    use std::ptr::{self, null_mut};
    use std::time::Duration;
    use thiserror::Error;
    use windows_sys::Win32::Foundation::GlobalFree;
    use windows_sys::Win32::System::DataExchange::{
        CloseClipboard, EmptyClipboard, GetClipboardData, OpenClipboard, SetClipboardData,
    };
    use windows_sys::Win32::System::Memory::{
        GMEM_MOVEABLE, GlobalAlloc, GlobalLock, GlobalSize, GlobalUnlock,
    };

    const CF_UNICODETEXT: u32 = 13;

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
    }
}
