//! AnkiConnect v6 transport. A timed-out addNote is never retried.
use super::Fields;
use reqwest::{Url, blocking::Client, redirect::Policy};
use serde_json::{Value, json};
use std::{io::Read, time::Duration};

pub(super) struct Anki {
    url: Url,
    client: Client,
}
type Result<T> = std::result::Result<T, &'static str>;
pub(super) fn endpoint(address: &str) -> Result<Url> {
    Url::parse(address.trim())
        .ok()
        .filter(|url| {
            matches!(url.scheme(), "http" | "https")
                && url.host().is_some()
                && url.username().is_empty()
                && url.password().is_none()
                && url.fragment().is_none()
                && url.port() != Some(0)
        })
        .ok_or("请填写不含账号和密码的 HTTP 或 HTTPS 地址")
}

impl Anki {
    pub fn new(address: &str) -> Result<Self> {
        let url = endpoint(address)?;
        let client = Client::builder()
            .no_proxy()
            .redirect(Policy::none())
            .timeout(Duration::from_secs(8))
            .build()
            .map_err(|_| "无法初始化 AnkiConnect")?;
        Ok(Self { url, client })
    }

    fn send(&self, action: &str, params: Value) -> Result<Value> {
        let response = self
            .client
            .post(self.url.clone())
            .json(&json!({"action":action,"params":params,"version":6}))
            .send()
            .map_err(|e| {
                if e.is_timeout() {
                    "AnkiConnect 请求超时"
                } else {
                    "无法连接，请确认 Anki 已运行且已安装 AnkiConnect 插件"
                }
            })?;
        if !response.status().is_success() {
            return Err("AnkiConnect 返回 HTTP 错误");
        }
        let mut bytes = Vec::new();
        response
            .take(2_097_153)
            .read_to_end(&mut bytes)
            .map_err(|_| "AnkiConnect 响应中断")?;
        if bytes.len() > 2_097_152 {
            return Err("AnkiConnect 响应过大");
        }
        let mut body: Value =
            serde_json::from_slice(&bytes).map_err(|_| "AnkiConnect 响应格式无效")?;
        if !matches!(body.get("error"), Some(Value::Null)) {
            return Err(
                if body["error"]
                    .as_str()
                    .is_some_and(|e| e.to_ascii_lowercase().contains("duplicate"))
                {
                    "Anki 已有重复笔记"
                } else {
                    "AnkiConnect 拒绝了请求，请检查插件权限、牌组和笔记类型"
                },
            );
        }
        if body["result"].is_null() {
            return Err("AnkiConnect 没有返回结果");
        }
        Ok(body["result"].take())
    }

    fn names(&self, action: &str, params: Value) -> Result<Vec<String>> {
        let names: Vec<String> =
            serde_json::from_value(self.send(action, params)?).map_err(|_| "Anki 列表格式无效")?;
        if names.is_empty() || names.iter().any(|s| s.trim().is_empty()) {
            return Err("没有可用的牌组、笔记类型或字段");
        }
        Ok(names)
    }
    pub fn catalog(&self) -> Result<(Vec<String>, Vec<String>)> {
        if self.send("version", json!({}))?.as_u64().unwrap_or(0) < 6 {
            return Err("需要 AnkiConnect 6 或更新版本");
        }
        Ok((
            self.names("deckNames", json!({}))?,
            self.names("modelNames", json!({}))?,
        ))
    }
    pub fn fields(&self, model: &str) -> Result<Vec<String>> {
        self.names("modelFieldNames", json!({"modelName":model}))
    }
    pub fn add(&self, deck: &str, model: &str, fields: &Fields) -> Result<u64> {
        if deck.trim().is_empty()
            || model.trim().is_empty()
            || fields.is_empty()
            || fields.keys().any(|k| k.trim().is_empty())
        {
            return Err("请先选择牌组、笔记类型和字段");
        }
        self.send(
            "addNote",
            json!({"note":{"deckName":deck,"modelName":model,"fields":fields,
            "tags":[],"options":{"allowDuplicate":false}}}),
        )?
        .as_u64()
        .filter(|&n| n > 0)
        .ok_or("Anki 没有返回有效的笔记编号")
    }
}
