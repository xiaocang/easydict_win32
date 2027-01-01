//! Run only fixed Foundry CLI verbs. Model IDs are passed as a single argument.
use super::{AtomicBool, Ordering, status_endpoint};
use std::{
    io::Read,
    os::windows::process::CommandExt,
    path::PathBuf,
    process::{Command, Stdio},
    time::{Duration, Instant},
};

type Result<T> = std::result::Result<T, &'static str>;

pub(super) struct Runtime {
    path: PathBuf,
    #[cfg(test)]
    fixture: Option<PathBuf>,
}

fn check(cancel: &dyn Fn() -> bool) -> Result<()> {
    if cancel() { Err("已取消") } else { Ok(()) }
}

impl Runtime {
    pub fn find() -> Result<Self> {
        let path = std::env::split_paths(&std::env::var_os("PATH").unwrap_or_default())
            .filter(|p| p.is_absolute())
            .map(|p| p.join("foundry.exe"))
            .find(|p| p.is_file())
            .ok_or("未找到 Foundry Local CLI，请安装或手动填写本机服务地址")?;
        Ok(Self {
            path,
            #[cfg(test)]
            fixture: None,
        })
    }
    fn command(&self, args: &[&str]) -> Command {
        let mut cmd = Command::new(&self.path);
        cmd.creation_flags(0x08000000)
            .stdin(Stdio::null())
            .stderr(Stdio::null())
            .stdout(Stdio::null());
        #[cfg(test)]
        if let Some(root) = &self.fixture {
            cmd.args(["--exact", "foundry::runtime::tests::fixture", "--nocapture"])
                .env("EASYDICT_MOCK_FOUNDRY", root)
                .env("EASYDICT_MOCK_ARGS", args.join("|"));
            return cmd;
        }
        cmd.args(args);
        cmd
    }

    fn run(
        &self,
        mut cmd: Command,
        timeout: Duration,
        cancel: &dyn Fn() -> bool,
    ) -> Result<String> {
        check(cancel)?;
        let mut child = cmd.spawn().map_err(|_| "无法启动 Foundry Local CLI")?;
        let output = child.stdout.take().map(|mut pipe| {
            let (tx, rx) = std::sync::mpsc::channel();
            std::thread::spawn(move || {
                let mut bytes = Vec::new();
                if pipe.by_ref().take(65536).read_to_end(&mut bytes).is_ok() {
                    let _ = tx.send(bytes);
                    let _ = std::io::copy(&mut pipe, &mut std::io::sink());
                }
            });
            rx
        });
        let start = Instant::now();
        loop {
            if check(cancel).is_err() || start.elapsed() >= timeout {
                let _ = child.kill();
                let _ = child.wait();
                check(cancel)?;
                return Err("Foundry Local 命令超时");
            }
            match child.try_wait() {
                Ok(Some(status)) if status.success() => break,
                Ok(Some(_)) => return Err("Foundry Local 命令失败，请检查服务和模型 ID"),
                Ok(None) => std::thread::sleep(Duration::from_millis(50)),
                Err(_) => {
                    let _ = child.kill();
                    let _ = child.wait();
                    return Err("读取 Foundry Local 进程状态失败");
                }
            }
        }
        if let Some(rx) = output {
            let since_exit = Instant::now();
            let data = loop {
                check(cancel)?;
                match rx.recv_timeout(Duration::from_millis(50)) {
                    Ok(data) => break data,
                    Err(std::sync::mpsc::RecvTimeoutError::Timeout)
                        if since_exit.elapsed() < Duration::from_secs(1) =>
                    {
                        continue;
                    }
                    Err(_) => return Err("无法读取 Foundry Local 服务状态"),
                }
            };
            Ok(String::from_utf8_lossy(&data).into_owned())
        } else {
            Ok(String::new())
        }
    }

    fn status(&self, args: &[&str], cancel: &dyn Fn() -> bool) -> Result<Option<String>> {
        let mut cmd = self.command(args);
        cmd.stdout(Stdio::piped());
        let text = self.run(cmd, Duration::from_secs(8), cancel)?;
        Ok(status_endpoint(&text))
    }

    pub fn discover(&self, cancel: &dyn Fn() -> bool) -> Result<String> {
        for args in [
            &["service", "status"][..],
            &["service", "status", "--verbose"],
            &["service", "status", "--json"],
        ] {
            check(cancel)?;
            if let Ok(Some(address)) = self.status(args, cancel) {
                return Ok(address);
            }
        }
        check(cancel)?;
        Err("未检测到本机 Foundry 服务，请启动服务或填写地址")
    }

