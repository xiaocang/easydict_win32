//! Prepare Windows OCR bitmaps without a full-frame DataWriter or resize buffer.
use super::Region;
use windows::{
    Graphics::Imaging::{
        BitmapAlphaMode, BitmapBufferAccessMode, BitmapPixelFormat, BitmapPlaneDescription,
        SoftwareBitmap,
    },
    Win32::{Foundation::E_INVALIDARG, System::WinRT::IMemoryBufferByteAccess},
    core::{Interface, Result},
};

fn bounds(plane: BitmapPlaneDescription, r: Region, capacity: usize) -> Option<(usize, usize)> {
    if r.w <= 0 || r.h <= 0 || plane.Width != r.w || plane.Height != r.h {
        return None;
    }
    let start = usize::try_from(plane.StartIndex).ok()?;
    let stride = usize::try_from(plane.Stride).ok()?;
    let width = (r.w as usize).checked_mul(4)?;
    let end = start
        .checked_add(stride.checked_mul(r.h as usize - 1)?)?
        .checked_add(width)?;
    (stride >= width && end <= capacity && end <= isize::MAX as usize).then_some((start, stride))
}

// Keep the COM buffer, reference and byte-access interface alive until the
// last row is copied and release them before handing the bitmap to WinRT.
fn locked<T>(
    bitmap: &SoftwareBitmap,
    r: Region,
    mode: BitmapBufferAccessMode,
    apply: impl FnOnce(*mut u8, usize) -> Result<T>,
) -> Result<T> {
    if bitmap.BitmapPixelFormat()? != BitmapPixelFormat::Bgra8 {
        return Err(E_INVALIDARG.into());
    }
    let buffer = bitmap.LockBuffer(mode)?;
    let result = {
        let reference = buffer.CreateReference()?;
        let access = reference.cast::<IMemoryBufferByteAccess>()?;
        let mut ptr = std::ptr::null_mut();
        let mut capacity = 0;
        // SAFETY: Both out parameters are valid. The reference owns the returned memory.
        unsafe { access.GetBuffer(&mut ptr, &mut capacity)? };
        let (start, stride) = bounds(buffer.GetPlaneDescription(0)?, r, capacity as usize)
            .filter(|_| !ptr.is_null())
            .ok_or(E_INVALIDARG)?;
        // SAFETY: start was checked against the capacity and the final row.
        apply(unsafe { ptr.add(start) }, stride)
    };
    buffer.Close()?;
    result
}

fn render(r: Region, fill: impl FnOnce(&mut dyn FnMut(usize, &[u8]))) -> Result<SoftwareBitmap> {
    let bitmap = SoftwareBitmap::CreateWithAlpha(
        BitmapPixelFormat::Bgra8,
        r.w,
        r.h,
        BitmapAlphaMode::Ignore,
    )?;
    locked(&bitmap, r, BitmapBufferAccessMode::Write, |ptr, stride| {
        fill(&mut |y, row| {
            assert!(y < r.h as usize && row.len() == r.w as usize * 4);
            // SAFETY: bounds checked the final row including its payload.
            // The source is a separate capture or scratch row, never this bitmap.
            unsafe { std::ptr::copy_nonoverlapping(row.as_ptr(), ptr.add(y * stride), row.len()) };
        });
        Ok(())
    })?;
    Ok(bitmap)
}

// Read only the initialized pixels, never the decoder's row padding.
pub(super) fn enlarged(
    bitmap: &SoftwareBitmap,
    src: Region,
    dst: Region,
) -> Result<SoftwareBitmap> {
    locked(bitmap, src, BitmapBufferAccessMode::Read, |ptr, stride| {
        render(dst, |put| {
            let read = |y: usize| {
                assert!(y < src.h as usize);
                // SAFETY: the decoded BGRA pixels are initialized, read-locked,
                // and bounds checked. The row never escapes this callback.
                unsafe { std::slice::from_raw_parts(ptr.add(y * stride), src.w as usize * 4) }
            };
            resample(src, dst, read, put)
        })
    })
}

