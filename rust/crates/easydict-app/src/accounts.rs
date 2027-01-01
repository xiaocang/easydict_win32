//! Each translation keeps the registry snapshot paired with its credentials. No decrypted keys in the registry.
use super::*;
use easydict_core::{ProviderError, TranslationResult};
use std::{
    collections::{BTreeMap, HashSet},
    sync::{LazyLock, RwLock},
};

#[derive(serde::Deserialize)]
#[serde(rename_all = "PascalCase")]
struct Profile {
    profile_id: String,
    service_id: String,
    provider_type: String,
    name: String,
    #[serde(default = "enabled")]
    is_enabled: bool,
    #[serde(default)]
    configuration_revision: u32,
    #[serde(default)]
    configuration: BTreeMap<String, String>,
}
impl Profile {
    fn cli_path_key(base: u8) -> &'static str {
        if base == CLAUDE {
            "executablePath"
        } else {
            "rustExecutablePath"
        }
    }
    // A copied profile, a provider change or a changed executable must not
    // silently inherit approval for a different command.
    fn consent(&self, path: &str) -> String {
        serde_json::to_string(&(&self.profile_id, &self.provider_type, path)).unwrap()
    }
    fn cli(&self, base: u8) -> agent_cli::Config {
        let get = |key: &str| self.configuration.get(key).map(|v| v.trim()).unwrap_or("");
        let path = get(Self::cli_path_key(base));
        let model = get("model");
        let effort = get("reasoningEffort").to_ascii_lowercase();
        agent_cli::Config {
            enabled: self.is_enabled && get("rustCliConsent") == self.consent(path),
            path: path.into(),
            model: if !model.is_empty() {
                model
            } else if base == COPILOT {
                agent_cli::DEFAULT_COPILOT
            } else if base == CODEX {
                agent_cli::DEFAULT_CODEX
            } else {
                "haiku"
            }
            .into(),
            effort: if base == CODEX && agent_cli::EFFORTS.contains(&effort.as_str()) {
                effort
            } else {
                "none".into()
            },
        }
    }
}
fn enabled() -> bool {
    true
}

pub(super) struct Account {
    profile: Profile,
    pub base: u8,
    pub label: String,
    pub secret_field: String,
    scope: String,
}

#[derive(Default)]
pub(super) struct Registry {
    pub(super) plugins: BTreeMap<u8, Arc<bob::Plugin>>,
    by_slot: BTreeMap<u8, Arc<Account>>,
    by_id: BTreeMap<String, u8>,
    extra: u8,
    invalid: bool,
}
static REGISTRY: LazyLock<RwLock<Arc<Registry>>> = LazyLock::new(Default::default);
pub(super) fn current() -> Arc<Registry> {
    REGISTRY.read().unwrap_or_else(|e| e.into_inner()).clone()
}
mod actions;
pub(super) use actions::install_actions;
mod editor;
#[cfg(test)]
pub(super) use editor::verify;
pub(super) use editor::{apply, install, populate};

