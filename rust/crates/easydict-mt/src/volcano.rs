//! Volcengine TranslateText. Sign the exact bytes sent over HTTP.
use super::{Error, Service};
use chrono::Utc;
use hmac::{Hmac, KeyInit, Mac};
use reqwest::{
    blocking::RequestBuilder,
    header::{AUTHORIZATION, CONTENT_TYPE, HOST, HeaderValue},
};
use serde_json::json;
use sha2::{Digest, Sha256};
use std::fmt::Write;

const HOST_NAME: &str = "translate.volcengineapi.com";
const QUERY: &str = "Action=TranslateText&Version=2020-06-01";
const SIGNED: &str = "content-type;host;x-date";

fn hex(bytes: &[u8]) -> String {
    let mut out = String::with_capacity(bytes.len() * 2);
    for b in bytes {
        write!(out, "{b:02x}").unwrap();
    }
    out
}

fn mac(key: &[u8], text: &str) -> [u8; 32] {
    let mut h = Hmac::<Sha256>::new_from_slice(key).expect("HMAC accepts variable-length keys");
    h.update(text.as_bytes());
    h.finalize().into_bytes().into()
}

fn authorization(id: &str, secret: &str, body: &[u8], date: &str) -> String {
    let day = &date[..8];
    let scope = format!("{day}/cn-north-1/translate/request");
    let hash = hex(&Sha256::digest(body));
    let canonical = format!(
        "POST\n/\n{QUERY}\ncontent-type:application/json\nhost:{HOST_NAME}\nx-date:{date}\n\n{SIGNED}\n{hash}"
    );
    let message = format!(
        "HMAC-SHA256\n{date}\n{scope}\n{}",
        hex(&Sha256::digest(canonical.as_bytes()))
    );
    let key = mac(secret.as_bytes(), day);
    let key = mac(&key, "cn-north-1");
    let key = mac(&key, "translate");
    let key = mac(&key, "request");
    let signature = hex(&mac(&key, &message));
    format!("HMAC-SHA256 Credential={id}/{scope}, SignedHeaders={SIGNED}, Signature={signature}")
}

pub(super) fn signed(
    post: RequestBuilder,
    id: &str,
    secret: &str,
    from: &str,
    to: &str,
    text: &str,
) -> Result<RequestBuilder, Error> {
    let id = id.trim();
    if id.is_empty()
        || !id
            .bytes()
            .all(|b| b.is_ascii_alphanumeric() || matches!(b, b'-' | b'_'))
    {
        return Err(Service::Volcano.error("请检查 Access Key ID"));
    }
    let mut payload = json!({"TargetLanguage":to,"TextList":[text]});
    if from != "auto" {
        payload["SourceLanguage"] = json!(from);
    }
    let body = payload.to_string();
    let date = Utc::now().format("%Y%m%dT%H%M%SZ").to_string();
    let mut auth = HeaderValue::from_str(&authorization(id, secret, body.as_bytes(), &date))
        .map_err(|_| Service::Volcano.error("密钥格式无效"))?;
    auth.set_sensitive(true);
    Ok(post
        .query(&[("Action", "TranslateText"), ("Version", "2020-06-01")])
        .header(CONTENT_TYPE, "application/json")
        .header(HOST, HOST_NAME)
        .header("X-Date", date)
        .header(AUTHORIZATION, auth)
        .body(body))
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn winui_fixture_matches_independent_hmac() {
        let body = br#"{"TargetLanguage":"zh","TextList":["Hello"]}"#;
        let auth = authorization("AKID12345", "SecretKey12345", body, "20240101T120000Z");
        assert_eq!(
            auth,
            "HMAC-SHA256 Credential=AKID12345/20240101/cn-north-1/translate/request, SignedHeaders=content-type;host;x-date, Signature=c2978c8ab175b4f4b1ea0caf6f81d721fd55ab42adcac34f378b56fd3564ba43"
        );
    }
    #[test]
    fn signed_body_and_headers_are_the_actual_request() {
        let post = reqwest::blocking::Client::new().post("https://translate.volcengineapi.com/");
        let req = signed(post, "testId", "test-secret", "en", "zh", "Hello\n\"hi\"")
            .unwrap()
            .build()
            .unwrap();
        assert_eq!(req.url().query(), Some(QUERY));
        let body = req.body().unwrap().as_bytes().unwrap();
        let date = req.headers()["x-date"].to_str().unwrap();
        assert_eq!(date.len(), 16);
        let auth = &req.headers()[AUTHORIZATION];
        assert!(auth.is_sensitive());
        assert_eq!(
            auth.to_str().unwrap(),
            authorization("testId", "test-secret", body, date)
        );
        assert_eq!(
            serde_json::from_slice::<serde_json::Value>(body).unwrap(),
            json!({"TargetLanguage":"zh","SourceLanguage":"en","TextList":["Hello\n\"hi\""]})
        );
    }
}
