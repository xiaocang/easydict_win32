//! One primary Rust UI per local profile and interactive Windows session.
//! Launchers create the auto-reset events *before* claiming the mutex, so an
//! activation arriving while the primary initializes is retained by the OS.
use std::{
    hash::{DefaultHasher, Hash, Hasher},
    io,
    path::Path,
    ptr::null,
};
use windows_sys::Win32::{
    Foundation::{CloseHandle, HANDLE, WAIT_ABANDONED, WAIT_OBJECT_0, WAIT_TIMEOUT},
    System::Threading::{CreateEventW, CreateMutexW, ReleaseMutex, SetEvent, WaitForSingleObject},
};

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum Launch {
    Show,
    Startup,
    Ocr,
}

impl Launch {
    pub fn parse(args: impl IntoIterator<Item = impl AsRef<str>>) -> Self {
        let mut launch = Self::Show;
        for arg in args {
            let arg = arg.as_ref();
            let route = arg
                .split(['?', '#'])
                .next()
                .unwrap_or_default()
                .trim_end_matches('/');
            if arg.eq_ignore_ascii_case("--ocr-translate")
                || route.eq_ignore_ascii_case("easydict://ocr-translate")
            {
                return Self::Ocr;
            }
            if arg.eq_ignore_ascii_case("--startup") {
                launch = Self::Startup;
            }
        }
        launch
    }
    pub fn hidden(self, minimize: bool, on_startup: bool, tray_ready: bool) -> bool {
        self == Self::Startup && minimize && on_startup && tray_ready
    }
}

struct Handle(HANDLE);
impl Handle {
    fn new(raw: HANDLE) -> io::Result<Self> {
        if raw.is_null() {
            Err(io::Error::last_os_error())
        } else {
            Ok(Self(raw))
        }
    }
}
impl Drop for Handle {
    fn drop(&mut self) {
        unsafe {
            CloseHandle(self.0);
        }
    }
}

pub struct Primary {
    mutex: Handle,
    show: Handle,
    ocr: Handle,
}
impl Primary {
    pub fn claim(profile: &Path, launch: Launch) -> io::Result<Option<Self>> {
        let mut hasher = DefaultHasher::new();
        profile.to_string_lossy().to_lowercase().hash(&mut hasher);
        let id = hasher.finish();
        let name = |suffix: &str| {
            format!("Local\\Easydict-Rust-{id:016x}-{suffix}\0")
                .encode_utf16()
                .collect::<Vec<_>>()
        };
        let event = |key| Handle::new(unsafe { CreateEventW(null(), 0, 0, name(key).as_ptr()) });
        let show = event("Show")?;
        let ocr = event("Ocr")?;
        let mutex = Handle::new(unsafe { CreateMutexW(null(), 0, name("Primary").as_ptr()) })?;
        match unsafe { WaitForSingleObject(mutex.0, 0) } {
            WAIT_OBJECT_0 | WAIT_ABANDONED => Ok(Some(Self { mutex, show, ocr })),
            WAIT_TIMEOUT => {
                let target = match launch {
                    Launch::Ocr => ocr,
                    Launch::Show => show,
                    Launch::Startup => return Ok(None),
                };
                if unsafe { SetEvent(target.0) } == 0 {
                    return Err(io::Error::last_os_error());
                }
                Ok(None)
            }
            _ => Err(io::Error::last_os_error()),
        }
    }
    pub fn poll_ocr(&self) -> bool {
        unsafe { WaitForSingleObject(self.ocr.0, 0) == WAIT_OBJECT_0 }
    }
    pub fn poll(&self) -> Option<Launch> {
        if self.poll_ocr() {
            Some(Launch::Ocr)
        } else if unsafe { WaitForSingleObject(self.show.0, 0) } == WAIT_OBJECT_0 {
            Some(Launch::Show)
        } else {
            None
        }
    }
}
impl Drop for Primary {
    fn drop(&mut self) {
        unsafe {
            ReleaseMutex(self.mutex.0);
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn respects_manual_launch_and_never_hides_without_tray() {
        assert!(Launch::parse(["--STARTUP"]).hidden(true, true, true));
        assert!(!Launch::Startup.hidden(true, true, false));
        assert!(!Launch::Startup.hidden(false, true, true));
        assert!(!Launch::Startup.hidden(true, false, true));
        assert!(!Launch::Show.hidden(true, true, true));
        assert_eq!(Launch::parse(["--startup", "--OCR-TRANSLATE"]), Launch::Ocr);
        assert_eq!(
            Launch::parse(["EASYDICT://OCR-translate/?a=1"]),
            Launch::Ocr
        );
        assert_eq!(
            Launch::parse(["easydict://ocr-translate-other"]),
            Launch::Show
        );
    }
    #[test]
    fn only_primary_receives_activations_and_releases_ownership() {
        let profile = std::env::temp_dir().join(format!("activation-{}", std::process::id()));
        let primary = Primary::claim(&profile, Launch::Show).unwrap().unwrap();
        for action in [Launch::Show, Launch::Ocr, Launch::Startup] {
            let path = profile.clone();
            std::thread::spawn(move || assert!(Primary::claim(&path, action).unwrap().is_none()))
                .join()
                .unwrap();
            assert_eq!(
                primary.poll(),
                (action != Launch::Startup).then_some(action)
            );
            assert_eq!(primary.poll(), None);
        }
        drop(primary);
        assert!(Primary::claim(&profile, Launch::Show).unwrap().is_some());
    }
}