impl Registry {
    pub(super) fn parse(values: &[serde_json::Value]) -> Result<Self, &'static str> {
        let mut result = Self::default();
        let mut ids = HashSet::new();
        let mut services = HashSet::new();
        for value in values {
            let p: Profile = serde_json::from_value(value.clone()).map_err(|_| "账户格式无效")?;
            if p.profile_id.trim().is_empty()
                || p.name.trim().is_empty()
                || p.service_id.trim().is_empty()
                || p.provider_type.trim().is_empty()
                || !ids.insert(p.profile_id.clone())
                || !services.insert(p.service_id.clone())
            {
                return Err("账户标识为空或重复");
            }
            let Some(base) = ENGINE_IDS
                .iter()
                .position(|&id| id == p.provider_type)
                .map(|n| n as u8)
            else {
                continue;
            };
            if !supported(base) {
                continue;
            }
            let slot = if p.service_id == p.provider_type {
                base
            } else if p.service_id == format!("ai-profile:{}", p.profile_id) {
                if !p.is_enabled {
                    continue;
                }
                let next = ENGINE_COUNT
                    .checked_add(result.extra)
                    .filter(|&n| n < u8::MAX)
                    .ok_or("AI 账户数量超出上限")?;
                result.extra += 1;
                next
            } else {
                return Err("账户与服务标识不一致");
            };
            let label = if p.is_enabled {
                p.name.clone()
            } else {
                format!("{}（已停用）", p.name)
            };
            let secret_field = format!("AiProfileSecret:{}:apiKey", p.profile_id);
            let scope = serde_json::to_string(&(
                &p.profile_id,
                &p.service_id,
                &p.provider_type,
                p.configuration_revision,
                &p.configuration,
            ))
            .unwrap();
            result.by_id.insert(p.service_id.clone(), slot);
            result.by_slot.insert(
                slot,
                Arc::new(Account {
                    profile: p,
                    base,
                    label,
                    secret_field,
                    scope,
                }),
            );
        }
        Ok(result)
    }
}

