//! Opt-in Windows logon and URL activation. Queries never create registry keys.
use crate::activation::Launch;
use std::path::Path;
use windows::{
    ApplicationModel::{
        Activation::{ActivationKind, IProtocolActivatedEventArgs},
        AppInstance, StartupTask, StartupTaskState as State,
    },
    Win32::System::WinRT::{RO_INIT_MULTITHREADED, RoInitialize, RoUninitialize},
    core::{HSTRING, Interface},
};
use windows_registry::{CURRENT_USER, Key, Transaction};

const TASK: &str = "EasydictStartup";
const NAME: &str = "Easydict Rust Preview";
const DESCRIPTION: &str = "URL:Easydict Rust Preview";
const OWNER: &str = "EasydictRustCommand";
type Result<T> = std::result::Result<T, Box<dyn std::error::Error>>;

struct Apartment;
impl Apartment {
    fn enter() -> windows::core::Result<Self> {
        unsafe { RoInitialize(RO_INIT_MULTITHREADED) }?;
        Ok(Self)
    }
}
impl Drop for Apartment {
    fn drop(&mut self) {
        unsafe { RoUninitialize() }
    }
}

pub fn launch(args: Launch) -> Launch {
    if args != Launch::Show || !crate::phi::packaged() {
        return args;
    }
    fn activation() -> windows::core::Result<Launch> {
        let _apt = Apartment::enter()?;
        let event = AppInstance::GetActivatedEventArgs()?;
        Ok(match event.Kind()? {
            ActivationKind::StartupTask => Launch::Startup,
            ActivationKind::Protocol => {
                let uri = event
                    .cast::<IProtocolActivatedEventArgs>()?
                    .Uri()?
                    .RawUri()?;
                Launch::parse([uri.to_string()])
            }
            _ => Launch::Show,
        })
    }
    activation().unwrap_or(args)
}

fn optional<T>(r: windows_registry::Result<T>) -> Result<Option<T>> {
    match r {
        Ok(v) => Ok(Some(v)),
        Err(e) if e.code().0 as u32 == 0x80070002 => Ok(None),
        Err(e) => Err(e.into()),
    }
}
fn string(path: &str, name: &str) -> Result<Option<String>> {
    let Some(key) = optional(CURRENT_USER.open(path))? else {
        return Ok(None);
    };
    optional(key.get_string(name))
}
struct Portable {
    run: String,
    scheme: String,
    command: String,
    startup: String,
    handler: String,
}
impl Portable {
    fn new(root: &str, exe: &Path) -> Result<Self> {
        let exe = exe
            .to_str()
            .filter(|e| !e.contains('"'))
            .ok_or("程序路径无效")?;
        let scheme = format!(r"{root}\Classes\easydict");
        Ok(Self {
            run: format!(r"{root}\Microsoft\Windows\CurrentVersion\Run"),
            command: format!(r"{scheme}\shell\open\command"),
            scheme,
            startup: format!("\"{exe}\" --startup"),
            handler: format!("\"{exe}\" \"%1\""),
        })
    }
    fn startup(&self, request: Option<bool>) -> Result<bool> {
        let Some(enabled) = request else {
            return Ok(
                string(&self.run, NAME)?.is_some_and(|v| v.eq_ignore_ascii_case(&self.startup))
            );
        };
        let tx = Transaction::new()?;
        let key = CURRENT_USER
            .options()
            .read()
            .write()
            .create()
            .transaction(&tx)
            .open(&self.run)?;
        let old = optional(key.get_string(NAME))?;
        if enabled {
            if self.startup.encode_utf16().count() > 260 {
                return Err("程序路径过长，无法设置登录启动".into());
            }
            key.set_string(NAME, &self.startup)?;
        } else if old.is_some_and(|v| v.eq_ignore_ascii_case(&self.startup)) {
            key.remove_value(NAME)?;
        }
        tx.commit()?;
        self.startup(None)
    }
    fn protocol(&self, request: Option<bool>) -> Result<bool> {
        let Some(enabled) = request else {
            return Ok(string(&self.command, "")?.as_deref() == Some(&self.handler)
                && string(&self.command, OWNER)?.as_deref() == Some(&self.handler)
                && string(&self.scheme, "URL Protocol")?.is_some());
        };
        let tx = Transaction::new()?;
        let open = |path: &str| {
            CURRENT_USER
                .options()
                .read()
                .write()
                .create()
                .transaction(&tx)
                .open(path)
        };
        let cmd = open(&self.command)?;
        let base = open(&self.scheme)?;
        let current = optional(cmd.get_string(""))?;
        let owner = optional(cmd.get_string(OWNER))?;
        let managed = owner.is_some() && current == owner;
        if !enabled && (!managed || current.as_deref() != Some(&self.handler)) {
            return Err("链接处理程序已变更，已保留其他应用的设置".into());
        }
        // Preserve prior value types and leave unrelated verbs and icons alone.
        for (key, name, backup, value) in [
            (&base, "", "EasydictRustOldDescription", DESCRIPTION),
            (&base, "URL Protocol", "EasydictRustOldProtocol", ""),
            (&cmd, "", "EasydictRustOldCommand", self.handler.as_str()),
        ] {
            if enabled {
                if !managed {
                    if let Some(old) = optional(key.get_value(name))? {
                        cmd.set_value(backup, &old)?;
                    } else if optional(cmd.get_value(backup))?.is_some() {
                        cmd.remove_value(backup)?;
                    }
                }
                key.set_string(name, value)?;
            } else {
                restore(&cmd, key, name, backup, value)?;
            }
        }
        if enabled {
            cmd.set_string(OWNER, &self.handler)?
        } else {
            cmd.remove_value(OWNER)?
        }
        tx.commit()?;
        self.protocol(None)
    }
}
fn restore(cmd: &Key, key: &Key, name: &str, backup: &str, expected: &str) -> Result<()> {
    let previous = optional(cmd.get_value(backup))?;
    if optional(key.get_string(name))?.as_deref() == Some(expected) {
        if let Some(old) = &previous {
            key.set_value(name, old)?;
        } else {
            key.remove_value(name)?;
        }
    }
    if previous.is_some() {
        cmd.remove_value(backup)?;
    }
    Ok(())
}

