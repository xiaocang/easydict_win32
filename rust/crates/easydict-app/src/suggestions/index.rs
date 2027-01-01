//! WinUI LexIndex v1 serializes unique originals in normalized ordinal order.
//! Read just the offset table and UTF-8 tail, not the much larger DAWG.
use super::Dictionary;
use std::{
    fs::File,
    io::{Read, Seek, SeekFrom},
    path::Path,
    time::SystemTime,
};
use unicode_normalization::UnicodeNormalization;

pub(super) fn normalize(s: &str) -> String {
    s.trim().nfkc().flat_map(char::to_lowercase).collect()
}
fn folder(id: &str) -> String {
    use std::fmt::Write;
    let mut out = String::new();
    for byte in id.bytes() {
        if byte.is_ascii_alphanumeric() || b"-._~".contains(&byte) {
            out.push(byte as char)
        } else {
            let _ = write!(out, "%{byte:02X}");
        }
    }
    out
}

#[derive(serde::Deserialize)]
#[serde(rename_all = "PascalCase")]
struct Manifest {
    service_id: String,
    source_path: String,
    source_length: u64,
    source_last_write_utc: String,
    index_format_version: u32,
    normalization_id: String,
    entry_count: u32,
}

#[derive(PartialEq, Eq, Clone)]
pub(super) struct Stamp {
    index: (SystemTime, u64),
    manifest: (SystemTime, u64),
    source: (SystemTime, u64),
}
fn stamp(p: &Path) -> Option<(SystemTime, u64)> {
    let info = p.metadata().ok()?;
    info.is_file()
        .then_some((info.modified().ok()?, info.len()))
}
pub(super) fn open(
    root: &Path,
    d: &Dictionary,
    cache: &mut Option<(String, Stamp, Index)>,
) -> Option<()> {
    let dir = root.join(folder(&d.id));
    let manifest = dir.join("manifest.json");
    let file = dir.join("index.bin");
    let path = Path::new(&d.path);
    if !path.is_absolute() || d.path.starts_with(r"\\") || d.path.starts_with("//") {
        return None;
    }
    let info = Stamp {
        index: stamp(&file)?,
        manifest: stamp(&manifest)?,
        source: stamp(path)?,
    };
    if cache
        .as_ref()
        .is_some_and(|(key, s, _)| key == &d.path && *s == info)
    {
        return Some(());
    }
    if info.manifest.1 > 65536 {
        return None;
    }
    let manifest: Manifest =
        serde_json::from_reader(File::open(manifest).ok()?.take(65536)).ok()?;
    let modified = chrono::DateTime::parse_from_rfc3339(&manifest.source_last_write_utc).ok()?;
    if manifest.service_id != d.id
        || !manifest.source_path.eq_ignore_ascii_case(&d.path)
        || manifest.index_format_version != 1
        || manifest.normalization_id != "nfkc-lower-invariant-v1"
        || manifest.source_length != info.source.1
        || SystemTime::from(modified) != info.source.0
    {
        return None;
    }
    let index = Index::read(File::open(file).ok()?, manifest.entry_count)?;
    *cache = Some((d.path.clone(), info, index));
    Some(())
}

