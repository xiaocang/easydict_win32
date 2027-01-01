//! Opt-in real-model timing. No desktop capture, network or downloaded assets.
use super::*;
use std::time::Instant;
use windows_sys::Win32::Graphics::Gdi::*;

fn fixture() -> Vec<u8> {
    unsafe {
        let dc = CreateCompatibleDC(std::ptr::null_mut());
        assert!(!dc.is_null());
        let mut info: BITMAPINFO = std::mem::zeroed();
        info.bmiHeader.biSize = std::mem::size_of::<BITMAPINFOHEADER>() as u32;
        info.bmiHeader.biWidth = 600;
        info.bmiHeader.biHeight = -120;
        info.bmiHeader.biPlanes = 1;
        info.bmiHeader.biBitCount = 32;
        let mut bits = std::ptr::null_mut();
        let bitmap = CreateDIBSection(
            dc,
            &info,
            DIB_RGB_COLORS,
            &mut bits,
            std::ptr::null_mut(),
            0,
        );
        assert!(!bitmap.is_null() && !bits.is_null());
        let old = SelectObject(dc, bitmap);
        PatBlt(dc, 0, 0, 600, 120, WHITENESS);
        let font = CreateFontW(
            54,
            0,
            0,
            0,
            400,
            0,
            0,
            0,
            0,
            0,
            0,
            0,
            0,
            windows_sys::w!("Arial"),
        );
        let prior = SelectObject(dc, font);
        assert_ne!(TextOutW(dc, 20, 20, windows_sys::w!("HELLO WORLD"), 11), 0);
        GdiFlush();
        let data = std::slice::from_raw_parts(bits.cast::<u8>(), 600 * 120 * 4).to_vec();
        SelectObject(dc, prior);
        SelectObject(dc, old);
        DeleteObject(font);
        DeleteObject(bitmap);
        DeleteDC(dc);
        data
    }
}

#[test]
#[ignore = "requires installed PP-OCRv6 Medium and ONNX Runtime"]
fn real_model_latency() {
    let data = fixture();
    let options = Options {
        root: models::root().unwrap(),
        model: models::IDS[2].into(),
        threads: 4,
        gpu: std::env::var_os("EASYDICT_BENCH_DML").is_some(),
    };
    let mut times = vec![];
    for _ in 0..12 {
        let start = Instant::now();
        let text = recognize(&options, &data, 600, 120, || false).unwrap();
        times.push(start.elapsed());
        assert_eq!(text.replace(' ', "").to_uppercase(), "HELLOWORLD");
    }
    let first = times.remove(0);
    times.sort();
    println!(
        "Medium 600x120 first {first:?}, warm median {:?} (11 runs)",
        times[5]
    );
}

#[test]
#[ignore = "release preprocessing microbenchmark"]
fn desktop_input_latency() {
    let data: Vec<_> = (0..1920 * 1080 * 4).map(|i| (i % 251) as u8).collect();
    let image = Image {
        bgra: &data,
        w: 1920,
        h: 1080,
    };
    let mut times = vec![];
    for _ in 0..21 {
        let start = Instant::now();
        let input = std::hint::black_box(&image).input(None);
        std::hint::black_box(&input.data);
        times.push(start.elapsed());
        assert_eq!(input.shape, [1, 3, 1088, 1920]);
    }
    times.sort();
    println!(
        "1920x1080 detector preprocessing median {:?} (21 runs)",
        times[10]
    );
}

#[test]
#[ignore = "release detector and CTC microbenchmark"]
fn postprocessing_latency() {
    let image = Image {
        bgra: &[],
        w: 1920,
        h: 1088,
    };
    let mut map = vec![0.; image.w * image.h];
    for y in 0..image.h {
        for x in 0..image.w {
            if y % 32 < 14 && x % 240 < 190 {
                map[y * image.w + x] = 0.95;
            }
        }
    }
    let chars = vec![String::from("A"); 18000];
    let mut data = vec![0.; 18001 * 80];
    for (i, row) in data.chunks_exact_mut(18001).enumerate() {
        row[(i * 7919 + 1) % 18001] = 1.;
    }
    let mut det = vec![];
    let mut rec = vec![];
    for _ in 0..21 {
        let mut copy = map.clone();
        let start = Instant::now();
        let boxes = image.boxes(&mut copy, &[1, 1, 1088, 1920]).unwrap();
        det.push(start.elapsed());
        assert_eq!(boxes.len(), 272);
        let start = Instant::now();
        let text = pixels::decode(std::hint::black_box(&data), &[1, 80, 18001], &chars).unwrap();
        rec.push(start.elapsed());
        assert_eq!(text.len(), 80);
    }
    det.sort();
    rec.sort();
    println!(
        "1920x1088 boxes {:?}, 80x18001 CTC {:?} (21 runs, median)",
        det[10], rec[10]
    );
}