#[derive(Debug, Clone, PartialEq, Eq)]
pub struct Status {
    pub enabled: bool,
    pub restriction: Option<&'static str>,
}
fn describe(state: State) -> Status {
    Status {
        enabled: matches!(state, State::Enabled | State::EnabledByPolicy),
        restriction: match state {
            State::DisabledByUser => Some("请在任务管理器的启动应用中重新启用"),
            State::DisabledByPolicy | State::EnabledByPolicy => Some("启动选项由系统策略管理"),
            State::Enabled | State::Disabled => None,
            _ => Some("无法识别 Windows 启动状态"),
        },
    }
}
fn packaged_startup(request: Option<bool>) -> Result<Status> {
    let _apt = Apartment::enter()?;
    let get = || StartupTask::GetAsync(&HSTRING::from(TASK))?.join();
    let task = get()?;
    let state = task.State()?;
    let effective = match (request, state) {
        (Some(true), State::Disabled) => task.RequestEnableAsync()?.join()?,
        (Some(false), State::Enabled) => {
            task.Disable()?;
            get()?.State()?
        }
        _ => state,
    };
    Ok(describe(effective))
}

#[derive(Clone, Copy)]
pub enum Feature {
    Startup,
    Protocol,
    ShellMenu,
}
pub fn update(feature: Feature, request: Option<bool>) -> std::result::Result<Status, String> {
    fn run(feature: Feature, request: Option<bool>) -> Result<Status> {
        let enabled = match feature {
            Feature::ShellMenu => crate::shell_menu::update(request)?,
            Feature::Startup if crate::phi::packaged() => return packaged_startup(request),
            Feature::Protocol if crate::phi::packaged() => {
                return Ok(Status {
                    enabled: false,
                    restriction: Some("MSIX 版请在 Windows 默认应用中设置 easydict 链接"),
                });
            }
            Feature::Startup => {
                Portable::new("Software", &std::env::current_exe()?)?.startup(request)?
            }
            Feature::Protocol => {
                Portable::new("Software", &std::env::current_exe()?)?.protocol(request)?
            }
        };
        Ok(Status {
            enabled,
            restriction: None,
        })
    }
    run(feature, request).map_err(|e| e.to_string())
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn policy_and_manual_refusal_are_distinct() {
        assert!(!describe(State::DisabledByUser).enabled);
        assert!(
            describe(State::DisabledByUser)
                .restriction
                .unwrap()
                .contains("任务管理器")
        );
        assert!(describe(State::EnabledByPolicy).enabled);
        assert_eq!(
            describe(State::DisabledByPolicy).restriction,
            describe(State::EnabledByPolicy).restriction
        );
        assert!(describe(State::Disabled).restriction.is_none());
    }
    #[test]
    fn commands_use_quoted_executable_and_exact_argument() {
        let p = Portable::new("test", Path::new(r"C:\应用 目录\dict.exe")).unwrap();
        assert_eq!(p.startup, r#""C:\应用 目录\dict.exe" --startup"#);
        assert_eq!(p.handler, r#""C:\应用 目录\dict.exe" "%1""#);
    }
    #[test]
    #[ignore = "uses temporary HKCU subtree"]
    fn reversible_integration() {
        let root = format!(
            r"Software\EasydictRustIntegrationTest-{}-{}",
            std::process::id(),
            std::time::SystemTime::now()
                .duration_since(std::time::UNIX_EPOCH)
                .unwrap()
                .as_nanos()
        );
        let app = Portable::new(&root, Path::new(r"C:\My Apps\dict.exe")).unwrap();
        assert!(!app.startup(None).unwrap() && !app.protocol(None).unwrap());
        assert!(CURRENT_USER.open(&root).is_err());
        let run = CURRENT_USER.create(&app.run).unwrap();
        run.set_string("Easydict", "old").unwrap();
        assert!(app.startup(Some(true)).unwrap());
        assert_eq!(run.get_string(NAME).unwrap(), app.startup);
        assert!(!app.startup(Some(false)).unwrap());
        assert_eq!(run.get_string("Easydict").unwrap(), "old");
        run.set_string(NAME, "other").unwrap();
        assert!(!app.startup(Some(false)).unwrap());
        assert_eq!(run.get_string(NAME).unwrap(), "other");
        let cmd = CURRENT_USER.create(&app.command).unwrap();
        let base = CURRENT_USER.open(&app.scheme).unwrap();
        cmd.set_string("", "original").unwrap();
        assert!(app.protocol(Some(true)).unwrap());
        assert!(app.protocol(Some(true)).unwrap());
        assert_eq!(cmd.get_string("").unwrap(), app.handler);
        assert_eq!(base.get_string("URL Protocol").unwrap(), "");
        assert!(!app.protocol(Some(false)).unwrap());
        assert_eq!(cmd.get_string("").unwrap(), "original");
        assert!(base.get_string("URL Protocol").is_err());
        app.protocol(Some(true)).unwrap();
        cmd.set_string("", "another").unwrap();
        assert!(app.protocol(Some(false)).is_err());
        assert_eq!(cmd.get_string("").unwrap(), "another");
        drop((run, cmd, base));
        CURRENT_USER.remove_tree(root).unwrap();
    }
}
