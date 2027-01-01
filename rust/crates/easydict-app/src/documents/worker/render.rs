//! Keep font loading, template analysis and PDF generation in a disposable
//! process. Only the parent chooses, stages and publishes destination files.
use super::{CONTROL, is_pdf, supervised};
use crate::worker_pipe::{receive, send};
use easydict_document::{
    export::{self, Mode, PdfOutput},
    pdf::Origin,
};
use serde::{Deserialize, Serialize};
use std::{
    io::{self, Read, Write},
    path::{Path, PathBuf},
    sync::atomic::AtomicBool,
};

pub const FLAG: &str = "--rust-pdf-render";

#[derive(Serialize, Deserialize)]
struct Request {
    mode: Mode,
    layout: Option<(PathBuf, Origin)>,
    source_len: u64,
    translated_len: u64,
}

#[derive(Serialize, Deserialize)]
enum Event {
    File(u64),
    Done(Vec<usize>),
    Error(String),
}

fn read_text(input: &mut impl Read, len: u64) -> io::Result<String> {
    let mut text = String::new();
    input.take(len).read_to_string(&mut text)?;
    if text.len() as u64 != len {
        return Err(io::Error::other("truncated document"));
    }
    Ok(text)
}

pub fn run() -> io::Result<()> {
    serve(io::stdin().lock(), io::stdout().lock())
}

fn serve(mut input: impl Read, mut output: impl Write) -> io::Result<()> {
    let request: Request = receive(&mut input, CONTROL)?;
    let source = read_text(&mut input, request.source_len)?;
    let translated = read_text(&mut input, request.translated_len)?;
    drop(input);
    let layout = request
        .layout
        .as_ref()
        .map(|(path, meta)| (path.as_path(), meta));
    let result = export::render_pdf(&source, &translated, request.mode, layout, |bytes| {
        send(&mut output, &Event::File(bytes.len() as u64), CONTROL)
            .and_then(|_| output.write_all(bytes))
            .and_then(|_| output.flush())
            .map_err(|e| e.to_string())
    });
    let event = match result {
        Ok(pages) => Event::Done(pages),
        Err(e) => Event::Error(e),
    };
    send(&mut output, &event, CONTROL)?;
    output.flush()
}

pub(in crate::documents) fn save(
    path: &Path,
    source: &str,
    translated: &str,
    mode: Mode,
    cancel: &AtomicBool,
    layout: Option<(&Path, &Origin)>,
    replace: bool,
) -> Result<(Option<PathBuf>, Vec<usize>), String> {
    if !is_pdf(path) {
        if !replace {
            return Err("批量导出仅支持 PDF".into());
        }
        return export::save_with_layout(path, source, translated, mode, cancel, layout);
    }
    let mut files = PdfOutput::new(path, mode, cancel, replace)?;
    let request = Request {
        mode,
        layout: layout.map(|(path, meta)| (path.to_owned(), meta.clone())),
        source_len: source.len() as u64,
        translated_len: translated.len() as u64,
    };
    let exchange = |mut input: &mut dyn Write,
                    mut output: &mut dyn Read,
                    progress: &dyn Fn()|
     -> Result<Vec<usize>, String> {
        send(&mut input, &request, CONTROL)
            .and_then(|_| input.write_all(source.as_bytes()))
            .and_then(|_| input.write_all(translated.as_bytes()))
            .and_then(|_| input.flush())
            .map_err(|e| format!("无法发送 PDF 内容：{e}"))?;
        loop {
            let event =
                receive(&mut output, CONTROL).map_err(|e| format!("PDF 渲染进程通信失败：{e}"))?;
            match event {
                Event::File(len) => {
                    progress();
                    files.push(&mut output, len)?;
                    progress();
                }
                Event::Done(pages) => return Ok(pages),
                Event::Error(e) => return Err(e),
            }
        }
    };
    let reflowed = dispatch(cancel, exchange)?;
    Ok((files.finish()?, reflowed))
}

fn dispatch<T>(
    cancel: &AtomicBool,
    exchange: impl FnOnce(&mut dyn Write, &mut dyn Read, &dyn Fn()) -> Result<T, String>,
) -> Result<T, String> {
    // Unit test executables enter libtest instead of main. Exercise the same
    // protocol over real pipes even when no packaged application is available.
    #[cfg(test)]
    if std::env::var_os("EASYDICT_TEST_BINARY").is_none() {
        let (input, mut tx) = io::pipe().map_err(|e| e.to_string())?;
        let (mut rx, output) = io::pipe().map_err(|e| e.to_string())?;
        let thread = std::thread::spawn(move || serve(input, output));
        let result = exchange(&mut tx, &mut rx, &|| {});
        drop((tx, rx));
        thread
            .join()
            .map_err(|_| "PDF 测试进程异常")?
            .map_err(|e| e.to_string())?;
        return result;
    }
    supervised(FLAG, "导出", cancel, |mut input, mut output, tx| {
        exchange(&mut input, &mut output, &|| {
            let _ = tx.try_send(());
        })
    })
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn truncated_text_is_never_rendered() {
        let request = Request {
            mode: Mode::Both,
            layout: None,
            source_len: 1,
            translated_len: 100,
        };
        let mut data = vec![];
        send(&mut data, &request, CONTROL).unwrap();
        data.extend_from_slice(b"ab");
        let mut output = vec![];
        assert!(serve(data.as_slice(), &mut output).is_err());
        assert!(output.is_empty());
    }
}