    fn start(&self, cancel: &dyn Fn() -> bool) -> Result<()> {
        check(cancel)?;
        let mut starter = self
            .command(&["service", "start"])
            .spawn()
            .map_err(|_| "无法启动 Foundry Local 服务")?;
        let start = Instant::now();
        // Some CLI versions stay alive as the service host. Leave a ready host running.
        while start.elapsed() < Duration::from_secs(15) && check(cancel).is_ok() {
            if let Ok(Some(_)) = self.status(&["service", "status"], cancel) {
                return Ok(());
            }
            if matches!(starter.try_wait(),Ok(Some(exit)) if !exit.success()) {
                return Err("Foundry Local 服务启动失败");
            }
            std::thread::sleep(Duration::from_millis(250));
        }
        let _ = starter.kill();
        let _ = starter.wait();
        check(cancel)?;
        Err("等待 Foundry Local 服务启动超时")
    }

    pub fn prepare(
        &self,
        model: &str,
        flag: &AtomicBool,
        progress: impl Fn(&'static str),
    ) -> Result<String> {
        let cancel = &|| flag.load(Ordering::Acquire);
        let model = model.trim();
        if model.is_empty() || model.starts_with('-') || model.chars().any(char::is_control) {
            return Err("请填写有效的 Foundry Local 模型 ID");
        }
        if self.discover(cancel).is_err() {
            check(cancel)?;
            progress("正在启动 Foundry Local…");
            self.start(cancel)?;
        }
        progress("正在加载模型，首次使用可能需要下载…");
        self.run(
            self.command(&["model", "load", model]),
            Duration::from_secs(180),
            cancel,
        )?;
        self.discover(cancel)
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::fs;
    #[test]
    fn fixture() {
        let Some(dir) = std::env::var_os("EASYDICT_MOCK_FOUNDRY") else {
            return;
        };
        let dir = PathBuf::from(dir);
        let args = std::env::var("EASYDICT_MOCK_ARGS").unwrap();
        match args.as_str() {
            "service|status" if dir.join("stall").exists() => {
                fs::write(dir.join("waiting"), "").unwrap();
                std::thread::sleep(Duration::from_secs(30));
            }
            "service|status" if dir.join("running").exists() => {
                println!("Service at http://127.0.0.1:5555/status")
            }
            "service|start" => fs::write(dir.join("running"), "").unwrap(),
            "model|load|delayed" => std::thread::sleep(Duration::from_secs(30)),
            _ if args.starts_with("model|load|") => fs::write(dir.join("loaded"), args).unwrap(),
            _ => {}
        }
    }
    #[test]
    fn start_load_reuse_cancel_and_invalid_model() {
        let root = std::env::temp_dir().join(uuid::Uuid::new_v4().to_string());
        fs::create_dir(&root).unwrap();
        let runtime = Runtime {
            path: std::env::current_exe().unwrap(),
            fixture: Some(root.clone()),
        };
        let stop = AtomicBool::new(false);
        assert!(runtime.prepare("--help", &stop, |_| panic!()).is_err());
        let address = runtime.prepare("model v1", &stop, |_| {}).unwrap();
        assert_eq!(address, "http://127.0.0.1:5555/v1/chat/completions");
        assert_eq!(
            fs::read_to_string(root.join("loaded")).unwrap(),
            "model|load|model v1"
        );
        std::thread::scope(|scope| {
            let result = runtime.prepare("delayed", &stop, |msg| {
                assert!(msg.contains("加载"));
                scope.spawn(|| {
                    std::thread::sleep(Duration::from_millis(250));
                    stop.store(true, Ordering::Release);
                });
            });
            assert_eq!(result.unwrap_err(), "已取消");
        });
        fs::write(root.join("stall"), "").unwrap();
        assert_eq!(
            runtime
                .discover(&|| root.join("waiting").exists())
                .unwrap_err(),
            "已取消"
        );
        fs::remove_file(root.join("waiting")).unwrap();
        fs::remove_file(root.join("stall")).unwrap();
        fs::remove_file(root.join("running")).unwrap();
        fs::remove_file(root.join("loaded")).unwrap();
        fs::remove_dir(root).unwrap();
    }
}
