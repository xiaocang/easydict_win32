//! Explicit management of files shared with WinUI's layout detector.
use crate::models::cancellable;
use sha2::{Digest, Sha256};
use std::{
    fs::{self, File},
    io::{Read, Write},
    path::Path,
    sync::atomic::{AtomicBool, Ordering},
    time::{Duration, Instant},
};

struct Asset {
    name: &'static str,
    size: u64,
    hash: &'static str,
    urls: &'static [&'static str],
}
const TATR: Asset = Asset {
    name: "tatr_structure.onnx",
    size: 115811109,
    hash: "2c90a63298df61006a45267932f47b345a8b104ce53fd504eacf11aee3c05a41",
    urls: &[
        "https://huggingface.co/Xenova/table-transformer-structure-recognition/resolve/main/onnx/model.onnx",
        "https://hf-mirror.com/Xenova/table-transformer-structure-recognition/resolve/main/onnx/model.onnx",
    ],
};
const DLL: Asset = Asset {
    name: "onnxruntime.dll",
    size: 13006392,
    hash: "2a24789bb06768fe41e5287ca3f35851861bc7902d2f5bf68c6bb9a4dc3c7332",
    urls: &[
        "https://github.com/microsoft/onnxruntime/releases/download/v1.21.0/onnxruntime-win-x64-1.21.0.zip",
    ],
};
const MODEL: Asset = Asset {
    name: "doclayout_yolo.onnx",
    size: 75324598,
    hash: "fece9af02f618b603ff7921ccec6861d13e7e1f9830e091dfb7e8ad9311e5b21",
    urls: &[
        "https://huggingface.co/wybxc/DocLayout-YOLO-DocStructBench-onnx/resolve/main/doclayout_yolo_docstructbench_imgsz1024.onnx",
        "https://hf-mirror.com/wybxc/DocLayout-YOLO-DocStructBench-onnx/resolve/main/doclayout_yolo_docstructbench_imgsz1024.onnx",
        "https://www.modelscope.cn/models/AI-ModelScope/DocLayout-YOLO-DocStructBench-onnx/resolve/master/doclayout_yolo_docstructbench_imgsz1024.onnx",
    ],
};
const ARCHIVE: Asset = Asset {
    name: "runtime.zip",
    size: 72311515,
    hash: "5c07bb2805cd666dda75fa9bfa60e75f2f90d478b952298dd9d55c00740d81bf",
    urls: &[],
};
const ENTRY: &str = "onnxruntime-win-x64-1.21.0/lib/onnxruntime.dll";
type Result<T> = std::result::Result<T, String>;
fn err(e: impl ToString) -> String {
    e.to_string()
}

fn verify(path: &Path, asset: &Asset) -> Result<()> {
    let mut file = File::open(path).map_err(err)?;
    let mut hash = Sha256::new();
    let mut buf = [0u8; 65536];
    let mut size = 0;
    while size <= asset.size {
        let n = file.read(&mut buf).map_err(err)?;
        if n == 0 {
            break;
        }
        hash.update(&buf[..n]);
        size += n as u64;
    }
    let digest = hash
        .finalize()
        .iter()
        .map(|b| format!("{b:02x}"))
        .collect::<String>();
    if size != asset.size || digest != asset.hash {
        return Err(format!("{} 版本不同或文件损坏，校验未通过", asset.name));
    }
    Ok(())
}
fn check(cancel: &AtomicBool) -> Result<()> {
    if cancel.load(Ordering::Acquire) {
        Err("已取消下载".into())
    } else {
        Ok(())
    }
}
async fn fetch(
    client: &reqwest::Client,
    url: &str,
    path: &Path,
    limit: u64,
    cancel: &AtomicBool,
    mut report: impl FnMut(u64),
) -> Result<()> {
    let mut response = cancellable(client.get(url).send(), cancel)
        .await?
        .and_then(|r| r.error_for_status())
        .map_err(|e| err(e.without_url()))?;
    if response.content_length().is_some_and(|len| len != limit) {
        return Err("下载长度不符".into());
    }
    let mut file = File::create(path).map_err(err)?;
    let mut bytes = 0;
    let mut last = Instant::now();
    while let Some(chunk) = cancellable(response.chunk(), cancel)
        .await?
        .map_err(|e| err(e.without_url()))?
    {
        bytes += chunk.len() as u64;
        if bytes > limit {
            return Err("文件超出预期大小".into());
        }
        file.write_all(&chunk).map_err(err)?;
        if last.elapsed() >= Duration::from_millis(100) {
            report(bytes);
            last = Instant::now();
        }
    }
    if bytes != limit {
        return Err("下载不完整".into());
    }
    file.sync_all().map_err(err)
}
fn extract(stage: &Path) -> Result<()> {
    let archive = stage.join(ARCHIVE.name);
    verify(&archive, &ARCHIVE)?;
    let mut zip = zip::ZipArchive::new(File::open(archive).map_err(err)?).map_err(err)?;
    let entry = zip.by_name(ENTRY).map_err(err)?;
    if entry.size() != DLL.size {
        return Err("运行库大小不符".into());
    }
    let mut out = File::create_new(stage.join(DLL.name)).map_err(err)?;
    std::io::copy(&mut entry.take(DLL.size + 1), &mut out).map_err(err)?;
    out.sync_all().map_err(err)
}

