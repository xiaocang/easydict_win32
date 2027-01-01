//! Windows Extended Linguistic Services, using only the system language detector.
use windows::Win32::Globalization::{
    ELS_GUID_LANGUAGE_DETECTION, MAPPING_ENUM_OPTIONS, MAPPING_PROPERTY_BAG,
    MappingFreePropertyBag, MappingFreeServices, MappingGetServices, MappingRecognizeText,
};

/// Read the highest ranked language tag in the UTF-16 MULTI_SZ response.
fn top_tag(data: &[u8]) -> Option<String> {
    if data.len() % 2 != 0 {
        return None;
    }
    let mut tag = String::new();
    for pair in data.chunks_exact(2).take(64) {
        match u16::from_le_bytes([pair[0], pair[1]]) {
            0 => return (!tag.is_empty()).then_some(tag),
            n if n < 128 && ((n as u8).is_ascii_alphanumeric() || n == 45) => {
                tag.push(n as u8 as char)
            }
            _ => return None,
        }
    }
    None
}

pub fn detect(text: &str) -> Option<String> {
    let mut sample: Vec<_> = text
        .encode_utf16()
        .take(2048)
        .take_while(|&u| u != 0)
        .collect();
    if matches!(sample.last(), Some(0xd800..=0xdbff)) {
        sample.pop();
    }
    if sample.is_empty() {
        return None;
    }
    let mut id = ELS_GUID_LANGUAGE_DETECTION;
    let options = MAPPING_ENUM_OPTIONS {
        Size: size_of::<MAPPING_ENUM_OPTIONS>(),
        pGuid: &mut id,
        ..Default::default()
    };
    let mut services = std::ptr::null_mut();
    let mut count = 0;
    let mut bag = MAPPING_PROPERTY_BAG {
        Size: size_of::<MAPPING_PROPERTY_BAG>(),
        ..Default::default()
    };
    // ELS owns the service list and result ranges. Copy only the tag before
    // releasing the bag, then free the services, including on recognition error.
    unsafe {
        MappingGetServices(Some(&options), &mut services, &mut count).ok()?;
        if services.is_null() {
            return None;
        }
        let mut result = None;
        if count > 0 && MappingRecognizeText(services, &sample, 0, None, &mut bag).is_ok() {
            if bag.dwRangesCount > 0 && !bag.prgResultRanges.is_null() {
                let range = &*bag.prgResultRanges;
                if !range.pData.is_null() && (2..=65536).contains(&range.dwDataSize) {
                    result = top_tag(std::slice::from_raw_parts(
                        range.pData.cast::<u8>(),
                        range.dwDataSize as usize,
                    ));
                }
            }
            let _ = MappingFreePropertyBag(&bag);
        }
        let _ = MappingFreeServices(services);
        result
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn bounded_language_tags() {
        assert_eq!(top_tag(b"f\0r\0\0\0e\0n\0\0\0").as_deref(), Some("fr"));
        for malformed in [&b""[..], b"f\0r\0", b"\0\0", b"f\0r", b"@\0\0\0"] {
            assert_eq!(top_tag(malformed), None);
        }
        assert_eq!(detect(""), None);
    }
    #[test]
    #[ignore = "requires the Windows ELS language detection service"]
    fn system_language_detection() {
        for (s, expected) in [
            ("Bonjour le monde, comment allez-vous aujourd'hui ?", "fr"),
            (
                "Please choose the language you would like to translate into.",
                "en",
            ),
            ("Wie geht es Ihnen heute? Ich spreche Deutsch.", "de"),
            ("这是一个中文句子，我们正在测试语言识别。", "zh"),
            ("這是一個繁體中文的句子，我們正在測試語言識別。", "zh"),
        ] {
            let start = std::time::Instant::now();
            let tag = detect(s);
            eprintln!("{expected} => {tag:?}, {:?}", start.elapsed());
            assert_eq!(
                tag.as_deref().and_then(|v| v.split('-').next()),
                Some(expected)
            );
        }
    }
}
