//! Login belongs to OrcaRouter's default service. Named AI profiles are independent.
use super::*;
use slint::{ComponentHandle, Model};
use std::{cell::RefCell, rc::Rc};
mod auth;
type Result<T> = std::result::Result<T, &'static str>;
const KEY: &str = "OrcaRouterApiKey";
const CHANGED: &str = "账户已更改，请重新打开设置后登录";
const SAVE: &str = "无法保存 OrcaRouter 登录状态";
const ID: u8 = 11;

pub fn signed(file: &SettingsFile) -> bool {
    file.settings().orca_router_signed_in_via_sso
        && file.raw_string(KEY).is_some_and(|v| !v.trim().is_empty())
}

#[derive(PartialEq, Eq)]
struct Target {
    profile: Option<String>,
    saved: Option<String>,
    profile_key: Option<String>,
}
impl Target {
    fn read(file: &SettingsFile) -> Result<Self> {
        let profile = file
            .ai_profiles()?
            .iter()
            .find(|v| v["ServiceId"] == "orcarouter" && v["ProviderType"] == "orcarouter")
            .and_then(|v| v["ProfileId"].as_str())
            .map(str::to_owned);
        let profile_key = profile
            .as_ref()
            .and_then(|id| file.raw_string(&format!("AiProfileSecret:{id}:apiKey")))
            .map(str::to_owned);
        Ok(Self {
            profile,
            saved: file.raw_string(KEY).map(str::to_owned),
            profile_key,
        })
    }
    fn managed(&self) -> bool {
        self.profile_key.as_ref().is_none_or(|v| v.is_empty()) || self.profile_key == self.saved
    }
}

fn commit(file: &mut SettingsFile, target: &Target, key: Option<&str>) -> Result<()> {
    if Target::read(file)? != *target || signed(file) != key.is_none() {
        return Err(CHANGED);
    }
    accounts::Registry::parse(file.ai_profiles()?)?;
    let mut draft = file.clone();
    let protected = match key {
        Some(key) => credentials::protect(key).map_err(|_| "无法加密 OrcaRouter 密钥")?,
        None => String::new(),
    };
    if let Some(id) = &target.profile
        && (key.is_some() || target.managed())
    {
        if key.is_some() {
            draft.set_raw_string(&format!("AiProfileSecret:{id}:apiKey"), protected.clone());
        } else {
            draft.remove_ai_secret(id);
        }
        let mut profiles = draft.ai_profiles()?.to_vec();
        let profile = profiles
            .iter_mut()
            .find(|v| v["ProfileId"] == id.as_str())
            .ok_or(CHANGED)?;
        let rev = profile["ConfigurationRevision"]
            .as_u64()
            .unwrap_or_default();
        profile["ConfigurationRevision"] = rev.saturating_add(1).min(u32::MAX as u64).into();
        draft.set_ai_profiles(profiles);
    }
    draft.set_raw_string(KEY, protected);
    draft.settings_mut().orca_router_signed_in_via_sso = key.is_some();
    draft.save().map_err(|_| SAVE)?;
    *file = draft;
    Ok(())
}

pub fn populate(ui: &SettingsWindow, file: &SettingsFile) {
    ui.set_orca_signed(signed(file));
    ui.set_orca_profile(
        Target::read(file)
            .ok()
            .and_then(|t| {
                if signed(file) && !t.managed() {
                    None
                } else {
                    t.profile
                }
            })
            .unwrap_or_default()
            .into(),
    );
}

fn pending(ui: &SettingsWindow, main: &AppWindow) -> bool {
    (main.get_engine_index() == ID as i32 && !main.get_api_key_input().is_empty())
        || ui.get_accounts().iter().any(|row| {
            row.id == ui.get_orca_profile()
                && (row.deleted || row.clear_key || !row.secret.is_empty())
        })
}

#[derive(Clone)]
struct Binding {
    main: slint::Weak<AppWindow>,
    file: Arc<Mutex<SettingsFile>>,
    keys: Arc<Mutex<ProviderKeys>>,
}
impl Binding {
    fn apply(&self, ui: &SettingsWindow, target: &Target, key: Option<&str>) -> Result<()> {
        let main = self.main.upgrade().ok_or(CHANGED)?;
        if pending(ui, &main) {
            return Err("请先保存或撤销待处理的密钥或账户修改");
        }
        {
            let mut file = self.file.lock().map_err(|_| SAVE)?;
            let mut keys = self.keys.lock().map_err(|_| SAVE)?;
            commit(&mut file, target, key)?;
            if target.profile.is_some() {
                accounts::init(&file);
            }
            *keys = ProviderKeys::load(&file);
            populate(ui, &file);
        }
        main.invoke_invalidate_translation();
        if main.get_engine_index() == ID as i32 {
            sync_credential_ui(&main, ID, &self.keys)
        }
        ui.invoke_reset_account_action();
        let rows = ui.get_accounts();
        for (i, mut row) in rows.iter().enumerate() {
            if Some(row.id.as_str()) == target.profile.as_deref()
                && (key.is_some() || target.managed())
            {
                row.saved = key.is_some();
                rows.set_row_data(i, row);
                break;
            }
        }
        Ok(())
    }
}