#[derive(Clone, Copy)]
pub enum Package {
    Layout,
    Table,
}
impl Package {
    fn assets(self) -> &'static [&'static Asset] {
        match self {
            Self::Layout => &[&DLL, &MODEL],
            Self::Table => &[&TATR],
        }
    }
    pub fn present(self, dir: &Path) -> bool {
        self.assets().iter().any(|a| dir.join(a.name).exists())
    }
    pub fn inspect(self, dir: &Path) -> Result<bool> {
        let mut complete = true;
        for &asset in self.assets() {
            let path = dir.join(asset.name);
            if path.try_exists().map_err(err)? {
                verify(&path, asset)?;
            } else {
                complete = false;
            }
        }
        Ok(complete)
    }

    pub fn remove(self, dir: &Path) -> Result<()> {
        for asset in self.assets().iter().rev() {
            let path = dir.join(asset.name);
            if path.try_exists().map_err(err)? {
                fs::remove_file(path)
                    .map_err(|e| format!("无法删除 {}，请关闭占用文件的程序。{e}", asset.name))?;
            }
        }
        Ok(())
    }

    pub fn install(
        self,
        dir: &Path,
        cancel: &AtomicBool,
        mut report: impl FnMut(&str, u64, u64),
    ) -> Result<()> {
        check(cancel)?;
        fs::create_dir_all(dir).map_err(err)?;
        let stage = tempfile::Builder::new()
            .prefix(".layout-")
            .tempdir_in(dir)
            .map_err(err)?;
        let stage = stage.path();
        let rt = tokio::runtime::Builder::new_current_thread()
            .enable_all()
            .build()
            .map_err(err)?;
        rt.block_on(async {
            let client = easydict_http::asynchronous()
                .https_only(true)
                .timeout(Duration::from_secs(600))
                .build()
                .map_err(err)?;
            let mut missing = Vec::new();
            for &asset in self.assets() {
                let path = dir.join(asset.name);
                if path.try_exists().map_err(err)? {
                    verify(&path, asset)?;
                } else {
                    missing.push(asset);
                }
            }
            for asset in &missing {
                let runtime = asset.name == DLL.name;
                let (filename, size) = if runtime {
                    (ARCHIVE.name, ARCHIVE.size)
                } else {
                    (asset.name, asset.size)
                };
                let mut result = Err("没有可用下载源".into());
                for url in asset.urls {
                    check(cancel)?;
                    report(asset.name, 0, size);
                    result = fetch(&client, url, &stage.join(filename), size, cancel, |n| {
                        report(asset.name, n, size)
                    })
                    .await
                    .and_then(|_| if runtime { extract(stage) } else { Ok(()) })
                    .and_then(|_| verify(&stage.join(asset.name), asset));
                    if result.is_ok() {
                        break;
                    }
                }
                result?;
            }
            check(cancel)?;
            // Publish only verified files. Never replace a concurrent WinUI installation.
            for asset in missing {
                fs::hard_link(stage.join(asset.name), dir.join(asset.name)).map_err(err)?;
            }
            Ok(())
        })
    }
}
#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn rejects_modified_files_and_limits_cleanup() {
        let dir = tempfile::tempdir().unwrap();
        let p = dir.path();
        let dll = p.join(DLL.name);
        fs::write(&dll, b"custom").unwrap();
        fs::write(p.join("tatr_structure.onnx"), b"keep").unwrap();
        assert!(
            Package::Layout
                .install(p, &AtomicBool::new(false), |_, _, _| panic!())
                .is_err()
        );
        assert_eq!(fs::read(dll).unwrap(), b"custom");
        assert_eq!(fs::read_dir(p).unwrap().count(), 2);
        Package::Layout.remove(p).unwrap();
        assert_eq!(fs::read(p.join("tatr_structure.onnx")).unwrap(), b"keep");
        assert!(!Package::Layout.inspect(p).unwrap());
    }
    #[test]
    #[ignore = "downloads TATR into a temporary directory"]
    fn real_table_download() {
        let dir = tempfile::tempdir().unwrap();
        let p = dir.path();
        fs::write(p.join(DLL.name), b"unchanged").unwrap();
        Package::Table
            .install(p, &AtomicBool::new(false), |_, _, _| {})
            .unwrap();
        assert!(Package::Table.inspect(p).unwrap());
        Package::Table.remove(p).unwrap();
        assert_eq!(fs::read(p.join(DLL.name)).unwrap(), b"unchanged");
        assert!(!Package::Table.present(p));
    }
    #[test]
    fn same_size_corruption_fails_verification() {
        let file = tempfile::NamedTempFile::new().unwrap();
        fs::write(file.path(), b"abc").unwrap();
        let asset = Asset {
            name: "test",
            size: 3,
            hash: "ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad",
            urls: &[],
        };
        verify(file.path(), &asset).unwrap();
        fs::write(file.path(), b"abd").unwrap();
        assert!(verify(file.path(), &asset).is_err());
    }
    #[test]
    fn pre_cancelled_does_not_create_directory() {
        let dir = tempfile::tempdir().unwrap();
        let p = dir.path().join("models");
        assert!(
            Package::Layout
                .install(&p, &AtomicBool::new(true), |_, _, _| panic!())
                .is_err()
        );
        assert!(!p.exists());
    }
    #[test]
    #[ignore = "downloads the official runtime and DocLayout-YOLO into a temporary directory"]
    fn real_download() {
        let dir = tempfile::tempdir().unwrap();
        let p = dir.path();
        let cancel = AtomicBool::new(false);
        Package::Layout
            .install(p, &cancel, |file, n, _| {
                if n == 0 {
                    println!("{file}")
                }
            })
            .unwrap();
        assert!(Package::Layout.inspect(p).unwrap());
        Package::Layout
            .install(p, &cancel, |_, _, _| panic!())
            .unwrap();
        Package::Layout.remove(p).unwrap();
        assert_eq!(fs::read_dir(p).unwrap().count(), 0);
    }
}
