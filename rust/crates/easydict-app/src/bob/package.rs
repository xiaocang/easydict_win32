//! A new version never overwrites the active plugin. Only a successful settings
//! save transfers ownership of the freshly extracted directory to the registry.
use super::*;
use sha2::{Digest, Sha256};
use std::{collections::HashSet, fs};
use zip::ZipArchive;

pub type Result<T> = std::result::Result<T, &'static str>;
const BAD: &str = "无法读取 Bob 插件包";
const UNSAFE: &str = "插件包含不安全或重复的文件路径";
const TOO_BIG: &str = "插件文件数量或大小超出限制";
const INVALID: &str = "插件清单无效，需要翻译插件的 info.json 和 main.js";

pub struct Pending {
    pub path: PathBuf,
    pub info: Value,
    pub saved: bool,
}
impl Drop for Pending {
    fn drop(&mut self) {
        if !self.saved {
            let _ = fs::remove_dir_all(&self.path);
        }
    }
}
pub(super) fn safe(name: &str) -> bool {
    if name.is_empty()
        || name.ends_with([' ', '.'])
        || name
            .chars()
            .any(|c| c.is_control() || "\\/:*?\"<>|".contains(c))
    {
        return false;
    }
    let base = name.split('.').next().unwrap().trim().to_ascii_uppercase();
    !matches!(
        base.as_str(),
        "CON" | "AUX" | "NUL" | "PRN" | "CONIN$" | "CONOUT$"
    ) && !["LPT", "COM"].iter().any(|p| {
        base.strip_prefix(p)
            .is_some_and(|s| s.len() <= 2 && "0123456789¹²³".contains(s) && !s.is_empty())
    })
}
pub fn instance(identifier: &str) -> String {
    Sha256::digest(identifier.as_bytes())[..3]
        .iter()
        .map(|b| format!("{b:02x}"))
        .collect()
}
pub fn info(text: &str) -> Result<Value> {
    let mut v: Value =
        serde_json::from_str(text.trim_start_matches('\u{feff}')).map_err(|_| INVALID)?;
    if !v["category"]
        .as_str()
        .is_some_and(|s| s.trim().eq_ignore_ascii_case("translate"))
    {
        return Err(INVALID);
    }
    let id = v["identifier"].as_str().ok_or(INVALID)?.trim().to_owned();
    if id.is_empty() || id.len() > 256 || id.contains(':') || id.chars().any(char::is_control) {
        return Err(INVALID);
    }
    v["identifier"] = json!(id);
    for (k, default) in [("version", "0.0.0"), ("name", id.as_str())] {
        let value = v[k]
            .as_str()
            .map(str::trim)
            .filter(|s| !s.is_empty())
            .unwrap_or(default);
        if value.len() > 512 {
            return Err(INVALID);
        }
        v[k] = json!(value);
    }
    let mut keys = HashSet::new();
    if !v["options"].is_null() && !v["options"].is_array() {
        return Err(INVALID);
    }
    for row in items(&v, "options") {
        let key = row["identifier"].as_str().ok_or(INVALID)?.trim();
        if key.is_empty() || key.len() > 256 || !keys.insert(key) || keys.len() > 128 {
            return Err(INVALID);
        }
    }
    Ok(v)
}

