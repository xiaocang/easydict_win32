//! Local, on-demand rendering for pages that lack a usable text layer.
use super::{Region, Runtime, engine, recognize};
use std::{marker::PhantomData, path::Path, rc::Rc};
use windows::{
    Data::Pdf::{PdfDocument, PdfPageRenderOptions},
    Graphics::Imaging::{BitmapAlphaMode, BitmapDecoder, BitmapPixelFormat},
    Media::Ocr::OcrEngine,
    Storage::Streams::{Buffer, DataReader, IRandomAccessStream, InMemoryRandomAccessStream},
    Win32::System::{Com::STGM_READ, WinRT::CreateRandomAccessStreamOnFile},
    core::HSTRING,
};

pub struct PdfReader {
    document: PdfDocument,
    engine: OcrEngine,
    // Release WinRT objects before uninitializing the original worker apartment.
    _runtime: Runtime,
    _thread: PhantomData<Rc<()>>,
}

impl PdfReader {
    pub fn open(path: &Path, language: &str) -> Result<Self, String> {
        let runtime = Runtime::start()?;
        let engine = engine(language)?;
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
        self.render(index).map_err(|e| e.to_string())
    }

    fn render(&self, index: u32) -> windows::core::Result<String> {
        let page = self.document.GetPage(index)?;
        let size = page.Size()?;
        let max = OcrEngine::MaxImageDimension()?;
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
        let decoder = BitmapDecoder::CreateAsync(&stream)?.join()?;
        let bitmap = decoder
            .GetSoftwareBitmapConvertedAsync(BitmapPixelFormat::Bgra8, BitmapAlphaMode::Ignore)?
            .join()?;
        let region = Region {
            x: 0,
            y: 0,
            w: bitmap.PixelWidth()?,
            h: bitmap.PixelHeight()?,
        };
        let length = (region.w * region.h * 4) as u32;
        let buffer = Buffer::Create(length)?;
        bitmap.CopyToBuffer(&buffer)?;
        let mut bytes = vec![0; length as usize];
        DataReader::FromBuffer(&buffer)?.ReadBytes(&mut bytes)?;
        bitmap.Close()?;
        recognize(&self.engine, region, &bytes, max as i32)
    }
}