fn refresh(ui: &SettingsWindow, key: String, cancel: Arc<AtomicBool>) {
    ui.set_orca_refreshing(true);
    ui.set_orca_status("已登录，正在刷新模型…".into());
    let weak = ui.as_weak();
    std::thread::spawn(move || {
        let list = easydict_openai::catalog::Source::OrcaRouter.fetch(&key, &cancel);
        let _ = weak.upgrade_in_event_loop(move |ui| {
            if cancel.load(Ordering::Acquire) || !ui.get_orca_signed() {
                return;
            }
            ui.set_orca_refreshing(false);
            match list {
                Ok(models) if !models.is_empty() => {
                    ui.set_orca_models(agent_cli::model_choices(models));
                    ui.set_orca_status("已刷新模型，选择后请保存设置".into());
                }
                _ => ui.set_orca_status("已登录，模型刷新失败，可手动填写模型".into()),
            }
        });
    });
}

fn select(ui: &SettingsWindow, value: slint::SharedString) {
    if !ui.get_orca_profile().is_empty() {
        let rows = ui.get_accounts();
        for (i, mut row) in rows.iter().enumerate() {
            if row.id == ui.get_orca_profile() {
                row.model = value;
                rows.set_row_data(i, row);
                ui.invoke_reset_account_action();
                return;
            }
        }
    } else {
        let rows = ui.get_preset_rows();
        if let Some((i, mut row)) = rows
            .iter()
            .enumerate()
            .find(|(_, r)| r.hint == "orcarouter/free")
        {
            row.value = value;
            rows.set_row_data(i, row);
        }
    }
}

pub fn install(
    ui: &SettingsWindow,
    main: slint::Weak<AppWindow>,
    file: Arc<Mutex<SettingsFile>>,
    keys: Arc<Mutex<ProviderKeys>>,
) {
    let binding = Binding { main, file, keys };
    let active = Rc::new(RefCell::new(Arc::new(AtomicBool::new(false))));
    let weak = ui.as_weak();
    let running = active.clone();
    ui.on_cancel_orca(move || {
        running.borrow().store(true, Ordering::Release);
        if let Some(ui) = weak.upgrade() {
            ui.set_orca_busy(false);
            ui.set_orca_refreshing(false);
            ui.set_orca_status(Default::default());
            ui.set_orca_models(Default::default());
        }
    });
    let weak = ui.as_weak();
    ui.on_orca_choose(move |v| {
        if let Some(ui) = weak.upgrade() {
            select(&ui, v)
        }
    });
    let weak = ui.as_weak();
    let running = active.clone();
    let file = binding.file.clone();
    ui.on_orca_refresh(move || {
        let Some(ui) = weak.upgrade() else { return };
        if !ui.get_orca_signed() || ui.get_orca_refreshing() {
            return;
        }
        let key = file.lock().ok().and_then(|f| {
            if !signed(&f) {
                return None;
            }
            credentials::unprotect_or_plaintext(f.raw_string(KEY)?).ok()
        });
        let Some(key) = key else {
            ui.set_orca_status("无法读取登录密钥，请重新登录".into());
            return;
        };
        ui.invoke_cancel_orca();
        let cancel = Arc::new(AtomicBool::new(false));
        running.replace(cancel.clone());
        refresh(&ui, key, cancel);
    });
    let weak = ui.as_weak();
    ui.on_orca_action(move || {
        let Some(ui) = weak.upgrade() else { return };
        let busy = ui.get_orca_busy();
        ui.invoke_cancel_orca();
        if busy {
            ui.set_orca_status("登录已取消".into());
            return;
        }
        let Some(main) = binding.main.upgrade() else {
            return;
        };
        if pending(&ui, &main) {
            ui.set_orca_status("请先保存或撤销待处理的密钥或账户修改".into());
            return;
        }
        let Ok(target) = binding
            .file
            .lock()
            .map_err(|_| SAVE)
            .and_then(|file| Target::read(&file))
        else {
            ui.set_orca_status("无法读取 OrcaRouter 账户".into());
            return;
        };
        if ui.get_orca_signed() {
            ui.set_orca_status(
                binding
                    .apply(&ui, &target, None)
                    .err()
                    .unwrap_or("已断开本机登录")
                    .into(),
            );
            return;
        }
        let cancel = Arc::new(AtomicBool::new(false));
        active.replace(cancel.clone());
        ui.set_orca_busy(true);
        ui.set_orca_status("请在浏览器中完成授权，5 分钟内有效".into());
        let weak = ui.as_weak();
        let binding = binding.clone();
        std::thread::spawn(move || {
            let result = auth::login(&cancel);
            let _ = weak.upgrade_in_event_loop(move |ui| {
                if cancel.load(Ordering::Acquire) {
                    return;
                }
                ui.set_orca_busy(false);
                match result.and_then(|key| {
                    binding.apply(&ui, &target, Some(&key))?;
                    Ok(key)
                }) {
                    Ok(key) => refresh(&ui, key, cancel),
                    Err(e) => ui.set_orca_status(e.into()),
                }
            });
        });
    });
}

#[cfg(test)]
mod tests;
#[cfg(test)]
pub fn verify(ui: &SettingsWindow) {
    tests::verify(ui)
}
