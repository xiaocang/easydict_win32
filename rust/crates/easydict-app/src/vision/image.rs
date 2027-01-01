//! Encode API screenshots directly into the string owned by the request.
//! A single scanline replaces the full-frame BGRA to RGBA conversion.
use super::{Protocol, ocr};
use base64::{engine::general_purpose::STANDARD, write::EncoderStringWriter};
use std::io::Write;

const DATA_URL: &str = "data:image/png;base64,";
const FAILED: &str = "截图编码失败";

pub(super) fn encode(
    image: ocr::Capture,
    protocol: Protocol,
    cancelled: impl Fn() -> bool,
) -> Result<String, String> {
    encode_png(image, protocol != Protocol::Ollama, cancelled)
}

pub(crate) fn encode_png(
    image: ocr::Capture,
    data_url: bool,
    cancelled: impl Fn() -> bool,
) -> Result<String, String> {
    let ocr::Capture {
        width,
        height,
        bgra,
    } = image;
    if !(1..=8192).contains(&width)
        || !(1..=8192).contains(&height)
        || width * height > 16_777_216
        || bgra.len() != (width * height * 4) as usize
    {
        return Err("截图尺寸或数据无效".into());
    }
    // Only use grayscale if every source pixel has identical channels.
    // Stop scanning at the first colored pixel (including subpixel text).
    let stride = width as usize * 4;
    let mut gray = true;
    for src in bgra.chunks_exact(stride) {
        if cancelled() {
            return Err("已取消识别".into());
        }
        if src.chunks_exact(4).any(|p| p[0] != p[1] || p[1] != p[2]) {
            gray = false;
            break;
        }
    }
    let prefix = if !data_url { "" } else { DATA_URL };
    let mut encoded = EncoderStringWriter::from_consumer(prefix.to_owned(), &STANDARD);
    let mut encoder = png::Encoder::new(&mut encoded, width, height);
    encoder.set_color(if gray {
        png::ColorType::Grayscale
    } else {
        png::ColorType::Rgb
    });
    encoder.set_depth(png::BitDepth::Eight);
    encoder.set_compression(png::Compression::Fast);
    let mut writer = encoder.write_header().map_err(|_| FAILED)?;
    let mut stream = writer
        .stream_writer_with_size(64 * 1024)
        .map_err(|_| FAILED)?;
    let mut row = vec![0; width as usize * if gray { 1 } else { 3 }];
    let mut previous: Option<&[u8]> = None;
    for src in bgra.chunks_exact(stride) {
        if cancelled() {
            return Err("已取消识别".into());
        }
        // Flat backgrounds and repeated text scanlines need no conversion
        // or adaptive filter search. Up encodes an identical row as zeros.
        if previous == Some(src) {
            stream.set_filter(png::Filter::Up);
            stream.write_all(&row).map_err(|_| FAILED)?;
            continue;
        }
        previous = Some(src);
        stream.set_filter(png::Filter::Adaptive);
        // Windows screen captures may contain arbitrary alpha bytes. Like
        // BitmapAlphaMode.Ignore, preserve the observed RGB values exactly.
        if gray {
            for (pixel, out) in src.chunks_exact(4).zip(&mut row) {
                *out = pixel[0];
            }
        } else {
            for (pixel, out) in src.chunks_exact(4).zip(row.chunks_exact_mut(3)) {
                out.copy_from_slice(&[pixel[2], pixel[1], pixel[0]]);
            }
        }
        stream.write_all(&row).map_err(|_| FAILED)?;
    }
    stream.finish().map_err(|_| FAILED)?;
    writer.finish().map_err(|_| FAILED)?;
    Ok(encoded.into_inner())
}

#[cfg(test)]
mod tests {
    use super::*;
    use base64::Engine as _;
    fn capture(width: u32, height: u32, bgra: Vec<u8>) -> ocr::Capture {
        ocr::Capture {
            width,
            height,
            bgra,
        }
    }

