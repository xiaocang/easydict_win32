//! Phi Silica via Windows App Runtime 2, activated on demand in unpackaged apps.
//! bindings.rs is the windows-bindgen 0.66 projection of the AI Text and AI
//! readiness classes from the 2.7.2.0 WinMD files, with --flat --reference windows.
mod bindings;
use bindings::*;
use std::{ptr::null_mut, sync::OnceLock, time::Duration};
use windows::{
    Win32::System::WinRT::{RO_INIT_MULTITHREADED, RoInitialize, RoUninitialize},
    core::{HRESULT, HSTRING},
};
use windows_future::{AsyncOperationProgressHandler, AsyncStatus};
use windows_sys::Win32::{
    Foundation::LocalFree,
    Storage::Packaging::Appx::*,
    System::LibraryLoader::{GetModuleHandleW, GetProcAddress},
};

type Result<T> = std::result::Result<T, String>;
const UNAVAILABLE: &str =
    "需要 Windows 11、Windows App Runtime 2 和支持 Phi Silica 的 Copilot+ 电脑";
fn error(e: windows::core::Error) -> String {
    format!("Windows AI · {} (0x{:08X})", e.message(), e.code().0)
}

// Use optional exports so older Windows installations can still launch Easydict.
// The package graph entry and cached activation factories share process lifetime.
pub fn packaged() -> bool {
    let mut len = 0;
    unsafe {
        GetCurrentPackageFullName(&mut len, null_mut())
            == windows_sys::Win32::Foundation::ERROR_INSUFFICIENT_BUFFER
    }
}
fn attach() -> Result<()> {
    if packaged() {
        return Ok(());
    }
    type Create = unsafe extern "system" fn(
        *mut std::ffi::c_void,
        *const u16,
        PACKAGE_VERSION,
        i32,
        i32,
        *const u16,
        i32,
        *mut *mut u16,
    ) -> i32;
    type Add = unsafe extern "system" fn(
        *const u16,
        i32,
        i32,
        *mut PACKAGEDEPENDENCY_CONTEXT,
        *mut *mut u16,
    ) -> i32;
    unsafe {
        let dll = GetModuleHandleW(windows_sys::core::w!("kernelbase.dll"));
        let create: Create = std::mem::transmute(
            GetProcAddress(dll, c"TryCreatePackageDependency".as_ptr().cast())
                .ok_or(UNAVAILABLE)?,
        );
        let add: Add = std::mem::transmute(
            GetProcAddress(dll, c"AddPackageDependency".as_ptr().cast()).ok_or(UNAVAILABLE)?,
        );
        let mut id = null_mut();
        let family = windows_sys::core::w!("Microsoft.WindowsAppRuntime.2_8wekyb3d8bbwe");
        HRESULT(create(
            null_mut(),
            family,
            std::mem::zeroed(),
            PackageDependencyProcessorArchitectures_None,
            PackageDependencyLifetimeKind_Process,
            null_mut(),
            0,
            &mut id,
        ))
        .ok()
        .map_err(|e| format!("{UNAVAILABLE} · {}", error(e)))?;
        let mut context = null_mut();
        let hr = HRESULT(add(id, 0, 0, &mut context, null_mut()));
        LocalFree(id.cast());
        hr.ok()
            .map_err(|e| format!("加载 Windows App Runtime 2 失败 · {}", error(e)))
    }
}
struct Apartment;
impl Drop for Apartment {
    fn drop(&mut self) {
        unsafe { RoUninitialize() }
    }
}
fn init() -> Result<Apartment> {
    unsafe { RoInitialize(RO_INIT_MULTITHREADED) }.map_err(error)?;
    let apartment = Apartment;
    static RUNTIME: OnceLock<std::result::Result<(), String>> = OnceLock::new();
    RUNTIME
        .get_or_init(|| {
            attach()?;
            // Generated WinRT factory caches survive worker threads. Keep their MTA
            // alive for the same lifetime, including between consecutive probes.
            unsafe { windows::Win32::System::Com::CoIncrementMTAUsage() }.map_err(error)?;
            Ok(())
        })
        .clone()?;
    Ok(apartment)
}
fn describe(state: AIFeatureReadyState) -> &'static str {
    match state {
        AIFeatureReadyState::Ready => "Phi Silica 已就绪",
        AIFeatureReadyState::NotReady => "请在设置中准备 Phi Silica 模型",
        AIFeatureReadyState::DisabledByUser => "Windows AI 已禁用，请检查系统设置",
        AIFeatureReadyState::CapabilityMissing => "缺少 Windows AI 功能，请检查应用权限和系统组件",
        AIFeatureReadyState::OSUpdateNeeded => "请先更新 Windows 及 AI 组件",
        AIFeatureReadyState::NotCompatibleWithSystemHardware => {
            "当前硬件不支持 Phi Silica，需要兼容的 Copilot+ 电脑"
        }
        _ => UNAVAILABLE,
    }
}

macro_rules! wait {
    ($op:ident,$cancel:expr,$tick:expr) => {{
        loop {
            if $cancel() {
                let _ = $op.Cancel();
                return Err("已取消".into());
            }
            if $op.Status().map_err(error)? != AsyncStatus::Started {
                break;
            }
            $tick;
            std::thread::sleep(Duration::from_millis(20));
        }
        let result = $op.GetResults().map_err(error)?;
        $tick;
        result
    }};
}

