//! Local, on-demand rendering for pages that lack a usable text layer.
use super::{Capture, Region, Runtime, bitmap, engine, recognize_pass, refine};
use std::{marker::PhantomData, path::Path, rc::Rc};
use windows::{
    Data::Pdf::{PdfDocument, PdfPageRenderOptions},
    Graphics::Imaging::{
        BitmapAlphaMode, BitmapDecoder, BitmapPixelFormat, BitmapTransform, ColorManagementMode,
        ExifOrientationMode,
    },
    Media::Ocr::OcrEngine,
    Storage::Streams::{IRandomAccessStream, InMemoryRandomAccessStream},
    Win32::System::{Com::STGM_READ, WinRT::CreateRandomAccessStreamOnFile},
    core::HSTRING,
};

pub struct PdfReader {
    document: PdfDocument,
    engine: Option<OcrEngine>,
    // Release WinRT objects before uninitializing the original worker apartment.
    _runtime: Runtime,
    _thread: PhantomData<Rc<()>>,
}

impl PdfReader {
    pub fn open(path: &Path, language: &str) -> Result<Self, String> {
        Self::load(path, Some(language))
    }

    /// PP-OCR works without the Windows OCR language packs.
    pub fn open_for_capture(path: &Path) -> Result<Self, String> {
        Self::load(path, None)
    }

    fn load(path: &Path, language: Option<&str>) -> Result<Self, String> {
        let runtime = Runtime::start()?;
        let engine = language.map(engine).transpose()?;
        let path = std::path::absolute(path).map_err(|e| e.to_string())?;
        let document = (|| -> windows::core::Result<_> {
            let file: IRandomAccessStream = unsafe {
                CreateRandomAccessStreamOnFile(&HSTRING::from(path.as_os_str()), STGM_READ.0)
            }?;
            PdfDocument::LoadFromStreamAsync(&file)?.join()
        })()
        .map_err(|e| e.to_string())?;
        Ok(Self {
            document,
            engine,
            _runtime: runtime,
            _thread: PhantomData,
        })
    }

    pub fn page_text(&self, number: u32) -> Result<String, String> {
        let index = number.checked_sub(1).ok_or("页码从 1 开始")?;
        let engine = self.engine.as_ref().ok_or("请先选择 Windows OCR 语言")?;
        (|| -> windows::core::Result<_> {
            let max = OcrEngine::MaxImageDimension()?;
            let decoder = self.render(index, max)?;
            let bitmap = decoder
                .GetSoftwareBitmapConvertedAsync(BitmapPixelFormat::Bgra8, BitmapAlphaMode::Ignore)?
                .join()?;
            let region = Region {
                x: 0,
                y: 0,
                w: bitmap.PixelWidth()?,
                h: bitmap.PixelHeight()?,
            };
            let first = recognize_pass(engine, &bitmap)?;
            Ok(refine(engine, region, max as i32, first, |larger| {
                bitmap::enlarged(&bitmap, region, larger)
            }))
        })()
        .map_err(|e| e.to_string())
    }

    pub fn page_capture(&self, number: u32) -> Result<Capture, String> {
        self.capture_at(number, 3200)
    }

    /// Native text pages only need the detector's 1024px input, not OCR resolution.
    pub fn layout_capture(&self, number: u32) -> Result<Capture, String> {
        self.capture_at(number, 1024)
    }

    fn capture_at(&self, number: u32, limit: u32) -> Result<Capture, String> {
        let index = number.checked_sub(1).ok_or("页码从 1 开始")?;
        (|| -> windows::core::Result<_> {
            let decoder = self.render(index, limit)?;
            // Windows can rasterize above the requested dimensions at high DPI.
            let (w, h) = (decoder.PixelWidth()?, decoder.PixelHeight()?);
            let mut width = w;
            let mut height = h;
            let transform = BitmapTransform::new()?;
            if w.max(h) > limit {
                let scale = limit as f64 / w.max(h) as f64;
                width = ((w as f64 * scale).round() as u32).max(1);
                height = ((h as f64 * scale).round() as u32).max(1);
                transform.SetScaledWidth(width)?;
                transform.SetScaledHeight(height)?;
            }
            let pixels = decoder
                .GetPixelDataTransformedAsync(
                    BitmapPixelFormat::Bgra8,
                    BitmapAlphaMode::Straight,
                    &transform,
                    ExifOrientationMode::IgnoreExifOrientation,
                    ColorManagementMode::DoNotColorManage,
                )?
                .join()?
                .DetachPixelData()?;
            let mut bgra = pixels.to_vec();
            white_background(&mut bgra);
            Ok(Capture {
                width,
                height,
                bgra,
            })
        })()
        .map_err(|e| e.to_string())
    }

    fn render(&self, index: u32, max: u32) -> windows::core::Result<BitmapDecoder> {
        let page = self.document.GetPage(index)?;
        let size = page.Size()?;
        let limit = max.min(3200) as f32;
        let scale = 2.5_f32.min(limit / size.Width.max(size.Height));
        let options = PdfPageRenderOptions::new()?;
        options.SetDestinationWidth((size.Width * scale).round().clamp(1., limit) as u32)?;
        options.SetDestinationHeight((size.Height * scale).round().clamp(1., limit) as u32)?;
        let stream = InMemoryRandomAccessStream::new()?;
        page.RenderWithOptionsToStreamAsync(&stream, &options)?
            .join()?;
        page.Close()?;
        stream.Seek(0)?;
        BitmapDecoder::CreateAsync(&stream)?.join()
    }
}

// The PDF renderer already applies fractional coverage to the color bytes.
// Avoid multiplying a second time and fill uncovered pixels against white.
fn white_background(bgra: &mut [u8]) {
    for p in bgra.chunks_exact_mut(4) {
        if p[3] != 255 {
            let white = 255 - p[3];
            for c in &mut p[..3] {
                *c = c.saturating_add(white);
            }
            p[3] = 255;
        }
    }
}

#[test]
fn composite_fractional_page_edges_without_erasing_light_ink() {
    let mut pixels = [
        254, 254, 254, 254, 0, 0, 0, 0, 253, 254, 254, 254, 254, 254, 254, 255,
    ];
    white_background(&mut pixels);
    assert_eq!(
        pixels,
        [
            255, 255, 255, 255, 255, 255, 255, 255, 254, 255, 255, 255, 254, 254, 254, 255
        ]
    );
}