    #[test]
    fn protocols_preserve_rgb_across_chunks_and_ignore_alpha() {
        let (w, h) = (319, 173);
        let mut seed = 12345u32;
        let pixels: Vec<u8> = (0..w * h * 4)
            .map(|_| {
                seed = seed.wrapping_mul(1664525).wrapping_add(1013904223);
                (seed >> 24) as u8
            })
            .collect();
        for protocol in [Protocol::Ollama, Protocol::Chat, Protocol::Responses] {
            let data = encode(capture(w, h, pixels.clone()), protocol, || false).unwrap();
            let raw = if protocol == Protocol::Ollama {
                &data
            } else {
                data.strip_prefix(DATA_URL).unwrap()
            };
            let bytes = STANDARD.decode(raw).unwrap();
            assert!(bytes.len() > 65536);
            let mut reader = png::Decoder::new(std::io::Cursor::new(bytes))
                .read_info()
                .unwrap();
            let mut rgb = vec![0; (w * h * 3) as usize];
            let info = reader.next_frame(&mut rgb).unwrap();
            assert_eq!(info.color_type, png::ColorType::Rgb);
            assert_eq!((info.width, info.height), (w, h));
            for (out, p) in rgb.chunks_exact(3).zip(pixels.chunks_exact(4)) {
                assert_eq!(out, [p[2], p[1], p[0]]);
            }
        }
    }
    #[test]
    fn grayscale_is_lossless_and_checks_the_last_pixel() {
        for last in [3, 4] {
            let data = encode(
                capture(
                    2,
                    2,
                    vec![
                        0, 0, 0, 0, 255, 255, 255, 1, 128, 128, 128, 255, 3, 3, last, 0,
                    ],
                ),
                Protocol::Ollama,
                || false,
            )
            .unwrap();
            let mut reader =
                png::Decoder::new(std::io::Cursor::new(STANDARD.decode(data).unwrap()))
                    .read_info()
                    .unwrap();
            let mut bytes = [0; 12];
            let info = reader.next_frame(&mut bytes).unwrap();
            if last == 3 {
                assert_eq!(info.color_type, png::ColorType::Grayscale);
                assert_eq!(bytes[..4], [0, 255, 128, 3]);
            } else {
                assert_eq!(info.color_type, png::ColorType::Rgb);
                assert_eq!(bytes, [0, 0, 0, 255, 255, 255, 128, 128, 128, 4, 3, 3]);
            }
        }
    }
    #[test]
    fn repeated_rows_survive_transitions_back_to_adaptive_filtering() {
        let mut bgra = Vec::new();
        let mut expected = Vec::new();
        for n in [1u8, 1, 1, 4, 3, 3, 2, 2, 2, 8] {
            for x in 0..13 {
                bgra.extend_from_slice(&[x, n, 42, 0]);
                expected.extend_from_slice(&[42, n, x]);
            }
        }
        let encoded = encode(capture(13, 10, bgra), Protocol::Ollama, || false).unwrap();
        let mut reader = png::Decoder::new(std::io::Cursor::new(STANDARD.decode(encoded).unwrap()))
            .read_info()
            .unwrap();
        let mut pixels = vec![0; expected.len()];
        reader.next_frame(&mut pixels).unwrap();
        assert_eq!(pixels, expected);
    }
    #[test]
    fn invalid_and_cancelled_frames_never_produce_an_upload() {
        for image in [
            capture(0, 1, vec![]),
            capture(u32::MAX, 2, vec![]),
            capture(1, 1, vec![0; 5]),
            capture(1, 1, vec![0; 3]),
        ] {
            assert!(encode(image, Protocol::Chat, || false).is_err());
        }
        let rows = std::cell::Cell::new(0);
        let result = encode(
            capture(2, 100, [1, 2, 3, 4].repeat(200)),
            Protocol::Chat,
            || {
                rows.set(rows.get() + 1);
                rows.get() == 5
            },
        );
        assert_eq!(result.unwrap_err(), "已取消识别");
        assert_eq!(rows.get(), 5);
    }

    #[test]
    #[ignore = "manual release-mode encoder comparison"]
    fn encoder_latency() {
        use std::time::Instant;
        fn previous(mut image: ocr::Capture) -> String {
            for p in image.bgra.chunks_exact_mut(4) {
                p.swap(0, 2);
            }
            let mut bytes = Vec::new();
            let mut encoder = png::Encoder::new(&mut bytes, image.width, image.height);
            encoder.set_color(png::ColorType::Rgba);
            encoder.set_depth(png::BitDepth::Eight);
            encoder.set_compression(png::Compression::Fast);
            let mut writer = encoder.write_header().unwrap();
            writer.write_image_data(&image.bgra).unwrap();
            writer.finish().unwrap();
            STANDARD.encode(bytes)
        }
        for (w, h, color) in [
            (600, 120, false),
            (1920, 1080, false),
            (3840, 2160, false),
            (1920, 1080, true),
            (3840, 2160, true),
        ] {
            let mut bgra = Vec::with_capacity((w * h * 4) as usize);
            for y in 0..h {
                for x in 0..w {
                    let shade = if y % 32 < 18 && x % 11 < 7 && (x / 11 + y / 32) % 9 != 0 {
                        (x * y % 95) as u8
                    } else {
                        245
                    };
                    bgra.extend_from_slice(&[
                        shade,
                        shade,
                        if color && shade < 245 {
                            shade + 45
                        } else {
                            shade
                        },
                        255,
                    ]);
                }
            }
            let mut old = vec![];
            let mut new = vec![];
            for i in 0..10 {
                for legacy in [i % 2 == 0, i % 2 != 0] {
                    let frame = capture(w, h, bgra.clone());
                    let now = Instant::now();
                    let encoded = if legacy {
                        previous(frame)
                    } else {
                        encode(frame, Protocol::Ollama, || false).unwrap()
                    };
                    let sample = (now.elapsed(), encoded.len());
                    if i > 0 {
                        if legacy {
                            old.push(sample)
                        } else {
                            new.push(sample)
                        }
                    }
                }
            }
            old.sort();
            new.sort();
            eprintln!(
                "{w}x{h} color={color}: old {:?}, streaming {:?}",
                old[4], new[4]
            );
        }
    }
}
