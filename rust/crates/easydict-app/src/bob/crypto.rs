//! Match the explicit-key operations used by WinUI's bundled CryptoJS shim.
use super::MAX;
use aes::cipher::{BlockDecryptMut, BlockEncryptMut, KeyIvInit, block_padding::Pkcs7};
use base64::{Engine, engine::general_purpose::STANDARD as B64};
use hmac::{Hmac, KeyInit, Mac};
use sha2::Digest;

pub(super) fn invoke(op: &str, input: &str, key: Option<&str>, iv: Option<&str>) -> Option<String> {
    let decode = |s: &str| {
        (s.len() <= MAX.div_ceil(3) * 4)
            .then(|| B64.decode(s).ok())
            .flatten()
    };
    if op == "latin1" {
        return Some(
            B64.encode(
                input
                    .chars()
                    .map(|c| u8::try_from(c as u32).unwrap_or(b'?'))
                    .collect::<Vec<_>>(),
            ),
        );
    }
    let data = decode(input)?;
    let key = match key {
        Some(s) => Some(decode(s)?),
        None => None,
    };
    macro_rules! digest {
        ($hash:ty) => {
            if let Some(key) = key {
                let mut mac = Hmac::<$hash>::new_from_slice(&key).ok()?;
                mac.update(&data);
                Some(B64.encode(mac.finalize().into_bytes()))
            } else {
                Some(B64.encode(<$hash>::digest(&data)))
            }
        };
    }
    match op {
        "unlatin1" => Some(data.into_iter().map(char::from).collect()),
        "md5" => digest!(md5::Md5),
        "sha1" => digest!(sha1::Sha1),
        "sha256" => digest!(sha2::Sha256),
        "sha512" => digest!(sha2::Sha512),
        "encrypt" | "decrypt" => {
            let key = key?;
            let iv = decode(iv?)?;
            macro_rules! transform {
                ($aes:ty) => {
                    if op == "encrypt" {
                        cbc::Encryptor::<$aes>::new_from_slices(&key, &iv)
                            .ok()?
                            .encrypt_padded_vec_mut::<Pkcs7>(&data)
                    } else {
                        cbc::Decryptor::<$aes>::new_from_slices(&key, &iv)
                            .ok()?
                            .decrypt_padded_vec_mut::<Pkcs7>(&data)
                            .ok()?
                    }
                };
            }
            Some(B64.encode(match key.len() {
                16 => transform!(aes::Aes128),
                24 => transform!(aes::Aes192),
                32 => transform!(aes::Aes256),
                _ => return None,
            }))
        }
        _ => None,
    }
}
