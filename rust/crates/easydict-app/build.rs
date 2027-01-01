//! Write numeric Win32 .res records for the MSVC linker (also works with
//! rust-lld in SDK-only builds without rc.exe or a .NET resource generator).
use std::{env, fs, path::PathBuf};

fn record(out: &mut Vec<u8>, kind: u16, id: u16, bytes: &[u8]) {
    out.extend(u32::try_from(bytes.len()).unwrap().to_le_bytes());
    out.extend(32u32.to_le_bytes());
    for word in [0xffff, kind, 0xffff, id] {
        out.extend(word.to_le_bytes());
    }
    // Neutral language, no version or characteristics.
    out.extend([0; 16]);
    out.extend(bytes);
    out.resize(out.len().next_multiple_of(4), 0);
}

fn icons(out: &mut Vec<u8>, ico: &[u8]) {
    assert_eq!(&ico[..4], &[0, 0, 1, 0]);
    let count = u16::from_le_bytes(ico[4..6].try_into().unwrap());
    assert!(count > 0);
    let mut group = ico[..6].to_vec();
    for id in 1..=count {
        let pos = 6 + usize::from(id - 1) * 16;
        let entry = &ico[pos..pos + 16];
        let length = u32::from_le_bytes(entry[8..12].try_into().unwrap()) as usize;
        let offset = u32::from_le_bytes(entry[12..].try_into().unwrap()) as usize;
        record(out, 3, id, &ico[offset..offset + length]); // RT_ICON
        // RT_GROUP_ICON entries replace the file offset with a resource ID.
        group.extend(&entry[..12]);
        group.extend(id.to_le_bytes());
    }
    record(out, 14, 1, &group);
}

fn main() {
    if env::var("CARGO_CFG_TARGET_OS").as_deref() != Ok("windows")
        || env::var("CARGO_CFG_TARGET_ENV").as_deref() != Ok("msvc")
    {
        return;
    }
    let icon = "../../../dotnet/src/Easydict.WinUI/Assets/Branding/Unplated/AppIcon.ico";
    println!("cargo:rerun-if-changed={icon}");
    println!("cargo:rerun-if-changed=app.manifest");
    let mut res = Vec::new();
    record(&mut res, 0, 0, &[]); // required null resource
    icons(&mut res, &fs::read(icon).unwrap());
    record(&mut res, 24, 1, &fs::read("app.manifest").unwrap());
    let path = PathBuf::from(env::var_os("OUT_DIR").unwrap()).join("easydict.res");
    fs::write(&path, res).unwrap();
    println!("cargo:rustc-link-arg-bin=easydict-rust={}", path.display());
}
