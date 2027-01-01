//! Pointer word lookup. No simulated keystrokes or clipboard access.
use super::*;
use windows::Win32::{
    Foundation::POINT as UiaPoint,
    System::{
        Com::{CLSCTX_INPROC_SERVER, CoCreateInstance},
        Ole::*,
    },
    UI::Accessibility::{
        CUIAutomation, IUIAutomation, IUIAutomationTextPattern, TextUnit_Word, UIA_TextPatternId,
    },
};
use windows_sys::Win32::{Foundation::POINT, UI::Input::KeyboardAndMouse::*};
pub mod popup;
mod recognition;
mod strip;
use recognition::{capture_rect, monitor_scale, word_at};

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub struct Position(pub i32, pub i32);
impl Position {
    pub fn near(self, other: Self, limit: i32) -> bool {
        self.0.abs_diff(other.0).max(self.1.abs_diff(other.1)) <= limit as u32
    }
    fn point(self) -> POINT {
        POINT {
            x: self.0,
            y: self.1,
        }
    }
    pub fn external(self) -> bool {
        unsafe {
            let hwnd = WindowFromPoint(self.point());
            let mut pid = 0;
            !hwnd.is_null()
                && GetWindowThreadProcessId(hwnd, &mut pid) != 0
                && pid != std::process::id()
        }
    }
}

/// Suppress the rest of a modifier hold after a click or shortcut.
#[derive(Default)]
pub struct Trigger {
    blocked: bool,
}
impl Trigger {
    pub fn pointer(&mut self, modifier: &str) -> Option<Position> {
        let trigger = match modifier {
            "Ctrl" => VK_CONTROL,
            "Shift" => VK_SHIFT,
            "Alt" => VK_MENU,
            "None" => 0,
            _ => return None,
        };
        unsafe {
            let down = |vk: u16| GetAsyncKeyState(vk as i32) < 0;
            if trigger != 0 && !down(trigger) {
                self.blocked = false;
                return None;
            }
            if self.blocked {
                return None;
            }
            if [
                VK_CONTROL, VK_SHIFT, VK_MENU, VK_LWIN, VK_RWIN, VK_ESCAPE, VK_LBUTTON, VK_RBUTTON,
                VK_MBUTTON,
            ]
            .into_iter()
            .any(|k| k != trigger && down(k))
                || (VK_0..=VK_Z).any(down)
                || (VK_F1..=VK_F24).any(down)
                || [VK_RETURN, VK_SPACE, VK_TAB, VK_BACK, VK_DELETE]
                    .into_iter()
                    .any(down)
            {
                self.blocked = trigger != 0;
                return None;
            }
            let mut p = POINT { x: 0, y: 0 };
            (GetCursorPos(&mut p) != 0).then_some(Position(p.x, p.y))
        }
    }
}
fn normalized(text: &str) -> Option<String> {
    let word = text.trim_matches(|c: char| {
        c.is_whitespace() || "\"'‘’“”.,!?;:()[]{}<>，。！？、：；《》【】（）".contains(c)
    });
    let cjk = |c: char| matches!(c,'\u{3400}'..='\u{9fff}'|'\u{3040}'..='\u{30ff}'|'\u{ac00}'..='\u{d7af}'|'\u{f900}'..='\u{faff}');
    if word.encode_utf16().count() > 48
        || !word.chars().any(char::is_alphabetic)
        || word
            .chars()
            .any(|c| !c.is_alphanumeric() && !matches!(c, '\'' | '’' | '-' | '\u{ad}'))
        || (word.chars().any(cjk) && (word.chars().count() > 8 || !word.chars().all(cjk)))
    {
        return None;
    }
    Some(word.to_owned())
}

/// Physical desktop coordinates, shared by accessibility and pixel lookup.
#[derive(Debug, Clone, Copy, PartialEq)]
pub struct WordBounds {
    left: i32,
    top: i32,
    right: i32,
    bottom: i32,
}
impl WordBounds {
    fn new(x: f64, y: f64, width: f64, height: f64) -> Self {
        Self {
            left: x.floor() as i32,
            top: y.floor() as i32,
            right: (x + width).ceil() as i32,
            bottom: (y + height).ceil() as i32,
        }
    }
}
#[derive(Debug, PartialEq)]
pub struct WordHit {
    pub text: String,
    pub bounds: WordBounds,
}

