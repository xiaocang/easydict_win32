//! Generate all output before replacing the explicitly chosen destination.
use std::{
    fs::{self, File},
    io::{Read, Write},
    path::{Path, PathBuf},
    sync::atomic::{AtomicBool, Ordering},
};

#[derive(Debug, Clone, Copy, PartialEq, serde::Serialize, serde::Deserialize)]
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

fn check(cancel: &AtomicBool) -> Result<(), String> {
    if cancel.load(Ordering::Acquire) {
        Err("已取消导出".into())
    } else {
        Ok(())
    }
}

fn stage(
    path: &Path,
    mut input: impl Read,
    length: u64,
    cancel: &AtomicBool,
) -> Result<Staged, String> {
    check(cancel)?;
    let temp = path.with_file_name(format!(".easydict-{}.tmp", uuid::Uuid::new_v4()));
    let mut file = File::create_new(&temp).map_err(|e| e.to_string())?;
    let staged = Staged(temp);
    // Always close the Windows file handle before Staged tries to unlink it.
    let result = (|| {
        let mut left = length;
        let mut buf = vec![0; 128 * 1024];
        while left > 0 {
            check(cancel)?;
            let n = left.min(buf.len() as u64) as usize;
            input
                .read_exact(&mut buf[..n])
                .map_err(|e| format!("导出数据不完整：{e}"))?;
            file.write_all(&buf[..n]).map_err(|e| e.to_string())?;
            left -= n as u64;
        }
        file.sync_all().map_err(|e| e.to_string())
    })();
    drop(file);
    result?;
    Ok(staged)
}

/// Only the parent owns destination paths. Both files stay private until
/// the renderer has sent the complete set and final layout diagnostics.
pub struct PdfOutput<'a> {
    path: &'a Path,
    other: Option<PathBuf>,
    staged: Vec<Staged>,
    cancel: &'a AtomicBool,
    replace: bool,
}
impl<'a> PdfOutput<'a> {
    pub fn new(
        path: &'a Path,
        mode: Mode,
        cancel: &'a AtomicBool,
        replace: bool,
    ) -> Result<Self, String> {
        check(cancel)?;
        if !replace && path.try_exists().map_err(|e| e.to_string())? {
            return Err("目标文件已存在".into());
        }
        let other = if mode == Mode::Both {
            let mut stem = path.file_stem().ok_or("无效文件名")?.to_owned();
            stem.push("-bilingual.pdf");
            let other = path.with_file_name(stem);
            if other.try_exists().map_err(|e| e.to_string())? {
                return Err(format!("双语文件已存在，请更换文件名：{}", other.display()));
            }
            Some(other)
        } else {
            None
        };
        Ok(Self {
            path,
            other,
            staged: vec![],
            cancel,
            replace,
        })
    }

    pub fn push(&mut self, mut input: impl Read, length: u64) -> Result<(), String> {
        if self.staged.len() >= 1 + usize::from(self.other.is_some()) || length < 5 {
            return Err("PDF 输出数量或长度无效".into());
        }
        let mut header = [0; 5];
        input.read_exact(&mut header).map_err(|e| e.to_string())?;
        if &header != b"%PDF-" {
            return Err("PDF 输出格式无效".into());
        }
        self.staged.push(stage(
            self.path,
            header.as_slice().chain(input),
            length,
            self.cancel,
        )?);
        Ok(())
    }

    pub fn finish(self) -> Result<Option<PathBuf>, String> {
        check(self.cancel)?;
        let mut files = self.staged.into_iter();
        let primary = files.next().ok_or("未收到 PDF")?;
        let second = match self.other {
            Some(path) => Some((path, files.next().ok_or("未收到双语 PDF")?)),
            None => None,
        };
        commit(self.path, primary, second, self.replace)
    }
}

