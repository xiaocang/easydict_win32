//! Private, length-prefixed control frames shared by native workers.
use serde::Serialize;
use std::{
    io::{self, Read, Write},
    os::windows::process::CommandExt,
    process::{Child, Command, Stdio},
};
pub fn send(out: &mut impl Write, value: &impl Serialize, limit: usize) -> io::Result<()> {
    let bytes = serde_json::to_vec(value)?;
    if bytes.len() > limit {
        return Err(io::Error::other("oversized worker frame"));
    }
    out.write_all(&(bytes.len() as u32).to_le_bytes())?;
    out.write_all(&bytes)
}
pub fn receive<T: serde::de::DeserializeOwned>(
    input: &mut impl Read,
    limit: usize,
) -> io::Result<T> {
    let mut len = [0; 4];
    input.read_exact(&mut len)?;
    let len = u32::from_le_bytes(len) as usize;
    if len == 0 || len > limit {
        return Err(io::Error::other("invalid worker frame"));
    }
    let mut bytes = vec![0; len];
    input.read_exact(&mut bytes)?;
    Ok(serde_json::from_slice(&bytes)?)
}

pub struct Worker(pub Child);
impl Drop for Worker {
    fn drop(&mut self) {
        let _ = self.0.kill();
        let _ = self.0.wait();
    }
}
impl Worker {
    pub fn spawn(flag: &str) -> io::Result<Self> {
        let exe = std::env::current_exe()?;
        #[cfg(test)]
        let exe = std::env::var_os("EASYDICT_TEST_BINARY")
            .map(std::path::PathBuf::from)
            .unwrap_or(exe);
        let mut command = Command::new(exe);
        // Provider requests run in the parent. Do not propagate credentials
        // or service URLs supplied through the environment to local workers.
        for name in [
            "GEMINI_API_KEY",
            "DEEPSEEK_API_KEY",
            "GROQ_API_KEY",
            "ZHIPU_API_KEY",
            "KIMI_API_KEY",
            "OPENROUTER_API_KEY",
            "ORCAROUTER_API_KEY",
            "GITHUB_MODELS_TOKEN",
            "DOUBAO_API_KEY",
            "ARK_API_KEY",
            "DEEPL_API_KEY",
            "OPENAI_API_BASE",
            "EASYDICT_LONGDOC_CUSTOM_PROMPT",
            "OPENAI_API_KEY",
            "CUSTOM_OPENAI_API_KEY",
            "OPENAI_ENDPOINT",
            "OPENAI_BASE_URL",
            "CUSTOM_OPENAI_ENDPOINT",
            "CUSTOM_OPENAI_BASE_URL",
            "CUSTOM_OPENAI_API_BASE",
            "OLLAMA_ENDPOINT",
            "OLLAMA_BASE_URL",
            "OLLAMA_HOST",
        ] {
            command.env_remove(name);
        }
        command
            .arg(flag)
            .creation_flags(0x08000000) // CREATE_NO_WINDOW
            .stdin(Stdio::piped())
            .stdout(Stdio::piped())
            .stderr(Stdio::null())
            .spawn()
            .map(Self)
    }
}
