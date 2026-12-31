use easydict_core::BootstrapSettings;

slint::slint! {
    #[edition = "1.19"]
    import { HorizontalBox, VerticalBox, LineEdit, Button, GroupBox } from "std-widgets.slint";

    export component AppWindow inherits Window {
        title: "Easydict · Rust rewrite";
        width: 720px;
        height: 560px;
        in-out property <string> source-text;
        in-out property <string> result-text: "翻译结果";
        in-out property <string> status-text: "Rust bootstrap · provider bridge not connected yet";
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
                text: "Rust 原生重构启动壳 — 设置与核心模型已迁移";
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
        let input = ui.get_source_text();
        if input.trim().is_empty() {
            ui.set_result_text("请先输入要翻译的文本".into());
            return;
        }
        // Bootstrap boundary: translation providers are migrated behind the
        // TranslationProvider trait in easydict-core. Do not fake a result here.
        ui.set_result_text(format!("待接入 Rust provider：\n{input}").into());
    });
    ui.run()
}