/// Render one variant at a time so dual export never retains two full PDFs.
pub fn render_pdf(
    source: &str,
    translated: &str,
    mode: Mode,
    origin: Option<(&Path, &super::pdf::Origin)>,
    mut emit: impl FnMut(&[u8]) -> Result<(), String>,
) -> Result<Vec<usize>, String> {
    let template = origin
        .map(|(path, metadata)| super::pdf::Template::prepare(path, metadata, source, translated))
        .transpose()?;
    let mut render = |dual| {
        let bytes = match &template {
            Some(t) => t.render(dual)?,
            None => super::pdf::export(source, translated, dual)?,
        };
        emit(&bytes)
    };
    render(mode == Mode::Bilingual)?;
    if mode == Mode::Both {
        render(true)?
    }
    Ok(template.as_ref().map(|t| t.reflowed()).unwrap_or_default())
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
    check(cancel)?;
    let ext = path
        .extension()
        .and_then(|ext| ext.to_str())
        .unwrap_or_default()
        .to_ascii_lowercase();
    let html;
    let bytes = match ext.as_str() {
        "html" | "htm" => {
            html = super::bilingual_html(source, translated);
            html.as_bytes()
        }
        "txt" | "md" | "markdown" => translated.as_bytes(),
        "pdf" => {
            let mut output = PdfOutput::new(path, mode, cancel, replace)?;
            let reflowed = render_pdf(source, translated, mode, origin, |bytes| {
                output.push(bytes, bytes.len() as u64)
            })?;
            return Ok((output.finish()?, reflowed));
        }
        _ => return Err("请选择 .txt、.md、.html 或 .pdf 后缀".into()),
    };
    let staged = stage(path, bytes, bytes.len() as u64, cancel)?;
    check(cancel)?;
    Ok((commit(path, staged, None, replace)?, vec![]))
}

/// Publish interleaved and translated text using the same staging rules as PDF.
pub fn save_text(
    path: &Path,
    translated: &str,
    bilingual: Option<(PathBuf, &str)>,
    mode: Mode,
    cancel: &AtomicBool,
    replace: bool,
) -> Result<(PathBuf, Option<PathBuf>), String> {
    let second = match bilingual {
        Some((other, text)) => Some((
            other.clone(),
            stage(&other, text.as_bytes(), text.len() as u64, cancel)?,
        )),
        None => None,
    };
    if mode == Mode::Bilingual {
        let (other, content) = second.ok_or("Missing bilingual text")?;
        check(cancel)?;
        commit(&other, content, None, false)?;
        return Ok((other, None));
    }
    let primary = stage(path, translated.as_bytes(), translated.len() as u64, cancel)?;
    check(cancel)?;
    let other = commit(path, primary, second, replace)?;
    Ok((path.to_owned(), other))
}

fn commit(
    path: &Path,
    staged: Staged,
    second: Option<(PathBuf, Staged)>,
    replace: bool,
) -> Result<Option<PathBuf>, String> {
    let mut sibling = None;
    if let Some((other, staged_second)) = second {
        // No overwrite confirmation exists for this derived path. A hard link
        // publishes the finished file only when that name is still vacant.
        fs::hard_link(&staged_second.0, &other)
            .map_err(|e| format!("双语副本创建失败，可单独导出双语 PDF：{e}"))?;
        sibling = Some(other);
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
    Ok(sibling)
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn incomplete_cancelled_or_conflicting_streams_never_replace_files() {
        let dir = std::env::temp_dir().join(uuid::Uuid::new_v4().to_string());
        fs::create_dir(&dir).unwrap();
        let path = dir.join("out.pdf");
        let other = dir.join("out-bilingual.pdf");
        fs::write(&path, b"previous").unwrap();
        let stop = AtomicBool::new(false);
        let bytes = &b"%PDF-fixture"[..];
        for action in 0..4 {
            let mut output = PdfOutput::new(&path, Mode::Both, &stop, true).unwrap();
            output.push(bytes, bytes.len() as u64).unwrap();
            match action {
                0 => {
                    assert!(output.push(bytes, 999).is_err());
                    drop(output);
                }
                1 => assert!(output.finish().is_err()),
                _ => {
                    output.push(bytes, bytes.len() as u64).unwrap();
                    if action == 2 {
                        stop.store(true, Ordering::Release)
                    } else {
                        fs::write(&other, b"new").unwrap()
                    }
                    assert!(output.finish().is_err());
                    stop.store(false, Ordering::Release);
                    if action == 3 {
                        assert_eq!(fs::read(&other).unwrap(), b"new");
                        fs::remove_file(&other).unwrap();
                    }
                }
            }
            assert_eq!(fs::read(&path).unwrap(), b"previous");
            assert_eq!(fs::read_dir(&dir).unwrap().count(), 1);
        }
        fs::remove_file(path).unwrap();
        fs::remove_dir(dir).unwrap();
    }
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