pub(super) fn prepare(bytes: &[u8], src: Region, dst: Region) -> Result<SoftwareBitmap> {
    if src.w <= 0
        || src.h <= 0
        || (src.w as usize)
            .checked_mul(src.h as usize)
            .and_then(|n| n.checked_mul(4))
            != Some(bytes.len())
    {
        return Err(E_INVALIDARG.into());
    }
    prepare_rows(bytes, src.w as usize * 4, src, dst)
}

// A trimmed screenshot still has the stride of the original desktop selection.
pub(super) fn prepare_rows(
    bytes: &[u8],
    stride: usize,
    src: Region,
    dst: Region,
) -> Result<SoftwareBitmap> {
    let read = |y: usize| &bytes[y * stride..y * stride + src.w as usize * 4];
    render(dst, |put| {
        if src.w == dst.w && src.h == dst.h {
            for y in 0..src.h as usize {
                put(y, read(y))
            }
        } else {
            resample(src, dst, read, put);
        }
    })
}

fn samples(from: i32, to: i32) -> impl Iterator<Item = (usize, usize, f64)> {
    let ratio = from as f64 / to as f64;
    (0..to).map(move |i| {
        let pos = ((i as f64 + 0.5) * ratio - 0.5).clamp(0., (from - 1) as f64);
        let a = pos as usize;
        (a, (a + 1).min(from as usize - 1), pos.fract())
    })
}

// Two adjacent source rows suffice for bilinear interpolation. Keep the
// horizontal blends unrounded so pixel centres and ties match WinUI.
fn resample<'a>(
    src: Region,
    dst: Region,
    read: impl Fn(usize) -> &'a [u8],
    put: &mut dyn FnMut(usize, &[u8]),
) {
    let xs: Vec<_> = samples(src.w, dst.w).collect();
    let width = dst.w as usize * 4;
    let mut rows = [vec![0.; width], vec![0.; width]];
    let mut cached = [usize::MAX; 2];
    let mut output = vec![0u8; width];
    for (y, (a, b, t)) in samples(src.h, dst.h).enumerate() {
        for index in [a, b] {
            let slot = index % 2;
            if cached[slot] == index {
                continue;
            }
            let source = read(index);
            for (pixel, &(l, r, f)) in rows[slot].chunks_exact_mut(4).zip(&xs) {
                let left = &source[l * 4..l * 4 + 4];
                let right = &source[r * 4..r * 4 + 4];
                for c in 0..4 {
                    pixel[c] = left[c] as f64 * (1. - f) + right[c] as f64 * f;
                }
            }
            cached[slot] = index;
        }
        for ((v, top), bottom) in output.iter_mut().zip(&rows[a % 2]).zip(&rows[b % 2]) {
            *v = channel(top * (1. - t) + bottom * t);
        }
        put(y, &output);
    }
}

