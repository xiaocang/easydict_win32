//! Fast path for the 32-bit DIBs supplied by Windows Snipping Tool.
//! Leave palettes, custom masks and other pixel formats to GDI.
use super::Capture;
use windows_sys::Win32::System::{
    DataExchange::GetClipboardData,
    Memory::{GlobalLock, GlobalSize, GlobalUnlock},
};

const CF_DIB: u32 = 8;

// Caller holds the clipboard open and has checked the owner and sequence.
pub(super) unsafe fn clipboard() -> Option<Capture> {
    unsafe {
        let handle = GetClipboardData(CF_DIB);
        if handle.is_null() {
            return None;
        }
        let size = GlobalSize(handle);
        if !(40..=16_777_216 * 4 + 4096).contains(&size) {
            return None;
        }
        let ptr = GlobalLock(handle);
        if ptr.is_null() {
            return None;
        }
        let image = decode(std::slice::from_raw_parts(ptr.cast::<u8>(), size));
        GlobalUnlock(handle);
        image
    }
}

fn decode(data: &[u8]) -> Option<Capture> {
    let header = data.get(..40)?;
    let field = |index: usize| u32::from_le_bytes(header[index..index + 4].try_into().unwrap());
    let width = field(4);
    let signed = field(8) as i32;
    let height = signed.unsigned_abs();
    if field(0) != 40
        || field(12) != 0x00200001
        || field(32) != 0
        || !(1..=8192).contains(&width)
        || !(1..=8192).contains(&height)
        || width * height > 16_777_216
    {
        return None;
    }
    let offset = match field(16) {
        0 => 40,
        3 if data.get(40..52)? == [0, 0, 255, 0, 0, 255, 0, 0, 255, 0, 0, 0] => 52,
        _ => return None,
    };
    let stride = width as usize * 4;
    let size = stride * height as usize;
    let pixels = data.get(offset..offset + size)?;
    let mut bgra = Vec::with_capacity(size);
    // DIB scanlines are DWORD-aligned. A negative height means top-down.
    for y in 0..height as usize {
        let src = if signed < 0 {
            y
        } else {
            height as usize - 1 - y
        } * stride;
        bgra.extend_from_slice(&pixels[src..src + stride]);
    }
    Some(Capture {
        width,
        height,
        bgra,
    })
}
#[cfg(test)]
mod tests {
    use super::*;
    fn fixture(w: u32, h: i32) -> Vec<u8> {
        let mut bytes = vec![0; 40];
        bytes[0..4].copy_from_slice(&40u32.to_le_bytes());
        bytes[4..8].copy_from_slice(&w.to_le_bytes());
        bytes[8..12].copy_from_slice(&h.to_le_bytes());
        bytes[12] = 1;
        bytes[14] = 32;
        bytes
    }
    #[test]
    #[ignore = "local release timing for DIB vs GDI copy, no clipboard access"]
    fn compare_native_bitmap_copy() {
        use std::time::Instant;
        use windows_sys::Win32::Graphics::Gdi::{CreateBitmap, DeleteObject};
        let mut d = fixture(1920, -1080);
        d.resize(40 + 1920 * 1080 * 4, 41);
        let bmp = unsafe { CreateBitmap(1920, 1080, 1, 32, d[40..].as_ptr().cast()) };
        assert!(!bmp.is_null());
        let run = |direct| {
            let start = Instant::now();
            let mut image = if direct {
                decode(&d).unwrap()
            } else {
                unsafe { super::super::copy_bitmap(bmp) }.unwrap()
            };
            let locked = start.elapsed();
            super::super::opaque(&mut image);
            (locked, start.elapsed(), image.bgra)
        };
        assert_eq!(run(true).2, run(false).2);
        let mut stats = [vec![], vec![]];
        for i in 0..15 {
            for j in 0..2 {
                let index = (i + j) % 2;
                let (locked, total, data) = run(index == 1);
                std::hint::black_box(data);
                stats[index].push((locked, total));
            }
        }
        unsafe {
            DeleteObject(bmp);
        }
        for (name, mut samples) in ["GDI", "DIB"].into_iter().zip(stats) {
            samples.sort_unstable();
            let locked = samples[7].0;
            samples.sort_unstable_by_key(|s| s.1);
            eprintln!(
                "{name} copy {locked:?}, including opacity {:?}",
                samples[7].1
            );
        }
    }
    #[test]
    fn orientation_and_standard_bitfields() {
        let mut d = fixture(1, 2);
        d.extend([1, 2, 3, 0, 4, 5, 6, 0]);
        assert_eq!(decode(&d).unwrap().bgra, [4, 5, 6, 0, 1, 2, 3, 0]);
        let mut d = fixture(1, -2);
        d[16] = 3;
        d.extend([
            0, 0, 255, 0, 0, 255, 0, 0, 255, 0, 0, 0, 1, 2, 3, 0, 4, 5, 6, 0,
        ]);
        assert_eq!(decode(&d).unwrap().bgra, [1, 2, 3, 0, 4, 5, 6, 0]);
        d[40] = 255;
        assert!(decode(&d).is_none());
    }
    #[test]
    fn malformed_or_unsupported_headers_fall_back() {
        for (w, h) in [(0, 1), (1, i32::MIN), (u32::MAX, -2), (8192, 8192), (2, 0)] {
            assert!(decode(&fixture(w, h)).is_none());
        }
        let mut d = fixture(1, 1);
        d.extend([1, 2, 3, 4]);
        for i in 0..d.len() {
            assert!(decode(&d[..i]).is_none())
        }
        for field in [0, 12, 14, 16, 32] {
            let mut invalid = d.clone();
            invalid[field] = 7;
            assert!(decode(&invalid).is_none());
        }
    }
}
