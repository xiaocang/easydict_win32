//! The WinUI icon catalog, embedded so portable builds need no loose artwork.
use std::ptr::null_mut;
use windows_sys::Win32::{
    Graphics::Gdi::{COLOR_WINDOW, GetSysColor},
    System::Registry::{HKEY_CURRENT_USER, RRF_RT_REG_DWORD, RegGetValueW},
    UI::{
        Accessibility::{HCF_HIGHCONTRASTON, HIGHCONTRASTW},
        WindowsAndMessaging::*,
    },
};

pub const IDS: [&str; 4] = ["default", "e", "ajp", "wen"];
pub fn index(id: &str) -> usize {
    IDS.iter()
        .position(|known| known.eq_ignore_ascii_case(id.trim()))
        .unwrap_or(0)
}
macro_rules! asset {
    ($name:literal) => {
        include_bytes!(concat!(
            "../../../../dotnet/src/Easydict.WinUI/Assets/Branding/",
            $name
        )) as &[u8]
    };
}
const FILES: [[&[u8]; 2]; 4] = [
    [
        asset!("Unplated/AppIcon.ico"),
        asset!("Unplated/AppIcon.Dark.ico"),
    ],
    [asset!("TrayIcons/e.ico"), asset!("TrayIcons/e.dark.ico")],
    [
        asset!("TrayIcons/ajp.ico"),
        asset!("TrayIcons/ajp.dark.ico"),
    ],
    [
        asset!("TrayIcons/wen.ico"),
        asset!("TrayIcons/wen.dark.ico"),
    ],
];

pub fn preview(id: usize, dark: bool) -> Option<&'static [u8]> {
    frame(FILES.get(id)?[dark as usize], 48).filter(|bytes| bytes.starts_with(b"\x89PNG"))
}
pub(super) fn high_contrast_dark() -> Option<bool> {
    unsafe {
        let mut contrast: HIGHCONTRASTW = std::mem::zeroed();
        contrast.cbSize = size_of::<HIGHCONTRASTW>() as u32;
        if SystemParametersInfoW(
            SPI_GETHIGHCONTRAST,
            contrast.cbSize,
            (&mut contrast as *mut HIGHCONTRASTW).cast(),
            0,
        ) != 0
            && contrast.dwFlags & HCF_HIGHCONTRASTON != 0
        {
            let c = GetSysColor(COLOR_WINDOW);
            let rgb = [c & 255, (c >> 8) & 255, (c >> 16) & 255];
            return Some(rgb.iter().max().unwrap() + rgb.iter().min().unwrap() < 255);
        }
        None
    }
}
pub fn dark() -> bool {
    if let Some(dark) = high_contrast_dark() {
        return dark;
    }
    unsafe {
        let mut light = 0u32;
        let mut size = 4;
        RegGetValueW(
            HKEY_CURRENT_USER,
            windows_sys::w!("Software\\Microsoft\\Windows\\CurrentVersion\\Themes\\Personalize"),
            windows_sys::w!("SystemUsesLightTheme"),
            RRF_RT_REG_DWORD,
            null_mut(),
            (&mut light as *mut u32).cast(),
            &mut size,
        ) != 0
            || light == 0
    }
}

// An ICO directory uses byte offsets, unlike an executable group resource.
// Prefer an exact size, then a larger frame to downsample, then the largest available.
fn frame(bytes: &[u8], size: i32) -> Option<&[u8]> {
    if bytes.get(..4)? != [0, 0, 1, 0] {
        return None;
    }
    let count = u16::from_le_bytes(bytes.get(4..6)?.try_into().ok()?) as usize;
    let entry = bytes
        .get(6..6 + 16 * count)?
        .chunks_exact(16)
        .min_by_key(|e| {
            let width = if e[0] == 0 { 256 } else { e[0] as i32 };
            (
                width < size,
                width.abs_diff(size),
                std::cmp::Reverse(u16::from_le_bytes([e[6], e[7]])),
            )
        })?;
    let len = u32::from_le_bytes(entry[8..12].try_into().ok()?) as usize;
    let start = u32::from_le_bytes(entry[12..16].try_into().ok()?) as usize;
    bytes
        .get(start..start.checked_add(len)?)
        .filter(|data| !data.is_empty())
}

pub(super) struct Icon(pub HICON);
impl Icon {
    pub fn load(id: usize, dark: bool) -> Option<Self> {
        let size = unsafe { GetSystemMetrics(SM_CXSMICON) }.max(16);
        Self::sized(id, dark, size)
    }
    pub fn sized(id: usize, dark: bool, size: i32) -> Option<Self> {
        Self::resource(frame(FILES.get(id)?[dark as usize], size)?, size)
    }
    pub fn resource(bytes: &[u8], size: i32) -> Option<Self> {
        let handle = unsafe {
            CreateIconFromResourceEx(
                bytes.as_ptr(),
                bytes.len() as u32,
                1,
                0x30000,
                size,
                size,
                LR_DEFAULTCOLOR,
            )
        };
        (!handle.is_null()).then(|| Self(handle))
    }
}
impl Drop for Icon {
    fn drop(&mut self) {
        unsafe {
            DestroyIcon(self.0);
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn loads_every_bundled_taskbar_icon() {
        assert_eq!(index(" WEN "), 3);
        assert_eq!(index("custom"), 0);
        for i in 0..IDS.len() {
            for theme in [true, false] {
                assert!(preview(i, theme).is_some());
                assert!(Icon::load(i, theme).is_some(), "icon {i}, dark {theme}");
            }
        }
        let _ = dark();
    }
    #[test]
    fn rejects_truncated_directories_and_out_of_range_offsets() {
        let data = FILES[0][0];
        for len in [0, 5, 6, 21, 40] {
            assert!(frame(&data[..len], 16).is_none())
        }
    }
}