fn supported(base: u8) -> bool {
    matches!(base, 2..=6 | 9..=14 | MAGPIE | CLAUDE | CODEX | COPILOT)
}
pub(super) fn init(file: &SettingsFile) {
    let mut registry = file
        .ai_profiles()
        .and_then(Registry::parse)
        .unwrap_or_else(|e| {
            eprintln!("[accounts] {e}");
            Registry {
                invalid: true,
                ..Default::default()
            }
        });
    for item in file.bob_plugins() {
        let Some(plugin) = bob::Plugin::load(file, item) else {
            continue;
        };
        if registry.by_id.contains_key(&plugin.id) {
            continue;
        }
        let Some(slot) = ENGINE_COUNT
            .checked_add(registry.extra)
            .filter(|&n| n < u8::MAX)
        else {
            break;
        };
        registry.extra += 1;
        registry.by_id.insert(plugin.id.clone(), slot);
        registry.plugins.insert(slot, Arc::new(plugin));
    }
    *REGISTRY.write().unwrap_or_else(|e| e.into_inner()) = Arc::new(registry);
}
impl Registry {
    pub fn get(&self, slot: u8) -> Option<&Account> {
        self.by_slot.get(&slot).map(Arc::as_ref)
    }
    pub fn available(&self, slot: u8) -> bool {
        !(supported(slot) && self.invalid)
            && (slot < ENGINE_COUNT
                || self.by_slot.contains_key(&slot)
                || self.plugins.contains_key(&slot))
            && self.get(slot).is_none_or(Account::enabled)
    }
}
pub(super) fn available(slot: u8) -> bool {
    current().available(slot)
}
pub(super) fn count() -> u8 {
    ENGINE_COUNT + current().extra
}
pub(super) fn get(slot: u8) -> Option<Arc<Account>> {
    current().by_slot.get(&slot).cloned()
}
pub(super) fn plugin(slot: u8) -> Option<Arc<bob::Plugin>> {
    if slot < ENGINE_COUNT {
        return None;
    }
    current().plugins.get(&slot).cloned()
}
pub(super) fn index(id: &str) -> Option<u8> {
    current().by_id.get(id).copied()
}
impl Account {
    pub fn enabled(&self) -> bool {
        self.profile.is_enabled
    }
    pub fn id(&self) -> &str {
        &self.profile.service_id
    }
    pub fn scope(&self) -> &str {
        &self.scope
    }
    pub(super) fn value<'a>(&'a self, name: &str, default: &'a str) -> &'a str {
        self.profile
            .configuration
            .get(name)
            .map(|s| s.trim())
            .filter(|s| !s.is_empty())
            .unwrap_or(default)
    }
    pub(super) fn gateway(&self, key: &str) -> easydict_openai::magpie::Gateway {
        easydict_openai::magpie::Gateway {
            endpoint: self
                .value("endpoint", easydict_openai::magpie::DEFAULT)
                .into(),
            model: self.value("model", "").into(),
            remote: self
                .value("allowRemote", "false")
                .eq_ignore_ascii_case("true"),
            key: key.into(),
        }
    }
    pub fn cli(&self) -> Option<agent_cli::Config> {
        matches!(self.base, CLAUDE | CODEX | COPILOT).then(|| self.profile.cli(self.base))
    }
    pub fn grammar(&self, key: &str) -> bool {
        self.enabled()
            && match self.base {
                CLAUDE | CODEX | COPILOT => self.profile.cli(self.base).enabled,
                DOUBAO => false,
                10 => true,
                12 => !self.value("endpoint", "").is_empty(),
                MAGPIE => self.gateway(key).configured(),
                _ => !key.trim().is_empty(),
            }
    }
    pub fn translate(
        &self,
        key: &str,
        req: &TranslationRequest,
        delta: impl FnMut(&str),
        cancel: &dyn Fn() -> bool,
    ) -> Result<TranslationResult, ProviderError> {
        if !self.enabled() {
            return Err(ProviderError::Upstream("此 AI 账户已停用".into()));
        }
        if let Some(cli) = self.cli() {
            return cli.translate(self.base, req, delta, cancel);
        }
        if self.base != 10 && !matches!(self.base, 12 | MAGPIE) && key.trim().is_empty() {
            return Err(ProviderError::Upstream(format!(
                "{} 未配置账户密钥",
                self.label
            )));
        }
        let value = |name| self.value(name, "");
        let model = value("model");
        let endpoint = value("endpoint");
        let provider = match self.base {
            2 => OpenAiCompatibleProvider::deepseek(key),
            3 => OpenAiCompatibleProvider::groq(key),
            4 => OpenAiCompatibleProvider::zhipu(key),
            5 => OpenAiCompatibleProvider::kimi(key),
            6 => OpenAiCompatibleProvider::openrouter(key),
            9 => {
                return GeminiProvider::new(key)
                    .with_model(self.value("model", easydict_gemini::DEFAULT_MODEL))
                    .translate_stream(req, delta);
            }
            10 => OpenAiCompatibleProvider::ollama()
                .with_endpoint(endpoint)
                .with_prompt_style(resolve_ollama_prompt_style(
                    value("promptStyle"),
                    value("customPrompt"),
                )),
            11 => OpenAiCompatibleProvider::orcarouter(key),
            12 => {
                if endpoint.is_empty() {
                    return Err(ProviderError::Upstream("请为自定义账户配置端点".into()));
                }
                OpenAiCompatibleProvider::new(
                    "custom-openai",
                    "Custom OpenAI",
                    endpoint,
                    key,
                    CUSTOM_OPENAI_DEFAULT_MODEL,
                )
                .with_optional_api_key()
                .with_api_format(ApiFormat::detect_from_endpoint(endpoint))
            }
            13 => {
                let endpoint = self.value("endpoint", OPENAI_DEFAULT_ENDPOINT);
                let format = ApiFormat::resolve(value("apiFormat"), endpoint);
                OpenAiCompatibleProvider::openai(key)
                    .with_endpoint(endpoint)
                    .with_api_format(format)
                    .with_temperature(
                        value("temperature")
                            .parse::<f64>()
                            .ok()
                            .filter(|v| v.is_finite())
                            .unwrap_or(0.3),
                    )
            }
            DOUBAO => OpenAiCompatibleProvider::doubao(key).with_endpoint(endpoint),
            MAGPIE => return self.gateway(key).translate(req, delta),
            _ => return Err(ProviderError::Upstream("尚未支持该账户类型".into())),
        };
        let provider = if model.is_empty() {
            provider
        } else {
            provider.with_model(model)
        };
        provider.translate_stream(req, delta)
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use serde_json::json;
    fn entry(id: &str, service: &str) -> serde_json::Value {
        json!({"ProfileId":id,"ServiceId":service,"Name":"Twin","ProviderType":"magpie","Configuration":{"model":"test"}})
    }
    #[test]
    #[ignore = "changes the process-wide registry, run in an isolated test process"]
    fn hot_reload_keeps_inflight_credentials_paired() {
        let mut f = SettingsFile::defaults(std::path::Path::new("fixture"));
        f.set_ai_profiles(vec![entry("a", "ai-profile:a")]);
        f.set_raw_string(
            "AiProfileSecret:a:apiKey",
            credentials::protect("first").unwrap(),
        );
        init(&f);
        let before = ProviderKeys::load(&f);
        let slot = engine_index_for_service("ai-profile:a").unwrap();
        f.set_ai_profiles(vec![entry("b", "ai-profile:b")]);
        f.set_raw_string(
            "AiProfileSecret:b:apiKey",
            credentials::protect("second").unwrap(),
        );
        init(&f);
        let after = ProviderKeys::load(&f);
        assert_eq!(engine_index_for_service("ai-profile:a"), None);
        assert_eq!(engine_index_for_service("ai-profile:b"), Some(slot));
        assert_eq!(engine_id(slot), "ai-profile:b");
        assert_eq!(before.registry.get(slot).unwrap().id(), "ai-profile:a");
        assert_eq!(before.get(slot), "first");
        assert_eq!(after.registry.get(slot).unwrap().id(), "ai-profile:b");
        assert_eq!(after.get(slot), "second");
        f.set_ai_profiles(vec![]);
        init(&f);
        assert!(!available(slot));
        assert_eq!(count(), ENGINE_COUNT);
    }
    #[test]
    fn distinct_profiles_do_not_share_identity_or_revision() {
        let first = entry("a", "magpie");
        let mut second = entry("b", "ai-profile:b");
        let mut disabled = entry("c", "ai-profile:c");
        disabled["IsEnabled"] = false.into();
        let r = Registry::parse(&[first.clone(), second.clone(), disabled]).unwrap();
        assert_eq!(r.by_id["magpie"], MAGPIE);
        assert_eq!(r.by_id["ai-profile:b"], ENGINE_COUNT);
        assert!(!r.by_id.contains_key("ai-profile:c"));
        let b = &r.by_slot[&ENGINE_COUNT];
        assert_ne!(r.by_slot[&MAGPIE].scope(), b.scope());
        assert_eq!(b.secret_field, "AiProfileSecret:b:apiKey");
        assert!(b.grammar(""));
        second["ConfigurationRevision"] = 1.into();
        let changed = Registry::parse(&[second]).unwrap();
        assert_ne!(b.scope(), changed.by_slot[&ENGINE_COUNT].scope());
        let mut inactive = first.clone();
        inactive["IsEnabled"] = false.into();
        let r = Registry::parse(&[inactive]).unwrap();
        assert!(!r.by_slot[&MAGPIE].grammar("key"));
        assert!(Registry::parse(&[first.clone(), first]).is_err());
        assert!(Registry::parse(&[entry("a", "ai-profile:b")]).is_err());
        assert!(Registry::parse(&[entry("a", "openai")]).is_err());
    }
    #[test]
    fn account_endpoint_and_key_policies() {
        let mut p = entry("a", "magpie");
        p["Configuration"]["endpoint"] = "https://example.invalid".into();
        let r = Registry::parse(&[p.clone()]).unwrap();
        let a = &r.by_slot[&MAGPIE];
        assert!(!a.grammar("authorized"));
        let request = TranslationRequest::new("hello", "en", "zh");
        assert!(
            a.translate("authorized", &request, |_| {}, &|| false)
                .unwrap_err()
                .to_string()
                .contains("HTTPS")
        );
        p["ServiceId"] = "ai-profile:a".into();
        p["ProviderType"] = "openai".into();
        let r = Registry::parse(&[p]).unwrap();
        assert!(
            r.by_slot[&ENGINE_COUNT]
                .translate("", &request, |_| {}, &|| false)
                .unwrap_err()
                .to_string()
                .contains("密钥")
        );
    }
}
