use easydict_core::BootstrapSettings;
use easydict_core::{TranslationProvider, TranslationRequest};
use easydict_youdao::YoudaoProvider;

slint::slint! {
    #[edition = "1.19"]
    import { HorizontalBox, VerticalBox, LineEdit, Button, GroupBox } from "std-widgets.slint";

    export component AppWindow inherits Window {
        title: "Easydict · Rust rewrite";
        width: 720px;
        height: 560px;
        in-out property <string> source-text;
        in-out property <string> result-text: "翻译结果";
        in-out property <string> status-text: "Rust bootstrap · Youdao provider ready";
        callback translate();

        VerticalBox {
            padding: 24px;
            spacing: 14px;

            Text {
                text: "Easydict";
                font-size: 28px;
                font-weight: 700;
                color: #155e75;
                horizontal-alignment: left;
            }
            Text {
                text: "Rust 原生窗口 — 核心模型与有道翻译已接入";
                font-size: 14px;
                color: #64748b;
                horizontal-alignment: left;
            }
            GroupBox {
                title: "原文";
                HorizontalBox {
                    spacing: 10px;
                    LineEdit {
                        placeholder-text: "输入或粘贴要翻译的文本…";
                        text <=> root.source-text;
                        horizontal-stretch: 1;
                    }
                    Button {
                        text: "翻译";
                        primary: true;
                        clicked => { root.translate(); }
                    }
                }
            }
            GroupBox {
                title: "翻译结果";
                Text {
                    text: root.result-text;
                    wrap: word-wrap;
                    vertical-stretch: 1;
                    horizontal-alignment: left;
                    vertical-alignment: top;
                }
            }
            Text {
                text: root.status-text;
                font-size: 12px;
                color: #64748b;
                wrap: word-wrap;
                horizontal-alignment: left;
            }
        }
    }
}

fn main() -> Result<(), slint::PlatformError> {
    let ui = AppWindow::new()?;
    let settings = BootstrapSettings::default();
    ui.set_status_text(
        format!(
            "Rust bootstrap · 默认服务: {} · 全局热键默认关闭",
            settings.enabled_services.join(", ")
        )
        .into(),
    );
    let weak = ui.as_weak();
    ui.on_translate(move || {
        let Some(ui) = weak.upgrade() else { return };
        let input = ui.get_source_text().to_string();
        if input.trim().is_empty() {
            ui.set_result_text("请先输入要翻译的文本".into());
            return;
        }
        ui.set_status_text("正在通过 Rust 有道实现翻译…".into());
        let weak = weak.clone();
        // Network I/O never blocks the UI thread. Slint Weak is thread-safe and
        // upgrade_in_event_loop schedules the completion back on the UI queue.
        std::thread::spawn(move || {
            let result = YoudaoProvider::new().translate(&TranslationRequest::new(
                input,
                "auto",
                "zh-CHS",
            ));
            let _ = weak.upgrade_in_event_loop(move |ui| match result {
                Ok(result) => {
                    ui.set_result_text(result.text.into());
                    ui.set_status_text("有道 Rust provider · 翻译成功".into());
                }
                Err(error) => {
                    ui.set_result_text(format!("翻译失败：{error}").into());
                    ui.set_status_text("请检查网络连接后重试 · Rust provider".into());
                }
            });
        });
    });
    ui.run()
}
