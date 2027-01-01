//! WinUI's pinned Xenova export, shared on disk with the original app.
use serde::Deserialize;
use sha2::{Digest, Sha256};
use std::{
    fs,
    io::{Read, Write},
    path::{Path, PathBuf},
    sync::{
        OnceLock,
        atomic::{AtomicBool, Ordering},
    },
    time::Duration,
};

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct File {
    local_file_name: String,
    remote_relative_path: String,
    approximate_bytes: u64,
    sha256: Option<String>,
}
#[derive(Deserialize)]
struct Manifest {
    revision: String,
    files: Vec<File>,
}
fn manifest() -> &'static Manifest {
    static DATA: OnceLock<Manifest> = OnceLock::new();
    DATA.get_or_init(|| {
        serde_json::from_str(include_str!("../manifest.json")).expect("bundled NLLB manifest")
    })
}
pub fn root() -> Result<PathBuf, String> {
    std::env::var_os("LOCALAPPDATA")
        .map(PathBuf::from)
        .filter(|p| p.is_absolute())
        .map(|p| p.join("Easydict/Models/nllb-200-distilled-600M"))
        .ok_or("缺少 LOCALAPPDATA".into())
}

pub fn installed() -> bool {
    root().is_ok_and(|dir| {
        manifest().files.iter().all(|f| {
            fs::metadata(dir.join(&f.local_file_name)).is_ok_and(|m| {
                if f.sha256.is_some() {
                    m.len() == f.approximate_bytes
                } else {
                    m.len() > 0
                }
            })
        })
    })
}
fn valid(path: &Path, f: &File) -> bool {
    let Ok(mut file) = fs::File::open(path) else {
        return false;
    };
    let Ok(size) = file.metadata().map(|m| m.len()) else {
        return false;
    };
    if let Some(expected) = &f.sha256 {
        if size != f.approximate_bytes {
            return false;
        }
        let mut hash = Sha256::new();
        let mut buffer = vec![0; 1024 * 1024];
        loop {
            match file.read(&mut buffer) {
                Ok(0) => break,
                Ok(n) => hash.update(&buffer[..n]),
                Err(_) => return false,
            }
        }
        hash.finalize()
            .iter()
            .map(|b| format!("{b:02x}"))
            .collect::<String>()
            == *expected
    } else {
        size <= 65536
            && serde_json::from_reader::<_, serde_json::Value>(file)
                .is_ok_and(|v| v["model_type"] == "m2m_100" && v["d_model"] == 1024)
    }
}
pub(super) fn verify(dir: &Path) -> Result<(), String> {
    for f in &manifest().files {
        if !valid(&dir.join(&f.local_file_name), f) {
            return Err(format!(
                "NLLB 模型文件缺失或校验失败：{}，请在设置中下载",
                f.local_file_name
            ));
        }
    }
    Ok(())
}

pub fn download(cancel: &AtomicBool, mut progress: impl FnMut(u64, u64)) -> Result<(), String> {
    static LOCK: std::sync::Mutex<()> = std::sync::Mutex::new(());
    let _guard = LOCK.try_lock().map_err(|_| "模型下载正在进行中")?;
    let dir = root()?;
    fs::create_dir_all(&dir).map_err(super::msg)?;
    let client = reqwest::blocking::Client::builder()
        .connect_timeout(Duration::from_secs(12))
        .timeout(Duration::from_secs(900))
        .build()
        .map_err(super::msg)?;
    let m = manifest();
    let total = m.files.iter().map(|f| f.approximate_bytes).sum::<u64>() + crate::runtime::SIZE;
    crate::runtime::install(&client, cancel, &mut |n| progress(n, total))?;
    let mut done = crate::runtime::SIZE;
    for f in &m.files {
        if cancel.load(Ordering::Acquire) {
            return Err("已取消下载".into());
        }
        let path = dir.join(&f.local_file_name);
        if !valid(&path, f) {
            let temp = dir.join(format!(
                ".{}.{}.part",
                f.local_file_name,
                std::process::id()
            ));
            let result = (|| -> Result<(), String> {
                let mut response = client
                    .get(format!(
                        "https://huggingface.co/Xenova/nllb-200-distilled-600M/resolve/{}/{}",
                        m.revision, f.remote_relative_path
                    ))
                    .send()
                    .and_then(|r| r.error_for_status())
                    .map_err(|e| format!("下载 {} 失败：{}", f.local_file_name, e.without_url()))?;
                let mut out = fs::File::create_new(&temp).map_err(super::msg)?;
                let mut buf = vec![0; 256 * 1024];
                let mut bytes = 0;
                loop {
                    if cancel.load(Ordering::Acquire) {
                        return Err("已取消下载".into());
                    }
                    let n = response.read(&mut buf).map_err(|_| "下载中断，请重试")?;
                    if n == 0 {
                        break;
                    }
                    bytes += n as u64;
                    if bytes > f.approximate_bytes.max(65536) {
                        return Err("模型文件过大".into());
                    }
                    out.write_all(&buf[..n]).map_err(super::msg)?;
                    progress(done + bytes.min(f.approximate_bytes), total);
                }
                drop(out);
                if !valid(&temp, f) {
                    return Err(format!("{} 校验失败", f.local_file_name));
                }
                if cancel.load(Ordering::Acquire) {
                    return Err("已取消下载".into());
                }
                fs::rename(&temp, &path).map_err(super::msg)
            })();
            if result.is_err() {
                let _ = fs::remove_file(&temp);
            }
            result?;
        }
        done += f.approximate_bytes;
        progress(done, total);
    }
    fs::write(dir.join(".complete"), &m.revision).map_err(super::msg)
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    #[ignore = "requires isolated test root with verified weights and an installed runtime"]
    fn repair_missing_configuration() {
        let local = std::env::var_os("EASYDICT_NLLB_TEST_ROOT").unwrap();
        assert_eq!(std::env::var_os("LOCALAPPDATA").unwrap(), local);
        let dir = root().unwrap();
        assert!(crate::runtime::installed());
        assert!(!dir.join("config.json").exists());
        let mut retained = Vec::new();
        for f in manifest().files.iter().filter(|f| f.sha256.is_some()) {
            let path = dir.join(&f.local_file_name);
            assert!(valid(&path, f));
            retained.push((
                path.clone(),
                fs::metadata(path).unwrap().modified().unwrap(),
            ));
        }
        let stop = AtomicBool::new(true);
        assert!(download(&stop, |_, _| panic!()).is_err());
        stop.store(false, Ordering::Release);
        let mut last = 0;
        download(&stop, |done, total| {
            assert!(done >= last && done <= total);
            last = done;
        })
        .unwrap();
        assert!(installed() && dir.join(".complete").is_file());
        for (path, modified) in retained {
            assert_eq!(fs::metadata(path).unwrap().modified().unwrap(), modified);
        }
    }
}
