//! Recover axis-aligned text runs without disturbing table rules or image draws.
//! If a page cannot be mapped unambiguously it uses the reflow renderer.
use lopdf::{Document, Object, ObjectId, content::Content};

#[derive(Clone, Copy)]
struct Matrix {
    sx: f32,
    sy: f32,
    x: f32,
    y: f32,
}
const IDENTITY: Matrix = Matrix {
    sx: 1.,
    sy: 1.,
    x: 0.,
    y: 0.,
};
impl Matrix {
    fn from(values: &[Object]) -> Option<Self> {
        let [a, b, c, d, e, f] = values else {
            return None;
        };
        if b.as_float().ok()?.abs() > 0.00001 || c.as_float().ok()?.abs() > 0.00001 {
            return None;
        }
        Some(Self {
            sx: a.as_float().ok()?,
            sy: d.as_float().ok()?,
            x: e.as_float().ok()?,
            y: f.as_float().ok()?,
        })
    }
    fn combine(self, m: Self) -> Self {
        Self {
            x: self.x + self.sx * m.x,
            y: self.y + self.sy * m.y,
            sx: self.sx * m.sx,
            sy: self.sy * m.sy,
        }
    }
}

#[derive(Clone)]
struct State {
    ctm: Matrix,
    font: Vec<u8>,
    size: f32,
    leading: f32,
    rise: f32,
    color: [u8; 3],
}

#[derive(Debug)]
pub(super) struct Row {
    pub text: String,
    pub x: f32,
    pub y: f32,
    pub size: f32,
    pub color: [u8; 3],
    pub right: f32,
    operators: Vec<usize>,
    pub math_chars: usize,
    pub font_chars: usize,
}
pub(super) struct Geometry {
    pub rows: Vec<Row>,
    content: Content,
}

impl Geometry {
    pub fn text(&self) -> String {
        self.rows
            .iter()
            .map(|row| row.text.as_str())
            .collect::<Vec<_>>()
            .join("\n\n")
    }
    /// Remove only actual translated text-show operators. Graphics, numerical
    /// cells, unchanged formulas and text-positioning commands stay intact.
    pub fn background(mut self, translations: &[&str]) -> Option<Vec<u8>> {
        let mut remove = vec![false; self.content.operations.len()];
        for (row, translated) in self.rows.iter().zip(translations) {
            if row.text != *translated {
                for &index in &row.operators {
                    remove[index] = true;
                }
            }
        }
        let mut mask = remove.into_iter();
        self.content.operations.retain(|_| !mask.next().unwrap());
        self.content.encode().ok()
    }
}

fn image(doc: &Document, id: ObjectId, name: &[u8]) -> Option<()> {
    let (direct, refs) = doc.get_page_resources(id).ok()?;
    let resources = direct.or_else(|| doc.get_dictionary(*refs.first()?).ok())?;
    let objects = doc
        .dereference(resources.get(b"XObject").ok()?)
        .ok()?
        .1
        .as_dict()
        .ok()?;
    let object = doc
        .dereference(objects.get(name).ok()?)
        .ok()?
        .1
        .as_stream()
        .ok()?;
    (object.dict.get(b"Subtype").ok()? == &Object::Name(b"Image".to_vec())).then_some(())
}

fn rotated(doc: &Document, mut id: ObjectId) -> Option<bool> {
    for _ in 0..64 {
        let dict = doc.get_dictionary(id).ok()?;
        if let Ok(value) = dict.get(b"Rotate") {
            return Some(value.as_i64().ok()? % 360 != 0);
        }
        let Ok(parent) = dict.get(b"Parent") else {
            return Some(false);
        };
        id = parent.as_reference().ok()?;
    }
    None
}

