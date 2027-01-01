//! Main, Mini and Fixed are service profiles in a single WinUI-style panel.
use super::{AppWindow, Saved, SettingsFile, main_handle};
use easydict_windows::window::{self, Focus, Placement};
use slint::ComponentHandle;
use std::sync::Mutex;

pub fn save(ui: &AppWindow, file: &Mutex<SettingsFile>) {
    if ui.get_guide_open() || !ui.window().is_visible() {
        return;
    }
    if let Some((w, h)) = main_handle(ui).and_then(window::dimensions)
        && let Ok(mut settings) = file.lock()
        && let Err(e) = settings.save_window_size(w, h)
    {
        eprintln!("[window] size could not be saved: {e}");
    }
}

#[derive(Default)]
struct Deactivation {
    seen_main: bool,
    pending: bool,
}
impl Deactivation {
    // Require two external samples so transient task switches can be cancelled.
    // A background clipboard translation has never owned the foreground.
    fn observe(&mut self, focus: Focus, pinned: bool) -> bool {
        match focus {
            Focus::Main => {
                self.seen_main = true;
                self.pending = false;
            }
            Focus::OtherApp if self.seen_main && !pinned => {
                if self.pending {
                    *self = Self::default();
                    return true;
                }
                self.pending = true;
            }
            Focus::Unknown => self.pending = false,
            _ => *self = Self::default(),
        }
        false
    }
}

pub struct Panel {
    icons: easydict_windows::window_icons::WindowIcons,
    placement: Placement,
    initial: ((f64, f64), bool),
    last_refresh: Option<std::time::Instant>,
    deactivation: Deactivation,
}
impl Panel {
    pub fn new(initial: ((f64, f64), bool)) -> Self {
        Self {
            icons: Default::default(),
            placement: Placement::default(),
            initial,
            last_refresh: None,
            deactivation: Deactivation::default(),
        }
    }
    pub fn poll(&mut self, ui: &AppWindow) -> bool {
        if ui.window().is_visible()
            && let Some(hwnd) = main_handle(ui)
        {
            self.icons
                .update(hwnd, ui.get_app_icon_style() as usize, ui.get_popup_dark());
            if !ui.window().is_minimized() {
                self.placement.caption.update(
                    hwnd,
                    self.last_refresh.is_some()
                        && !ui.get_wide()
                        && !ui.get_guide_open()
                        && !ui.global::<Saved>().get_opened()
                        && !ui.get_timing_open()
                        && !ui.window().is_maximized(),
                );
            }
        }
        if !ui.window().is_visible()
            || ui.window().is_minimized()
            || ui.get_ocr_active()
            || ui.get_guide_open()
            || ui.global::<Saved>().get_opened()
        {
            self.deactivation = Deactivation::default();
            self.last_refresh = None;
            ui.set_hide_on_blur(false);
            return false;
        }
        let Some(handle) = main_handle(ui) else {
            return false;
        };
        if self
            .last_refresh
            .is_none_or(|last| last.elapsed() >= std::time::Duration::from_millis(500))
        {
            self.placement
                .refresh(handle, self.initial.0, self.initial.1);
            if let Some((width, height)) = self.placement.minimum_client.take() {
                ui.set_minimum_client_width(width);
                ui.set_minimum_client_height(height);
            }
            self.last_refresh = Some(std::time::Instant::now());
        }
        if !ui.get_hide_on_blur() {
            self.deactivation = Deactivation::default();
            return false;
        }
        if self
            .deactivation
            .observe(window::focus(handle), ui.get_pin_window())
        {
            ui.set_hide_on_blur(false);
            return true;
        }
        false
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn background_internal_and_pinned_windows_do_not_trigger_hide() {
        use Focus::*;
        let mut state = Deactivation::default();
        for focus in [
            OtherApp, OtherApp, Main, Internal, OtherApp, OtherApp, Main, OtherApp, Main, Unknown,
        ] {
            assert!(!state.observe(focus, false));
        }
        assert!(!state.observe(OtherApp, true));
        assert!(!state.observe(OtherApp, false));
        assert!(!state.observe(Main, false));
        assert!(!state.observe(OtherApp, false));
        assert!(state.observe(OtherApp, false));
        assert!(!state.observe(OtherApp, false));
    }
}
