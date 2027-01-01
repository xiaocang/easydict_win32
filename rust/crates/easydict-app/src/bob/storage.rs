//! Bob $file. Package data is read-only, and never used as a write destination.
use super::*;
use base64::{Engine, engine::general_purpose::STANDARD as B64};
use std::{fs, os::windows::fs::MetadataExt};

fn segment(s: &str) -> Option<String> {
    let name: String = s
        .chars()
        .map(|c| {
            if c.is_alphanumeric() || ".-_".contains(c) {
                c
            } else {
                '_'
            }
        })
        .collect();
    let name = name.trim_matches('.');
    package::safe(name).then(|| name.to_owned())
}

pub(super) struct Storage {
    base: PathBuf,
    relative: PathBuf,
    written: usize,
}

// Walk one component at a time so even a junction pointing to a missing file
// cannot cause directory creation outside the instance.
fn resolve(base: &Path, relative: &Path, create: bool) -> Option<PathBuf> {
    let mut p = base.to_owned();
    for part in relative.components() {
        let std::path::Component::Normal(name) = part else {
            return None;
        };
        p.push(name);
        if create {
            match fs::create_dir(&p) {
                Err(e) if e.kind() != io::ErrorKind::AlreadyExists => return None,
                _ => {}
            }
        }
        let meta = fs::symlink_metadata(&p).ok()?;
        if meta.file_attributes() & 0x400 != 0 || (create && !meta.is_dir()) {
            return None;
        }
    }
    Some(p)
}

impl Storage {
    pub fn new(base: PathBuf, id: &str, instance: &str) -> Option<Self> {
        if instance.is_empty()
            || !instance
                .bytes()
                .all(|c| c.is_ascii_alphanumeric() || b"-_".contains(&c))
            || !package::safe(instance)
        {
            return None;
        }
        Some(Self {
            base,
            relative: PathBuf::from("_sandbox").join(segment(id)?).join(instance),
            written: 0,
        })
    }

    pub fn retire(self) {
        if let Some(path) = resolve(&self.base, &self.relative, false) {
            let _ = fs::remove_dir_all(path);
        }
    }

    pub fn invoke(
        &mut self,
        package: &Path,
        op: &str,
        name: &str,
        data: Option<&str>,
    ) -> Option<String> {
        let name = name.trim().replace('\\', "/");
        if name.is_empty() || name.starts_with('/') || name.len() > 4096 {
            return None;
        }
        let explicit = name
            .get(..9)
            .is_some_and(|s| s.eq_ignore_ascii_case("$sandbox/"));
        let mut path = PathBuf::new();
        for part in (if explicit { &name[9..] } else { &name }).split('/') {
            if part == "." || part.is_empty() {
                continue;
            }
            if !package::safe(part) {
                return None;
            }
            path.push(part);
        }
        let target = self.relative.join(&path);
        let yes = || Some(String::from("yes"));
        match op {
            "mkdir" => {
                resolve(&self.base, &target, true)?;
                return yes();
            }
            "delete" => {
                path.file_name()?;
                fs::remove_file(resolve(&self.base, &target, false)?).ok()?;
                return yes();
            }
            "write" => {
                let leaf = path.file_name()?;
                let data = data?;
                if data.len() > MAX.div_ceil(3) * 4 {
                    return None;
                }
                let bytes = B64.decode(data).ok()?;
                if bytes.len() > MAX || self.written + bytes.len() > 64 << 20 {
                    return None;
                }
                let dir = resolve(&self.base, target.parent()?, true)?;
                let dest = dir.join(leaf);
                if fs::symlink_metadata(&dest).is_ok() {
                    resolve(&self.base, &target, false)?;
                }
                // Replace in one rename so a cancelled worker cannot truncate existing data.
                let tmp = dir.join(format!(".{}.tmp", uuid::Uuid::new_v4()));
                let mut file = fs::File::create_new(&tmp).ok()?;
                let result = file.write_all(&bytes);
                drop(file);
                if result.and_then(|_| fs::rename(&tmp, dest)).is_err() {
                    let _ = fs::remove_file(tmp);
                    return None;
                }
                self.written += bytes.len();
                return yes();
            }
            _ => {}
        }
        let p = (!explicit)
            .then(|| resolve(package, &path, false))
            .flatten()
            .filter(|p| p.is_file())
            .or_else(|| resolve(&self.base, &target, false))
            .or_else(|| {
                if !explicit {
                    resolve(package, &path, false)
                } else {
                    None
                }
            })?;
        match op {
            "exists" => yes(),
            "list" => {
                let names = fs::read_dir(p)
                    .ok()?
                    .take(2000)
                    .filter_map(|e| e.ok()?.file_name().into_string().ok())
                    .collect::<Vec<_>>();
                serde_json::to_string(&names).ok()
            }
            "read" if p.is_file() => {
                let mut bytes = vec![];
                fs::File::open(p)
                    .ok()?
                    .take(MAX as u64 + 1)
                    .read_to_end(&mut bytes)
                    .ok()?;
                (bytes.len() <= MAX).then(|| B64.encode(bytes))
            }
            _ => None,
        }
    }
}
