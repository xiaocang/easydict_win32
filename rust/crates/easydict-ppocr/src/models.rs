//! Fixed PaddlePaddle revisions, file names and sizes from PpOcrV6ModelCatalog.
use std::{
    fs,
    io::{self, Write},
    path::{Path, PathBuf},
    sync::atomic::{AtomicBool, Ordering},
    time::Duration,
};
pub const IDS: [&str; 3] = ["PP-OCRv6_tiny", "PP-OCRv6_small", "PP-OCRv6_medium"];
const FILES: [&str; 4] = ["det.onnx", "det.yml", "rec.onnx", "rec.yml"];
const SIZES: [[u64; 4]; 3] = [
    [1_780_590, 883, 4_462_639, 55_571],
    [9_880_512, 885, 21_159_378, 150_579],
    [62_032_837, 886, 76_554_979, 150_580],
];
const REVISIONS: [[&str; 2]; 3] = [
    [
        "2ba1506c0380b8f0b03dd142459aac66d4421f6c",
        "2612ab37152ae0a677521bae4e1e3d4fb4cf7c30",
    ],
    [
        "28fe5895c24fd108c19eb3e8479f4ab385fbfc62",
        "b8f84f0b80c529de40b4fbb3544b84fa7233a513",
    ],
    [
        "61323801669c338b7891481ec7bac61ce31b576a",
        "50c7eacafc52fa7bcf4194e8cd08e46f8558504b",
    ],
];

pub fn root() -> Result<PathBuf, String> {
    Ok(
        PathBuf::from(std::env::var_os("LOCALAPPDATA").ok_or("找不到本机应用目录")?)
            .join("Easydict/Models/PpOcrV6"),
    )
}
pub fn index(id: &str) -> Result<usize, String> {
    IDS.iter()
        .position(|s| s.eq_ignore_ascii_case(id))
        .ok_or_else(|| "未知的 PP-OCRv6 模型".into())
}
fn verify(dir: &Path, i: usize) -> Result<(), String> {
    for (name, size) in FILES.iter().zip(SIZES[i]) {
        if !fs::metadata(dir.join(name)).is_ok_and(|m| m.is_file() && m.len() == size) {
            return Err(format!("{} 的 {name} 缺失或大小不符", IDS[i]));
        }
    }
    Ok(())
}
pub fn installed(root: &Path, id: &str) -> Result<PathBuf, String> {
    let i = index(id)?;
    let path = root.join(IDS[i]);
    if !path.join(".complete").is_file() {
        return Err(format!("{} 尚未安装", IDS[i]));
    }
    verify(&path, i)?;
    Ok(path)
}
/// Only remove known catalog artifacts. A WinUI installation may share this root.
pub fn remove(root: &Path, id: &str) -> Result<(), String> {
    let id = IDS[index(id)?];
    let dir = installed(root, id)?;
    for path in [root, &dir] {
        let m = fs::symlink_metadata(path).map_err(|e| e.to_string())?;
        #[cfg(windows)]
        let linked = std::os::windows::fs::MetadataExt::file_attributes(&m) & 0x400 != 0;
        #[cfg(not(windows))]
        let linked = m.is_symlink();
        if linked || !m.is_dir() {
            return Err("不能移除链接目录中的模型".into());
        }
    }
    for entry in fs::read_dir(&dir).map_err(|e| e.to_string())? {
        let entry = entry.map_err(|e| e.to_string())?;
        let name = entry.file_name();
        if !entry.file_type().is_ok_and(|t| t.is_file())
            || !(name == ".complete" || FILES.iter().any(|f| name == *f))
        {
            return Err("模型目录含有其他文件，已取消移除".into());
        }
    }
    // Unpublish in one rename. Never recursively delete an arbitrary directory.
    let retired = root.join(format!(
        ".{id}-removed-{}-{}",
        std::process::id(),
        std::time::SystemTime::now()
            .duration_since(std::time::UNIX_EPOCH)
            .unwrap_or_default()
            .as_nanos()
    ));
    fs::rename(&dir, &retired).map_err(|e| format!("无法移除模型：{e}"))?;
    let cleanup = || -> io::Result<()> {
        for file in FILES.into_iter().chain([".complete"]) {
            fs::remove_file(retired.join(file))?;
        }
        fs::remove_dir(&retired)
    };
    cleanup().map_err(|e| format!("模型已停用，清理 {} 失败：{e}", retired.display()))
}

