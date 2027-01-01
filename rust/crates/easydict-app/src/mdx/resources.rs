//! MDD companion archives. HTML may only name a key within an archive.
//! Neither local paths nor URLs in entries are opened as files.
use super::Cache;
use image::{ImageFormat, ImageReader, Limits, RgbaImage};
use regex::Regex;
use slint::{Image, ModelRc, SharedPixelBuffer, VecModel};
use std::{
    io::Cursor,
    path::{Path, PathBuf},
    sync::LazyLock,
};

pub(super) fn discover(path: &Path) -> Vec<PathBuf> {
    let mut paths = vec![];
    let base = path.with_extension("mdd");
    if base.is_file() {
        paths.push(base)
    }
    for n in 1..=99 {
        let next = path.with_extension(format!("{n}.mdd"));
        if !next.is_file() {
            break;
        }
        paths.push(next);
    }
    paths
}

fn keys(raw: &str) -> Vec<String> {
    static SRC: LazyLock<Regex> = LazyLock::new(|| {
        Regex::new(r#"(?is)<img\b[^>]*?\s+src\s*=\s*(?:"([^"]+)"|'([^']+)'|([^\s>]+))"#).unwrap()
    });
    references(raw, &SRC, false)
}

pub(super) fn recordings(raw: &str) -> Vec<String> {
    static LINKS: LazyLock<Regex> = LazyLock::new(|| {
        Regex::new(r#"(?is)<(?:a\b[^>]*?\s+href|(?:audio|source)\b[^>]*?\s+src)\s*=\s*(?:"([^"]+)"|'([^']+)'|([^\s>]+))"#).unwrap()
    });
    references(raw, &LINKS, true)
}

fn references(raw: &str, pattern: &Regex, audio: bool) -> Vec<String> {
    let mut keys = vec![];
    for captures in pattern.captures_iter(raw).take(32) {
        let Some(src) = captures.iter().skip(1).flatten().next() else {
            continue;
        };
        let src = src.as_str().trim().split(['?', '#']).next().unwrap_or("");
        let src = if audio
            && src
                .get(..8)
                .is_some_and(|s| s.eq_ignore_ascii_case("sound://"))
        {
            &src[8..]
        } else {
            src
        };
        if src.len() > 2048 {
            continue;
        }
        let Ok(path) = percent_encoding::percent_decode_str(src).decode_utf8() else {
            continue;
        };
        let path = path.replace("&amp;", "&").replace('/', "\\");
        if path.starts_with("\\\\") || path.contains(':') || path.chars().any(char::is_control) {
            continue;
        }
        if audio
            && !path.rsplit_once('.').is_some_and(|(_, ext)| {
                matches!(ext.to_ascii_lowercase().as_str(), "wav" | "mp3" | "ogg")
            })
        {
            continue;
        }
        let mut parts = vec![];
        for part in path.split('\\') {
            match part {
                "" | "." => {}
                ".." => {
                    parts.clear();
                    break;
                }
                p => parts.push(p),
            }
        }
        if !parts.is_empty() {
            let key = format!("\\{}", parts.join("\\"));
            if !keys.contains(&key) {
                keys.push(key)
            }
        }
        if keys.len() == 6 {
            break;
        }
    }
    keys
}

pub(super) fn recording(
    cache: &mut Cache,
    path: &Path,
    paths: Option<&[PathBuf]>,
    key: &str,
) -> Result<Vec<u8>, String> {
    let fallback;
    let paths = if let Some(paths) = paths {
        paths
    } else {
        fallback = discover(path);
        fallback.as_slice()
    };
    for archive in paths.iter().take(100) {
        let Ok((reader, mut f)) = cache.get(archive, true) else {
            continue;
        };
        if let Ok(Some(data)) = reader.bytes(&mut f, key, 8 * 1024 * 1024)
            && !data.is_empty()
        {
            return Ok(data);
        }
    }
    Err("未找到词典发音，请检查 MDD 资源包".into())
}
fn decode(bytes: Vec<u8>) -> Option<RgbaImage> {
    let format = image::guess_format(&bytes).ok()?;
    if !matches!(format, ImageFormat::Png | ImageFormat::Jpeg) {
        return None;
    }
    let mut decoder = ImageReader::with_format(Cursor::new(bytes), format);
    let mut limits = Limits::default();
    limits.max_image_width = Some(4096);
    limits.max_image_height = Some(4096);
    limits.max_alloc = Some(32 * 1024 * 1024);
    decoder.limits(limits);
    let mut image = decoder.decode().ok()?;
    if image.width() > 800 || image.height() > 480 {
        image = image.thumbnail(800, 480)
    }
    Some(image.into_rgba8())
}

pub(super) fn images(
    cache: &mut Cache,
    path: &Path,
    paths: Option<&[PathBuf]>,
    raw: &str,
) -> Vec<RgbaImage> {
    let keys = keys(raw);
    if keys.is_empty() {
        return vec![];
    }
    let fallback;
    let paths = if let Some(paths) = paths {
        paths
    } else {
        fallback = discover(path);
        fallback.as_slice()
    };
    let mut found = vec![None; keys.len()];
    for archive in paths.iter().take(100) {
        if !archive
            .extension()
            .is_some_and(|s| s.eq_ignore_ascii_case("mdd"))
        {
            continue;
        }
        let Ok((reader, mut file)) = cache.get(archive, true) else {
            continue;
        };
        for (slot, key) in found.iter_mut().zip(&keys) {
            if slot.is_none() {
                *slot = reader
                    .bytes(&mut file, key, 8 * 1024 * 1024)
                    .ok()
                    .flatten()
                    .and_then(decode);
            }
        }
        if found.iter().all(Option::is_some) {
            break;
        }
    }
    found.into_iter().flatten().collect()
}
pub(super) fn model(images: Vec<RgbaImage>) -> ModelRc<Image> {
    let list = images
        .into_iter()
        .map(|img| {
            Image::from_rgba8(SharedPixelBuffer::clone_from_slice(
                img.as_raw(),
                img.width(),
                img.height(),
            ))
        })
        .collect::<Vec<_>>();
    std::rc::Rc::new(VecModel::from(list)).into()
}
#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn local_keys_only() {
        assert_eq!(
            recordings(
                r#"<a href="sound://voice/us%20one.mp3">US</a><a href="sound://voice/us%20one.mp3"><audio src='voice/cn.wav'><source src='/voice/jp.ogg'><a href="entry://other"><audio src="http://host/b.mp3"><a href="sound://../x.wav"><img src="skip.wav">"#
            ),
            [r"\voice\us one.mp3", r"\voice\cn.wav", r"\voice\jp.ogg"]
        );
        assert_eq!(
            keys(
                r#"<img src="https://host/logo.png"><img src="//host/x"><img src='C:\x'><img src='%2e%2e/secret'><img data-src="x" src='./pic/a%20b.png?x=1'><IMG SRC=/pic/a%20b.png><img src=data:image/png>"#
            ),
            [r"\pic\a b.png"]
        );
        assert!(decode(b"garbage".to_vec()).is_none());
    }
    #[test]
    fn numbered_archives_and_missing_resources() {
        let dir = std::env::temp_dir().join(format!("mdd-{}", uuid::Uuid::new_v4()));
        std::fs::create_dir(&dir).unwrap();
        let path = dir.join("a.b.mdx");
        let base = dir.join("a.b.mdd");
        let one = dir.join("a.b.1.mdd");
        std::fs::write(&base, b"invalid").unwrap();
        std::fs::write(&one, include_bytes!("fruit.mdd")).unwrap();
        std::fs::write(dir.join("a.b.3.mdd"), b"gap").unwrap();
        assert_eq!(discover(&path), [base, one]);
        let mut cache = Cache::default();
        let pictures = images(
            &mut cache,
            &path,
            None,
            r#"<img src='missing'><img src='images/苹果%20pear.png'>"#,
        );
        assert_eq!(pictures.len(), 1);
        assert_eq!(pictures[0].dimensions(), (128, 64));
        assert_eq!(pictures[0].get_pixel(40, 33).0, [198, 53, 48, 255]);
        std::fs::remove_dir_all(dir).unwrap();
    }
}