// UIA returns an owned SAFEARRAY of x,y,width,height tuples, in screen pixels.
fn hit(
    range: &windows::Win32::UI::Accessibility::IUIAutomationTextRange,
    p: Position,
) -> Option<WordBounds> {
    unsafe {
        let a = range.GetBoundingRectangles().ok()?;
        if a.is_null() {
            return None;
        }
        let found = (|| {
            if SafeArrayGetDim(a) != 1 || SafeArrayGetElemsize(a) != 8 {
                return None;
            }
            let first = SafeArrayGetLBound(a, 1).ok()?;
            let last = SafeArrayGetUBound(a, 1).ok()?;
            let mut rect = [0.0_f64; 4];
            for (n, i) in (first..=last).take(64).enumerate() {
                SafeArrayGetElement(a, &i, (&mut rect[n % 4] as *mut f64).cast()).ok()?;
                if n % 4 == 3 {
                    let [x, y, w, h] = rect;
                    if w.is_finite()
                        && w > 0.
                        && h > 0.
                        && h <= 120.
                        && (x - 4. ..=x + w + 4.).contains(&f64::from(p.0))
                        && (y - 4. ..=y + h + 4.).contains(&f64::from(p.1))
                    {
                        return Some(WordBounds::new(x, y, w, h));
                    }
                }
            }
            None
        })();
        let _ = SafeArrayDestroy(a);
        found
    }
}

enum Accessible {
    Private,
    Word(WordHit),
    Missing,
}
fn accessible(p: Position) -> windows::core::Result<Accessible> {
    unsafe {
        let api: IUIAutomation = CoCreateInstance(&CUIAutomation, None, CLSCTX_INPROC_SERVER)?;
        let pt = UiaPoint { x: p.0, y: p.1 };
        let mut element = api.ElementFromPoint(pt)?;
        let walker = api.ControlViewWalker()?;
        for _ in 0..6 {
            if element.CurrentIsPassword()?.as_bool() {
                return Ok(Accessible::Private);
            }
            if let Ok(pattern) =
                element.GetCurrentPatternAs::<IUIAutomationTextPattern>(UIA_TextPatternId)
            {
                if let Ok(range) = pattern.RangeFromPoint(pt) {
                    if range.ExpandToEnclosingUnit(TextUnit_Word).is_ok()
                        && let Some(bounds) = hit(&range, p)
                        && let Some(text) = normalized(&range.GetText(64)?.to_string())
                    {
                        return Ok(Accessible::Word(WordHit { text, bounds }));
                    }
                }
            }
            let Ok(parent) = walker.GetParentElement(&element) else {
                break;
            };
            element = parent;
        }
        Ok(Accessible::Missing)
    }
}

// UIA can be unavailable even for standard Win32 controls. Check
// password edit styles independently before permitting pixel fallback.
fn protected_edit(hwnd: HWND) -> bool {
    unsafe {
        let mut name = [0u16; 128];
        let n = GetClassNameW(hwnd, name.as_mut_ptr(), name.len() as i32);
        if n <= 0 {
            return true;
        }
        let name = String::from_utf16_lossy(&name[..n as usize]).to_ascii_lowercase();
        (name == "edit" || name.starts_with("richedit"))
            && GetWindowLongW(hwnd, GWL_STYLE) & ES_PASSWORD as i32 != 0
    }
}