pub(crate) async fn cancellable<T>(
    future: impl Future<Output = T>,
    cancel: &AtomicBool,
) -> Result<T, String> {
    let mut task = std::pin::pin!(future);
    loop {
        if cancel.load(Ordering::Acquire) {
            return Err("已取消下载".into());
        }
        if let Ok(value) = tokio::time::timeout(Duration::from_millis(80), task.as_mut()).await {
            return Ok(value);
        }
    }
}

pub fn download(
    root: &Path,
    id: &str,
    cancel: &AtomicBool,
    mut progress: impl FnMut(&str, u64, u64),
) -> Result<(), String> {
    let i = index(id)?;
    let id = IDS[i];
    let dest = root.join(id);
    if dest.exists() {
        return installed(root, id)
            .map(|_| ())
            .map_err(|e| format!("{e}，请先移走不完整的目录 {}", dest.display()));
    }
    fs::create_dir_all(root).map_err(|e| e.to_string())?;
    let stage = root.join(format!(
        ".{id}-{}-{}",
        std::process::id(),
        std::time::SystemTime::now()
            .duration_since(std::time::UNIX_EPOCH)
            .unwrap_or_default()
            .as_nanos()
    ));
    let runtime = tokio::runtime::Builder::new_current_thread()
        .enable_all()
        .build()
        .map_err(|e| e.to_string())?;
    fs::create_dir(&stage).map_err(|e| e.to_string())?;
    let result = runtime.block_on(async {
        let total=SIZES[i].iter().sum();
        let mut completed=0;
        let client = easydict_http::asynchronous()
            .https_only(true)
            .timeout(Duration::from_secs(300))
            .build()
            .map_err(|_| "无法初始化模型下载")?;
        for (j, file) in FILES.iter().enumerate() {
            progress(file,completed,total);
            let component = if j < 2 { "det" } else { "rec" };
            let ext = if j % 2 == 0 { "onnx" } else { "yml" };
            let revision = REVISIONS[i][j / 2];
            let url = format!(
                "https://huggingface.co/PaddlePaddle/{id}_{component}_onnx/resolve/{revision}/inference.{ext}"
            );
            let mut response = cancellable(client.get(url).send(),cancel).await?
                .and_then(|r| r.error_for_status())
                .map_err(|_| format!("{id} 的 {file} 下载失败，请检查 Hugging Face 连接"))?;
            let mut output = fs::File::create_new(stage.join(file)).map_err(|e| e.to_string())?;
            let size = SIZES[i][j];
            let mut received=0;
            let mut last=std::time::Instant::now();
            while let Some(chunk)=cancellable(response.chunk(),cancel).await?.map_err(|_|format!("{file} 下载中断"))?{
                received+=chunk.len() as u64;
                if received>size{return Err(format!("{file} 长度不符"));}
                output.write_all(&chunk).map_err(|e|e.to_string())?;
                if last.elapsed()>=Duration::from_millis(100) || received==size{
                    progress(file,completed+received,total);
                    last=std::time::Instant::now();
                }
            }
            if received!=size{return Err(format!("{file} 长度不符"));}
            completed+=received;
            output.sync_all().map_err(|e| e.to_string())?;
        }
        if cancel.load(Ordering::Acquire){return Err("已取消下载".into());}
        verify(&stage, i)?;
        fs::write(stage.join(".complete"), format!("{id}\n")).map_err(|e| e.to_string())?;
        fs::rename(&stage, dest).map_err(|e| e.to_string())
    });
    if result.is_err() {
        let _ = fs::remove_dir_all(&stage);
    }
    result
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn cancelled_download_cleans_staging_and_interrupts_a_stalled_request() {
        let root = std::env::temp_dir().join(format!("ppocr-cancel-{}", std::process::id()));
        fs::create_dir(&root).unwrap();
        let cancel = AtomicBool::new(false);
        let result = download(&root, IDS[0], &cancel, |file, n, total| {
            assert_eq!(
                (file, n, total),
                ("det.onnx", 0, SIZES[0].iter().sum::<u64>())
            );
            cancel.store(true, Ordering::Release);
        });
        assert_eq!(result.unwrap_err(), "已取消下载");
        fs::remove_dir(root).unwrap();
        cancel.store(false, Ordering::Release);
        tokio::runtime::Builder::new_current_thread()
            .enable_time()
            .build()
            .unwrap()
            .block_on(async {
                let task = async {
                    cancel.store(true, Ordering::Release);
                    std::future::pending::<()>().await
                };
                assert_eq!(
                    tokio::time::timeout(Duration::from_secs(2), cancellable(task, &cancel))
                        .await
                        .unwrap()
                        .unwrap_err(),
                    "已取消下载"
                );
            });
    }

    #[test]
    fn removal_is_limited_to_a_complete_catalog_model() {
        let root = std::env::temp_dir().join(format!("ppocr-remove-{}", std::process::id()));
        fs::create_dir(&root).unwrap();
        let dir = root.join(IDS[0]);
        fs::create_dir(&dir).unwrap();
        for (file, size) in FILES.iter().zip(SIZES[0]) {
            fs::File::create(dir.join(file))
                .unwrap()
                .set_len(size)
                .unwrap();
        }
        fs::write(dir.join(".complete"), "").unwrap();
        fs::write(root.join("other"), "keep").unwrap();
        fs::write(dir.join("notes"), "keep").unwrap();
        assert!(remove(&root, "../bad").is_err());
        assert!(remove(&root, IDS[0]).is_err());
        assert!(installed(&root, IDS[0]).is_ok());
        fs::remove_file(dir.join("notes")).unwrap();
        remove(&root, IDS[0]).unwrap();
        assert!(!dir.exists());
        assert_eq!(fs::read_to_string(root.join("other")).unwrap(), "keep");
        fs::remove_dir_all(root).unwrap();
    }

    #[test]
    fn model_paths_are_fixed_and_require_a_complete_set() {
        assert!(index("../bad").is_err());
        let root = std::env::temp_dir().join(format!("ppocr-size-{}", std::process::id()));
        let path = root.join(IDS[0]);
        fs::create_dir_all(&path).unwrap();
        assert!(installed(&root, IDS[0]).is_err());
        fs::write(path.join(".complete"), "").unwrap();
        assert!(installed(&root, IDS[0]).is_err());
        assert!(download(&root, IDS[0], &AtomicBool::new(false), |_, _, _| panic!()).is_err());
        assert!(path.join(".complete").exists());
        fs::remove_dir_all(root).unwrap();
    }

    #[test]
    #[ignore = "downloads Tiny model into an isolated temporary directory"]
    fn tiny_download() {
        let root = std::env::temp_dir().join(format!("ppocr-tiny-{}", std::process::id()));
        fs::create_dir(&root).unwrap();
        let result = download(&root, IDS[0], &AtomicBool::new(false), |file, _, _| {
            println!("{file}")
        })
        .and_then(|_| installed(&root, IDS[0]));
        if let Ok(path) = &result {
            let chars =
                crate::pixels::dictionary(&fs::read_to_string(path.join("rec.yml")).unwrap())
                    .unwrap();
            assert!(chars.len() > 1000);
        }
        fs::remove_dir_all(root).unwrap();
        result.unwrap();
    }
}
