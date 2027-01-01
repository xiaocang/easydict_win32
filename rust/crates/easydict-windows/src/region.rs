//! Local Windows signals only. A time zone alone does not identify a region.
use windows::Win32::Globalization::{GetUserDefaultUILanguage, LCIDToLocaleName};

fn mainland(name: &str) -> bool {
    name.eq_ignore_ascii_case("zh-CN") || name.eq_ignore_ascii_case("zh-Hans-CN")
}

pub fn mainland_ui() -> bool {
    let mut name = [0u16; 85];
    let n = unsafe { LCIDToLocaleName(GetUserDefaultUILanguage().into(), Some(&mut name), 0) };
    n > 1 && mainland(&String::from_utf16_lossy(&name[..n as usize - 1]))
}

pub fn china_time_zone() -> bool {
    windows_registry::LOCAL_MACHINE
        .open(r"SYSTEM\CurrentControlSet\Control\TimeZoneInformation")
        .and_then(|key| key.get_string("TimeZoneKeyName"))
        .is_ok_and(|name| {
            name.eq_ignore_ascii_case("China Standard Time")
                || name.eq_ignore_ascii_case("Asia/Shanghai")
        })
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn only_explicit_mainland_locales_match() {
        for name in ["zh-CN", "ZH-hans-cn"] {
            assert!(mainland(name));
        }
        for name in [
            "zh",
            "zh-Hans",
            "zh-SG",
            "zh-Hans-SG",
            "zh-HK",
            "zh-TW",
            "en-US",
            "",
        ] {
            assert!(!mainland(name));
        }
        println!(
            "Windows UI mainland={}, China time zone={}",
            mainland_ui(),
            china_time_zone()
        );
    }
}
