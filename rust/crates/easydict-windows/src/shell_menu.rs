//! Per-user screenshot verbs. The selected file is never passed to Easydict.
use std::{
    path::Path,
    ptr::{null, null_mut},
};
use windows_registry::{CURRENT_USER, Transaction};
use windows_sys::Win32::{
    Foundation::{CloseHandle, WAIT_OBJECT_0},
    System::{
        Registry::{HKEY_CURRENT_USER, RegDeleteKeyTransactedW},
        Threading::{GetExitCodeProcess, WaitForSingleObject},
    },
    UI::Shell::{
        SEE_MASK_NOASYNC, SEE_MASK_NOCLOSEPROCESS, SHCNE_ASSOCCHANGED, SHCNF_IDLIST,
        SHChangeNotify, SHELLEXECUTEINFOW, ShellExecuteExW,
    },
};

type Result<T> = std::result::Result<T, Box<dyn std::error::Error>>;
const OWNER: &str = "EasydictRustCommand";
const LABEL: &str = "OCR 截图翻译 · Easydict";
struct Verbs {
    paths: [String; 2],
    command: String,
    icon: String,
}
impl Verbs {
    fn new(root: &str, exe: &Path) -> Result<Self> {
        let icon = exe.to_str().ok_or("无法编码程序路径")?.to_owned();
        Ok(Self {
            paths: [r"*", r"Directory\Background"]
                .map(|kind| format!(r"{root}\Classes\{kind}\shell\EasydictRustOCR")),
            command: format!("\"{icon}\" --ocr-translate"),
            icon,
        })
    }
    fn apply(&self, request: Option<bool>) -> Result<bool> {
        let tx = Transaction::new()?;
        let mut installed = true;
        for path in &self.paths {
            let cmd = format!(r"{path}\command");
            let open = |name: &str| CURRENT_USER.options().read().transaction(&tx).open(name);
            let existing = match open(path) {
                Ok(key) => Some(key),
                Err(e) if e.code().0 as u32 == 0x80070002 => None,
                Err(e) => return Err(e.into()),
            };
            if let Some(key) = existing {
                let owner = key
                    .get_string(OWNER)
                    .map_err(|_| "右键菜单已被其他程序占用")?;
                let actual = open(&cmd)?.get_string("")?;
                if owner != actual {
                    return Err("右键菜单命令已被更改，已保留原设置".into());
                }
                installed &= actual == self.command;
                if request == Some(false) {
                    if actual != self.command {
                        return Err("右键菜单属于另一份 Easydict，已保留原设置".into());
                    }
                    drop(key);
                    // Nonrecursive deletion refuses unexpected nested keys. Both
                    // verbs roll back together on any conflict.
                    for name in [&cmd, path] {
                        let wide: Vec<_> = name.encode_utf16().chain([0]).collect();
                        let code = unsafe {
                            RegDeleteKeyTransactedW(
                                HKEY_CURRENT_USER,
                                wide.as_ptr(),
                                0,
                                0,
                                tx.as_raw(),
                                null(),
                            )
                        };
                        if code != 0 {
                            return Err(std::io::Error::from_raw_os_error(code as i32).into());
                        }
                    }
                }
            } else {
                installed = false;
            }
            if request == Some(true) {
                let create = |name: &str| {
                    CURRENT_USER
                        .options()
                        .read()
                        .write()
                        .create()
                        .transaction(&tx)
                        .open(name)
                };
                let key = create(path)?;
                key.set_string("", LABEL)?;
                key.set_string("Icon", &self.icon)?;
                key.set_string(OWNER, &self.command)?;
                create(&cmd)?.set_string("", &self.command)?;
            }
        }
        if let Some(enabled) = request {
            tx.commit()?;
            Ok(enabled)
        } else {
            Ok(installed)
        }
    }
}

fn local(exe: &Path, request: Option<bool>) -> Result<bool> {
    let verbs = Verbs::new("Software", exe)?;
    if request.is_some() {
        verbs.apply(request)?;
        unsafe { SHChangeNotify(SHCNE_ASSOCCHANGED as i32, SHCNF_IDLIST, null(), null()) };
    }
    verbs.apply(None)
}