pub(super) fn analyze(doc: &Document, id: ObjectId) -> Option<Geometry> {
    analyze_fonts(doc, id, None)
}
pub(super) fn analyze_fonts(
    doc: &Document,
    id: ObjectId,
    rules: Option<&crate::FormulaRules>,
) -> Option<Geometry> {
    if rotated(doc, id)? {
        return None;
    }
    let bytes = doc.get_page_content_with_limit(id, 64 * 1024 * 1024).ok()?;
    let content = Content::decode(&bytes).ok()?;
    let fonts = doc.get_page_fonts(id).ok()?;
    let math_fonts = fonts
        .iter()
        .filter_map(|(key, font)| {
            let rules = rules?;
            let name = font.get(b"BaseFont").ok()?.as_name().ok()?;
            if name.is_empty() {
                return None;
            }
            Some((key.as_slice(), rules.font(&String::from_utf8_lossy(name))))
        })
        .collect::<std::collections::HashMap<_, _>>();
    let mut encodings = std::collections::HashMap::new();
    let mut rows = Vec::<Row>::new();
    let mut state = State {
        ctm: IDENTITY,
        font: vec![],
        size: 0.,
        leading: 0.,
        rise: 0.,
        color: [0; 3],
    };
    let mut stack = Vec::new();
    let mut tm = IDENTITY;
    let mut positioned = false;
    let mut in_text = false;
    let mut rules = Vec::new();
    let mut pen = None;
    for (index, op) in content.operations.iter().enumerate() {
        let args = &op.operands;
        let n = |i: usize| args.get(i)?.as_float().ok();
        let color = |i| n(i).map(|v| (v.clamp(0., 1.) * 255.).round() as u8);
        let point = |i| {
            Some((
                state.ctm.x + state.ctm.sx * n(i)?,
                state.ctm.y + state.ctm.sy * n(i + 1)?,
            ))
        };
        match op.operator.as_str() {
            "q" => stack.push(state.clone()),
            "Q" => state = stack.pop()?,
            "cm" => state.ctm = state.ctm.combine(Matrix::from(args)?),
            "g" => state.color = [color(0)?; 3],
            "rg" => state.color = [color(0)?, color(1)?, color(2)?],
            "k" => {
                let channel = |i| Some(((1. - n(i)? - n(3)?).clamp(0., 1.) * 255.) as u8);
                state.color = [channel(0)?, channel(1)?, channel(2)?];
            }
            "m" => pen = Some(point(0)?),
            "l" => {
                let (x, y) = point(0)?;
                if let Some((a, b)) = pen {
                    if (a - x).abs() < 0.5 {
                        rules.push((x, b.min(y), b.max(y)));
                    }
                }
                pen = Some((x, y));
            }
            "re" => {
                let (x, y) = point(0)?;
                let right = x + n(2)? * state.ctm.sx;
                let bottom = y + n(3)? * state.ctm.sy;
                for edge in [x, right] {
                    rules.push((edge, y.min(bottom), y.max(bottom)));
                }
            }
            "Do" => {
                let Object::Name(name) = args.first()? else {
                    return None;
                };
                image(doc, id, name)?;
                let m = state.ctm;
                for edge in [m.x, m.x + m.sx] {
                    rules.push((edge, m.y.min(m.y + m.sy), m.y.max(m.y + m.sy)));
                }
            }
            "BT" => {
                in_text = true;
                tm = IDENTITY;
                positioned = true;
            }
            "ET" => {
                in_text = false;
                positioned = false;
            }
            "Tf" => {
                let Object::Name(name) = args.first()? else {
                    return None;
                };
                state.font = name.clone();
                state.size = n(1)?;
            }
            "Tm" => {
                tm = Matrix::from(args)?;
                positioned = true;
            }
            "TL" => state.leading = n(0)?,
            "Ts" => state.rise = n(0)?,
            "Tr" if n(0)? != 0. => return None,
            "Td" | "TD" | "T*" => {
                let (x, y) = if op.operator == "T*" {
                    (0., -state.leading)
                } else {
                    (n(0)?, n(1)?)
                };
                if op.operator == "TD" {
                    state.leading = -y;
                }
                tm.x += tm.sx * x;
                tm.y += tm.sy * y;
                positioned = true;
            }
            "Tj" | "TJ" => {
                if !in_text {
                    return None;
                }
                if !encodings.contains_key(&state.font) {
                    encodings.insert(
                        state.font.clone(),
                        fonts.get(&state.font)?.get_font_encoding(doc).ok()?,
                    );
                }
                let encoding = encodings.get(&state.font)?;
                let operands = match args.first()? {
                    Object::Array(a) => a.as_slice(),
                    _ => args.as_slice(),
                };
                let mut text = String::new();
                for operand in operands {
                    if let Ok(bytes) = operand.as_str() {
                        text.push_str(&Document::decode_text(encoding, bytes).ok()?);
                    } else if operand.as_float().ok()? < -100. {
                        text.push(' ');
                    }
                }
                if text.contains(['\u{fffd}', '\x00', '\x0c', '\n', '\r']) {
                    return None;
                }
                let m = state.ctm.combine(tm);
                let size = m.sy * state.size;
                if !(2.0..=180.).contains(&size)
                    || m.sx <= 0.
                    || !m.x.is_finite()
                    || !m.y.is_finite()
                {
                    return None;
                }
                // A single Tj can paint a whole sentence. Count decoded characters,
                // not PDF operators, when combining runs with different fonts.
                let (weight, math) = match math_fonts.get(state.font.as_slice()) {
                    Some(&is_math) => {
                        let n = text.chars().count();
                        (n, if is_math { n } else { 0 })
                    }
                    None => (0, 0),
                };
                if positioned {
                    rows.push(Row {
                        text,
                        x: m.x,
                        y: m.y + state.rise * m.sy,
                        size,
                        color: state.color,
                        right: f32::INFINITY,
                        operators: vec![index],
                        math_chars: math,
                        font_chars: weight,
                    });
                } else {
                    let row = rows.last_mut()?;
                    if (row.size - size).abs() > 0.1 || row.color != state.color {
                        return None;
                    }
                    row.text.push_str(&text);
                    row.operators.push(index);
                    row.math_chars += math;
                    row.font_chars += weight;
                }
                positioned = false;
            }
            "'" | "\"" | "BI" | "ID" | "EI" | "BDC" => return None,
            _ => {}
        }
    }
    if in_text || !stack.is_empty() {
        return None;
    }
    for row in &mut rows {
        row.text = row.text.trim().to_owned();
    }
    rows.retain(|r| !r.text.is_empty());
    if rows.is_empty() || rows.len() > 2500 || rules.len() > 12000 {
        return None;
    }
    // Sort by baseline then by x within a row. Keep the neighbouring cell
    // and vertical rule as hard limits for the fitted translation.
    rows.sort_by(|a, b| b.y.total_cmp(&a.y));
    // Some generators position every glyph individually. Do not turn
    // consecutive characters into separate translation requests.
    if rows.windows(3).any(|runs| {
        runs.iter().all(|r| {
            r.text.chars().count() == 1
                && (r.y - runs[0].y).abs() < 0.5
                && (r.x - runs[0].x).abs() < 3. * r.size
        })
    }) {
        return None;
    }
    let mut start = 0;
    while start < rows.len() {
        let mut end = start + 1;
        while end < rows.len() && (rows[start].y - rows[end].y).abs() < rows[start].size * 0.35 {
            end += 1;
        }
        rows[start..end].sort_by(|a, b| a.x.total_cmp(&b.x));
        for i in start..end {
            let next = if i + 1 < end {
                rows[i + 1].x - 2.
            } else {
                f32::INFINITY
            };
            let row = &mut rows[i];
            row.right = next;
            for &(x, low, high) in &rules {
                if row.y >= low && row.y <= high && x > row.x + 1. {
                    row.right = row.right.min(x - 1.);
                }
            }
            if row.right <= row.x + 2. {
                return None;
            }
        }
        start = end;
    }
    Some(Geometry { rows, content })
}
