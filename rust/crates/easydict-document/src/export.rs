//! Generate all output before replacing the explicitly chosen destination.
use std::{
    fs::{self, File},
    io::Write,
    path::{Path, PathBuf},
    sync::atomic::{AtomicBool, Ordering},
};

#[derive(Debug, Clone, Copy, PartialEq)]
pub enum Mode {
    Monolingual,
    Bilingual,
    Both,
}

impl Mode {
    pub fn parse(value: &str) -> Self {
        match value.to_ascii_lowercase().as_str() {
            "dual" | "bilingual" => Self::Bilingual,
            "both" => Self::Both,
            _ => Self::Monolingual,
        }
    }
    pub fn setting(self) -> &'static str {
        match self {
            Self::Monolingual => "Monolingual",
            Self::Bilingual => "Bilingual",
            Self::Both => "Both",
        }
    }
}

struct Staged(PathBuf);
impl Drop for Staged {
    fn drop(&mut self) {
        let _ = fs::remove_file(&self.0);
    }
}

fn stage(path: &Path, bytes: &[u8]) -> Result<Staged, String> {
    let temp = path.with_file_name(format!(".easydict-{}.tmp", uuid::Uuid::new_v4()));
    let mut file = File::create_new(&temp).map_err(|e| e.to_string())?;
    let staged = Staged(temp);
    let result = file.write_all(bytes).and_then(|_| file.sync_all());
    drop(file);
    result.map_err(|e| e.to_string())?;
    Ok(staged)
}

pub fn save(
    path: &Path,
    source: &str,
    translated: &str,
    mode: Mode,
    cancel: &AtomicBool,
) -> Result<Option<PathBuf>, String> {
    save_with_layout(path, source, translated, mode, cancel, None).map(|(second, _)| second)
}

pub fn save_with_layout(
    path: &Path,
    source: &str,
    translated: &str,
    mode: Mode,
    cancel: &AtomicBool,
    origin: Option<(&Path, &super::pdf::Origin)>,
) -> Result<(Option<PathBuf>, Vec<usize>), String> {
    publish(path, source, translated, mode, cancel, origin, true)
}

pub fn save_new_pdf(
    path: &Path,
    source: &str,
    translated: &str,
    mode: Mode,
    cancel: &AtomicBool,
    origin: Option<(&Path, &super::pdf::Origin)>,
) -> Result<(Option<PathBuf>, Vec<usize>), String> {
    publish(path, source, translated, mode, cancel, origin, false)
}

fn publish(
    path: &Path,
    source: &str,
    translated: &str,
    mode: Mode,
    cancel: &AtomicBool,
    origin: Option<(&Path, &super::pdf::Origin)>,
    replace: bool,
) -> Result<(Option<PathBuf>, Vec<usize>), String> {
    let check = || {
        if cancel.load(Ordering::Acquire) {
            Err("已取消导出")
        } else {
            Ok(())
        }
    };
    check()?;
    let ext = path
        .extension()
        .and_then(|ext| ext.to_str())
        .unwrap_or_default()
        .to_ascii_lowercase();
    let mut second = None;
    let mut reflowed = vec![];
    let primary = match ext.as_str() {
        "html" | "htm" => super::bilingual_html(source, translated).into_bytes(),
        "txt" | "md" | "markdown" => translated.as_bytes().to_vec(),
        "pdf" => {
            let template = origin
                .map(|(file, metadata)| {
                    super::pdf::Template::prepare(file, metadata, source, translated)
                })
                .transpose()?;
            check()?;
            if let Some(t) = &template {
                reflowed = t.reflowed();
            }
            let render = |dual| match &template {
                Some(t) => t.render(dual),
                None => super::pdf::export(source, translated, dual),
            };
            if mode == Mode::Both {
                let mut name = path.file_stem().ok_or("无效文件名")?.to_owned();
                name.push("-bilingual.pdf");
                let other = path.with_file_name(name);
                if other.try_exists().map_err(|e| e.to_string())? {
                    return Err(format!("双语文件已存在，请更换文件名：{}", other.display()));
                }
                second = Some((other, render(true)?));
                check()?;
            }
            render(mode == Mode::Bilingual)?
        }
        _ => return Err("请选择 .txt、.md、.html 或 .pdf 后缀".into()),
    };
    check()?;
    let staged = stage(path, &primary)?;
    let mut sibling = None;
    if let Some((other, bytes)) = second {
        let staged_second = stage(&other, &bytes)?;
        check()?;
        // No overwrite confirmation exists for this derived path. A hard link
        // publishes the finished file only when that name is still vacant.
        fs::hard_link(&staged_second.0, &other)
            .map_err(|e| format!("双语副本创建失败，可单独导出双语 PDF：{e}"))?;
        sibling = Some(other);
    } else {
        check()?;
    }
    let result = if replace {
        fs::rename(&staged.0, path)
    } else {
        fs::hard_link(&staged.0, path)
    };
    if let Err(e) = result {
        return Err(match sibling {
            Some(other) => format!("双语文件已保存到 {}，主文件写入失败：{e}", other.display()),
            None => e.to_string(),
        });
    }
    Ok((sibling, reflowed))
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn both_outputs_preserve_existing_siblings_and_cancelled_exports() {
        let dir = std::env::temp_dir().join(uuid::Uuid::new_v4().to_string());
        fs::create_dir(&dir).unwrap();
        let path = dir.join("双语测试.pdf");
        fs::write(&path, b"old").unwrap();
        let stop = AtomicBool::new(true);
        assert!(save(&path, "original", "translation", Mode::Both, &stop).is_err());
        assert_eq!(fs::read(&path).unwrap(), b"old");
        stop.store(false, Ordering::Release);
        assert!(save_new_pdf(&path, "a", "b", Mode::Monolingual, &stop, None).is_err());
        assert_eq!(fs::read(&path).unwrap(), b"old");
        let second = save(&path, "original", "translation", Mode::Both, &stop)
            .unwrap()
            .unwrap();
        assert_eq!(second, dir.join("双语测试-bilingual.pdf"));
        assert_eq!(lopdf::Document::load(&path).unwrap().get_pages().len(), 1);
        assert_eq!(lopdf::Document::load(&second).unwrap().get_pages().len(), 2);
        let before = fs::read(&path).unwrap();
        assert!(save(&path, "other", "replacement", Mode::Both, &stop).is_err());
        assert_eq!(before, fs::read(&path).unwrap());
        fs::remove_file(path).unwrap();
        fs::remove_file(second).unwrap();
        fs::remove_dir(dir).unwrap();
    }
}