// For a convex blend of byte values the rounded result fits in 8 bits.
// At 2^52 adjacent f64s are one unit apart. Adding this bias rounds the
// mantissa to nearest-even and leaves the result in its low byte.
fn channel(value: f64) -> u8 {
    const BIAS: f64 = (1u64 << 52) as f64;
    (BIAS + value).to_bits() as u8
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::ocr::{Runtime, upscale};
    use windows::Storage::Streams::{Buffer, DataReader};

    fn size(w: i32, h: i32) -> Region {
        Region { x: 0, y: 0, w, h }
    }
    fn pixels(r: Region) -> Vec<u8> {
        let mut seed = 13_u32;
        (0..r.w * r.h * 4)
            .map(|_| {
                seed = seed.wrapping_mul(1664525).wrapping_add(1013904223);
                (seed >> 24) as u8
            })
            .collect()
    }
    #[test]
    fn channel_rounds_even_at_every_boundary() {
        for k in 0..255 {
            let mid = k as f64 + 0.5;
            for x in [mid.next_down(), mid, mid.next_up()] {
                assert_eq!(channel(x), x.round_ties_even() as u8);
            }
        }
        assert_eq!(channel(255.), 255);
    }
    #[test]
    fn validate_plane_before_writing() {
        let p = BitmapPlaneDescription {
            StartIndex: 3,
            Width: 3,
            Height: 2,
            Stride: 16,
        };
        let r = size(3, 2);
        assert_eq!(bounds(p, r, 31), Some((3, 16)));
        assert_eq!(bounds(p, r, 30), None);
        assert_eq!(bounds(p, size(4, 2), 100), None);
        for stride in [-1, 0, 11] {
            assert!(
                bounds(
                    BitmapPlaneDescription {
                        Stride: stride,
                        ..p
                    },
                    r,
                    100
                )
                .is_none()
            )
        }
        assert!(
            bounds(
                BitmapPlaneDescription {
                    StartIndex: -1,
                    ..p
                },
                r,
                100
            )
            .is_none()
        );
        assert!(prepare(&[0; 23], r, r).is_err());
    }
    #[test]
    fn cached_rows_match_scalar_bgra() {
        for (w, h) in [
            (1, 1),
            (1, 13),
            (7, 1),
            (2, 3),
            (13, 17),
            (49, 39),
            (173, 88),
        ] {
            let src = size(w, h);
            let data = pixels(src);
            for dst in [
                size((w / 2).max(1), (h / 2).max(1)),
                size(w + 1, h + 1),
                size(w * 2, h * 2),
                size(w * 4, h * 4),
                size(w * 3 + 1, h * 2 + 1),
            ] {
                let mut output = Vec::new();
                let stride = w as usize * 4;
                resample(
                    src,
                    dst,
                    |y| &data[y * stride..(y + 1) * stride],
                    &mut |_, row| output.extend_from_slice(row),
                );
                assert_eq!(output, upscale(&data, src, dst));
            }
        }
    }
    #[test]
    #[ignore = "requires Windows Runtime imaging"]
    fn winrt_readback_preserves_every_channel() {
        let _runtime = Runtime::start().unwrap();
        let src = size(37, 19);
        let data = pixels(src);
        for dst in [src, size(99, 50)] {
            let bitmap = prepare(&data, src, dst).unwrap();
            let buffer = Buffer::Create((dst.w * dst.h * 4) as u32).unwrap();
            bitmap.CopyToBuffer(&buffer).unwrap();
            let mut out = vec![0; (dst.w * dst.h * 4) as usize];
            DataReader::FromBuffer(&buffer)
                .unwrap()
                .ReadBytes(&mut out)
                .unwrap();
            assert_eq!(out, upscale(&data, src, dst));
            let decoded = prepare(&data, src, src).unwrap();
            let scaled = enlarged(&decoded, src, dst).unwrap();
            scaled.CopyToBuffer(&buffer).unwrap();
            let mut other = vec![0; out.len()];
            DataReader::FromBuffer(&buffer)
                .unwrap()
                .ReadBytes(&mut other)
                .unwrap();
            assert_eq!(other, out);
        }
    }
    #[test]
    #[cfg(not(debug_assertions))]
    #[ignore = "release timing only, requires Windows Runtime imaging"]
    fn benchmark_bitmap_preparation() {
        use std::{hint::black_box, time::Instant};
        let _runtime = Runtime::start().unwrap();
        for (src, dst) in [
            (size(480, 120), size(960, 240)),
            (size(1280, 720), size(1280, 720)),
            (size(1280, 720), size(2560, 1440)),
        ] {
            let data = pixels(src);
            let mut times = [vec![], vec![]];
            for i in 0..12 {
                for index in [i % 2, 1 - i % 2] {
                    let start = Instant::now();
                    if index == 0 {
                        let expanded;
                        let input = if src == dst {
                            &data
                        } else {
                            expanded = upscale(&data, src, dst);
                            &expanded
                        };
                        let writer = windows::Storage::Streams::DataWriter::new().unwrap();
                        writer.WriteBytes(input).unwrap();
                        black_box(
                            SoftwareBitmap::CreateCopyFromBuffer(
                                &writer.DetachBuffer().unwrap(),
                                BitmapPixelFormat::Bgra8,
                                dst.w,
                                dst.h,
                            )
                            .unwrap(),
                        );
                    } else {
                        black_box(prepare(&data, src, dst).unwrap());
                    }
                    if i > 0 {
                        times[index].push(start.elapsed())
                    }
                }
            }
            for t in &mut times {
                t.sort_unstable()
            }
            println!(
                "{}x{} to {}x{} median old {:?} direct {:?}",
                src.w, src.h, dst.w, dst.h, times[0][5], times[1][5]
            );
        }
    }
}
