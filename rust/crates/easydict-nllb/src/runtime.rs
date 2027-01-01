//! Install the same pinned Intel x64 runtime used by WinUI. Publish all native
//! files together, after verifying the complete archive and extracting it.
use crate::msg;
use sha2::{Digest, Sha256};
use std::{
    fs,
    io::{Read, Write},
    path::{Path, PathBuf},
    sync::atomic::{AtomicBool, Ordering},
};
const URL: &str = "https://api.nuget.org/v3-flatcontainer/intel.ml.onnxruntime.openvino/1.21.0/intel.ml.onnxruntime.openvino.1.21.0.nupkg";
const HASH: &str = "a70be78c7ce5c0ff82538f8934fffaafa5f63409ee0604d3990c8b393e178e15";
pub(super) const SIZE: u64 = 40568710;
const PREFIX: &str = "runtimes/win-x64/native/";
pub(super) fn directory() -> Result<PathBuf, String> {
    let base = std::env::var_os("LOCALAPPDATA")
        .map(PathBuf::from)
        .filter(|p| p.is_absolute())
        .ok_or("缺少 LOCALAPPDATA")?;
    Ok(base.join("Easydict/runtimes/openvino/1.21.0/win-x64/native"))
}
fn ready(dir: &Path) -> bool {
    [
        ".complete",
        "onnxruntime.dll",
        "onnxruntime_providers_openvino.dll",
        "openvino.dll",
        "tbb12.dll",
    ]
    .iter()
    .all(|name| dir.join(name).is_file())
}
pub fn installed() -> bool {
    directory().is_ok_and(|p| ready(&p))
}

fn extract(data: Vec<u8>, dir: &Path, cancel: &AtomicBool) -> Result<(), String> {
    if data.len() as u64 != SIZE
        || Sha256::digest(&data)
            .iter()
            .map(|b| format!("{b:02x}"))
            .collect::<String>()
            != HASH
    {
        return Err("Intel 运行库校验失败".into());
    }
    let mut archive = zip::ZipArchive::new(std::io::Cursor::new(data)).map_err(msg)?;
    let staging = dir.with_file_name(format!(".prepare-{}", uuid::Uuid::new_v4()));
    fs::create_dir(&staging).map_err(msg)?;
    let result = (|| {
        for index in 0..archive.len() {
            if cancel.load(Ordering::Acquire) {
                return Err("已取消下载".into());
            }
            let mut item = archive.by_index(index).map_err(msg)?;
            let Some(name) = item.name().strip_prefix(PREFIX) else {
                continue;
            };
            if name.contains(['/', '\\', ':'])
                || !(name.ends_with(".dll") || name.ends_with(".lib"))
            {
                continue;
            }
            let mut out = fs::File::create_new(staging.join(name)).map_err(msg)?;
            std::io::copy(&mut item, &mut out).map_err(msg)?;
            out.flush().map_err(msg)?;
        }
        fs::write(staging.join(".complete"), "1.21.0").map_err(msg)?;
        if !ready(&staging) {
            return Err("运行库文件不完整".into());
        }
        if dir.exists() {
            return Err("运行库目录已有不完整的安装，请先修复原版运行库".into());
        }
        fs::rename(&staging, dir).map_err(msg)
    })();
    if result.is_err() {
        let _ = fs::remove_dir_all(&staging);
    }
    result
}

pub(super) fn install(
    client: &reqwest::blocking::Client,
    cancel: &AtomicBool,
    progress: &mut impl FnMut(u64),
) -> Result<(), String> {
    let dir = directory()?;
    if ready(&dir) {
        return Ok(());
    }
    if !cfg!(all(windows, target_arch = "x86_64")) {
        return Err("Intel 运行库需要 Windows x64".into());
    }
    if cancel.load(Ordering::Acquire) {
        return Err("已取消下载".into());
    }
    fs::create_dir_all(dir.parent().unwrap()).map_err(msg)?;
    let mut response = client
        .get(URL)
        .send()
        .and_then(|r| r.error_for_status())
        .map_err(|e| msg(e.without_url()))?;
    let mut data = Vec::with_capacity(SIZE as usize);
    let mut buf = vec![0; 256 * 1024];
    loop {
        if cancel.load(Ordering::Acquire) {
            return Err("已取消下载".into());
        }
        let n = response.read(&mut buf).map_err(|_| "运行库下载中断")?;
        if n == 0 {
            break;
        }
        if data.len() + n > SIZE as usize {
            return Err("运行库超过预期大小".into());
        }
        data.extend_from_slice(&buf[..n]);
        progress(data.len() as u64)
    }
    extract(data, &dir, cancel)
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn malformed_runtime_never_installs() {
        assert!(extract(vec![0; 100], Path::new("unused"), &AtomicBool::new(false)).is_err());
    }
    #[test]
    #[ignore = "downloads and installs pinned Intel runtime in isolated LOCALAPPDATA"]
    fn install_runtime() {
        let local = std::env::var_os("EASYDICT_NLLB_TEST_ROOT").unwrap();
        assert_eq!(std::env::var_os("LOCALAPPDATA").unwrap(), local);
        install(
            &reqwest::blocking::Client::new(),
            &AtomicBool::new(false),
            &mut |_| {},
        )
        .unwrap();
        assert!(installed());
    }
}