// Keep registry changes outside the package's virtualized user hive. The
// registrar accepts fixed operations only, never a caller-supplied command.
pub fn registrar(request: Option<bool>) -> i32 {
    let Ok(exe) = std::env::current_exe() else {
        return 1;
    };
    let desktop = exe.with_file_name("easydict-rust.exe");
    if !desktop.is_file() {
        return 1;
    }
    match local(&desktop, request) {
        Ok(true) => 11,
        Ok(false) => 10,
        Err(_) => 1,
    }
}
pub(crate) fn update(request: Option<bool>) -> Result<bool> {
    use std::os::windows::ffi::OsStrExt;
    let exe = std::env::current_exe()?;
    if !crate::phi::packaged() {
        return local(&exe, request);
    }
    let registrar = exe.with_file_name("easydict-native-bridge.exe");
    let wide: Vec<_> = registrar.as_os_str().encode_wide().chain([0]).collect();
    let args = match request {
        None => windows_sys::w!("--shell-status"),
        Some(true) => windows_sys::w!("--shell-enable"),
        Some(false) => windows_sys::w!("--shell-disable"),
    };
    unsafe {
        let mut info: SHELLEXECUTEINFOW = std::mem::zeroed();
        info.cbSize = std::mem::size_of_val(&info) as u32;
        info.lpFile = wide.as_ptr();
        info.lpParameters = args;
        info.fMask = SEE_MASK_NOCLOSEPROCESS | SEE_MASK_NOASYNC;
        if ShellExecuteExW(&mut info) == 0 || info.hProcess == null_mut() {
            return Err("无法启动右键菜单助手".into());
        }
        let mut exit = 0;
        let done = WaitForSingleObject(info.hProcess, 8000) == WAIT_OBJECT_0
            && GetExitCodeProcess(info.hProcess, &mut exit) != 0;
        CloseHandle(info.hProcess);
        match (done, exit) {
            (true, 11) => Ok(true),
            (true, 10) => Ok(false),
            _ => Err("无法访问右键菜单，请检查浏览器桥接程序和注册表权限".into()),
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn never_passes_files_to_ocr() {
        let verbs = Verbs::new("Software", Path::new(r"C:\应用 目录\dict.exe")).unwrap();
        assert_eq!(verbs.command, r#""C:\应用 目录\dict.exe" --ocr-translate"#);
        assert_eq!(verbs.paths[0], r"Software\Classes\*\shell\EasydictRustOCR");
        assert_eq!(
            verbs.paths[1],
            r"Software\Classes\Directory\Background\shell\EasydictRustOCR"
        );
    }
    #[test]
    #[ignore = "uses temporary HKCU subtree"]
    fn both_verbs_commit_or_roll_back() {
        let root = format!(
            r"Software\EasydictRustMenuTest-{}-{}",
            std::process::id(),
            std::time::SystemTime::now()
                .duration_since(std::time::UNIX_EPOCH)
                .unwrap()
                .as_nanos()
        );
        let v = Verbs::new(&root, Path::new(r"C:\程序 目录\dict.exe")).unwrap();
        assert!(!v.apply(None).unwrap());
        assert!(CURRENT_USER.open(&root).is_err());
        let other = format!(r"{root}\Classes\*\shell\EasydictOCR");
        CURRENT_USER
            .create(&other)
            .unwrap()
            .set_string("", "WinUI")
            .unwrap();
        for _ in 0..2 {
            assert!(v.apply(Some(true)).unwrap());
        }
        assert!(v.apply(None).unwrap());
        for path in &v.paths {
            let k = CURRENT_USER.open(path).unwrap();
            assert_eq!(k.get_string("Icon").unwrap(), v.icon);
            assert_eq!(
                k.open("command").unwrap().get_string("").unwrap(),
                v.command
            );
        }
        let second = format!(r"{}\command", v.paths[1]);
        CURRENT_USER
            .create(&second)
            .unwrap()
            .set_string("", "other")
            .unwrap();
        assert!(v.apply(Some(false)).is_err());
        assert_eq!(
            CURRENT_USER
                .open(&v.paths[0])
                .unwrap()
                .open("command")
                .unwrap()
                .get_string("")
                .unwrap(),
            v.command
        );
        CURRENT_USER
            .create(&second)
            .unwrap()
            .set_string("", &v.command)
            .unwrap();
        assert!(!v.apply(Some(false)).unwrap());
        assert!(v.paths.iter().all(|p| CURRENT_USER.open(p).is_err()));
        assert_eq!(
            CURRENT_USER.open(&other).unwrap().get_string("").unwrap(),
            "WinUI"
        );
        CURRENT_USER.remove_tree(root).unwrap();
    }
}
