//! Keep the user's original host mapping when switching between WinUI and Rust.
use serde_json::{Value, json};
use std::{
    fs,
    path::{Path, PathBuf},
    ptr::null_mut,
};
use windows_registry::{CURRENT_USER, Key, Transaction};
use windows_sys::Win32::UI::WindowsAndMessaging::*;

const HOST: &str = "com.easydict.bridge";
const PREVIOUS: &str = "EasydictRustPreviousHost";
type Result<T> = std::result::Result<T, Box<dyn std::error::Error>>;

#[derive(Clone, Copy)]
pub enum Browser {
    Chrome,
    Firefox,
}
impl Browser {
    fn label(self) -> &'static str {
        match self {
            Self::Chrome => "Chrome",
            Self::Firefox => "Firefox",
        }
    }
    fn registration(self, base: &Path, root: &str) -> Host {
        let vendor = match self {
            Self::Chrome => r"Google\Chrome",
            Self::Firefox => "Mozilla",
        };
        Host {
            browser: self,
            key: format!(r"{root}\{vendor}\NativeMessagingHosts\{HOST}"),
            dir: base
                .join("Easydict")
                .join("browser-bridge-rust")
                .join(self.label()),
        }
    }
}
struct Host {
    browser: Browser,
    key: String,
    dir: PathBuf,
}
fn optional<T>(value: windows_registry::Result<T>) -> Result<Option<T>> {
    match value {
        Ok(v) => Ok(Some(v)),
        Err(e) if e.code().0 as u32 == 0x80070002 => Ok(None),
        Err(e) => Err(e.into()),
    }
}
impl Host {
    fn manifest(&self) -> PathBuf {
        self.dir.join("com.easydict.bridge.json")
    }
    fn binary(&self) -> PathBuf {
        self.dir.join("easydict-native-bridge.exe")
    }
    fn data(&self) -> Value {
        let mut doc = json!({"name":HOST,"type":"stdio","description":"Easydict OCR Translate","path":self.binary()});
        match self.browser {
            Browser::Chrome => {
                doc["allowed_origins"] = json!([
                    "chrome-extension://dmokdfinnomehfpmhoeekomncpobgagf/",
                    "chrome-extension://cbhpnmadpnoedfgonddpmlhaclbicllg/"
                ])
            }
            Browser::Firefox => doc["allowed_extensions"] = json!(["easydict-ocr@easydict.app"]),
        }
        doc
    }
    fn owns(&self, key: &Key) -> Result<bool> {
        Ok(optional(key.get_string(""))?.is_some_and(|p| Path::new(&p) == self.manifest()))
    }
    fn installed(&self) -> Result<bool> {
        let Some(key) = optional(CURRENT_USER.open(&self.key))? else {
            return Ok(false);
        };
        Ok(self.owns(&key)?
            && self.binary().is_file()
            && fs::read(self.manifest())
                .ok()
                .and_then(|s| serde_json::from_slice::<Value>(&s).ok())
                == Some(self.data()))
    }
    fn install(&self, source: &Path) -> Result<()> {
        let manifest = self.manifest();
        let path = manifest.to_str().ok_or("无法编码安装路径")?;
        let tx = Transaction::new()?;
        let key = CURRENT_USER
            .options()
            .read()
            .write()
            .create()
            .transaction(&tx)
            .open(&self.key)?;
        if !self.owns(&key)? {
            if let Some(old) = optional(key.get_value(""))? {
                key.set_value(PREVIOUS, &old)?;
            } else if optional(key.get_value(PREVIOUS))?.is_some() {
                key.remove_value(PREVIOUS)?;
            }
        }
        fs::create_dir_all(&self.dir)?;
        let stage = self.dir.join(format!("{}.tmp", std::process::id()));
        fs::copy(source, &stage)?;
        fs::rename(&stage, self.binary())?;
        fs::write(&stage, serde_json::to_vec_pretty(&self.data())?)?;
        fs::rename(&stage, &manifest)?;
        key.set_string("", path)?;
        tx.commit()?;
        Ok(())
    }
    fn uninstall(&self) -> Result<()> {
        let tx = Transaction::new()?;
        let key = CURRENT_USER
            .options()
            .read()
            .write()
            .transaction(&tx)
            .open(&self.key)?;
        if !self.owns(&key)? {
            return Err("浏览器注册已更改，请重新检查".into());
        }
        if let Some(old) = optional(key.get_value(PREVIOUS))? {
            key.set_value("", &old)?;
            key.remove_value(PREVIOUS)?;
        } else {
            key.remove_value("")?;
        }
        tx.commit()?;
        // Remove only our two files. A browser can still hold the executable.
        let _ = fs::remove_file(self.manifest());
        let _ = fs::remove_file(self.binary());
        let _ = fs::remove_dir(&self.dir);
        Ok(())
    }
}
fn dialog(text: &str, flags: u32) -> i32 {
    let wide: Vec<_> = text.encode_utf16().chain([0]).collect();
    unsafe {
        MessageBoxW(
            null_mut(),
            wide.as_ptr(),
            windows_sys::w!("Easydict · 浏览器截图翻译"),
            flags | MB_SETFOREGROUND,
        )
    }
}
pub fn manage(profile: &Path, browser: Browser) {
    let host = browser.registration(profile, "Software");
    let name = browser.label();
    let action = || -> Result<()> {
        let installed = host.installed()?;
        let message = if installed {
            format!(
                "{name} 已连接 Rust 版。\n\n是：更新桥接程序\n否：停用并恢复此前的注册\n取消：保持现状"
            )
        } else {
            format!(
                "为当前用户启用 {name} 右键截图翻译？\n\n将安装本地桥接程序并切换 Easydict 扩展的连接，停用时恢复原注册。需要单独安装扩展并保持 Rust 版运行。"
            )
        };
        let flags = if installed {
            MB_YESNOCANCEL | MB_DEFBUTTON3
        } else {
            MB_OKCANCEL | MB_DEFBUTTON2
        };
        match dialog(&message, flags | MB_ICONQUESTION) {
            IDYES | IDOK => {
                host.install(&std::env::current_exe()?)?;
                dialog(
                    "已启用。请在安装扩展后使用浏览器右键菜单。",
                    MB_OK | MB_ICONINFORMATION,
                );
            }
            IDNO if installed => {
                host.uninstall()?;
                dialog("已停用 Rust 版浏览器支持。", MB_OK | MB_ICONINFORMATION);
            }
            _ => {}
        }
        Ok(())
    };
    if let Err(e) = action() {
        dialog(&format!("无法配置 {name}：{e}"), MB_OK | MB_ICONERROR);
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn only_official_and_sideloaded_extensions_are_allowed() {
        let base = Path::new(r"C:\profile");
        let chrome = Browser::Chrome.registration(base, "Software");
        let firefox = Browser::Firefox.registration(base, "Software");
        assert_eq!(
            chrome.key,
            r"Software\Google\Chrome\NativeMessagingHosts\com.easydict.bridge"
        );
        assert_eq!(
            firefox.key,
            r"Software\Mozilla\NativeMessagingHosts\com.easydict.bridge"
        );
        assert_eq!(
            chrome.data()["allowed_origins"],
            json!([
                "chrome-extension://dmokdfinnomehfpmhoeekomncpobgagf/",
                "chrome-extension://cbhpnmadpnoedfgonddpmlhaclbicllg/"
            ])
        );
        assert_eq!(
            firefox.data()["allowed_extensions"],
            json!(["easydict-ocr@easydict.app"])
        );
        assert!(chrome.data().get("allowed_extensions").is_none());
        assert!(firefox.data().get("allowed_origins").is_none());
    }
    #[test]
    #[ignore = "requires write access to an isolated temporary HKCU key"]
    fn isolated_registration_restores_existing_host_and_keeps_other_browser() {
        let id = format!(
            "EasydictRustTest-{}-{}",
            std::process::id(),
            std::time::SystemTime::now()
                .duration_since(std::time::UNIX_EPOCH)
                .unwrap()
                .as_nanos()
        );
        let root = format!(r"Software\{id}");
        let dir = std::env::temp_dir().join(id);
        let chrome = Browser::Chrome.registration(&dir, &root);
        let firefox = Browser::Firefox.registration(&dir, &root);
        let key = CURRENT_USER.create(&chrome.key).unwrap();
        key.set_string("", r"C:\旧版\host.json").unwrap();
        let source = std::env::current_exe().unwrap();
        assert!(!chrome.installed().unwrap());
        chrome.install(&source).unwrap();
        chrome.install(&source).unwrap();
        firefox.install(&source).unwrap();
        assert!(chrome.installed().unwrap() && firefox.installed().unwrap());
        assert_eq!(
            chrome.data()["allowed_origins"].as_array().unwrap().len(),
            2
        );
        assert_eq!(
            firefox.data()["allowed_extensions"][0],
            "easydict-ocr@easydict.app"
        );
        chrome.uninstall().unwrap();
        assert_eq!(key.get_string("").unwrap(), r"C:\旧版\host.json");
        assert!(chrome.uninstall().is_err());
        assert!(firefox.installed().unwrap());
        firefox.uninstall().unwrap();
        assert!(!firefox.installed().unwrap());
        drop(key);
        CURRENT_USER.remove_tree(root).unwrap();
        fs::remove_dir(dir.join("Easydict/browser-bridge-rust")).unwrap();
        fs::remove_dir(dir.join("Easydict")).unwrap();
        fs::remove_dir(dir).unwrap();
    }
}
