//! A CLI owns one job and private working directory per invocation. Never
//! invoke a shell or put the source text in process arguments or files.
use std::{
    ffi::OsStr,
    fs,
    io::{BufRead, BufReader, Read, Write},
    mem::{size_of, zeroed},
    os::windows::{
        io::{AsRawHandle, FromRawHandle, OwnedHandle},
        process::CommandExt,
    },
    path::{Path, PathBuf},
    process::{Command, Stdio},
    ptr::null,
    sync::mpsc::{self, RecvTimeoutError},
    thread,
    time::{Duration, Instant},
};
use windows_sys::Win32::{
    Foundation::INVALID_HANDLE_VALUE,
    System::{Diagnostics::ToolHelp::*, JobObjects::*, Threading::*},
};

pub struct WorkDir(pub PathBuf);
impl WorkDir {
    pub fn new() -> Result<Self, &'static str> {
        let path = std::env::temp_dir().join(format!("easydict-cli-{}", uuid::Uuid::new_v4()));
        fs::create_dir(&path).map_err(|_| "无法创建临时目录")?;
        Ok(Self(path))
    }
}
impl Drop for WorkDir {
    fn drop(&mut self) {
        let _ = fs::remove_file(self.0.join("instructions.txt"));
        let _ = fs::remove_dir(&self.0);
    }
}

// Attach before the first instruction so descendants cannot outlive cancellation.
pub(super) fn attach(child: &std::process::Child) -> Option<OwnedHandle> {
    unsafe {
        let job = CreateJobObjectW(null(), null());
        if job.is_null() {
            return None;
        }
        let job = OwnedHandle::from_raw_handle(job);
        let mut limits: JOBOBJECT_EXTENDED_LIMIT_INFORMATION = zeroed();
        limits.BasicLimitInformation.LimitFlags = JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE;
        if SetInformationJobObject(
            job.as_raw_handle(),
            JobObjectExtendedLimitInformation,
            (&limits as *const JOBOBJECT_EXTENDED_LIMIT_INFORMATION).cast(),
            size_of::<JOBOBJECT_EXTENDED_LIMIT_INFORMATION>() as u32,
        ) == 0
            || AssignProcessToJobObject(job.as_raw_handle(), child.as_raw_handle()) == 0
        {
            return None;
        }
        let snapshot = CreateToolhelp32Snapshot(TH32CS_SNAPTHREAD, 0);
        if snapshot == INVALID_HANDLE_VALUE {
            return None;
        }
        let snapshot = OwnedHandle::from_raw_handle(snapshot);
        let mut entry: THREADENTRY32 = zeroed();
        entry.dwSize = size_of::<THREADENTRY32>() as u32;
        let mut more = Thread32First(snapshot.as_raw_handle(), &mut entry);
        while more != 0 {
            if entry.th32OwnerProcessID == child.id() {
                let thread = OpenThread(THREAD_SUSPEND_RESUME, 0, entry.th32ThreadID);
                if thread.is_null() {
                    return None;
                }
                let thread = OwnedHandle::from_raw_handle(thread);
                return (ResumeThread(thread.as_raw_handle()) != u32::MAX).then_some(job);
            }
            entry.dwSize = size_of::<THREADENTRY32>() as u32;
            more = Thread32Next(snapshot.as_raw_handle(), &mut entry);
        }
        None
    }
}

pub fn run(
    path: &Path,
    dir: &WorkDir,
    args: &[impl AsRef<OsStr>],
    input: String,
    timeout: Duration,
    cancelled: &dyn Fn() -> bool,
    mut line: impl FnMut(&str) -> Result<(), &'static str>,
) -> Result<(), &'static str> {
    const FAILED: &str = "命令行服务执行失败，请检查登录状态、模型和版本";
    const CANCEL: &str = "查询已取消";
    if cancelled() {
        return Err(CANCEL);
    }
    let start = Instant::now();
    let mut cmd = Command::new(path);
    cmd.args(args)
        .current_dir(&dir.0)
        .stdin(Stdio::piped())
        .stdout(Stdio::piped())
        .stderr(Stdio::null())
        .creation_flags(CREATE_NO_WINDOW | CREATE_SUSPENDED);
    if args.first().is_some_and(|a| a.as_ref() == "-p") {
        cmd.env("MAX_THINKING_TOKENS", "0");
    }
    let mut child = cmd
        .spawn()
        .map_err(|_| "无法启动命令行服务，请检查可执行文件")?;
    let Some(job) = attach(&child) else {
        let _ = child.kill();
        let _ = child.wait();
        return Err("无法隔离命令行进程");
    };
    let mut stdin = child.stdin.take().unwrap();
    let stdout = child.stdout.take().unwrap();
    let (tx, rx) = mpsc::sync_channel(8);
    let writer = tx.clone();
    let result = (|| {
        thread::Builder::new()
            .spawn(move || {
                if stdin.write_all(input.as_bytes()).is_err() {
                    let _ = writer.send(Err(FAILED));
                }
            })
            .map_err(|_| FAILED)?;
        thread::Builder::new()
            .spawn(move || {
                const MAX: u64 = 8 * 1024 * 1024;
                let mut reader = BufReader::new(stdout.take(MAX + 1));
                let mut used = 0;
                loop {
                    let mut buf = String::new();
                    match reader.read_line(&mut buf) {
                        Ok(0) => break,
                        Ok(n) => used += n as u64,
                        Err(_) => {
                            let _ = tx.send(Err(FAILED));
                            break;
                        }
                    }
                    if used > MAX {
                        let _ = tx.send(Err("命令行输出超过限制"));
                        break;
                    }
                    if tx.send(Ok(buf)).is_err() {
                        break;
                    }
                }
            })
            .map_err(|_| FAILED)?;
        loop {
            if cancelled() {
                return Err(CANCEL);
            }
            if start.elapsed() >= timeout {
                return Err("命令行服务超时");
            }
            match rx.recv_timeout(Duration::from_millis(25)) {
                Ok(s) => line(s?.trim_end())?,
                Err(RecvTimeoutError::Timeout) => {}
                Err(RecvTimeoutError::Disconnected) => {
                    if let Some(status) = child.try_wait().map_err(|_| FAILED)? {
                        return if status.success() {
                            Ok(())
                        } else {
                            Err(FAILED)
                        };
                    }
                    thread::sleep(Duration::from_millis(10));
                }
            }
        }
    })();
    drop(job);
    let _ = child.wait();
    result
}