pub(super) struct Index {
    offsets: Vec<u32>,
    words: String,
}
impl Index {
    pub(super) fn size(&self) -> usize {
        self.words.len() + 4 * self.offsets.len()
    }
    fn read(mut file: impl Read + Seek, entries: u32) -> Option<Self> {
        let mut header = [0u8; 40];
        file.read_exact(&mut header).ok()?;
        let n = |i: usize| u32::from_le_bytes(header[i..i + 4].try_into().unwrap()) as u64;
        if &header[..4] != b"LXDX"
            || n(4) != 1
            || n(8) != 1
            || n(12) == 0
            || n(20) != u64::from(entries)
            || n(24) != n(20)
            || n(28) != n(32)
            || n(32) < n(20)
        {
            return None;
        }
        let start = 40 + n(12) * 12 + n(16) * 8 + n(24) * 8 + n(28) * 4;
        let tail = (n(32) + 1) * 4 + n(36);
        if tail > 64 * 1024 * 1024 || file.seek(SeekFrom::End(0)).ok()? != start + tail {
            return None;
        }
        file.seek(SeekFrom::Start(start)).ok()?;
        let mut table = vec![0; (n(32) as usize + 1) * 4];
        file.read_exact(&mut table).ok()?;
        let offsets: Vec<_> = table
            .chunks_exact(4)
            .map(|x| u32::from_le_bytes(x.try_into().unwrap()))
            .collect();
        drop(table);
        let mut text = vec![0; n(36) as usize];
        file.read_exact(&mut text).ok()?;
        let words = String::from_utf8(text).ok()?;
        if offsets.first() != Some(&0)
            || offsets.last().copied() != Some(words.len() as u32)
            || offsets
                .windows(2)
                .any(|w| w[0] >= w[1] || !words.is_char_boundary(w[1] as usize))
        {
            return None;
        }
        Some(Self { offsets, words })
    }
    fn word(&self, i: usize) -> &str {
        &self.words[self.offsets[i] as usize..self.offsets[i + 1] as usize]
    }
    pub(super) fn find(&self, query: &str, wild: bool, stop: &impl Fn() -> bool) -> Vec<String> {
        let q = normalize(query);
        let Some((prefix, pattern)) = matcher(&q, wild) else {
            return vec![];
        };
        let count = self.offsets.len() - 1;
        let (mut lo, mut hi) = (0, count);
        while lo < hi {
            let mid = (lo + hi) / 2;
            if normalize(self.word(mid))
                .encode_utf16()
                .cmp(prefix.encode_utf16())
                .is_lt()
            {
                lo = mid + 1
            } else {
                hi = mid
            }
        }
        let mut results = vec![];
        let mut previous = None;
        for i in lo..count {
            if i % 256 == 0 && stop() {
                break;
            }
            let word = self.word(i);
            let key = normalize(word);
            if !key.starts_with(prefix) {
                break;
            }
            if previous.as_ref() != Some(&key)
                && pattern.as_ref().is_none_or(|p| p.is_match(&key))
                && word.len() <= 2048
                && !word.chars().any(char::is_control)
            {
                previous = Some(key);
                results.push(word.to_owned());
                if results.len() == if wild { 10 } else { 5 } {
                    break;
                }
            }
        }
        results
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::io::Cursor;
    // Produced by dotnet/lib/LexIndex LexIndexBuilder.BuildAsync, not a Rust round trip.
    const DATA: &[u8] = include_bytes!("fixture.bin");
    #[test]
    fn winui_v1_unicode_prefix_and_wildcards() {
        let index = Index::read(Cursor::new(DATA), 17).unwrap();
        let query = |s, w| index.find(s, w, &|| false);
        assert_eq!(
            query("Ａpp", false),
            ["appetite", "Apple", "appliance", "application", "apply"]
        );
        assert_eq!(query("abc", false), ["ＡＢＣ"]);
        assert_eq!(query("中", false), ["中文"]);
        assert_eq!(query("a?t*", true), ["apt", "art", "artful"]);
        assert_eq!(query("*fé", true), ["café"]);
        assert_eq!(query("一?三", true), ["一二三"]);
        assert!(index.find("*fé", true, &|| true).is_empty());
    }
    #[test]
    fn malformed_indexes_and_paths() {
        assert_eq!(folder("mdx::英/.."), "mdx%3A%3A%E8%8B%B1%2F..");
        for n in [0, 39, 40, DATA.len() - 1] {
            assert!(Index::read(Cursor::new(&DATA[..n]), 17).is_none())
        }
        for i in [0, 4, 8, 20, 32, 36, DATA.len() - 116 - 8, DATA.len() - 1] {
            let mut bytes = DATA.to_vec();
            bytes[i] = 255;
            assert!(Index::read(Cursor::new(bytes), 17).is_none(), "{i}");
        }
    }
}

pub(super) fn matcher(q: &str, wild: bool) -> Option<(&str, Option<regex::Regex>)> {
    let (prefix, pattern) = if wild {
        let mut pattern = String::from(r"\A");
        for c in q.chars() {
            match c {
                '*' => pattern.push_str(".*"),
                '?' => pattern.push('.'),
                _ => pattern.push_str(&regex::escape(&c.to_string())),
            }
        }
        pattern.push_str(r"\z");
        let Ok(pattern) = regex::Regex::new(&pattern) else {
            return None;
        };
        (q.split(['*', '?']).next().unwrap_or(""), Some(pattern))
    } else {
        (q, None)
    };

    Some((prefix, pattern))
}
