//! Unicode shell dialogs. Keep the caller's working directory unchanged.
use std::{ffi::OsString, os::windows::ffi::OsStringExt, path::PathBuf};
use windows_sys::Win32::UI::Controls::Dialogs::*;

const DOCUMENTS: &str = "文档 (*.txt;*.md;*.markdown;*.pdf)\0*.txt;*.md;*.markdown;*.pdf\0\0";

pub fn choose_documents(owner: isize) -> Result<Vec<PathBuf>, String> {
    dialog(owner, false, DOCUMENTS, true)
}

pub fn choose_folder(owner: isize) -> Result<Option<PathBuf>, String> {
    use windows::Win32::System::Com::CoTaskMemFree;
    use windows_sys::Win32::UI::Shell::*;
    let mut display = [0u16; 260];
    let info = BROWSEINFOW {
        hwndOwner: owner as _,
        pszDisplayName: display.as_mut_ptr(),
        lpszTitle: windows_sys::w!("选择 PDF 输出文件夹"),
        ulFlags: BIF_RETURNONLYFSDIRS | BIF_NEWDIALOGSTYLE,
        ..unsafe { std::mem::zeroed() }
    };
    let item = unsafe { SHBrowseForFolderW(&info) };
    if item.is_null() {
        return Ok(None);
    }
    let mut path = [0u16; 260];
    let ok = unsafe { SHGetPathFromIDListW(item, path.as_mut_ptr()) };
    unsafe { CoTaskMemFree(Some(item.cast())) };
    if ok == 0 {
        return Err("无法读取文件夹路径，请手动填写".into());
    }
    Ok(parse_selection(&path).into_iter().next())
}

pub fn choose_document(owner: isize, save: bool) -> Result<Option<PathBuf>, String> {
    let filter = if save {
        "纯文本 (*.txt)\0*.txt\0Markdown (*.md)\0*.md\0双语 HTML (*.html)\0*.html\0PDF 文档 (*.pdf)\0*.pdf\0\0"
    } else {
        DOCUMENTS
    };
    choose(owner, save, filter)
}
pub fn choose_bob_plugin(owner: isize) -> Result<Option<PathBuf>, String> {
    choose(owner, false, "Bob 翻译插件 (*.bobplugin)\0*.bobplugin\0\0")
}
pub fn choose_dictionary(owner: isize) -> Result<Option<PathBuf>, String> {
    choose(owner, false, "MDict 词典 (*.mdx)\0*.mdx\0\0")
}
pub fn choose_resource(owner: isize) -> Result<Option<PathBuf>, String> {
    choose(owner, false, "MDict 资源包 (*.mdd)\0*.mdd\0\0")
}
fn choose(owner: isize, save: bool, filter: &str) -> Result<Option<PathBuf>, String> {
    Ok(dialog(owner, save, filter, false)?.into_iter().next())
}
fn dialog(owner: isize, save: bool, filter: &str, multi: bool) -> Result<Vec<PathBuf>, String> {
    let filter = filter.encode_utf16().collect::<Vec<_>>();
    let mut buffer = vec![0u16; if multi { 1 << 20 } else { 32768 }];
    let mut options = OPENFILENAMEW {
        lStructSize: std::mem::size_of::<OPENFILENAMEW>() as u32,
        hwndOwner: owner as _,
        lpstrFile: buffer.as_mut_ptr(),
        nMaxFile: buffer.len() as u32,
        nFilterIndex: 1,
        lpstrFilter: filter.as_ptr(),
        lpstrDefExt: if save {
            windows_sys::w!("txt")
        } else {
            std::ptr::null()
        },
        Flags: OFN_EXPLORER
            | if multi { OFN_ALLOWMULTISELECT } else { 0 }
            | OFN_PATHMUSTEXIST
            | OFN_NOCHANGEDIR
            | OFN_HIDEREADONLY
            | if save {
                OFN_OVERWRITEPROMPT
            } else {
                OFN_FILEMUSTEXIST
            },
        ..unsafe { std::mem::zeroed() }
    };
    let ok = unsafe {
        if save {
            GetSaveFileNameW(&mut options)
        } else {
            GetOpenFileNameW(&mut options)
        }
    };
    if ok == 0 {
        let error = unsafe { CommDlgExtendedError() };
        return if error == 0 {
            Ok(vec![])
        } else {
            Err(format!("文件对话框错误 {error}"))
        };
    }
    Ok(parse_selection(&buffer))
}

fn parse_selection(buffer: &[u16]) -> Vec<PathBuf> {
    let mut parts = buffer
        .split(|&c| c == 0)
        .take_while(|v| !v.is_empty())
        .map(|v| PathBuf::from(OsString::from_wide(v)))
        .peekable();
    let Some(first) = parts.next() else {
        return vec![];
    };
    if parts.peek().is_none() {
        return vec![first];
    }
    parts.map(|name| first.join(name)).collect()
}

#[test]
fn explorer_returns_full_path_or_directory_then_names() {
    let parse = |s: &str| parse_selection(&s.encode_utf16().collect::<Vec<_>>());
    assert_eq!(
        parse("C:\\文 档\\a.pdf\0\0"),
        [PathBuf::from(r"C:\文 档\a.pdf")]
    );
    assert_eq!(
        parse("C:\\文 档\0a.pdf\0测试 b.md\0\0"),
        [
            PathBuf::from(r"C:\文 档\a.pdf"),
            PathBuf::from(r"C:\文 档\测试 b.md")
        ]
    );
}
