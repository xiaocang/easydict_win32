//! Lazy MDict directory and record reader. No scripts or external resources are loaded.
use encoding_rs::{Encoding, UTF_16LE};
use regex::Regex;
use std::{
    fs::File,
    io::{Read, Seek, SeekFrom},
    path::Path,
    sync::LazyLock,
};
type Result<T> = std::result::Result<T, &'static str>;
const BAD: &str = "词典格式或校验和错误";
const IO: &str = "无法读取本地词典";
const LIMIT: usize = 32 * 1024 * 1024;
fn check(ok: bool) -> Result<()> {
    if ok { Ok(()) } else { Err(BAD) }
}
fn take<'a>(b: &mut &'a [u8], n: usize) -> Result<&'a [u8]> {
    let (head, rest) = b.split_at_checked(n).ok_or(BAD)?;
    *b = rest;
    Ok(head)
}
fn num(b: &mut &[u8], w: usize) -> Result<usize> {
    let mut bytes = [0; 8];
    bytes[8 - w..].copy_from_slice(take(b, w)?);
    usize::try_from(u64::from_be_bytes(bytes)).map_err(|_| BAD)
}
fn read(f: &mut File, n: usize) -> Result<Vec<u8>> {
    check(n <= LIMIT)?;
    let mut data = vec![0; n];
    f.read_exact(&mut data).map_err(|_| IO)?;
    Ok(data)
}
fn unpack(mut b: &[u8], n: usize) -> Result<Vec<u8>> {
    check(n <= LIMIT)?;
    let kind = take(&mut b, 4)?;
    let sum = num(&mut b, 4)?;
    let out = match kind {
        [0, 0, 0, 0] => b.to_vec(),
        [1, 0, 0, 0] => {
            let mut out = vec![0; n];
            let written = lzokay::decompress::decompress(b, &mut out).map_err(|_| BAD)?;
            check(written == n)?;
            out
        }
        [2, 0, 0, 0] => {
            let mut out = Vec::new();
            flate2::read::ZlibDecoder::new(b)
                .take(n as u64 + 1)
                .read_to_end(&mut out)
                .map_err(|_| BAD)?;
            out
        }
        _ => return Err("暂不支持该词典的压缩方式"),
    };
    check(out.len() == n && adler2::adler32_slice(&out) as usize == sum)?;
    Ok(out)
}
struct Block {
    at: usize,
    packed: usize,
    len: usize,
}
impl Block {
    fn parse(info: &mut &[u8], w: usize, at: &mut usize) -> Result<Self> {
        let b = Self {
            at: *at,
            packed: num(info, w)?,
            len: num(info, w)?,
        };
        check(b.packed >= 8 && b.len > 0)?;
        *at = at.checked_add(b.packed).ok_or(BAD)?;
        Ok(b)
    }
    fn load(&self, f: &mut File) -> Result<Vec<u8>> {
        f.seek(SeekFrom::Start(self.at as u64)).map_err(|_| IO)?;
        unpack(&read(f, self.packed)?, self.len)
    }
}
struct Keys {
    block: Block,
    first: String,
    last: String,
    count: usize,
}
pub(super) struct Reader {
    keys: Vec<Keys>,
    records: Vec<(usize, Block)>,
    end: usize,
    encoding: &'static Encoding,
    width: usize,
    unit: usize,
    case: bool,
    strip: bool,
}
impl Reader {
    fn key(&self, text: &str) -> String {
        let mut s = if self.case {
            text.trim().to_owned()
        } else {
            text.trim().to_lowercase()
        };
        if self.strip {
            s.retain(|c| !" ().,/\\@_-'\"".contains(c))
        }
        s
    }
    fn decode(&self, b: &[u8]) -> String {
        self.encoding
            .decode_without_bom_handling(b)
            .0
            .trim_matches('\0')
            .to_owned()
    }
    pub(super) fn parse(f: &mut File, resource: bool) -> Result<Self> {
        f.rewind().map_err(|_| IO)?;
        let size = f.metadata().map_err(|_| IO)?.len();
        let len = num(&mut read(f, 4)?.as_slice(), 4)?;
        check(len <= 1024 * 1024 && len % 2 == 0)?;
        let raw = read(f, len)?;
        check(read(f, 4)? == adler2::adler32_slice(&raw).to_le_bytes())?;
        let header = UTF_16LE.decode_without_bom_handling(&raw).0;
        static ATTR: LazyLock<Regex> =
            LazyLock::new(|| Regex::new(r#"(\w+)\s*=\s*"([^"]*)""#).unwrap());
        let attrs = ATTR
            .captures_iter(&header)
            .map(|c| c.extract::<2>().1)
            .collect::<Vec<_>>();
        let attr = |name: &str| {
            attrs
                .iter()
                .find(|[k, _]| k.eq_ignore_ascii_case(name))
                .map_or("", |a| a[1])
        };
        if !matches!(
            attr("Encrypted").to_ascii_lowercase().as_str(),
            "" | "no" | "0" | "false"
        ) {
            return Err("暂不支持加密词典");
        }
        let w = match attr("GeneratedByEngineVersion").split('.').next() {
            Some("2") => 8,
            Some("1") => 4,
            _ => return Err("暂不支持此 MDX 版本"),
        };
        let v2 = w == 8;
        let encoding = if resource {
            UTF_16LE
        } else {
            match attr("Encoding").to_ascii_lowercase().as_str() {
                "" | "utf-16" | "utf16" => UTF_16LE,
                "gbk" | "gb2312" => encoding_rs::GB18030,
                label => Encoding::for_label(label.as_bytes()).ok_or("不支持该词典编码")?,
            }
        };
        let unit = if encoding == UTF_16LE || encoding == encoding_rs::UTF_16BE {
            2
        } else {
            1
        };
        let mut reader = Self {
            keys: vec![],
            records: vec![],
            end: 0,
            encoding,
            width: w,
            unit,
            case: attr("KeyCaseSensitive").eq_ignore_ascii_case("yes"),
            strip: !resource && !attr("StripKey").eq_ignore_ascii_case("no"),
        };
        let header = read(f, if v2 { 40 } else { 16 })?;
        let mut h = header.as_slice();
        let count = num(&mut h, w)?;
        let entries = num(&mut h, w)?;
        let unpacked = if v2 { num(&mut h, w)? } else { 0 };
        let packed = num(&mut h, w)?;
        let key_size = num(&mut h, w)?;
        if v2 {
            check(read(f, 4)? == adler2::adler32_slice(&header).to_be_bytes())?
        }
        let info = read(f, packed)?;
        let info = if v2 { unpack(&info, unpacked)? } else { info };
        let mut buf = info.as_slice();
        let start = f.stream_position().map_err(|_| IO)? as usize;
        let mut at = start;
        let mut total = 0usize;
        check(count > 0 && count <= 250_000)?;
        for _ in 0..count {
            let n = num(&mut buf, w)?;
            check(n > 0)?;
            total = total.checked_add(n).ok_or(BAD)?;
            let mut bound = || -> Result<String> {
                let len = num(&mut buf, w / 4)?;
                Ok(reader.key(&reader.decode(take(&mut buf, (len + usize::from(v2)) * unit)?)))
            };
            let first = bound()?;
            let last = bound()?;
            let block = Block::parse(&mut buf, w, &mut at)?;
            reader.keys.push(Keys {
                block,
                first,
                last,
                count: n,
            });
        }
        check(total == entries && buf.is_empty() && at - start == key_size && (at as u64) < size)?;
        f.seek(SeekFrom::Start(at as u64)).map_err(|_| IO)?;
        let header = read(f, w * 4)?;
        let mut h = header.as_slice();
        let count = num(&mut h, w)?;
        check(num(&mut h, w)? == entries)?;
        let len = num(&mut h, w)?;
        let record_size = num(&mut h, w)?;
        check(count > 0 && count <= 1_000_000 && count * 2 * w == len)?;
        let info = read(f, len)?;
        let mut buf = info.as_slice();
        let start = f.stream_position().map_err(|_| IO)? as usize;
        let mut at = start;
        for _ in 0..count {
            let b = Block::parse(&mut buf, w, &mut at)?;
            let offset = reader.end;
            reader.end = offset.checked_add(b.len).ok_or(BAD)?;
            reader.records.push((offset, b));
        }
        check(at as u64 <= size && at - start == record_size)?;
        Ok(reader)
    }
    pub(super) fn entry_count(&self) -> usize {
        self.keys.iter().map(|k| k.count).sum()
    }
    pub(super) fn visit(
        &self,
        f: &mut File,
        prefix: &str,
        stop: &impl Fn() -> bool,
        mut visit: impl FnMut(String) -> bool,
    ) -> Result<()> {
        let prefix = self.key(prefix);
        for kb in &self.keys {
            if stop() {
                break;
            }
            if !self.case
                && !prefix.is_empty()
                && (kb.last < prefix || kb.first > prefix && !kb.first.starts_with(&prefix))
            {
                continue;
            }
            let data = kb.block.load(f)?;
            let mut buf = data.as_slice();
            for i in 0..kb.count {
                if i % 256 == 0 && stop() {
                    return Ok(());
                }
                take(&mut buf, self.width)?;
                let n = buf
                    .chunks_exact(self.unit)
                    .position(|chunk| chunk.iter().all(|b| *b == 0))
                    .ok_or(BAD)?
                    * self.unit;
                let bytes = take(&mut buf, n + self.unit)?;
                if n <= 4096 && !visit(self.decode(bytes)) {
                    return Ok(());
                }
            }
        }
        Ok(())
    }
    fn locate(&self, f: &mut File, query: &str) -> Result<Option<(usize, usize)>> {
        let word = self.key(query);
        let mut found = None;
        for kb in &self.keys {
            if found.is_none() && (word < kb.first || word > kb.last) {
                continue;
            }
            let data = kb.block.load(f)?;
            let mut buf = data.as_slice();
            for _ in 0..kb.count {
                let pos = num(&mut buf, self.width)?;
                check(pos <= self.end)?;
                if let Some(start) = found {
                    check(pos >= start)?;
                    if pos > start {
                        return Ok(Some((start, pos)));
                    }
                }
                let n = buf
                    .chunks_exact(self.unit)
                    .position(|chunk| chunk.iter().all(|b| *b == 0))
                    .ok_or(BAD)?
                    * self.unit;
                let bytes = take(&mut buf, n + self.unit)?;
                if found.is_none() && self.key(&self.decode(bytes)) == word {
                    found = Some(pos)
                }
            }
        }
        Ok(found.map(|start| (start, self.end)))
    }
    pub(super) fn bytes(&self, f: &mut File, key: &str, limit: usize) -> Result<Option<Vec<u8>>> {
        let Some((start, end)) = self.locate(f, key)? else {
            return Ok(None);
        };
        check(end - start <= limit)?;
        let mut bytes = vec![];
        let idx = self.records.partition_point(|(at, b)| at + b.len <= start);
        for (at, b) in &self.records[idx..] {
            if *at >= end {
                break;
            }
            let data = b.load(f)?;
            bytes.extend_from_slice(&data[start.saturating_sub(*at)..(end - at).min(b.len)]);
        }
        Ok(Some(bytes))
    }
    pub(super) fn lookup(&self, f: &mut File, query: &str) -> Result<Option<(String, String)>> {
        let mut query = query.trim().to_owned();
        let mut visited = Vec::new();
        for _ in 0..=5 {
            if visited.contains(&query) {
                break;
            }
            let Some(bytes) = self.bytes(f, &query, 2 * 1024 * 1024)? else {
                return Ok(None);
            };
            let raw = self.decode(&bytes);
            if let Some(link) = raw.trim().strip_prefix("@@@LINK=") {
                visited.push(query);
                query = link.lines().next().unwrap_or("").trim().to_owned();
            } else {
                let text = readable(&raw);
                if text.is_empty() {
                    return Ok(None);
                }
                return Ok(Some((text, raw)));
            }
        }
        Err("词条重定向循环或层数过多")
    }
}
fn readable(input: &str) -> String {
    static TAGS: LazyLock<Regex> = LazyLock::new(|| {
        Regex::new(r"(?is)<script\b[^>]*>.*?</script\s*>|<style\b[^>]*>.*?</style\s*>|<[^>]+>")
            .unwrap()
    });
    static ENTITY: LazyLock<Regex> =
        LazyLock::new(|| Regex::new(r"&(#x[\da-fA-F]+|#[0-9]+|[a-z]+);").unwrap());
    let body = TAGS.replace_all(input, |cap: &regex::Captures| {
        match cap[0].to_ascii_lowercase().as_str() {
            "<br>" | "<br/>" | "<br />" | "<p>" | "<div>" | "<li>" | "</p>" | "</div>"
            | "</li>" => "\n",
            _ => "",
        }
    });
    let body = ENTITY.replace_all(&body, |cap: &regex::Captures| match &cap[1] {
        "amp" => "&".into(),
        "lt" => "<".into(),
        "gt" => ">".into(),
        "nbsp" => " ".into(),
        "quot" => "\"".into(),
        "apos" => "'".into(),
        n => n
            .strip_prefix("#x")
            .and_then(|s| u32::from_str_radix(s, 16).ok())
            .or_else(|| n.strip_prefix('#')?.parse().ok())
            .and_then(char::from_u32)
            .map_or_else(|| cap[0].to_owned(), |c| c.to_string()),
    });
    body.lines()
        .map(str::trim)
        .filter(|s| !s.is_empty())
        .collect::<Vec<_>>()
        .join("\n")
}
pub(super) fn open(path: &Path, resource: bool) -> Result<File> {
    let text = path.to_string_lossy();
    if !path.is_absolute()
        || text.starts_with(r"\\")
        || text.starts_with("//")
        || !path
            .extension()
            .is_some_and(|s| s.eq_ignore_ascii_case(if resource { "mdd" } else { "mdx" }))
    {
        return Err(if resource {
            "请选择本地 MDD 资源包"
        } else {
            "请选择本地 MDX 文件"
        });
    }
    File::open(path).map_err(|_| IO)
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn truncated_or_wrong_sized_lzo_cannot_produce_a_record() {
        let mut block = vec![1, 0, 0, 0];
        block.extend(adler2::adler32_slice(b"apple").to_be_bytes());
        block.extend(b"\x16apple\x11\0\0");
        assert_eq!(unpack(&block, 5).unwrap(), b"apple");
        for n in [0, 1, 4, 6, LIMIT + 1] {
            assert!(unpack(&block, n).is_err());
        }
        for i in 0..block.len() {
            assert!(unpack(&block[..i], 5).is_err())
        }
        block[4] ^= 1;
        assert!(unpack(&block, 5).is_err());
    }
}