const DENIED: &str = "Windows 拒绝访问 Phi Silica (0x80070005)，请使用声明 systemAIModels 权限的 MSIX 版本并检查系统策略";
fn readiness() -> Result<AIFeatureReadyState> {
    LanguageModel::GetReadyState().map_err(|e| {
        if e.code().0 as u32 == 0x80070005 {
            DENIED.into()
        } else {
            format!("查询 Phi Silica 失败 · {}", error(e))
        }
    })
}

/// Probe only on first launch of a packaged build. Never request a download.
pub fn supported_for_default() -> bool {
    packaged()
        && std::thread::Builder::new()
            .name("phi-default".into())
            .spawn(|| {
                let Ok(_apartment) = init() else { return false };
                matches!(
                    readiness(),
                    Ok(AIFeatureReadyState::Ready | AIFeatureReadyState::NotReady)
                )
            })
            .is_ok_and(|thread| thread.join().unwrap_or(false))
}
pub fn ready() -> bool {
    let Ok(_apartment) = init() else {
        return false;
    };
    matches!(readiness(), Ok(AIFeatureReadyState::Ready))
}
pub fn check(prepare: bool, cancelled: &dyn Fn() -> bool) -> Result<String> {
    let _apartment = init()?;
    let state = readiness()?;
    if prepare && state == AIFeatureReadyState::NotReady && !cancelled() {
        let op = LanguageModel::EnsureReadyAsync().map_err(error)?;
        let result = wait!(op, cancelled, ());
        if result.Status().map_err(error)? != AIFeatureReadyResultState::Success {
            let message = result.ErrorDisplayText().map_err(error)?.to_string();
            return Err(format!("模型准备失败 · {message}"));
        }
        return Ok(describe(readiness()?).into());
    }
    Ok(describe(state).into())
}

struct Model(LanguageModel);
impl Drop for Model {
    fn drop(&mut self) {
        let _ = self.0.Close();
    }
}
pub fn generate(
    prompt: &str,
    cancelled: &dyn Fn() -> bool,
    mut paint: impl FnMut(&str),
) -> Result<String> {
    let _apartment = init()?;
    let state = readiness()?;
    if state != AIFeatureReadyState::Ready {
        return Err(describe(state).into());
    }
    if cancelled() {
        return Err("已取消".into());
    }
    let create = LanguageModel::CreateAsync().map_err(error)?;
    let model = Model(wait!(create, cancelled, ()));
    let options = LanguageModelOptions::new().map_err(error)?;
    options.SetTemperature(0.1).map_err(error)?;
    options.SetTopK(1).map_err(error)?;
    options.SetTopP(0.9).map_err(error)?;
    let op = model
        .0
        .GenerateResponseAsync2(&HSTRING::from(prompt), &options)
        .map_err(error)?;
    let (tx, rx) = std::sync::mpsc::channel();
    op.SetProgress(&AsyncOperationProgressHandler::<
        LanguageModelResponseResult,
        HSTRING,
    >::new(move |_, part| {
        let _ = tx.send(part.to_string());
        Ok(())
    }))
    .map_err(error)?;
    let result = wait!(op, cancelled, {
        for part in rx.try_iter() {
            if !part.is_empty() {
                paint(&part);
            }
        }
    });
    let message = match result.Status().map_err(error)? {
        LanguageModelResponseStatus::Complete => {
            let text = result.Text().map_err(error)?.to_string();
            if !text.trim().is_empty() {
                return Ok(text);
            }
            "Phi Silica 未返回文本"
        }
        LanguageModelResponseStatus::PromptLargerThanContext => "文本过长，请分段翻译",
        LanguageModelResponseStatus::BlockedByPolicy => "系统策略禁止此操作",
        LanguageModelResponseStatus::UnsupportedLanguage
        | LanguageModelResponseStatus::LanguageMismatch => "Phi Silica 不支持当前语言",
        LanguageModelResponseStatus::PromptBlockedByContentModeration
        | LanguageModelResponseStatus::ResponseBlockedByContentModeration => {
            "Windows AI 内容审核未通过"
        }
        _ => "Phi Silica 生成失败",
    };
    Err(message.into())
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn readiness_messages_distinguish_setup_and_hardware() {
        assert!(describe(AIFeatureReadyState::NotReady).contains("准备"));
        assert!(describe(AIFeatureReadyState::NotCompatibleWithSystemHardware).contains("硬件"));
        assert!(describe(AIFeatureReadyState::DisabledByUser).contains("禁用"));
    }
    #[test]
    #[ignore = "requires Windows App Runtime 2"]
    fn installed_runtime() {
        let state = match check(false, &|| false) {
            Err(e) if !packaged() && e == DENIED => {
                eprintln!("{e}");
                assert!(!ready());
                assert_eq!(
                    generate("test", &|| false, |_| panic!()).unwrap_err(),
                    DENIED
                );
                return;
            }
            result => result.unwrap(),
        };
        eprintln!("{state}");
        if state == describe(AIFeatureReadyState::Ready) {
            let text = generate(
                "Translate hello to French. Output only the translation.",
                &|| false,
                |_| {},
            )
            .unwrap();
            assert!(!text.trim().is_empty());
        } else {
            assert_eq!(
                generate("test", &|| false, |_| panic!()).unwrap_err(),
                state
            );
        }
    }
}