pub fn extract(path: &Path, root: &Path) -> Result<Pending> {
    let file = fs::File::open(path).map_err(|_| BAD)?;
    if file.metadata().map_err(|_| BAD)?.len() > 80 << 20 {
        return Err(TOO_BIG);
    }
    let mut zip = ZipArchive::new(file).map_err(|_| BAD)?;
    if zip.len() > 2000 {
        return Err(TOO_BIG);
    }
    let mut paths = Vec::new();
    let mut seen = HashSet::new();
    let mut total = 0u64;
    for i in 0..zip.len() {
        let entry = zip.by_index(i).map_err(|_| BAD)?;
        let name = entry.name().trim_end_matches('/');
        if name.split('/').count() > 32
            || !name.split('/').all(safe)
            || entry.is_symlink()
            || !seen.insert(name.to_lowercase())
        {
            return Err(UNSAFE);
        }
        if entry.size() > 32 << 20 {
            return Err(TOO_BIG);
        }
        total += entry.size();
        if total > 64 << 20 {
            return Err(TOO_BIG);
        }
        if entry.is_dir() || name.starts_with("__MACOSX/") || name.ends_with(".DS_Store") {
            continue;
        }
        paths.push((i, name.to_owned()));
    }
    let mut prefix = "";
    if !paths.iter().any(|(_, p)| p == "info.json") {
        let (_, p) = paths
            .iter()
            .find(|(_, p)| p.ends_with("/info.json") && p.matches('/').count() == 1)
            .ok_or(INVALID)?;
        prefix = p.strip_suffix("info.json").unwrap();
    }
    let index = |target: &str| {
        paths
            .iter()
            .find(|(_, p)| p.strip_prefix(prefix) == Some(target))
            .map(|(i, _)| *i)
            .ok_or(INVALID)
    };
    let mut manifest = String::new();
    zip.by_index(index("info.json")?)
        .map_err(|_| BAD)?
        .take(1024 * 1024 + 1)
        .read_to_string(&mut manifest)
        .map_err(|_| BAD)?;
    if manifest.len() > 1024 * 1024 {
        return Err(TOO_BIG);
    }
    let info = info(&manifest)?;
    let main = zip.by_index(index("main.js")?).map_err(|_| BAD)?.size();
    if main == 0 || main > MAX as u64 {
        return Err(INVALID);
    }
    let id = info["identifier"].as_str().unwrap();
    let folder = root.join(format!("rust-{}", instance(id)));
    fs::create_dir_all(&folder).map_err(|_| BAD)?;
    if folder.canonicalize().map_err(|_| BAD)?.parent()
        != Some(root.canonicalize().map_err(|_| BAD)?.as_path())
    {
        return Err(UNSAFE);
    }
    let path = folder.join(uuid::Uuid::new_v4().to_string());
    fs::create_dir(&path).map_err(|_| BAD)?;
    let pending = Pending {
        path,
        info,
        saved: false,
    };
    for (i, name) in &paths {
        let relative = name.strip_prefix(prefix).ok_or(INVALID)?;
        let dest = pending.path.join(relative);
        fs::create_dir_all(dest.parent().ok_or(UNSAFE)?).map_err(|_| BAD)?;
        let mut output = fs::File::create_new(dest).map_err(|_| UNSAFE)?;
        let entry = zip.by_index(*i).map_err(|_| BAD)?;
        let size = entry.size();
        if io::copy(&mut entry.take(size + 1), &mut output).map_err(|_| BAD)? != size {
            return Err(BAD);
        }
    }
    runtime::read(
        &pending.path.join("main.js"),
        &pending.path.canonicalize().map_err(|_| BAD)?,
    )
    .filter(|s| !s.trim().is_empty())
    .ok_or(INVALID)?;
    Ok(pending)
}

/// Never recursively remove a legacy install or a path supplied by a plugin.
pub fn retire(root: &Path, dir: &Path, id: &str) -> Option<()> {
    let folder = root.join(format!("rust-{}", instance(id)));
    if dir.parent()? != folder || uuid::Uuid::parse_str(dir.file_name()?.to_str()?).is_err() {
        return None;
    }
    let canonical = root.canonicalize().ok()?;
    if folder.canonicalize().ok()?.parent()? != canonical
        || dir.canonicalize().ok()?.parent()? != folder.canonicalize().ok()?
    {
        return None;
    }
    let manifest = read_info(dir)?;
    if manifest["identifier"] != id {
        return None;
    }
    fs::remove_dir_all(dir).ok()
}
pub fn read_info(path: &Path) -> Option<Value> {
    let base = path.parent()?.parent()?.canonicalize().ok()?;
    let canonical = path.canonicalize().ok()?;
    if !canonical.starts_with(base) {
        return None;
    }
    let text = runtime::read(&canonical.join("info.json"), &canonical)?;
    info(&text).ok()
}