/// Run on a worker. Screen pixels never leave this module.
pub fn lookup(
    p: Position,
    fallback: bool,
    tag: &str,
    active: &dyn Fn() -> bool,
) -> Option<WordHit> {
    let _runtime = Runtime::start().ok()?;
    unsafe {
        SetThreadDpiAwarenessContext(DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2);
    }
    if !p.external() {
        return None;
    }
    let window = unsafe { WindowFromPoint(p.point()) };
    if protected_edit(window) {
        return None;
    }
    match accessible(p).unwrap_or(Accessible::Missing) {
        Accessible::Word(text) => return Some(text),
        Accessible::Private => return None,
        Accessible::Missing if !fallback => return None,
        _ => {}
    }
    if !active() {
        return None;
    }
    let engine = engine(tag).ok()?;
    let scale = monitor_scale(p);
    let r = capture_rect(p, scale, unsafe {
        Region {
            x: GetSystemMetrics(SM_XVIRTUALSCREEN),
            y: GetSystemMetrics(SM_YVIRTUALSCREEN),
            w: GetSystemMetrics(SM_CXVIRTUALSCREEN),
            h: GetSystemMetrics(SM_CYVIRTUALSCREEN),
        }
    });
    if !active()
        || r.w < 16
        || r.h < 12
        || !p.external()
        || unsafe { WindowFromPoint(p.point()) } != window
        || protected_edit(window)
    {
        return None;
    }
    let data = pixels(r, |dc, screen| unsafe {
        BitBlt(dc, 0, 0, r.w, r.h, screen, r.x, r.y, SRCCOPY | CAPTUREBLT) != 0
    })
    .ok()?;
    word_at(&engine, r, &data, (p.0 - r.x, p.1 - r.y), scale, active).ok()?
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    #[ignore = "requires an interactive desktop"]
    fn reject_native_password_before_ocr() {
        unsafe {
            let hwnd = CreateWindowExW(
                0,
                windows_sys::w!("EDIT"),
                null(),
                WS_POPUP | ES_PASSWORD as u32,
                0,
                0,
                200,
                30,
                null_mut(),
                null_mut(),
                GetModuleHandleW(null()),
                null(),
            );
            assert!(!hwnd.is_null());
            assert!(protected_edit(hwnd));
            DestroyWindow(hwnd);
        }
    }
    #[test]
    fn word_limits() {
        for bad in [
            "",
            "...",
            "1234",
            "hello world",
            "site.test",
            "a@b",
            "a/b",
            "中文A",
            "一二三四五六七八九",
            &"a".repeat(49),
        ] {
            assert_eq!(normalized(bad), None, "{bad}");
        }
        assert_eq!(normalized("  “don't!” ").as_deref(), Some("don't"));
        assert_eq!(normalized("【翻译】").as_deref(), Some("翻译"));
    }
    #[test]
    #[ignore = "requires Windows English OCR"]
    fn pointer_selects_a_single_word() {
        let _runtime = Runtime::start().unwrap();
        let engine = engine("en-US").unwrap();
        let r = Region {
            x: 0,
            y: 0,
            w: 480,
            h: 120,
        };
        let render = |size| {
            pixels(r, |dc, _| unsafe {
                PatBlt(dc, 0, 0, r.w, r.h, WHITENESS);
                let font = CreateFontW(
                    size,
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
                let old = SelectObject(dc, font);
                TextOutW(dc, 30, 35, windows_sys::w!("HELLO"), 5);
                TextOutW(dc, 220, 35, windows_sys::w!("WORLD"), 5);
                SelectObject(dc, old);
                DeleteObject(font);
                true
            })
            .unwrap()
        };
        let bytes = render(38);
        for scale in [1., 1.25, 1.5, 2.] {
            for (x, expected) in [(70, Some("HELLO")), (245, Some("WORLD")), (420, None)] {
                assert_eq!(
                    word_at(&engine, r, &bytes, (x, 54), scale, &|| true)
                        .unwrap()
                        .as_ref()
                        .map(|hit| {
                            assert!((hit.bounds.left..=hit.bounds.right).contains(&x));
                            assert!((hit.bounds.top..=hit.bounds.bottom).contains(&54));
                            hit.text.as_str()
                        }),
                    expected,
                    "{scale} {x}"
                );
            }
        }
        let tiny = render(16);
        for (x, expected) in [(42, "HELLO"), (234, "WORLD")] {
            assert_eq!(
                word_at(&engine, r, &tiny, (x, 43), 2., &|| true)
                    .unwrap()
                    .as_ref()
                    .map(|hit| hit.text.as_str()),
                Some(expected)
            );
        }
        assert_eq!(
            word_at(&engine, r, &[], (70, 54), 1., &|| false).unwrap(),
            None
        );
    }
}
