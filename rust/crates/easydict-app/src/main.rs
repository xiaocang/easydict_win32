#![windows_subsystem = "windows"]

mod accounts;
mod actions;
mod agent_cli;
mod anki;
mod bob;
mod clipboard_monitor;
mod diagnostics;
mod documents;
mod foundry;
mod guide;
mod hover;
mod language_menu;
mod languages;
mod magpie;
mod mdx;
mod mouse;
mod mt_settings;
use diagnostics::{Stage, Trace};
mod hotkey_notice;
mod ocr_worker;
mod orca;
mod panel;
mod preferences;
mod presets;
mod profiles;
mod refinement;
mod region;
mod worker_pipe;
use easydict_mt::Service as MachineTranslation;
use presets::DOUBAO;
mod icons;
mod insertion;
mod markdown;
mod phonetics;
mod requests;
mod saved;
mod speech;
mod suggestions;
mod vision;
use easydict_cache::{DEFAULT_CAPACITY, DEFAULT_TTL_SECONDS, TranslationCache};
use easydict_core::{Language, SettingsFile, TranslationProvider, TranslationRequest};
use easydict_deepl::DeepLProvider;
use easydict_gemini::GeminiProvider;
use easydict_glossary;
use easydict_google::GoogleProvider;
use easydict_history::{
    HistoryEntry, HistoryKind, HistoryStore, MetadataError, import_legacy_history, parse_tag_list,
};
use easydict_openai::{
    ApiFormat, CUSTOM_OPENAI_DEFAULT_MODEL, OLLAMA_DEFAULT_ENDPOINT, OLLAMA_DEFAULT_MODEL,
    OPENAI_DEFAULT_ENDPOINT, OPENAI_DEFAULT_MODEL, OpenAiCompatibleProvider, PromptStyle,
};
use easydict_windows::{clipboard, credentials, hotkey, ocr, selection, tray, tts};
use easydict_youdao::YoudaoProvider;
use raw_window_handle::{HasWindowHandle, RawWindowHandle};
use std::sync::atomic::{AtomicBool, AtomicU8, AtomicU32, AtomicUsize, Ordering};
use std::sync::{Arc, Mutex};

slint::slint! {
    #[edition = "1.19"]
    import { HorizontalBox, VerticalBox, LineEdit, TextEdit, Button, GroupBox, ScrollView, Palette, ComboBox, CheckBox, SpinBox } from "std-widgets.slint";
    import { TimingButton, TimingDialog, TimingRow } from "diagnostics.slint";
    export { TimingRow }
    import { SourceEditor, ResultScroll } from "source.slint";
    import { Ink, Tool, Shapes, Symbol, Card, LanguagePicker, ProviderIcons, ProviderIcon } from "chrome.slint";
    import { GuidePage } from "guide.slint";
    import { SavedPage, Saved, SavedRow, SavedAction, DraftChoice } from "saved.slint";
    import { WindowServices, ServiceOption } from "profiles.slint";
    export { ProviderIcons, Palette, ServiceOption, Saved, SavedRow, SavedAction, DraftChoice }

    component HotkeyNotice inherits Rectangle {
        in property<bool> win-space;
        in-out property<string> message;
        background:#0006;
        init=>{keys.focus();}
        keys:=FocusScope {
            key-pressed(e)=>{
                if e.text==Key.Escape || e.text==Key.Return {root.message="";return accept;}
                return reject;
            }
        }
        TouchArea {}
        Rectangle {
            width:min(390px,parent.width - 28px); height:min(340px,parent.height - 28px,174px + details.preferred-height);
            x:(parent.width - self.width)/2;y:(parent.height - self.height)/2;
            background:Ink.surface;border-radius:12px;border-width:1px;border-color:Ink.edge;
            VerticalLayout {
                padding:18px; spacing:12px;
                Text {text:root.win-space?"Win+空格已启用":"部分快捷键无法使用";font-size:18px;font-weight:600;color:Ink.text;}
                Text {text:root.win-space?"运行期间，Win+空格将触发 Easydict。":"请在设置中更换以下快捷键，或关闭占用它们的程序后重新保存。";wrap:word-wrap;color:Ink.muted;}
                Rectangle {
                    background:Ink.inset;border-radius:8px;vertical-stretch:1;
                    ScrollView {
                        x:10px;y:8px;width:parent.width - 20px;height:parent.height - 16px;
                        VerticalLayout {
                            alignment:start;
                            details:=Text {text:root.message;wrap:word-wrap;color:Ink.text;vertical-alignment:top;horizontal-alignment:left;}
                        }
                    }
                }
                HorizontalLayout { alignment:end; Button {text:"知道了";primary:true;clicked=>{root.message="";}} }
            }
        }
    }

    export struct ActionDraft {glyph:string, key:string, label:string, service:bool, target:string, active:bool, strip:bool, choice:int}
    export struct BobField {key:string,label:string,hint:string,secret:bool,value:string,clear:bool,choices:[string],values:[string],choice:int}
    export struct BobDraft {id:string,label:string,version:string,summary:string,cache:bool,retry:bool,expanded:bool,removed:bool,pending:bool,trusted:bool,valid:bool,fields:[BobField]}
    export struct MtKey {youdao:bool,pair:bool, access-id:string,label:string, hint:string, input:string, clear-key:bool, status:string, ticket:int}
    export struct PresetRow {label:string, value:string, hint:string}
    export struct Suggestion {word:string,dictionary:string}
    export enum DictionaryAction {add,rescan,check,detach,remove}
    export struct DictionaryChoice {removed:bool,automatic-resources:bool,resources-changed:bool,status:string,resources:[string],path:string,pending:bool,id:string,name:string,main:bool,mini:bool,fixed:bool}
    export struct IdleService {provider:string,name:string, automatic:bool}
    export struct SpeechReading {label:string,tag:string,destination:bool}
    export struct Pronunciation {key:string,label:string}
    export enum RevisionAction { context, words, replace, cancel }
    export struct Alternative {offset:int, original:string, replacement:string}
    export struct RevisionUi {scope:string, busy:bool, context:string, message:string, labels:[string], alternatives:[Alternative], confirmed:[string]}
    export struct ServiceRow {revision:RevisionUi,no-result:bool,collapsed:bool,recordings:[Pronunciation],illustrations:[image],dictionary-id:string,dictionary-ticket:int,provider:string,favorite:bool, duration:string,name:string, engine:int, answer:string, busy:bool, success:bool, readings:[SpeechReading], details:string}
    component FoundryHelp inherits VerticalLayout {
        in property<bool> missing;
        in property<bool> busy;
        in property<string> message;
        in property<string> model-name;
        callback recover();
        callback docs();
        spacing:6px;
        Text {text:root.message!="" ? root.message : root.missing ? "安装 Foundry Local 后可重试。" : "启动时会加载 " + root.model-name + "，首次使用可能需要下载模型。";wrap:word-wrap;color:Ink.muted;}
        HorizontalLayout {
            spacing:6px;
            Button {text:root.busy?"取消准备":root.missing?"重新检测":"启动并重试";clicked=>{root.recover();}}
            if !root.busy: Button {text:"安装指南";clicked=>{root.docs();}}
            Rectangle {horizontal-stretch:1;}
        }
    }
    component InsertTool inherits Tool {
        in property<int> slot;
        in property<int> feedback;
        in property<bool> failed;
        label:feedback==slot ? (failed?"回填失败":"已发送粘贴") : "回填到来源窗口";
        shape:feedback==slot ? (failed?Shapes.close:"M4 12 L10 18 L21 6") : "M10 5 L3 12 L10 19 M3 12 H16 Q21 12 21 7 V4";
        checked:feedback==slot;
    }
    component SaveTools inherits HorizontalLayout {
        in property<bool> anki;
        in property<bool> prefer-anki;
        in property<bool> starred;
        callback add-note();
        callback favorite();
        private property<bool> note-first:root.anki && root.prefer-anki;
        if !root.note-first: Tool {
            label:root.starred?"取消收藏":"收藏";shape:Shapes.star;checked:root.starred;
            clicked=>{root.favorite();}
        }
        if root.note-first: Button {text:"Anki";clicked=>{root.add-note();}}
        if root.anki: Tool {label:"更多保存操作";shape:Shapes.more;clicked=>{options.show();}}
        options := PopupWindow {
            x:parent.width - self.width;y:parent.height;
            width:152px;height:48px;
            Rectangle {
                background:Ink.surface;border-width:1px;border-color:Ink.edge;border-radius:6px;
                Button {
                    x:6px;y:6px;width:parent.width - 12px;height:parent.height - 12px;
                    text:root.note-first?(root.starred?"取消收藏":"收藏"):"添加到 Anki";
                    clicked=>{options.close();if root.note-first{root.favorite();}else{root.add-note();}}
                }
            }
        }
    }
    export struct MarkdownBlock { cells:[styled-text], heading:int, code:bool, quote:bool, table:bool }
    export global ResultFormatting {
        pure callback format(string) -> [MarkdownBlock];
    }
    component DictionaryText inherits VerticalLayout {
        in property<bool> markdown;
        private property<bool> raw;
        private property<[MarkdownBlock]> blocks:root.markdown ? ResultFormatting.format(root.body) : [];
        changed body => {root.raw=false;}
        in property <[SpeechReading]> readings;
        in property<int> active-reading:-1;
        callback pronounce(int);
        in property <string> body;
        in property <float> scale;
        in property <float> phonetic;
        spacing: 6px;
        for reading[i] in root.readings: HorizontalLayout {
            spacing:4px;
            Text {text:reading.label; color:Ink.accent; font-size:10px * root.scale * root.phonetic;wrap:word-wrap;min-width:0px;vertical-alignment:center;}
            Tool {
                label:root.active-reading==i ? "停止朗读" : "朗读 " + reading.label;
                shape:root.active-reading==i ? Shapes.stop : Shapes.sound;
                checked:root.active-reading==i;
                clicked=>{root.pronounce(i);}
            }
            Rectangle {horizontal-stretch:1;}
        }
        if root.blocks.length>0: HorizontalLayout {
            Rectangle {horizontal-stretch:1;}
            Button {text:root.raw?"显示排版":"查看源码";clicked=>{root.raw=!root.raw;}}
        }
        if !root.raw && root.blocks.length>0: VerticalLayout {
            spacing:6px;
            for block in root.blocks: Rectangle {
                background:block.code || block.quote || block.table ? Ink.surface : transparent;
                border-radius:4px;
                HorizontalLayout {
                    padding:block.code || block.quote || block.table ? 6px : 0px;
                    spacing:6px;
                    if block.quote: Rectangle {width:3px;background:Ink.accent;}
                    for cell in block.cells: StyledText {
                        text:cell;selectable:true;default-color:Ink.text;
                        default-font-family:block.code?"Consolas":"";
                        default-font-size:(block.heading==1?21px:block.heading==2?18px:block.heading>0?16px:14px) * root.scale;
                        vertical-alignment:top;
                        horizontal-stretch:1;min-width:0px;preferred-width:0px;
                    }
                }
            }
        }
        if root.raw || root.blocks.length==0: Text {text:root.body;font-size:14px * root.scale;wrap:word-wrap;vertical-alignment:top;}
    }
    export struct AccountDraft {
        id:string, provider:string, label:string, active:bool, deleted:bool, fresh:bool,
        model:string, endpoint:string, secret:string, clear-key:bool, saved:bool,
        cli:bool, executable:string, consent:bool, effort:string,
        remote:bool, temperature:string, format:int, style:int, prompt:string
    }
    export component AppWindow inherits Window {
        in-out property<string> hotkey-notice;
        in-out property<bool> timing-open;
        in property<bool> timing-live;
        in property<[TimingRow]> timing-rows;
        in property<string> timing-report;
        in property<string> timing-summary;
        in-out property<string> timing-feedback;
        private property<int> timing-slot;
        private property<string> timing-service;
        callback refresh-timing(int);
        callback copy-timing();
        public function inspect-timing(slot:int,service:string) {
            root.timing-slot=slot;
            root.timing-service=service;
            root.timing-feedback="";
            root.timing-open=true;
            root.refresh-timing(slot);
        }
        title: "Easydict · Rust rewrite";
        preferred-width: 720px;
        in property<bool> start-with-guide;
        preferred-height:start-with-guide?760px:600px;
        // WinUI's 400 x 500 minimum includes the native window frame.
        in property<float> minimum-client-width:380;
        in property<float> minimum-client-height:450;
        min-width:root.minimum-client-width * 1px;
        min-height:root.minimum-client-height * 1px;
        in-out property<bool> hide-on-blur;
        in-out property <string> source-text;
        in-out property <[SpeechReading]> readings;
        in-out property<int> speaking-index:-1;
        callback speak-reading(int,int);
        in-out property <string> details;
        in-out property <string> result-text: "";
        in-out property <string> status-text: "就绪";
        in-out property <string> service-name: "Youdao";
        in-out property <string> target-language: "中文";
        in-out property <string> source-language: "自动";
        in-out property <bool> auto-direction;
        callback change-direction(bool);
        in-out property <int> app-icon-style;
        in-out property <bool> pin-window;
        in property <bool> close-to-background:true;
        in property <bool> minimize-to-tray;
        in-out property <bool> tray-available;
        in property <bool> show-pin:true;
        in property <bool> show-ocr:true;
        in property <bool> show-swap:true;
        in property <bool> show-play:true;
        in property<bool> markdown-enabled;
        in property <float> result-scale:1;
        in property <float> phonetic-scale:1.4;
        callback swap-languages();
        in-out property <string> theme-label: "System";
        in-out property <bool> history-has-selection;
        in-out property <bool> history-favorite;
        in-out property <string> query-key;
        in-out property <bool> query-starred;
        in-out property <bool> clipboard-monitoring;
        in-out property <bool> auto-translate;
        in-out property <string> api-key-input;
        in-out property <string> api-key-placeholder;
        in-out property <bool> api-key-enabled;
        always-on-top: root.pin-window;
        callback translate(bool);
        callback insert-newline();
        in property<bool> suggestions-enabled;
        in-out property<[Suggestion]> suggestions;
        in-out property<int> suggestion-index:-1;
        out property<int> caret:source-edit.caret;
        out property<bool> source-focused:source-edit.focused;
        callback suggest(bool)->bool;
        callback accept-suggestion(int);
        callback dismiss-suggestions();
        public function position-source(pos:int){source-edit.position-source(pos);}
        changed source-focused=>{if !root.source-focused {root.dismiss-suggestions();}}
        changed caret=>{if root.suggestions.length>0 {root.dismiss-suggestions();}}
        public function focus-input(){source-edit.focus();}
        callback open-profile(int,string);
        callback submit-profile(int,bool,bool);
        in-out property <bool> grammar-mode;
        in-out property <bool> grammar-fallback;
        in-out property <bool> include-explanations;
        in-out property <string> query-language;
        // -3 idle, -2 source, -1 single answer, otherwise a result slot.
        in-out property<int> speaking-row:-3;
        callback stop-speech(int);
        in-out property<int> recording-row:-1;
        in-out property<int> recording-index:-1;
        callback play-recording(int,int);
        callback stop-recording();
        callback query-dictionary(int);
        callback query-service(int,int,bool);
        in property<bool> ai-context;
        in property<bool> ai-words;
        callback refine(int,RevisionAction,string,int);
        callback use-answer(int,bool);
        in-out property <int> profile-index;
        in-out property <int> next-profile;
        in-out property <bool> screenshot-query;
        in-out property <[ServiceRow]> results;
        in property <bool> hide-empty:true;
        in property <[int]> result-order;
        callback toggle-result(int);
        callback refresh-services();
        callback reload-hover();
        callback reload-languages();
        in property <[int]> language-ids;
        in-out property <int> source-choice;
        in-out property <int> target-choice;
        in-out property<int> recovery-row:-2;
        in-out property<bool> recovery-missing;
        in-out property<bool> recovery-busy;
        in-out property<string> recovery-message;
        in-out property<string> recovery-model;
        callback reset-recovery();
        callback recover-foundry();
        callback foundry-docs();
        callback invalidate-translation();
        callback ocr-translate(bool);
        callback stop-ocr();
        in-out property <bool> ocr-active;
        in-out property <bool> selection-active;
        out property <bool> popup-dark: Ink.dark;
        callback switch-service(int);
        callback switch-target(int);
        in property <[string]> action-names;
        callback execute-action(int);
        callback anki(int);
        in property <bool> anki-enabled;
        in property <bool> anki-first;
        callback refresh-actions();
        callback paste-source();
        callback copy-source();
        out property<int> page-command;
        callback copy-result();
        in-out property<bool> can-insert;
        in-out property<bool> inserting;
        in-out property<int> inserted-row:-2;
        in-out property<bool> insert-failed;
        callback capture-return();
        callback insert-result(int);
        callback speak-result(int);
        callback speak-source();
        callback window-command(bool);
        callback quit-app();
        callback toggle-pin();
        callback cycle-theme();
        callback toggle-history-favorite(int);
        callback cycle-source(int);
        callback toggle-clipboard();
        callback toggle-auto-translate();
        callback save-api-key();
        callback clear-api-key();
        callback open-settings();
        callback open-documents();
        callback open-guide();
        callback leave-guide();
        callback practice(string,int,int);
        callback dismiss-support();
        in-out property<bool> guide-open;
        in-out property<bool> guide-busy;
        in-out property<bool> guide-done;
        in-out property<bool> guide-invite;
        in-out property<string> guide-answer;
        in-out property<string> guide-service;
        in-out property<string> guide-status;
        if root.guide-open: GuidePage {
            width:parent.width;height:parent.height;
            busy:root.guide-busy;completed:root.guide-done;invite:root.guide-invite;
            answer:root.guide-answer;status:root.guide-status;service:root.guide-service;
            translate(t,a,b)=>{root.practice(t,a,b);}
            dismiss=>{root.dismiss-support();}
            settings=>{root.open-settings();}
            leave=>{root.leave-guide();}
        }

        in property <[string]> sources;
        in property <[string]> targets;
        in property <[string]> engines;
        in-out property <int> source-index;
        in-out property <int> target-index;
        in-out property <int> engine-index;
        in-out property <bool> working;
        in-out property <string> duration;
        in-out property <string> answer-service;
        in-out property <string> answer-provider;
        in property <bool> compact;
        in property <[IdleService]> main-services;
        in property <[IdleService]> mini-services;
        in property <[IdleService]> fixed-services;
        private property <[IdleService]> idle-services: root.profile-index==1?root.mini-services:root.profile-index==2?root.fixed-services:root.main-services;
        private property <bool> idle: root.results.length==0 && root.result-text=="" && !root.working;
        out property <bool> wide: root.width >= 960px;
        private property <length> gap: root.compact ? 8px : root.wide?16px:10px;
        private property <length> margin: root.wide ? 24px : 12px;
        private property <int> pane;
        background: Ink.page;
        if Saved.opened && !root.guide-open: SavedPage {
            recognizing:root.ocr-active;
            stop-ocr=>{root.stop-ocr();}
            width:parent.width; height:parent.height;
            settings=>{root.open-settings();}
        }
        function open-saved(favorites:bool) {
            root.pane=0;
            root.hide-on-blur=false;
            Saved.dispatch(favorites?SavedAction.favorites:SavedAction.history,0);
        }
        function submit() {
            root.pane=0;
            if root.working {root.invalidate-translation();}
            else {root.submit-profile(root.next-profile,false,false);}
        }
        Rectangle {
            width:100%; height:100%;
            visible:!root.guide-open && !Saved.opened;
        VerticalLayout {
            x:0px; y:0px;
            width:min(parent.width,1280px);
            height:parent.height;
            padding-left:root.margin;
            padding-right:root.margin;
            padding-top:root.wide?12px:6px;
            padding-bottom:root.margin;
            spacing:root.gap;
            HorizontalLayout {
                height:34px;
                spacing:root.wide?4px:0px;
                if !root.wide && root.show-pin: Tool {header:!root.wide;label:"置顶";shape:Shapes.pin;checked:root.pin-window;clicked=>{root.toggle-pin();}}
                if root.wide: Rectangle {
                    width:166px;
                    border-radius:6px;
                    background:mode.has-hover ? Ink.edge : transparent;
                    Symbol {x:4px; y:2px;width:30px;height:30px;shape:Shapes.globe;tint:Ink.accent;}
                    Text {x:42px;text:"Easydict";font-size:24px;font-weight:600;color:Ink.text;vertical-alignment:center;height:100%;}
                    Symbol {x:146px;y:9px;width:16px;height:16px;shape:Shapes.arrow;tint:Ink.muted;}
                    mode := TouchArea {mouse-cursor:pointer;clicked=>{root.pane=root.pane==3?0:3;}}
                    accessible-role:button;
                    accessible-label:"切换翻译模式";
                    accessible-action-default=>{root.pane=3;}
                }
                Rectangle {horizontal-stretch:1;}
                if root.wide: Rectangle {
                    width:74px;
                    height:34px;
                    border-radius:17px;
                    background:root.ocr-active || root.working ? #0067c0 : #107c10;
                    Rectangle {x:10px;y:13px;width:8px;height:8px;border-radius:4px;background:#fff;}
                    Text {x:23px;text:root.ocr-active?"识别中":root.working?"翻译中":"就绪";color:#fff;font-size:13px;vertical-alignment:center;height:100%;}
                }
                if !root.wide: Tool {header:!root.wide;label:"收藏";shape:Shapes.star;clicked=>{root.open-saved(true);}}
                if root.wide && root.show-pin: Tool {header:!root.wide;label:root.pin-window?"取消置顶":"置顶";shape:Shapes.pin;checked:root.pin-window;clicked=>{root.toggle-pin();}}
                if root.show-ocr || root.ocr-active: Tool {header:!root.wide;
                    label:root.ocr-active?"取消识别":"截图翻译";shape:root.ocr-active?Shapes.close:root.wide?Shapes.scan:Shapes.scissors;
                    captions:root.wide;
                    clicked=>{if root.ocr-active {root.stop-ocr();}else{root.pane=0;root.ocr-translate(false);}}
                }
                Tool {header:!root.wide;label:"更多操作";shape:root.wide?Shapes.more:Shapes.cube;checked:root.pane==2;clicked=>{root.pane=root.pane==2?0:2;}}
                if root.wide: Tool {header:!root.wide;label:"历史";shape:Shapes.history;clicked=>{root.open-saved(false);}}
                if root.wide: Tool {header:!root.wide;label:"收藏";shape:Shapes.star;clicked=>{root.open-saved(true);}}
                Tool {header:!root.wide;label:"设置";shape:root.wide?Shapes.settings:Shapes.sliders;clicked=>{root.open-settings();}}
            }
            if root.pane==3: Card {
                height:60px;
                HorizontalLayout {
                    padding:12px;spacing:8px;
                    Button {text:"文本翻译";primary:true;clicked=>{root.pane=0;source-edit.focus();}}
                    Button {text:"长文档翻译";clicked=>{root.pane=0;root.open-documents();}}
                    Button {text:"快速上手";enabled:!root.ocr-active;clicked=>{root.pane=0;root.open-guide();}}
                }
            }
            if root.pane==2: Card {
                height:(root.wide?146px:226px) + (root.action-names.length>0?40px:0px);
                VerticalLayout {
                    spacing:8px;padding:10px;
                    if !root.wide: HorizontalLayout {
                        spacing:6px;
                        CheckBox {text:"自动双向";checked <=> root.auto-direction;toggled=>{root.change-direction(self.checked);}}
                        Button {text:"历史";clicked=>{root.open-saved(false);}}
                        Button {text:"最小化";clicked=>{root.pane=0;root.window-command(false);}}
                        Button {text:"关闭窗口";clicked=>{root.pane=0;root.window-command(true);}}
                    }
                    if !root.wide: HorizontalLayout {
                        spacing:6px;
                        Button {text:"长文档翻译";clicked=>{root.pane=0;root.open-documents();}}
                        Button {text:"快速上手";clicked=>{root.pane=0;root.open-guide();}}
                        Button {text:"语法纠错";enabled:!root.ocr-active && !root.working && root.source-text!="";clicked=>{root.pane=0;root.submit-profile(root.next-profile,false,true);}}
                    }
                    HorizontalLayout {
                        spacing:8px;
                        CheckBox { text:"剪贴板监听";checked:root.clipboard-monitoring;toggled=>{root.toggle-clipboard();}}
                        CheckBox { text:"自动翻译";checked:root.auto-translate;toggled=>{root.toggle-auto-translate();}}
                        Button { text:"主题 · "+root.theme-label;clicked=>{root.cycle-theme();}}
                        if !root.tray-available: Button {text:"退出";clicked=>{root.quit-app();}}
                        Tool {label:"关闭";shape:Shapes.close;clicked=>{root.pane=0;}}
                    }
                    HorizontalLayout {
                        spacing:8px;
                        Text {text:"翻译引擎";vertical-alignment:center;}
                        ComboBox {model:root.engines;current-index <=> root.engine-index;horizontal-stretch:1;selected(v)=>{root.switch-service(self.current-index);}}
                        Button {text:"翻译服务设置";clicked=>{root.open-settings();}}
                    }
                    if root.action-names.length>0: HorizontalLayout {
                        spacing:8px;
                        Text {text:"文本操作";vertical-alignment:center;}
                        action := ComboBox {model:root.action-names;horizontal-stretch:1;}
                        Button {text:"执行";enabled:root.source-text!="" && !root.ocr-active && action.current-index>=0;clicked=>{root.pane=0;root.execute-action(action.current-index);}}
                    }
                    HorizontalLayout {
                        spacing:8px;
                        LineEdit {placeholder-text:root.api-key-placeholder;input-type:password;text <=> root.api-key-input;enabled:root.api-key-enabled;horizontal-stretch:1;}
                        Button {text:"保存密钥";enabled:root.api-key-enabled;clicked=>{root.save-api-key();}}
                        Button {text:"清除密钥";enabled:root.api-key-enabled;clicked=>{root.clear-api-key();}}
                    }
                }
            }
            content := Rectangle {
                vertical-stretch:1;
                property <length> left-width: root.wide ? 360px : self.width;
                property <length> left-height: root.wide ? self.height : min(max(122px,self.height - root.gap),max(150px,min(222px,self.height * 0.46)));
                VerticalLayout {
                    x:0px;y:0px;
                    width:content.left-width;
                    height:content.left-height;
                    spacing:root.gap;
                    Card {
                        background:root.wide?Ink.surface:Ink.inset;
                        border-width:root.wide?1px:0px;
                        vertical-stretch:1;
                        VerticalLayout {
                            padding:root.wide?12px:6px;spacing:2px;
                            if root.wide: HorizontalLayout {
                                height:32px;
                                Text {text:"原文";font-size:16px;font-weight:600;color:Ink.muted;vertical-alignment:center;}
                                Tool {label:"快速上手";shape:Shapes.help;enabled:!root.ocr-active;clicked=>{root.open-guide();}}
                                Rectangle {horizontal-stretch:1;}
                                if root.source-text!="": Tool {label:"复制原文";shape:Shapes.copy;enabled:!root.ocr-active;clicked=>{root.copy-source();}}
                                Tool {label:"粘贴";shape:root.source-text==""?Shapes.copy:Shapes.paste;captions:true;enabled:!root.ocr-active;clicked=>{root.paste-source();}}
                                if root.show-play: Tool {label:root.speaking-row == -2 ? "停止朗读" : "朗读原文";shape:root.speaking-row == -2 ? Shapes.stop : Shapes.play;enabled:root.source-text!="" && !root.ocr-active;clicked=>{root.speak-source();}}
                                if root.source-text!="": Tool {label:"清空原文";shape:Shapes.close;enabled:!root.ocr-active;clicked=>{root.source-text="";root.invalidate-translation();root.result-text="";source-edit.focus();}}
                            }
                            source-edit := SourceEditor {
                                suggestion-count:root.suggestions.length;
                                selected <=> root.suggestion-index;
                                accept-suggestion(i)=>{root.accept-suggestion(i);}
                                dismiss-suggestions=>{root.dismiss-suggestions();}
                                text <=> root.source-text;
                                placeholder-text:root.wide?"输入或粘贴要翻译的文本…":"";
                                enabled:!root.ocr-active;
                                newline=>{root.insert-newline();}
                                submit=>{if !root.working && !root.suggest(true) {root.submit();}}
                                page(direction)=>{root.page-command=direction * (abs(root.page-command) + 1);}
                                edited=>{root.invalidate-translation();root.profile-index=root.next-profile;root.suggest(false);}
                            }
                            if !root.wide: HorizontalLayout {
                                height:34px;
                                if root.show-play: Tool {label:root.speaking-row == -2 ? "停止朗读" : "朗读原文";shape:root.speaking-row == -2 ? Shapes.stop : Shapes.sound;enabled:root.source-text!="" && !root.ocr-active;clicked=>{root.speak-source();}}
                                if root.source-text!="": Tool {label:"复制原文";shape:Shapes.copy;enabled:!root.ocr-active;clicked=>{root.copy-source();}}
                                Tool {label:"粘贴";shape:root.source-text==""?Shapes.copy:Shapes.paste;enabled:!root.ocr-active;clicked=>{root.paste-source();}}
                                Rectangle {horizontal-stretch:1;}
                                if root.source-text!="": Tool {label:"清空原文";shape:Shapes.close;enabled:!root.ocr-active;clicked=>{root.source-text="";root.invalidate-translation();source-edit.focus();}}
                                if root.source-text!="" || root.working: Button {text:root.working?"取消":"翻译";primary:true;enabled:!root.ocr-active;clicked=>{root.submit();}}
                            }
                        }
                    }
                    Rectangle {
                        height:38px;
                        border-radius:10px;background:root.wide?transparent:Ink.inset;
                        HorizontalLayout {
                            spacing:6px;
                            LanguagePicker {flat:!root.wide;choices:root.sources;index <=> root.source-choice;display:root.auto-direction || root.source-language=="自动"?"自动检测":"";picked(i)=>{root.cycle-source(i == 0 ? 0 : root.language-ids[i - 1]);}}
                            if root.show-swap && !root.grammar-mode: Tool {shape:Shapes.swap;label:"交换语言";enabled:!root.ocr-active;clicked=>{root.swap-languages();}}
                            LanguagePicker {flat:!root.wide;choices:root.targets;index <=> root.target-choice;display:root.auto-direction?"自动选择":"";picked(i)=>{if i == 0 { root.change-direction(true); } else { root.switch-target(root.language-ids[i - 1] - 1); }}}
                            if root.wide: Button {text:root.working?"取消":"翻译";enabled:!root.ocr-active;primary:true;clicked=>{root.submit();}}
                        }
                    }
                    if root.wide: HorizontalLayout {
                        height:32px;
                        spacing:6px;
                        CheckBox {text:"自动双向";checked <=> root.auto-direction;toggled=>{root.change-direction(self.checked);}}
                        Rectangle {horizontal-stretch:1;}
                        Button {text:"语法纠错";enabled:!root.ocr-active && !root.working && root.source-text!="";clicked=>{root.submit-profile(root.next-profile,false,true);}}
                    }
                }
                if !root.wide && root.idle: ResultScroll {
                    page-command:root.page-command;
                    y:content.left-height + root.gap;
                    width:parent.width;height:parent.height - self.y;
                    VerticalLayout {
                        spacing:10px;alignment:start;
                        if root.idle-services.length==0: Button {text:"选择翻译服务";clicked=>{root.open-settings();}}
                        for service in root.idle-services: idle-card := Rectangle {
                            private property<bool> expanded;
                            accessible-role:button;
                            accessible-label:service.name;
                            accessible-expanded:self.expanded;
                            accessible-action-default=>{self.expanded=!self.expanded;}
                            height:self.expanded?78px:40px;
                            background:Ink.inset;border-radius:10px;
                            HorizontalLayout {
                                y:0px;height:40px;padding-left:12px;padding-right:12px;spacing:12px;
                                ProviderIcon {provider:service.provider;size:20px;}
                                Text {text:service.name;font-size:15px;font-weight:600;vertical-alignment:center;color:Ink.text;horizontal-stretch:1;}
                                Symbol {y:12px;shape:idle-card.expanded?Shapes.arrow:Shapes.left;width:16px;height:16px;}
                            }
                            TouchArea {y:0px;height:40px;mouse-cursor:pointer;clicked=>{parent.expanded=!parent.expanded;}}
                            if idle-card.expanded: HorizontalLayout {
                                y:40px;height:34px;padding-left:46px;padding-right:12px;
                                Text {text:service.automatic?"提交后自动翻译":"提交后点击查询";color:Ink.muted;vertical-alignment:center;horizontal-stretch:1;}
                                Button {text:"服务设置";clicked=>{root.open-settings();}}
                            }
                        }
                    }
                }
                if root.wide || !root.idle: Card {
                    border-width:root.wide?1px:0px;
                    background:root.wide?Ink.surface:transparent;
                    x:root.wide ? content.left-width + 16px : 0px;
                    y:root.wide ? 0px : content.left-height + root.gap;
                    width:parent.width - self.x;
                    height:parent.height - self.y;
                    VerticalLayout {
                        padding:root.wide?12px:0px;
                        spacing:6px;
                        HorizontalLayout {
                            height:34px;
                            Text {text:root.grammar-mode?"语法纠错":"翻译结果";font-size:16px;font-weight:600;color:Ink.muted;vertical-alignment:center;}
                            if root.width>=480px && root.profile-index!=0: Text {text:root.profile-index==1?"  /  Mini":"  /  固定窗口";vertical-alignment:center;color:Ink.muted;}
                            Rectangle {horizontal-stretch:1;}
                            if root.query-key!="": Button {
                                text: root.width<480px ? (root.query-starred?"★":"☆") : root.query-starred ? "★ 已收藏本次查询" : "☆ 收藏本次查询";
                                accessible-label:"收藏本次查询";
                                enabled: Saved.cleaning==0;
                                clicked => { Saved.dispatch(SavedAction.query-favorite,0); }
                            }
                            if root.results.length==0 && root.history-has-selection && !root.working: SaveTools {
                                anki:root.anki-enabled;prefer-anki:root.anki-first;starred:root.history-favorite;
                                favorite=>{root.toggle-history-favorite(-1);}
                                add-note=>{root.anki(-1);}
                            }
                            if root.can-insert && root.results.length==0 && root.history-has-selection && !root.working: InsertTool {slot:-1;feedback:root.inserted-row;failed:root.insert-failed;enabled:!root.inserting;clicked=>{root.insert-result(-1);}}
                            if root.results.length==0 && root.result-text!="": Tool {shape:Shapes.copy;label:"复制译文";clicked=>{root.copy-result();}}
                            if root.results.length==0 && root.result-text!="": Tool {shape:root.speaking-row == -1 && root.speaking-index == -1 ? Shapes.stop : Shapes.play;label:root.speaking-row == -1 && root.speaking-index == -1 ? "停止朗读" : "朗读译文";clicked=>{root.speak-result(-1);}}
                        }
                        if root.grammar-fallback: Text {text:"没有可用的纠错服务，已切换到其他语言翻译";wrap:word-wrap;color:Ink.muted;}
                        if root.results.length==0 && root.result-text=="" && !root.working: Text {
                            text:"译文将在这里显示";font-size:14px;color:Ink.muted;
                            horizontal-alignment:center;vertical-alignment:center;vertical-stretch:1;
                        }
                        if root.results.length==0 && (root.result-text!="" || root.working): ResultScroll {
                            page-command:root.page-command;
                            vertical-stretch:1;
                            Rectangle {
                                background:Ink.inset;border-radius:7px;
                                height:single.preferred-height;
                                single := VerticalLayout {
                                    padding:12px;spacing:8px;
                                    HorizontalLayout {
                                        if root.answer-provider!="": ProviderIcon {provider:root.answer-provider;}
                                        Text {text:root.answer-service!=""?root.answer-service:root.service-name;font-weight:600;font-size:12px * root.result-scale;horizontal-stretch:1;}
                                        if root.working || root.duration!="": TimingButton {label:root.working?"诊断…":root.duration;inspect=>{root.inspect-timing(-1,root.answer-service);}}
                                    }
                                    if root.recovery-row == -1: FoundryHelp {missing:root.recovery-missing;busy:root.recovery-busy;message:root.recovery-message;model-name:root.recovery-model;recover=>{root.recover-foundry();}docs=>{root.foundry-docs();}}
                                    DictionaryText {markdown:root.markdown-enabled && root.history-has-selection && !root.working && root.details=="";scale:root.result-scale;phonetic:root.phonetic-scale;readings:root.readings;active-reading:root.speaking-row == -1 ? root.speaking-index : -1;pronounce(i)=>{root.speak-reading(-1,i);}body:root.details!=""?root.details:root.result-text;}
                                }
                            }
                        }
                        if root.results.length>0: ResultScroll {
                            page-command:root.page-command;
                            vertical-stretch:1;
                            VerticalLayout {
                                spacing:8px;alignment:start;
                                for original[i] in root.results: result-card := Rectangle {
                                    private property <int> slot: root.result-order.length==root.results.length ? root.result-order[i] : i;
                                    private property <ServiceRow> item: root.results[self.slot];
                                    private property <bool> demoted: root.hide-empty && self.item.no-result;
                                    private property <bool> closed: self.demoted || self.item.collapsed;
                                    opacity:self.demoted ? 0.5 : 1;
                                    background:Ink.inset;border-radius:10px;
                                    height:service-content.preferred-height;
                                    service-content := VerticalLayout {
                                        padding:10px;spacing:6px;
                                        HorizontalLayout {
                                            spacing:4px;
                                            if result-card.item.provider!="": ProviderIcon {provider:result-card.item.provider;size:20px;}
                                            Rectangle {
                                                min-width:0px;horizontal-stretch:1;min-height:24px;
                                                Text {x:0px;width:parent.width;horizontal-alignment:left;text:result-card.item.name;overflow:elide;font-size:12px * root.result-scale;font-weight:600;vertical-alignment:center;}
                                                if !result-card.demoted && result-card.item.answer!="": TouchArea {
                                                    mouse-cursor:pointer;
                                                    clicked=>{root.toggle-result(result-card.slot);}
                                                }
                                            }
                                            if result-card.item.busy || result-card.item.duration!="": TimingButton {
                                                label:result-card.item.busy?"诊断…":result-card.demoted?"无结果 · "+result-card.item.duration:result-card.item.duration;
                                                inspect=>{root.inspect-timing(result-card.slot,result-card.item.name);}
                                            }
                                            if result-card.item.success && result-card.item.answer!="": SaveTools {
                                                anki:root.anki-enabled;prefer-anki:root.anki-first;starred:result-card.item.favorite;
                                                favorite=>{root.toggle-history-favorite(result-card.slot);}
                                                add-note=>{root.anki(result-card.slot);}
                                            }
                                            if root.can-insert && result-card.item.success && !result-card.item.busy && result-card.item.answer!="": InsertTool {slot:result-card.slot;feedback:root.inserted-row;failed:root.insert-failed;enabled:!root.inserting;clicked=>{root.insert-result(result-card.slot);}}
                                            if result-card.item.success: Tool {label:"复制";shape:Shapes.copy;clicked=>{root.use-answer(result-card.slot,false);}}
                                            if result-card.item.success: Tool {label:root.speaking-row == result-card.slot && root.speaking-index == -1 ? "停止朗读" : "朗读";shape:root.speaking-row == result-card.slot && root.speaking-index == -1 ? Shapes.stop : Shapes.play;clicked=>{root.use-answer(result-card.slot,true);}}
                                            if !result-card.demoted && (result-card.item.engine>=0 || result-card.item.dictionary-id!=""): Button {text:result-card.item.busy?"翻译中…":result-card.item.success?"重试":"查询";enabled:!result-card.item.busy && !root.ocr-active && !(root.recovery-busy && root.recovery-row==result-card.slot);clicked=>{if result-card.item.dictionary-id!="" {root.query-dictionary(result-card.slot);}else{root.query-service(result-card.item.engine,result-card.slot,root.screenshot-query);}}}
                                            if !result-card.demoted && result-card.item.answer!="": Tool {
                                                label:result-card.closed?"展开结果":"折叠结果";
                                                shape:result-card.closed?Shapes.left:Shapes.arrow;
                                                clicked=>{root.toggle-result(result-card.slot);}
                                            }
                                        }
                                        if !result-card.closed && (result-card.item.recordings.length>0 || result-card.item.illustrations.length>0): VerticalLayout {
                                            for sound[j] in result-card.item.recordings: Button {
                                                text: root.recording-row==result-card.slot && root.recording-index==j ? "停止播放" : "词典发音 · " + sound.label;
                                                enabled:result-card.item.success && !root.ocr-active;
                                                clicked=>{root.play-recording(result-card.slot,j);}
                                            }
                                            for picture in result-card.item.illustrations: Image {
                                                source:picture;
                                                height:min(220px,picture.height * 1px);
                                                image-fit:contain;
                                                horizontal-stretch:1;
                                            }
                                        }
                                        if !result-card.closed && root.recovery-row==result-card.slot: FoundryHelp {missing:root.recovery-missing;busy:root.recovery-busy;message:root.recovery-message;model-name:root.recovery-model;recover=>{root.recover-foundry();}docs=>{root.foundry-docs();}}
                                        if !result-card.closed && result-card.item.answer!="": DictionaryText {markdown:root.markdown-enabled && result-card.item.dictionary-id=="" && result-card.item.success && !result-card.item.busy && result-card.item.details=="";scale:root.result-scale;phonetic:root.phonetic-scale;readings:result-card.item.readings;active-reading:root.speaking-row == result-card.slot ? root.speaking-index : -1;pronounce(i)=>{root.speak-reading(result-card.slot,i);}body:result-card.item.details!=""?result-card.item.details:result-card.item.answer;}
                                        if !result-card.closed && result-card.item.success && result-card.item.revision.scope!="" && (root.ai-context || root.ai-words): VerticalLayout {
                                            spacing:5px;
                                            if root.ai-context: HorizontalLayout {
                                                spacing:6px;
                                                context-input := LineEdit {horizontal-stretch:1;placeholder-text:"添加语境，例如金融或河流";text:result-card.item.revision.context;enabled:!result-card.item.revision.busy;}
                                                Button {text:"应用语境";enabled:!result-card.item.revision.busy;clicked=>{root.refine(result-card.slot,RevisionAction.context,context-input.text,-1);}}
                                            }
                                            if root.ai-words && !result-card.item.revision.busy && result-card.item.revision.labels.length>0: HorizontalLayout {
                                                spacing:6px;
                                                candidate := ComboBox {horizontal-stretch:1;model:result-card.item.revision.labels;current-index:0;}
                                                Button {text:"替换措辞";clicked=>{root.refine(result-card.slot,RevisionAction.replace,"",candidate.current-index);}}
                                            }
                                            if result-card.item.revision.busy || result-card.item.revision.message!="" || (root.ai-words && result-card.item.revision.labels.length==0): HorizontalLayout {
                                                spacing:6px;
                                                Text {text:result-card.item.revision.message;color:Ink.muted;wrap:word-wrap;vertical-alignment:center;horizontal-stretch:1;}
                                                if result-card.item.revision.busy: Button {text:"取消";clicked=>{root.refine(result-card.slot,RevisionAction.cancel,"",-1);}}
                                                if !result-card.item.revision.busy && root.ai-words: Button {text:"获取候选词";clicked=>{root.refine(result-card.slot,RevisionAction.words,"",-1);}}
                                            }
                                        }
                                    }
                                }
                            }
                        }
                    }
                }
            }
            if root.status-text!="" && (root.wide || !root.idle || root.status-text!="就绪"): Text {text:root.status-text;font-size:12px * root.result-scale;color:Ink.muted;wrap:word-wrap;max-height:42px;overflow:elide;}
        }
        }
        if root.suggestions.length>0 && root.source-focused && !Saved.opened && !root.guide-open && !root.ocr-active: Rectangle {
            x:source-edit.absolute-position.x;
            y:max(0px,min(source-edit.absolute-position.y + source-edit.caret-bottom,root.height - self.height - 8px));
            width:min(source-edit.width,420px);
            height:root.suggestions.length * 32px + 8px;
            background:Ink.surface;border-color:Ink.edge;border-radius:8px;border-width:1px;
            for row[i] in root.suggestions: Rectangle {
                x:4px;y:4px + i * 32px;width:parent.width - 8px;height:32px;border-radius:5px;
                background:i==root.suggestion-index?Ink.accent:touch.has-hover?Ink.inset:transparent;
                accessible-role:button;accessible-label:row.word+" "+row.dictionary;
                accessible-action-default=>{root.accept-suggestion(i);}
                HorizontalLayout {
                    padding-left:8px;padding-right:8px;spacing:8px;
                    Text {text:row.word;horizontal-stretch:1;overflow:elide;color:i==root.suggestion-index?Ink.page:Ink.text;}
                    Text {text:row.dictionary;max-width:parent.width * 0.38;overflow:elide;font-size:12px;color:i==root.suggestion-index?Ink.page:Ink.muted;}
                }
                touch:=TouchArea {clicked=>{root.accept-suggestion(i);}}
            }
        }
        if root.timing-open: TimingDialog {
            width:parent.width;height:parent.height;
            service:root.timing-service;summary:root.timing-summary;rows:root.timing-rows;
            feedback:root.timing-feedback;live:root.timing-live;
            refresh=>{root.refresh-timing(root.timing-slot);}
            copy-report=>{root.copy-timing();}
            dismiss=>{root.timing-open=false;}
        }
        if root.hotkey-notice!="": HotkeyNotice {width:parent.width;height:parent.height;message<=>root.hotkey-notice;}
    }

    export global CopilotAccess {
        in-out property<int> scope:-2;
        in-out property<bool> busy;
        in-out property<bool> authenticated;
        in-out property<string> login;
        in-out property<string> status;
        in-out property<string> code;
        in-out property<[string]> choices;
        in-out property<[string]> models;
        callback request(int,int);
        callback choose(int);
        callback open();
        callback reset();
    }
    component CopilotPanel inherits VerticalLayout {
        in property<int> slot;
        in property<bool> granted;
        private property<bool> here:CopilotAccess.scope==slot;
        private property<bool> signed:here && CopilotAccess.authenticated;
        private property<bool> confirming;
        changed signed => {confirming=false;}
        spacing:6px;
        HorizontalLayout {
            spacing:6px;
            if !root.signed: Button {text:"登录 GitHub";enabled:root.granted && !CopilotAccess.busy;clicked=>{CopilotAccess.request(root.slot,1);}}
            Button {text:"检查登录并刷新模型";enabled:root.granted && !CopilotAccess.busy;clicked=>{root.confirming=false;CopilotAccess.request(root.slot,0);}}
            if root.signed && CopilotAccess.login!="": Button {text:"退出登录";enabled:root.granted && !CopilotAccess.busy;clicked=>{root.confirming=true;}}
            if root.here && CopilotAccess.busy: Button {text:"取消";clicked=>{CopilotAccess.reset();}}
        }
        if root.signed && root.confirming: VerticalLayout {
            Text {text:"退出 " + CopilotAccess.login + " 会影响共用此 Copilot CLI 登录的所有配置。确定退出？";wrap:word-wrap;}
            HorizontalLayout {
                Button {text:"确定退出";clicked=>{root.confirming=false;CopilotAccess.request(root.slot,2);}}
                Button {text:"返回";clicked=>{root.confirming=false;}}
            }
        }
        if root.here && CopilotAccess.status!="": Text {text:CopilotAccess.status;wrap:word-wrap;}
        if root.here && CopilotAccess.code!="": HorizontalLayout {
            spacing:6px;
            LineEdit {text:CopilotAccess.code;read-only:true;horizontal-stretch:1;}
            Button {text:"打开 GitHub 验证页面";clicked=>{CopilotAccess.open();}}
        }
        if root.here && CopilotAccess.choices.length>0: HorizontalLayout {
            choice := ComboBox {model:CopilotAccess.choices;current-index:0;horizontal-stretch:1;}
            Button {text:"使用此账户";clicked=>{CopilotAccess.choose(choice.current-index);}}
        }
    }
    export struct MenuLanguage {label:string, selected:bool}
    export component SettingsWindow inherits Window {
        in-out property <[MenuLanguage]> available-languages;
        in-out property <int> language-count;
        in-out property <[string]> preferred-labels;
        in-out property <int> preferred-first;
        in-out property <int> preferred-second;
        in-out property <int> first-choice;
        in-out property <int> second-choice;
        callback prefer-language(bool,int);
        in-out property <bool> languages-open;
        in-out property <bool> languages-dirty;
        callback toggle-language(int);
        callback reset-languages(bool);
        in-out property<bool> suggestions-enabled;
        in-out property<[DictionaryChoice]> dictionaries;
        in property<string> dictionary-status;
        in property<bool> importing;
        callback import-dictionary();
        callback dictionary-action(DictionaryAction,int,int);
        in property<int> dictionary-generation;
        in-out property<int> dictionary-open:-1;
        title: "Easydict · 设置";
        width: 640px;
        height: 640px;
        in-out property <string> gemini-model: "gemini-2.5-flash";
        in-out property <[AccountDraft]> accounts;
        in-out property <[string]> account-labels;
        in-out property <[string]> account-providers;
        in-out property <int> account-index;
        in-out property <bool> account-open;
        in-out property <int> account-task;
        in-out property <int> account-ticket;
        in-out property <string> account-status;
        in-out property <[string]> account-models;
        callback account-action(bool);
        callback reset-account-action();
        function model-edited() {
            if root.account-task==1 { root.reset-account-action(); } else if root.account-task==0 {root.account-status="";}
        }
        in-out property <string> account-error;
        callback add-account(int);
        in-out property<bool> claude-enabled;
        in-out property<bool> claude-consent;
        in-out property<string> claude-model;
        in-out property<string> claude-path;
        in-out property<bool> copilot-enabled;
        in-out property<bool> copilot-consent;
        in-out property<string> copilot-model;
        in-out property<string> copilot-path;
        in-out property<bool> codex-enabled;
        in-out property<bool> codex-consent;
        in-out property<string> codex-model;
        in-out property<string> codex-path;
        in-out property<string> codex-effort;
        in-out property <string> magpie-url;
        in-out property <string> magpie-model;
        in-out property <string> magpie-key;
        in-out property <bool> magpie-clear;
        in-out property <bool> magpie-remote;
        in-out property <[string]> magpie-models;
        in-out property <int> magpie-ticket;
        in-out property <string> magpie-status;
        callback discover-magpie();
        callback cancel-magpie();
        in-out property <bool> magpie-busy;
        in-out property <string> foundry-url;
        in-out property <string> foundry-model;
        in-out property <int> local-provider;
        in-out property <int> nllb-device;
        in-out property <bool> nllb-busy;
        in-out property <bool> nllb-installed;
        in-out property <string> nllb-status;
        callback download-nllb();
        in-out property <bool> foundry-busy;
        in-out property <string> foundry-status;
        in-out property <[string]> foundry-models;
        callback connect-foundry(bool);
        callback cancel-foundry();
        in-out property <string> ollama-endpoint: "http://localhost:11434/v1/chat/completions";
        in-out property <string> ollama-model: "llama3.2";
        in-out property <string> ollama-prompt-label: "Standard";
        in-out property <string> ollama-custom-prompt;
        in-out property <bool> deep-l-use-free-api: true;
        in-out property <bool> deep-l-use-quality-optimized;
        in-out property<bool> ai-context;
        in-out property<bool> ai-words;
        in-out property <bool> grammar-explanations;
        in-out property <bool> compact-mode;
        in-out property <bool> hide-empty:true;
        callback browser-support(bool,bool);
        pure callback icon-preview(int, bool) -> image;
        in-out property <int> app-icon-style;
        in-out property <int> tray-style;
        in-out property <bool> history-enabled;
        in-out property <int> history-days;
        in-out property <bool> confirming-clear;
        in-out property <bool> cleaning-history;
        in-out property <string> history-status;
        callback cleanup-history(int);
        in-out property <bool> close-to-background;
        in property <bool> tray-available;
        in-out property <bool> minimize-to-tray;
        in-out property <bool> tray-on-startup;
        in-out property <bool> integration-busy;
        in-out property <bool> startup-enabled;
        in-out property <bool> startup-original;
        in-out property <bool> startup-editable;
        in-out property <bool> protocol-enabled;
        in-out property <bool> protocol-original;
        in-out property <bool> protocol-editable;
        in-out property <bool> shell-menu-enabled;
        in-out property <bool> shell-menu-original;
        in-out property <bool> shell-menu-editable;
        in-out property <string> integration-note;
        in-out property <bool> show-pin;
        in-out property <bool> show-ocr;
        in-out property <bool> show-play;
        in-out property <bool> show-swap;
        in-out property<bool> markdown-enabled;
        in-out property <int> result-percent;
        in-out property <int> phonetic-percent;
        in-out property <bool> auto-play-translation;
        in-out property <[string]> voice-labels;
        in-out property <[string]> voice-ids;
        in-out property <int> voice-index;
        in-out property <int> speed-index;
        in-out property <bool> voice-loading;
        in-out property <bool> previewing;
        in-out property <string> speech-error;
        callback refresh-voices();
        callback preview-voice();
        callback stop-preview();
        in-out property <bool> mini-enabled;
        in-out property <bool> fixed-enabled;
        in-out property <string> mini-key;
        in-out property <string> fixed-key;
        in-out property <bool> edit-services;
        in-out property <bool> bob-network;
        in-out property <bool> bob-busy;
        in-out property <bool> bob-open;
        in-out property <bool> bob-ready;
        in-out property <string> bob-status;
        in-out property <[BobDraft]> bob-rows;
        callback bob-action(bool);
        in-out property <bool> international-enabled: true;
        in-out property <bool> proxy-enabled;
        in-out property <string> proxy-uri;
        in-out property <bool> proxy-bypass-local;
        in-out property <bool> proxy-bypass-china;
        in-out property <[ServiceOption]> main-options;
        in-out property <[ServiceOption]> mini-options;
        in-out property <[ServiceOption]> fixed-options;
        callback move-service(int,int,int);
        in-out property <bool> show-hotkey-enabled;
        in-out property <string> show-hotkey: "Ctrl+Alt+T";
        in-out property <bool> selection-hotkey-enabled;
        in-out property <bool> ocr-hotkey-enabled;
        in-out property <bool> silent-ocr-hotkey-enabled;
        in-out property <string> ocr-hotkey;
        in-out property <string> silent-ocr-hotkey;
        in-out property <bool> native-snip;
        in-out property <string> ocr-language;
        in-out property <[ActionDraft]> action-rows;
        in-out property <bool> actions-open;
        in-out property <bool> actions-dirty;
        in property <[string]> action-services;
        callback edit-action(int,int);
        callback configure-anki();
        in-out property <bool> mouse-enabled;
        in-out property <int> mouse-delay;
        in-out property <string> mouse-excluded;
        in-out property <string> mouse-copy-apps;
        in-out property <bool> hover-enabled;
        in-out property <int> hover-key;
        in-out property <int> hover-delay;
        in-out property <bool> hover-ocr;
        in-out property <int> hover-service;
        in-out property <[string]> hover-services;
        in-out property <[string]> hover-ids;
        in-out property <[string]> ocr-tags: ["auto"];
        in-out property <[string]> ocr-labels: ["跟随系统","自定义语言标签"];
        in-out property <int> ocr-index;
        in-out property <bool> loading-ocr-languages;
        callback refresh-ocr-languages();
        in-out property <int> vision-engine;
        in-out property <string> vision-endpoint;
        in-out property <string> vision-model;
        in-out property <string> vision-key;
        in-out property <string> vision-prompt;
        in-out property <bool> forget-key;
        in-out property <bool> vision-think;
        in-out property <bool> allow-image;
        in-out property <string> selection-hotkey: "Ctrl+Alt+D";
        in-out property <string> custom-openai-endpoint;
        in-out property <string> custom-openai-model: "gpt-3.5-turbo";
        in-out property <string> openai-endpoint: "https://api.openai.com/v1/responses";
        callback orca-action();
        callback orca-refresh();
        in-out property <bool> orca-refreshing;
        callback cancel-orca();
        callback orca-choose(string);
        in-out property <bool> orca-signed;
        in-out property <bool> orca-busy;
        in-out property <string> orca-profile;
        in-out property <string> orca-status;
        in-out property <[string]> orca-models;
        in-out property <[PresetRow]> preset-rows;
        in-out property <[MtKey]> mt-keys;
        in-out property <bool> youdao-official;
        in-out property <string> formula-font;
        in-out property <string> formula-char;
        in-out property <bool> edit-formula;
        callback test-mt(int);
        in-out property <string> doubao-endpoint;
        pure callback detected-openai(string)->string;
        in-out property <int> openai-format;
        in-out property <string> openai-temperature:"0.3";
        in-out property <string> openai-model: "gpt-6-luna";
        in-out property<string> hotkey-notice;
        in-out property<bool> win-space-enabled;
        pure callback is-win-space(string)->bool;
        out property<bool> uses-win-space:
            (root.show-hotkey-enabled && root.is-win-space(root.show-hotkey)) ||
            (root.selection-hotkey-enabled && root.is-win-space(root.selection-hotkey)) ||
            (root.ocr-hotkey-enabled && root.is-win-space(root.ocr-hotkey)) ||
            (root.silent-ocr-hotkey-enabled && root.is-win-space(root.silent-ocr-hotkey)) ||
            (root.mini-enabled && root.is-win-space(root.mini-key)) ||
            (root.fixed-enabled && root.is-win-space(root.fixed-key));
        in-out property <string> settings-status: "修改后点击保存，立即应用到后续翻译。";
        callback save-settings();
        callback cycle-ollama-prompt();
        in-out property <int> pp-model:1;
        in-out property <int> pp-threads:4;
        in-out property <bool> pp-gpu;
        in-out property <bool> pp-fallback:true;
        in-out property <bool> pp-installed;
        in-out property <bool> model-busy;
        in-out property <bool> cancelling;
        in-out property <float> download-ratio;
        in-out property <string> pp-status;
        callback download();
        callback inspect-model();
        callback test-model();
        callback remove-model();
        in-out property <bool> confirm-remove;
        in-out property <string> test-output;

        ScrollView {
            VerticalBox {
            padding: 20px;
            spacing: 12px;

            HorizontalLayout {
                Text { text:"引擎设置"; font-size:24px; font-weight:700; color:#155e75; vertical-alignment:center; }
                Button { text:root.languages-open ? "收起语言列表" : "可用语言  ·  " + root.language-count;
                    clicked=>{root.languages-open = !root.languages-open;} }
            }
            if root.languages-open: GroupBox {
                title:"可用语言";
                VerticalBox {
                    HorizontalBox {
                        Text {text:"第一语言";vertical-alignment:center;}
                        ComboBox {model:root.preferred-labels; current-index <=> root.first-choice; horizontal-stretch:1; selected(v)=>{root.prefer-language(true,self.current-index);}}
                        Text {text:"第二语言";vertical-alignment:center;}
                        ComboBox {model:root.preferred-labels; current-index <=> root.second-choice; horizontal-stretch:1; selected(v)=>{root.prefer-language(false,self.current-index);}}
                    }
                    HorizontalBox {
                        Text {text:"已选 " + root.language-count + " 种，至少保留两种";vertical-alignment:center;}
                        Button {text:"全选";clicked=>{root.reset-languages(true);}}
                        Button {text:"恢复默认";clicked=>{root.reset-languages(false);}}
                    }
                    for row in ceil(root.available-languages.length / 3): HorizontalLayout {
                        for col in 3: CheckBox {
                            width:33.333%;
                            private property<int> pos:row * 3 + col;
                            visible:self.pos < root.available-languages.length;
                            text:root.available-languages[self.pos].label;
                            checked:root.available-languages[self.pos].selected;
                            enabled:!root.available-languages[self.pos].selected || root.language-count > 2;
                            toggled=>{root.toggle-language(self.pos);}
                        }
                    }
                }
            }
            GroupBox {
                title: "全局热键";
                VerticalBox {
                    spacing: 10px;
                    HorizontalBox {
                        spacing: 10px;
                        Button {
                            text: "显示窗口 · " + (root.show-hotkey-enabled ? "开" : "关");
                            clicked => { root.show-hotkey-enabled = !root.show-hotkey-enabled; }
                        }
                        LineEdit {
                            placeholder-text: "Ctrl+Alt+T";
                            text <=> root.show-hotkey;
                            horizontal-stretch: 1;
                        }
                    }
                    HorizontalBox {
                        spacing: 10px;
                        Button {
                            text: "选区翻译 · " + (root.selection-hotkey-enabled ? "开" : "关");
                            clicked => { root.selection-hotkey-enabled = !root.selection-hotkey-enabled; }
                        }
                        LineEdit {
                            placeholder-text: "Ctrl+Alt+D";
                            text <=> root.selection-hotkey;
                            horizontal-stretch: 1;
                        }
                    }
                    HorizontalBox {
                        spacing: 10px;
                        Button {
                            text: "截图翻译 · " + (root.ocr-hotkey-enabled ? "开" : "关");
                            clicked => { root.ocr-hotkey-enabled = !root.ocr-hotkey-enabled; }
                        }
                        LineEdit {
                            placeholder-text: "Ctrl+Alt+S";
                            text <=> root.ocr-hotkey;
                            horizontal-stretch: 1;
                        }
                    }
                    HorizontalBox {
                        spacing: 10px;
                        Button {
                            text: "静默识别 · " + (root.silent-ocr-hotkey-enabled ? "开" : "关");
                            clicked => { root.silent-ocr-hotkey-enabled = !root.silent-ocr-hotkey-enabled; }
                        }
                        LineEdit {
                            placeholder-text: "Ctrl+Alt+Shift+S";
                            text <=> root.silent-ocr-hotkey;
                            horizontal-stretch: 1;
                        }
                    }
                    HorizontalBox {
                        CheckBox {text:"迷你窗口";checked <=> root.mini-enabled;}
                        LineEdit {text <=> root.mini-key; horizontal-stretch:1;}
                        CheckBox {text:"固定窗口";checked <=> root.fixed-enabled;}
                        LineEdit {text <=> root.fixed-key; horizontal-stretch:1;}
                    }
                    if root.uses-win-space: Text {text:"Win+空格通常用于切换输入法。启用后，Easydict 运行期间将接管这个组合。";wrap:word-wrap;font-size:13px;color:Ink.accent;}
                    Text {text:"迷你或固定窗口快捷键加 Shift 可直接显示或隐藏窗口，不读取选区。已含 Shift 时不另注册。";wrap:word-wrap;font-size:12px;color:Ink.muted;}
                    HorizontalBox {
                        Text { text: "Windows OCR 语言"; vertical-alignment:center; }
                        ComboBox { model:root.ocr-labels;current-index <=> root.ocr-index;horizontal-stretch:1; }
                        Button {text:root.loading-ocr-languages?"读取中…":"刷新";enabled:!root.loading-ocr-languages;clicked=>{root.refresh-ocr-languages();}}
                    }
                    if root.ocr-index == root.ocr-tags.length: HorizontalBox {
                        Text { text:"语言标签";vertical-alignment:center; }
                        LineEdit { placeholder-text:"例如 zh-CN 或 en-US";text <=> root.ocr-language;horizontal-stretch:1; }
                    }
                    CheckBox { text: "使用 Windows 截图工具"; checked <=> root.native-snip; }
                    if root.native-snip: Text { text: "系统会将截图写入剪贴板，也可能自动保存图片。静默识别成功后会用文字覆盖剪贴板。"; wrap: word-wrap; font-size: 12px; }
                    if !root.loading-ocr-languages && root.ocr-tags.length == 1: Text {text:"未检测到语言包，请在 Windows 语言设置中安装文字识别功能后刷新。";wrap:word-wrap;font-size:12px;}
                    Text {
                        text: "保存后立即注册；若组合无效或被占用，下方会显示具体原因。";
                        font-size: 12px;
                        color: #64748b;
                        wrap: word-wrap;
                    }
                }
            }
            GroupBox {
                title:"翻译服务";
                VerticalBox {
                    Button {text:root.account-open?"收起 AI 账户":"管理 AI 账户";clicked=>{root.reset-account-action();root.account-open=!root.account-open;}}
                    if root.account-open && root.account-error!="": Text {text:root.account-error;wrap:word-wrap;}
                    if root.account-open && root.account-error=="": VerticalBox {
                        HorizontalBox {
                            types:=ComboBox {model:root.account-providers;horizontal-stretch:1;}
                            Button {text:"添加账户";clicked=>{root.add-account(types.current-index);}}
                        }
                        if root.accounts.length>0: ComboBox {
                            model:root.account-labels;current-index <=> root.account-index;selected(t)=>{root.reset-account-action();}
                        }
                        for row[i] in root.accounts: VerticalBox {
                            visible:i==root.account-index;
                            if i==root.account-index: VerticalBox {
                                HorizontalBox {
                                    Text {text:row.provider;vertical-alignment:center;}
                                    LineEdit {text:row.label;placeholder-text:"账户名称";horizontal-stretch:1;edited(t)=>{row.label=t;}}
                                    CheckBox {text:"启用";checked:row.active;toggled=>{row.active=self.checked;root.reset-account-action();}}
                                    CheckBox {text:"删除";checked:row.deleted;toggled=>{row.deleted=self.checked;root.reset-account-action();}}
                                }
                                if row.deleted: Text {text:"保存时删除账户与密钥。关联服务将改用同类账户，若无则移除引用。";wrap:word-wrap;}
                                if !row.deleted: VerticalBox {
                                    LineEdit {text:row.model;placeholder-text:"模型 ID";edited(t)=>{row.model=t;root.model-edited();}}
                                    if root.account-models.length>0: ComboBox {
                                        model:root.account-models;current-index:0;
                                        selected(t)=>{if self.current-index>0 {row.model=t;root.model-edited();} self.current-index=0;}
                                    }
                                    if row.provider=="ollama" || row.provider=="openai" || row.provider=="custom-openai" || row.provider=="magpie" || row.provider=="doubao": LineEdit {
                                        text:row.endpoint;placeholder-text:"API 端点";edited(t)=>{row.endpoint=t;root.reset-account-action();}
                                    }
                                    if row.cli: VerticalLayout {
                                        spacing:6px;
                                        LineEdit {text:row.executable;placeholder-text:"可信的 .exe 完整路径，留空自动查找";edited(t)=>{row.executable=t;row.consent=false;root.reset-account-action();}}
                                        if row.provider=="codex": HorizontalLayout {
                                            spacing:8px;
                                            Text {text:"推理强度";vertical-alignment:center;}
                                            ComboBox {model:["none","minimal","low","medium","high","xhigh"];current-value:row.effort;selected(v)=>{row.effort=v;root.reset-account-action();}}
                                        }
                                        Text {text:"刷新模型会运行本机程序。测试和翻译会通过该程序发送文本，可能消耗当前登录账户的额度。";wrap:word-wrap;font-size:12px;}
                                        if row.provider=="copilot": CopilotPanel {slot:i;granted:row.consent && root.account-task==0;}
                                        CheckBox {text:"允许此账户调用命令行程序";checked:row.consent;toggled=>{row.consent=self.checked;root.reset-account-action();}}
                                    }
                                    if row.provider=="orcarouter" && row.id==root.orca-profile && root.orca-signed: Text {text:"由 OrcaRouter 登录管理，可在翻译模型中断开。";}
                                    if row.provider!="ollama" && !row.cli && !(row.provider=="orcarouter" && row.id==root.orca-profile && root.orca-signed): HorizontalBox {
                                        LineEdit {input-type:password;text:row.secret;horizontal-stretch:1;enabled:!row.clear-key;
                                            placeholder-text:row.saved?"已保存密钥，留空保留":"API 密钥";edited(t)=>{row.secret=t;root.reset-account-action();}}
                                        CheckBox {text:"清除密钥";checked:row.clear-key;toggled=>{row.clear-key=self.checked;root.reset-account-action();}}
                                    }
                                    if row.provider=="magpie": CheckBox {text:"允许远程 HTTPS 网关";checked:row.remote;toggled=>{row.remote=self.checked;root.reset-account-action();}}
                                    if row.provider=="openai": HorizontalBox {
                                        Text {text:"温度";vertical-alignment:center;}
                                        LineEdit {text:row.temperature;edited(t)=>{row.temperature=t;root.reset-account-action();}}
                                        ComboBox {model:["自动","Chat Completions","Responses"];current-index:row.format;selected(v)=>{row.format=self.current-index;root.reset-account-action();}}
                                    }
                                    if row.provider=="ollama": ComboBox {model:["标准提示","简洁提示","自定义提示"];current-index:row.style;selected(v)=>{row.style=self.current-index;root.reset-account-action();}}
                                    if row.provider=="ollama" && row.style==2: LineEdit {text:row.prompt;placeholder-text:"自定义提示";edited(t)=>{row.prompt=t;root.reset-account-action();}}
                                    HorizontalBox {
                                        Button {text:root.account-task==1?"测试中…":"测试账户";enabled:root.account-task==0 && !CopilotAccess.busy;clicked=>{root.account-action(false);}}
                                        if row.provider!="groq" && row.provider!="gemini" && row.provider!="custom-openai" && row.provider!="doubao": Button {
                                            text:root.account-task==2?"刷新中…":"刷新模型";enabled:root.account-task==0 && !CopilotAccess.busy;clicked=>{root.account-action(true);}
                                        }
                                        if root.account-task!=0: Button {text:"取消";clicked=>{root.reset-account-action();}}
                                    }
                                    Text {text:root.account-status==""?"测试仅发送固定英文例句，不保存草稿或查询记录。":root.account-status;wrap:word-wrap;font-size:12px;}
                                }
                            }
                        }
                        Text {text:"同类首个账户会接替原服务的窗口选择。更换端点时，请重新输入或清除密钥。";wrap:word-wrap;font-size:12px;}
                    }
                    CheckBox {text:"使用 HTTP 代理";checked <=> root.proxy-enabled;}
                    if root.proxy-enabled: VerticalBox {
                        LineEdit {text <=> root.proxy-uri;placeholder-text:"http://127.0.0.1:7890";}
                        CheckBox {text:"本地地址不使用代理";checked <=> root.proxy-bypass-local;}
                        CheckBox {text:"中国大陆服务不使用代理";checked <=> root.proxy-bypass-china;}
                        Text {text:"代理设置在重启后生效。请勿在地址中填写账号或密码。";wrap:word-wrap;font-size:12px;}
                    }
                    Button {text:root.bob-open?"收起 Bob 插件":"管理 Bob 插件";clicked=>{root.bob-open=!root.bob-open;if root.bob-open {root.bob-action(false);}}}
                    if root.bob-open: VerticalBox {
                        Button {text:"安装或更新 .bobplugin";enabled:root.bob-ready && !root.bob-busy;clicked=>{root.bob-action(true);}}
                        Text {text:"新插件保存后加入主窗口，默认手动查询。仅安装可信来源的插件。";wrap:word-wrap;font-size:12px;}
                        CheckBox {text:"允许所有 Bob 插件通过 HTTPS 发送查询内容和插件选项";checked <=> root.bob-network;}
                        if root.bob-status!="": Text {text:root.bob-status;wrap:word-wrap;}
                        for plugin in root.bob-rows: VerticalBox {
                            HorizontalBox {
                                Text {text:plugin.label+" · "+plugin.version;horizontal-stretch:1;overflow:elide;vertical-alignment:center;}
                                Button {text:plugin.expanded?"收起":"选项";enabled:!plugin.removed;clicked=>{plugin.expanded=!plugin.expanded;}}
                                CheckBox {text:"移除";checked:plugin.removed;toggled=>{plugin.removed=self.checked;}}
                            }
                            if plugin.removed: Text {text:"保存后移除服务和密钥，原版安装目录保留。";wrap:word-wrap;}
                            if plugin.expanded && !plugin.removed: VerticalBox {
                                Text {text:plugin.id;wrap:word-wrap;font-size:12px;}
                                if !plugin.valid: Text {text:"无法读取插件文件，请重新安装。";}
                                if plugin.valid: VerticalBox {
                                    if plugin.summary!="": Text {text:plugin.summary;wrap:word-wrap;}
                                    if plugin.pending: CheckBox {text:"我信任该插件，并允许它读取本实例的选项和密钥";checked:plugin.trusted;toggled=>{plugin.trusted=self.checked;}}
                                    for f in plugin.fields: HorizontalBox {
                                        Text {width:124px;text:f.label;wrap:word-wrap;vertical-alignment:center;}
                                        if f.choices.length>0: ComboBox {model:f.choices;current-index:f.choice;horizontal-stretch:1;selected(t)=>{f.choice=self.current-index;}}
                                        if f.choices.length==0 && !f.secret: LineEdit {text:f.value;placeholder-text:f.hint;horizontal-stretch:1;edited(v)=>{f.value=v;}}
                                        if f.secret: LineEdit {input-type:password;text:f.value;placeholder-text:f.hint;enabled:!f.clear;horizontal-stretch:1;edited(v)=>{f.value=v;}}
                                        if f.secret: CheckBox {text:"清除";checked:f.clear;toggled=>{f.clear=self.checked;}}
                                    }
                                    HorizontalBox {
                                        CheckBox {text:"允许结果缓存";checked:plugin.cache;toggled=>{plugin.cache=self.checked;}}
                                        CheckBox {text:"允许文档自动重试";checked:plugin.retry;toggled=>{plugin.retry=self.checked;}}
                                    }
                                }
                            }
                        }
                    }
                    Button {text:root.edit-services?"收起服务列表":"选择主窗口、迷你窗口和固定窗口的服务";clicked=>{root.edit-services=!root.edit-services;}}
                    if root.edit-services: VerticalBox {
                        CheckBox {text:"启用国际服务";checked <=> root.international-enabled;}
                        for item[i] in root.mt-keys: VerticalBox {
                            if item.youdao: CheckBox {text:"优先使用有道官方 API（需同时配置两项，连接失败时改用网页版）";checked <=> root.youdao-official;}
                            if item.pair: HorizontalBox {
                                Text {text:item.label; width:84px;vertical-alignment:center;}
                                LineEdit {text:item.access-id;placeholder-text:item.youdao?"App Key":"Access Key ID";input-type:password;horizontal-stretch:1;
                                    enabled:!item.clear-key && item.ticket==0;
                                    edited(v)=>{item.access-id=v;item.status="";}
                                }
                            }
                            HorizontalBox {
                                Text {text:item.pair?"密钥":item.label; width:84px; vertical-alignment:center;}
                                LineEdit {text:item.input;placeholder-text:item.hint;input-type:password;horizontal-stretch:1;
                                    enabled:!item.clear-key && item.ticket==0;
                                    edited(v)=>{item.input=v;item.status="";}
                                }
                                CheckBox {text:"清除";checked:item.clear-key;enabled:item.ticket==0;toggled=>{item.clear-key=self.checked; item.status="";}}
                                Button {text:item.ticket==0?"测试":"测试中";enabled:item.ticket==0 && !item.clear-key;clicked=>{root.test-mt(i);}}
                            }
                            if item.status!="": Text {text:item.status;wrap:word-wrap;font-size:12px;}
                        }
                        Text {text:"测试会使用输入或已配置的密钥翻译 hello。勾选清除后，保存设置才会删除本机密钥。";wrap:word-wrap;font-size:12px;}
                        Text {text:"自动查询会将原文发送给该服务。手动查询仅在点击查询后发送。";wrap:word-wrap;}
                        HorizontalLayout {
                            Button {text:"导入 MDX 词典";enabled:!root.importing;clicked=>{root.import-dictionary();}}
                            CheckBox {text:"本地词典输入联想";checked <=> root.suggestions-enabled;}
                        }
                        if root.dictionary-status!="": Text {text:root.dictionary-status;wrap:word-wrap;}
                        if root.suggestions-enabled: Text {
                            text:"输入前缀查看候选词，或输入含 *、? 的词后按回车匹配。";
                            wrap:word-wrap;font-size:12px;
                        }
                        for item[i] in root.dictionaries: VerticalLayout {
                            spacing:5px;
                            HorizontalLayout {
                                spacing:6px;
                                Text {text:item.name;horizontal-stretch:1;overflow:elide;vertical-alignment:center;}
                                if !item.removed: CheckBox {text:"主窗口";checked:item.main;toggled=>{item.main=self.checked;}}
                                if !item.removed: CheckBox {text:"迷你";checked:item.mini;toggled=>{item.mini=self.checked;}}
                                if !item.removed: CheckBox {text:"固定";checked:item.fixed;toggled=>{item.fixed=self.checked;}}
                                if !item.removed: Button {text:root.dictionary-open==i?"收起":"管理";clicked=>{root.dictionary-open=root.dictionary-open==i ? -1 : i;}}
                                if item.removed: Text {text:"保存后移除，保留磁盘文件";vertical-alignment:center;font-size:12px;}
                                if item.removed: Button {text:"撤销移除";enabled:!root.importing;clicked=>{root.dictionary-action(DictionaryAction.remove,i,0);}}
                            }
                            if root.dictionary-open==i && !item.removed: VerticalLayout {
                                padding-left:10px;spacing:5px;
                                Text {text:item.path;wrap:char-wrap;font-size:12px;color:Ink.muted;}
                                Text {text:item.automatic-resources?"自动查找同名 MDD 资源包":"MDD 资源包（"+item.resources.length+"）";font-weight:600;font-size:13px;}
                                for path[j] in item.resources: HorizontalLayout {
                                    spacing:6px;
                                    Text {text:path;wrap:char-wrap;horizontal-stretch:1;vertical-alignment:center;font-size:12px;}
                                    Button {text:"解除关联";enabled:!root.importing;clicked=>{root.dictionary-action(DictionaryAction.detach,i,j);}}
                                }
                                HorizontalLayout {
                                    spacing:6px;
                                    Button {text:"添加 MDD";enabled:!root.importing;clicked=>{root.dictionary-action(DictionaryAction.add,i,0);}}
                                    Button {text:"重新扫描";enabled:!root.importing;clicked=>{root.dictionary-action(DictionaryAction.rescan,i,0);}}
                                    Button {text:"检查文件";enabled:!root.importing;clicked=>{root.dictionary-action(DictionaryAction.check,i,0);}}
                                    Button {text:"移除词典";enabled:!root.importing;clicked=>{root.dictionary-action(DictionaryAction.remove,i,0);}}
                                }
                                Text {text:"重新扫描会用同名和连续编号的 MDD 文件替换当前列表。保存后生效。";wrap:word-wrap;font-size:12px;color:Ink.muted;}
                                if item.status!="": Text {text:item.status;wrap:word-wrap;font-size:12px;}
                            }
                        }
                        WindowServices {
                            heading: "主窗口";
                            options <=> root.main-options;
                            international-enabled: root.international-enabled;
                            move-row(i,d) => { root.move-service(0,i,d); }
                        }
                        WindowServices {
                            heading: "迷你窗口（含截图翻译）";
                            options <=> root.mini-options;
                            international-enabled: root.international-enabled;
                            move-row(i,d) => { root.move-service(1,i,d); }
                        }
                        WindowServices {
                            heading: "固定窗口";
                            options <=> root.fixed-options;
                            international-enabled: root.international-enabled;
                            move-row(i,d) => { root.move-service(2,i,d); }
                        }
                    }
                }
            }
            GroupBox {
                title: "悬停取词";
                VerticalBox {
                    Button {text:"Anki 制卡与字段模板";clicked=>{root.configure-anki();}}
                    Button {text:root.actions-open?"收起文本操作":"文本操作与划词按钮";clicked=>{root.actions-open=!root.actions-open;}}
                    if root.actions-open: VerticalBox {
                        Text {text:"勾选「划词」后，前四个启用的操作会显示在翻译图标旁。网页操作将在浏览器打开并发送对应文本。";wrap:word-wrap;font-size:12px;}
                        Text {text:"网页占位符   {encodedText} 原文   {encodedTranslation} 译文   {from} 源语言   {to} 目标语言";wrap:word-wrap;font-size:12px;}
                        for item[i] in root.action-rows: VerticalBox {
                            HorizontalBox {
                                CheckBox {text:"启用";checked:item.active;toggled=>{item.active=self.checked;root.actions-dirty=true;}}
                                CheckBox {text:"划词";checked:item.strip;toggled=>{item.strip=self.checked;root.actions-dirty=true;}}
                                LineEdit {text:item.label;placeholder-text:"名称";horizontal-stretch:1;edited(v)=>{item.label=v;root.actions-dirty=true;}}
                                Button {text:"↑";enabled:i>0;clicked=>{root.edit-action(i,-1);}}
                                Button {text:"↓";enabled:i+1<root.action-rows.length;clicked=>{root.edit-action(i,1);}}
                                Button {text:"删除";clicked=>{root.edit-action(i,0);}}
                            }
                            if !item.service: LineEdit {text:item.target;placeholder-text:"https://example.com/?q={encodedText}";edited(v)=>{item.target=v;root.actions-dirty=true;}}
                            if item.service: ComboBox {model:root.action-services;current-index:item.choice;selected(v)=>{item.choice=self.current-index;root.actions-dirty=true;}}
                            if item.service && item.choice<0: Text {text:"暂不支持的服务 · "+item.target;}
                        }
                        HorizontalBox {
                            Button {text:"添加网页";clicked=>{root.edit-action(-1,0);}}
                            Button {text:"添加服务";clicked=>{root.edit-action(-1,1);}}
                            Button {text:"恢复默认";clicked=>{root.edit-action(-1,2);}}
                        }
                    }
                    CheckBox { text:"鼠标划词翻译"; checked <=> root.mouse-enabled; }
                    if root.mouse-enabled: VerticalBox {
                        HorizontalBox {
                            Text {text:"弹出延迟（毫秒）";vertical-alignment:center;}
                            SpinBox {minimum:0;maximum:600;value <=> root.mouse-delay;}
                        }
                        Text {text:"拖选或双击文字后，点击弹条左侧的图标翻译。以下进程名用逗号分隔。";wrap:word-wrap;font-size:12px;}
                        HorizontalBox { Text {text:"排除应用";vertical-alignment:center;} LineEdit {text <=> root.mouse-excluded;horizontal-stretch:1;} }
                        HorizontalBox { Text {text:"允许模拟复制";vertical-alignment:center;} LineEdit {text <=> root.mouse-copy-apps;placeholder-text:"默认不模拟 Ctrl+C";horizontal-stretch:1;} }
                    }
                    CheckBox { text:"启用悬停取词"; checked <=> root.hover-enabled; }
                    if root.hover-enabled: HorizontalBox {
                        Text {text:"按住";vertical-alignment:center;}
                        ComboBox {model:["Ctrl","Shift","Alt","无需按键"];current-index <=> root.hover-key;}
                        Text {text:"停留时间（毫秒）";vertical-alignment:center;}
                        SpinBox {minimum:10;maximum:600;value <=> root.hover-delay;}
                    }
                    if root.hover-enabled: HorizontalBox {
                        Text {text:"翻译服务";vertical-alignment:center;}
                        ComboBox {model:root.hover-services;current-index <=> root.hover-service;horizontal-stretch:1;}
                        CheckBox { text:"取词失败时用本地 OCR"; checked <=> root.hover-ocr; }
                    }
                    if root.hover-enabled: Text {text:"指针下的单词会发送到翻译服务。选择无需按键时，鼠标停留即可触发。";wrap:word-wrap;font-size:12px;color:#64748b;}
                }
            }
            GroupBox {
                title: "截图与静默识别";
                VerticalBox {
                    ComboBox {
                        model: ["Windows 本地 OCR","Ollama · Generate","自定义视觉 API","PP-OCRv6 本地识别"];
                        current-index <=> root.vision-engine;
                        enabled: !root.model-busy;
                        changed current-index => { root.confirm-remove = false; root.test-output = ""; }
                        selected(value) => {
                            root.allow-image=false;
                            root.vision-key="";
                            if (root.vision-engine == 1 && root.vision-endpoint == "https://api.openai.com/v1/responses") {
                                root.vision-endpoint="http://localhost:11434/api/generate";
                                root.vision-model="glm-ocr";
                            }
                            if (root.vision-engine == 2 && root.vision-endpoint == "http://localhost:11434/api/generate") {
                                root.vision-endpoint="https://api.openai.com/v1/responses";
                                root.vision-model="gpt-6-luna";
                            }
                        }
                    }
                    if root.vision-engine == 3: VerticalBox {
                        HorizontalBox {
                            Text {text:"模型";vertical-alignment:center;}
                            ComboBox {model:["Tiny · 6 MB","Small · 31 MB","Medium · 139 MB"];current-index <=> root.pp-model;enabled:!root.model-busy;selected(value)=>{root.inspect-model();}}
                            if !root.pp-installed: Button {text:root.cancelling?"正在取消…":root.model-busy?"取消下载":"下载模型";enabled:!root.cancelling;clicked=>{root.download();}}
                        }
                        if root.model-busy && !root.pp-installed: Rectangle {
                            height:4px; background:#80808033;
                            Rectangle { x:0px; width:parent.width*root.download-ratio; background:Palette.accent-background; }
                        }
                        if root.pp-installed && !root.confirm-remove: HorizontalBox {
                            Button { text:"框选测试"; enabled:!root.model-busy; clicked=>{root.test-model();} }
                            Button { text:"移除模型"; enabled:!root.model-busy; clicked=>{root.confirm-remove=true;} }
                        }
                        if root.confirm-remove: VerticalBox {
                            Text { text:"确定移除 " + (root.pp-model == 0 ? "Tiny" : root.pp-model == 1 ? "Small" : "Medium") + "？原版也会失去这个本地模型，重新使用前需再次下载。"; wrap:word-wrap; }
                            HorizontalBox {
                                Button { text:"取消"; clicked=>{root.confirm-remove=false;} }
                                Button { text:"确认移除"; clicked=>{root.remove-model();} }
                            }
                        }
                        Text {text:root.pp-status;wrap:word-wrap;font-size:12px;}
                        if root.test-output != "": TextEdit { text:root.test-output; read-only:true; height:100px; wrap:word-wrap; }
                        HorizontalBox {
                            Text {text:"CPU 线程数";vertical-alignment:center;}
                            SpinBox {enabled:!root.model-busy;minimum:1;maximum:16;value <=> root.pp-threads;}
                            CheckBox {enabled:!root.model-busy;text:"DirectML 显卡加速";checked <=> root.pp-gpu;}
                        }
                        CheckBox {text:"识别失败时使用 Windows 本地 OCR";checked <=> root.pp-fallback;}
                    }
                    if root.vision-engine == 1 || root.vision-engine == 2: VerticalBox {
                        LineEdit {placeholder-text:"OCR 端点";text <=> root.vision-endpoint;edited=>{root.allow-image=false;root.vision-key="";}}
                        LineEdit {placeholder-text:"视觉模型";text <=> root.vision-model;}
                        LineEdit {placeholder-text:"识别提示词";text <=> root.vision-prompt;}
                        if root.vision-engine == 2: LineEdit {placeholder-text:"OCR 密钥 · 留空沿用，变更端点需重新填写";input-type:password;text <=> root.vision-key;}
                        if root.vision-engine == 2: CheckBox {text:"删除已保存的 OCR 密钥";checked <=> root.forget-key;}
                        CheckBox {text:"允许模型思考";checked <=> root.vision-think;}
                        CheckBox {text:"允许将框选图像发送到上述端点（含静默识别）";checked <=> root.allow-image;}
                        Text {text:"未勾选时使用 Windows 本地识别。文档 OCR 始终在本机运行。";wrap:word-wrap;font-size:12px;}
                    }
                }
            }
            GroupBox {
                title:"PDF 公式保护";
                VerticalBox {
                    Button {text:root.edit-formula?"收起公式检测规则":"自定义公式检测规则";clicked=>{root.edit-formula=!root.edit-formula;}}
                    if root.edit-formula: VerticalBox {
                        Text {text:"留空使用默认规则。保存后重新导入 PDF 生效，历史任务沿用导入时的规则。";wrap:word-wrap;font-size:12px;}
                        LineEdit {text <=> root.formula-font;placeholder-text:"数学字体正则表达式（忽略大小写）";}
                        LineEdit {text <=> root.formula-char;placeholder-text:"数学字符正则表达式";}
                    }
                }
            }
            GroupBox {
                title:"翻译模型";
                VerticalBox {
                    spacing:8px;
                    HorizontalBox {
                        Button {text:root.orca-busy?"取消登录":root.orca-signed?"断开 OrcaRouter":"登录 OrcaRouter";clicked=>{root.orca-action();}}
                        if root.orca-signed: Button {text:root.orca-refreshing?"刷新中…":"刷新模型";enabled:!root.orca-refreshing;clicked=>{root.orca-refresh();}}
                        if root.orca-models.length>1: ComboBox {model:root.orca-models;horizontal-stretch:1;selected(v)=>{if self.current-index>0 {root.orca-choose(v);}}}
                    }
                    Text {font-size:12px;wrap:word-wrap;text:root.orca-status!=""?root.orca-status:root.orca-signed?"已登录，断开后可手动填写密钥。":"浏览器授权成功后将立即替换并保存默认 OrcaRouter 服务的密钥。";}
                    for preset in root.preset-rows: HorizontalBox {
                        Text {width:144px;text:preset.label;vertical-alignment:center;}
                        LineEdit {text:preset.value;placeholder-text:preset.hint;horizontal-stretch:1;edited(v)=>{preset.value=v;}}
                    }
                    HorizontalBox {
                        Text {width:144px;text:"Doubao 端点";vertical-alignment:center;}
                        LineEdit {text <=> root.doubao-endpoint;horizontal-stretch:1;}
                    }
                    Text {text:"豆包仅用于翻译。请确认端点可信，翻译时将发送原文和 API 密钥。环境变量优先于这里的设置。";wrap:word-wrap;font-size:12px;}
                }
            }
            GroupBox {
                title: "OpenAI（Responses / Chat Completions）";
                VerticalBox {
                    spacing: 10px;
                    HorizontalBox {
                        spacing: 10px;
                        Text {
                            text: "端点";
                            vertical-alignment: center;
                        }
                        LineEdit {
                            placeholder-text: "https://api.openai.com/v1/responses";
                            text <=> root.openai-endpoint;
                            horizontal-stretch: 1;
                        }
                    }
                    HorizontalBox {
                        spacing:10px;
                        Text { text:"接口格式";vertical-alignment:center; }
                        ComboBox { model:["自动检测","Responses API","Chat Completions API"];current-index <=> root.openai-format;horizontal-stretch:1; }
                        Text { text:"温度"; vertical-alignment:center; }
                        LineEdit {text <=> root.openai-temperature;placeholder-text:"0–2";width:78px;}
                    }
                    Text {text:(root.openai-format==0?"自动检测到 "+root.detected-openai(root.openai-endpoint)+"。":"手动选择不会改写端点。")+"温度范围为 0 到 2。环境变量优先。";wrap:word-wrap;font-size:12px;}
                    HorizontalBox {
                        spacing: 10px;
                        Text {
                            text: "模型";
                            vertical-alignment: center;
                        }
                        LineEdit {
                            placeholder-text: "gpt-6-luna";
                            text <=> root.openai-model;
                            horizontal-stretch: 1;
                        }
                    }
                }
            }
            GroupBox {
                title: "Gemini";
                HorizontalBox {
                    spacing: 10px;
                    Text {
                        text: "模型";
                        vertical-alignment: center;
                    }
                    LineEdit {
                        placeholder-text: "gemini-2.5-flash";
                        text <=> root.gemini-model;
                        horizontal-stretch: 1;
                    }
                }
            }
            GroupBox {
                title: "命令行翻译";
                VerticalBox {
                    spacing:8px;
                    Text {text:"请安装对应的 CLI。Claude Code 和 Codex 需先在本机登录。启用后，所选窗口、截图或划词查询的原文会通过该程序发送到模型服务，可能消耗账户额度。仅使用可信的程序。";wrap:word-wrap;font-size:12px;}
                    CheckBox {text:"Claude Code";checked <=> root.claude-enabled;toggled=>{root.claude-consent=false;}}
                    if root.claude-enabled: VerticalLayout {
                        spacing:6px;
                        LineEdit {text <=> root.claude-model;placeholder-text:"模型，例如 haiku";}
                        LineEdit {text <=> root.claude-path;placeholder-text:"claude.exe 完整路径，留空自动查找";edited(t)=>{root.claude-consent=false;}}
                        CheckBox {text:"我了解风险，允许 Rust 版调用 Claude Code";checked <=> root.claude-consent;}
                    }
                    CheckBox {text:"GitHub Copilot";checked <=> root.copilot-enabled;toggled=>{root.copilot-consent=false;CopilotAccess.reset();}}
                    if root.copilot-enabled: VerticalLayout {
                        Text {text:"使用本机 GitHub Copilot CLI 的共享登录。翻译内容将发送至所选模型，可能消耗账户额度。";wrap:word-wrap;}
                        LineEdit {text <=> root.copilot-model;placeholder-text:"模型名称";}
                        LineEdit {text <=> root.copilot-path;placeholder-text:"copilot.exe 完整路径，留空自动查找";edited(t)=>{root.copilot-consent=false;CopilotAccess.reset();}}
                        CheckBox {text:"我了解风险，允许 Rust 版调用 GitHub Copilot";checked <=> root.copilot-consent;toggled=>{CopilotAccess.reset();}}
                        CopilotPanel {slot:-1;granted:root.copilot-consent;}
                        if CopilotAccess.scope == -1 && CopilotAccess.models.length>0: ComboBox {model:CopilotAccess.models;current-index:0;selected(t)=>{if self.current-index>0 {root.copilot-model=t;} self.current-index=0;}}
                    }
                    CheckBox {text:"Codex CLI";checked <=> root.codex-enabled;toggled=>{root.codex-consent=false;}}
                    if root.codex-enabled: VerticalLayout {
                        spacing:6px;
                        HorizontalLayout {
                            spacing:8px;
                            LineEdit {text <=> root.codex-model;placeholder-text:"模型名称";horizontal-stretch:1;}
                            Text {text:"推理强度";vertical-alignment:center;}
                            ComboBox {model:["none","minimal","low","medium","high","xhigh"];current-value:root.codex-effort;selected(v)=>{root.codex-effort=v;}}
                        }
                        LineEdit {text <=> root.codex-path;placeholder-text:"codex.exe 完整路径，留空自动查找";edited(t)=>{root.codex-consent=false;}}
                        CheckBox {text:"我了解风险，允许 Rust 版调用 Codex CLI";checked <=> root.codex-consent;}
                    }
                }
            }
            GroupBox {
                title: "Magpie";
                VerticalBox {
                    spacing: 10px;
                    HorizontalBox {
                        Text {text:"网关";vertical-alignment:center;}
                        LineEdit {text <=> root.magpie-url;horizontal-stretch:1;edited(t)=>{root.cancel-magpie();root.magpie-models=[];root.magpie-status="";}}
                        Button {text:root.magpie-busy?"取消连接":"连接 Magpie";clicked=>{if(root.magpie-busy){root.cancel-magpie();}else{root.discover-magpie();}}}
                    }
                    HorizontalBox {
                        Text {text:"模型";vertical-alignment:center;}
                        LineEdit {text <=> root.magpie-model;placeholder-text:"输入模型 ID 或连接后选择";horizontal-stretch:1;}
                        if root.magpie-models.length>0: ComboBox {width:220px;model:root.magpie-models;current-value:root.magpie-model;selected(v)=>{root.magpie-model=v;}}
                    }
                    HorizontalBox {
                        LineEdit {text <=> root.magpie-key;edited(t)=>{root.cancel-magpie();}placeholder-text:"本地可留空，变更地址会清除旧密钥";input-type:password;enabled:!root.magpie-clear;horizontal-stretch:1;}
                        CheckBox {text:"清除密钥";checked <=> root.magpie-clear;toggled=>{root.cancel-magpie();}}
                        CheckBox {text:"允许远程 HTTPS";checked <=> root.magpie-remote;toggled=>{root.cancel-magpie();}}
                    }
                    if root.magpie-status!="": Text {text:root.magpie-status;wrap:word-wrap;}
                }
            }
            GroupBox {
                title: "Windows 本地 AI";
                VerticalBox {
                    HorizontalBox {
                        Text {text:"推理引擎";}
                        ComboBox {model:["自动","Foundry Local","OpenVINO · NLLB","Windows AI · Phi Silica"];current-index <=> root.local-provider;selected(v)=>{root.cancel-foundry();root.foundry-status="";}horizontal-stretch:1;}
                    }
                    if root.local-provider==0: Text {text:"MSIX 版优先使用已就绪的 Phi Silica，其次尝试 Foundry Local 和已安装的 NLLB。";wrap:word-wrap;}
                    if root.local-provider==3: VerticalBox {
                        Text {text:"需要支持 Phi Silica 的 Copilot+ 电脑和 MSIX 版。准备模型时 Windows 可能下载组件。";wrap:word-wrap;}
                        HorizontalBox {
                            Button {text:root.foundry-busy?"取消":"检查设备";clicked=>{if(root.foundry-busy){root.cancel-foundry();}else{root.connect-foundry(false);}}}
                            Button {text:"准备模型";enabled:!root.foundry-busy;clicked=>{root.connect-foundry(true);}}
                        }
                        if root.foundry-status!="": Text {text:root.foundry-status;wrap:word-wrap;}
                    }
                    if root.local-provider==0 || root.local-provider==2: VerticalBox {
                        HorizontalBox {
                            Text {text:"NLLB 编码设备";}
                            ComboBox {model:["自动","NPU","GPU","CPU"];current-index <=> root.nllb-device;}
                            Button {text:root.nllb-busy?"取消下载":root.nllb-installed?"校验并修复":"下载模型和运行库";clicked=>{root.download-nllb();}}
                        }
                        Text {text:"NLLB-200 与 Intel 运行库共约 952 MB，来自 Hugging Face 和 NuGet。加速不可用时使用 CPU，仅支持翻译。";wrap:word-wrap;font-size:12px;}
                        Text {text:root.nllb-status;wrap:word-wrap;}
                    }
                    if root.local-provider==0 || root.local-provider==1: VerticalBox {
                    HorizontalBox {
                        Text {text:"本机地址";}
                        LineEdit {text <=> root.foundry-url;enabled:!root.foundry-busy;edited(t)=>{root.foundry-models=[];root.foundry-status="";}placeholder-text:"留空时通过 foundry service status 查找";horizontal-stretch:1;}
                    }
                    HorizontalBox {
                        Text {text:"模型 ID";}
                        LineEdit {text <=> root.foundry-model;enabled:!root.foundry-busy;edited(t)=>{root.foundry-status="";}placeholder-text:"qwen2.5-0.5b";horizontal-stretch:1;}
                        if root.foundry-models.length>0: ComboBox {width:220px;model:root.foundry-models;current-value:root.foundry-model;selected(v)=>{root.foundry-model=v;root.foundry-status="已选择模型，请保存设置";}}
                    }
                    HorizontalBox {
                        Button {text:root.foundry-busy?"取消":"连接并列出模型";clicked=>{if(root.foundry-busy){root.cancel-foundry();}else{root.connect-foundry(false);}}}
                        if root.foundry-url=="": Button {text:"启动服务并加载模型";enabled:!root.foundry-busy;clicked=>{root.connect-foundry(true);}}
                    }
                    if root.foundry-url=="": Text {text:"加载时可能下载模型并占用磁盘空间。取消操作不会卸载模型。";wrap:word-wrap;font-size:12px;}
                    if root.foundry-status!="": Text {text:root.foundry-status;wrap:word-wrap;}
                    }
                }
            }
            GroupBox {
                title: "Ollama（本地模型）";
                VerticalBox {
                    spacing: 10px;
                    HorizontalBox {
                        spacing: 10px;
                        Text {
                            text: "端点";
                            vertical-alignment: center;
                        }
                        LineEdit {
                            placeholder-text: "http://localhost:11434/v1/chat/completions";
                            text <=> root.ollama-endpoint;
                            horizontal-stretch: 1;
                        }
                    }
                    HorizontalBox {
                        spacing: 10px;
                        Text {
                            text: "模型";
                            vertical-alignment: center;
                        }
                        LineEdit {
                            placeholder-text: "llama3.2";
                            text <=> root.ollama-model;
                            horizontal-stretch: 1;
                        }
                    }
                    HorizontalBox {
                        spacing: 10px;
                        Button {
                            text: "提示词 · " + root.ollama-prompt-label;
                            clicked => { root.cycle-ollama-prompt(); }
                        }
                        LineEdit {
                            placeholder-text: "自定义提示词，可用 {from} / {to}";
                            text <=> root.ollama-custom-prompt;
                            enabled: root.ollama-prompt-label == "Custom";
                            horizontal-stretch: 1;
                        }
                    }
                }
            }
            GroupBox {
                title: "DeepL";
                HorizontalBox {
                    spacing: 10px;
                    Button {
                        text: "免密钥网页优先 · " + (root.deep-l-use-free-api ? "开" : "关");
                        clicked => { root.deep-l-use-free-api = !root.deep-l-use-free-api; }
                    }
                    Button {
                        text: "质量优先 · " + (root.deep-l-use-quality-optimized ? "开" : "关");
                        clicked => { root.deep-l-use-quality-optimized = !root.deep-l-use-quality-optimized; }
                    }
                }
            }
            GroupBox {
                title:"历史记录";
                VerticalBox {
                    HorizontalBox {
                        CheckBox {text:"自动保存翻译记录";checked <=> root.history-enabled;}
                        Text {text:"保留天数";vertical-alignment:center;}
                        SpinBox {minimum:1;maximum:3650;value <=> root.history-days;enabled:root.history-enabled;}
                    }
                    Text {text:"关闭后仍可手动收藏。过期记录将从历史中移除，收藏仍会保留。";font-size:12px;wrap:word-wrap;}
                    if !root.confirming-clear: Button {
                        text:root.cleaning-history ? "正在清理…" : "清空历史记录";
                        enabled:!root.cleaning-history;
                        clicked => {root.history-status="";root.confirming-clear=true;}
                    }
                    if root.confirming-clear: VerticalBox {
                        Text {text:"确定清空全部历史记录？此操作无法撤销，收藏、笔记和标签将保留。";wrap:word-wrap;}
                        HorizontalBox {
                            Button {text:"取消";clicked=>{root.confirming-clear=false;}}
                            Button {text:"确认清空";enabled:!root.cleaning-history;clicked=>{root.cleanup-history(0);}}
                        }
                    }
                    if root.history-status != "": Text {text:root.history-status;wrap:word-wrap;}
                }
            }
            GroupBox {
                title:"外观";
                VerticalBox {
                    CheckBox {text:"使用 Markdown 排版译文";checked <=> root.markdown-enabled;}
                    HorizontalBox {
                        Text {text:"译文字号 (%)";vertical-alignment:center;}
                        SpinBox {minimum:85;maximum:140;value <=> root.result-percent;}
                        Text {text:"音标字号 (%)";vertical-alignment:center;}
                        SpinBox {minimum:100;maximum:240;value <=> root.phonetic-percent;}
                    }
                    HorizontalBox {
                        Text {text:"应用与任务栏图标";vertical-alignment:center;}
                        Image {width:24px;height:24px;source:root.icon-preview(root.app-icon-style,Ink.dark);}
                        ComboBox {model:["默认","E","AJP","文"];current-index <=> root.app-icon-style;}
                        Text {text:"托盘图标";vertical-alignment:center;}
                        Image {width:24px;height:24px;source:root.icon-preview(root.tray-style,Ink.dark);}
                        ComboBox {model:["默认","E","AJP","文"];current-index <=> root.tray-style;}
                    }
                    HorizontalBox {
                        CheckBox {text:"关闭后在后台运行";checked <=> root.close-to-background;}
                        CheckBox {text:"最小化到托盘";checked <=> root.minimize-to-tray;}
                        CheckBox {text:"开机启动时隐藏主窗口";checked <=> root.tray-on-startup;enabled:root.minimize-to-tray;}
                    }
                    HorizontalBox {
                        CheckBox {text:"登录 Windows 时启动";checked <=> root.startup-enabled;enabled:root.startup-editable && !root.integration-busy;}
                        if root.protocol-editable: CheckBox {text:"用 Rust 版打开 easydict:// 链接";checked <=> root.protocol-enabled;enabled:!root.integration-busy;}
                    }
                    CheckBox {text:"在桌面和资源管理器右键菜单中显示截图翻译";checked <=> root.shell-menu-enabled;enabled:root.shell-menu-editable && !root.integration-busy;}
                    if root.integration-note!="": Text {text:root.integration-note;wrap:word-wrap;font-size:12px;}
                    if root.protocol-enabled && !root.protocol-original: Text {text:"保存后会接管链接，取消勾选并保存可恢复此前的关联。";wrap:word-wrap;font-size:12px;}
                    if !root.tray-available: Text {text:"系统托盘暂不可用。最小化会保留任务栏按钮，可再次启动应用以恢复窗口。";wrap:word-wrap;font-size:12px;}
                    HorizontalBox {
                        Text {text:"浏览器截图翻译";vertical-alignment:center;}
                        Button {text:"Chrome";clicked=>{root.browser-support(false,false);}}
                        Button {text:"获取扩展";clicked=>{root.browser-support(false,true);}}
                        Button {text:"Firefox";clicked=>{root.browser-support(true,false);}}
                        Button {text:"获取扩展";clicked=>{root.browser-support(true,true);}}
                    }
                    CheckBox {text:"将无结果的服务折叠并移到末尾";checked <=> root.hide-empty;}
                    CheckBox {text:"紧凑模式 · 隐藏辅助按钮";checked <=> root.compact-mode;}
                    HorizontalBox {
                        CheckBox {text:"截图翻译"; enabled:!root.compact-mode;checked <=> root.show-ocr;}
                        CheckBox {text:"置顶";enabled:!root.compact-mode;checked <=> root.show-pin;}
                        CheckBox {text:"朗读原文";enabled:!root.compact-mode;checked <=> root.show-play;}
                        CheckBox {text:"交换语言";enabled:!root.compact-mode;checked <=> root.show-swap;}
                    }
                }
            }
            GroupBox {
                title: "朗读与纠错";
                VerticalBox {
                    HorizontalBox {
                        ComboBox {model:root.voice-labels; current-index <=> root.voice-index; horizontal-stretch:1;}
                        Button {text:root.voice-loading ? "正在刷新" : "刷新"; enabled:!root.voice-loading;clicked=>{root.refresh-voices();}}
                    }
                    HorizontalBox {
                        Text {text:"语速";vertical-alignment:center;}
                        ComboBox {model:["0.5×","1×","1.5×","2×","2.5×","3×"];current-index <=> root.speed-index;}
                        Button {text:root.previewing ? "停止试听" : "试听";clicked=>{root.preview-voice();}}
                    }
                    if root.speech-error != "": Text {text:root.speech-error;wrap:word-wrap;}
                    HorizontalBox {
                        spacing: 10px;
                        Button {
                            text: "自动朗读译文 · " + (root.auto-play-translation ? "开" : "关");
                            clicked => { root.auto-play-translation = !root.auto-play-translation; }
                        }
                        CheckBox {text:"显示纠错说明";checked <=> root.grammar-explanations;}
                    }
                }
            }
            GroupBox {
                title:"AI 译文调整";
                VerticalBox {
                    CheckBox {text:"添加语境后重新翻译";checked <=> root.ai-context;}
                    CheckBox {text:"自动获取候选词，支持替换措辞";checked <=> root.ai-words;}
                    Text {text:"适用于 OpenAI 兼容服务。获取候选词会把原文和译文再次发送到同一服务，可能额外计费。";wrap:word-wrap;color:Ink.muted;}
                }
            }
            GroupBox {
                title: "Custom OpenAI（Chat Completions 兼容端点）";
                VerticalBox {
                    spacing: 10px;
                    HorizontalBox {
                        spacing: 10px;
                        Text {
                            text: "端点";
                            vertical-alignment: center;
                        }
                        LineEdit {
                            placeholder-text: "https://example.com/v1/chat/completions";
                            text <=> root.custom-openai-endpoint;
                            horizontal-stretch: 1;
                        }
                    }
                    HorizontalBox {
                        spacing: 10px;
                        Text {
                            text: "模型";
                            vertical-alignment: center;
                        }
                        LineEdit {
                            placeholder-text: "gpt-3.5-turbo";
                            text <=> root.custom-openai-model;
                            horizontal-stretch: 1;
                        }
                    }
                }
            }
            Text {
                text: "质量优先启用时会关闭免密钥网页优先；端点、模型为空时保存为默认值。环境变量覆盖仍优先。";
                font-size: 12px;
                color: #64748b;
                wrap: word-wrap;
                horizontal-alignment: left;
            }
            HorizontalBox {
                spacing: 10px;
                Button {
                    text: "保存设置";
                    enabled: !root.bob-busy && !root.importing && !root.model-busy && !root.cleaning-history && !root.integration-busy;
                    primary: true;
                    clicked => { root.save-settings(); }
                }
            }
            Text {
                text: root.settings-status;
                font-size: 12px;
                color: #64748b;
                wrap: word-wrap;
                horizontal-alignment: left;
            }
            }
        }
        if root.hotkey-notice!="": HotkeyNotice {width:parent.width;height:parent.height;message<=>root.hotkey-notice;win-space:root.win-space-enabled;}
    }
}

// Secondary windows retain drafts across hides. Retry creation on failure.
fn lazy_window<'a, T>(
    slot: &'a std::cell::OnceCell<T>,
    make: impl FnOnce() -> Result<T, slint::PlatformError>,
    main: &slint::Weak<AppWindow>,
) -> Option<&'a T> {
    if slot.get().is_none() {
        match make() {
            Ok(window) => {
                let _ = slot.set(window);
            }
            Err(error) => {
                if let Some(ui) = main.upgrade() {
                    ui.set_status_text(format!("无法打开窗口：{error}").into());
                }
                return None;
            }
        }
    }
    slot.get()
}
fn main_handle(ui: &AppWindow) -> Option<isize> {
    let handle = ui.window().window_handle();
    match HasWindowHandle::window_handle(&handle) {
        Ok(raw) => match raw.as_raw() {
            RawWindowHandle::Win32(win32) => Some(win32.hwnd.get() as isize),
            _ => None,
        },
        Err(_) => None,
    }
}

fn install_input(ui: &AppWindow) {
    let weak = ui.as_weak();
    ui.on_insert_newline(move || {
        let Some(ui) = weak.upgrade() else { return };
        // TextInput consumes Ctrl shortcuts. Commit through its editor to preserve selection and undo.
        let mut event = i_slint_core::input::InternalKeyEvent::default();
        event.event_type = i_slint_core::input::KeyEventType::CommitComposition;
        event.key_event.text = "\n".into();
        ui.window()
            .dispatch_event(slint::platform::WindowEvent::internal(event));
    });
}

fn main() -> Result<(), slint::PlatformError> {
    if std::env::args_os().nth(1).is_some_and(|a| a == bob::FLAG) {
        return bob::run().map_err(|e| slint::PlatformError::Other(e.to_string()));
    }
    if std::env::args_os()
        .nth(1)
        .is_some_and(|a| a == documents::worker::translation::FLAG)
    {
        return documents::worker::translation::run()
            .map_err(|e| slint::PlatformError::Other(e.to_string()));
    }
    if std::env::args_os()
        .nth(1)
        .is_some_and(|a| a == documents::worker::render::FLAG)
    {
        return documents::worker::render::run()
            .map_err(|e| slint::PlatformError::Other(e.to_string()));
    }
    if std::env::args_os()
        .nth(1)
        .is_some_and(|a| a == documents::worker::FLAG)
    {
        return documents::worker::run().map_err(|e| slint::PlatformError::Other(e.to_string()));
    }
    if std::env::args_os()
        .nth(1)
        .is_some_and(|a| a == ocr_worker::FLAG)
    {
        return ocr_worker::run().map_err(|e| slint::PlatformError::Other(e.to_string()));
    }
    let local_app_data = std::env::var_os("LOCALAPPDATA")
        .map(std::path::PathBuf::from)
        .unwrap_or_else(std::env::temp_dir);
    if std::env::args_os()
        .nth(1)
        .is_some_and(|s| documents::cli::command(&s.to_string_lossy()))
    {
        std::process::exit(documents::cli::run(local_app_data.join("Easydict")));
    }
    use easydict_windows::activation::{Launch, Primary};
    let launch = Launch::parse(
        std::env::args_os()
            .skip(1)
            .filter_map(|s| s.into_string().ok()),
    );
    let launch = easydict_windows::integration::launch(launch);
    let primary = match Primary::claim(&local_app_data, launch) {
        Ok(Some(instance)) => instance,
        Ok(None) => return Ok(()),
        Err(e) => {
            return Err(slint::PlatformError::Other(format!(
                "无法初始化实例通信：{e}"
            )));
        }
    };
    let ui = AppWindow::new()?;
    ui.global::<ProviderIcons>().on_load(icons::load);
    markdown::install(&ui);
    install_input(&ui);
    ui.on_window_command({
        let weak = ui.as_weak();
        move |close| {
            if let Some(hwnd) = weak.upgrade().as_ref().and_then(main_handle) {
                easydict_windows::panel_caption::command(hwnd, close);
            }
        }
    });
    ui.on_quit_app({
        let weak = ui.as_weak();
        move || {
            if let Some(ui) = weak.upgrade() {
                saved::request_exit(&ui);
            }
        }
    });
    let settings_path = local_app_data.join("Easydict").join("settings.json");
    let loaded = SettingsFile::load_or_default(&settings_path);
    let can_save_size = loaded.is_ok();
    let mut settings_file = loaded.unwrap_or_else(|_| SettingsFile::defaults(&settings_path));
    let fresh_profile = !settings_path.exists();
    vision::migrate(&mut settings_file);
    region::initialize(&mut settings_file);
    let initial_size = settings_file.window_size();
    easydict_http::init(settings_file.settings());
    foundry::migrate(&mut settings_file);
    accounts::init(&settings_file);
    let settings = settings_file.settings().clone();
    let show_guide = guide::should_show(&settings, fresh_profile, std::env::args_os().len() == 1);
    let initial_theme = theme_code(&settings.app_theme);
    let theme_index = Arc::new(AtomicU8::new(initial_theme));
    ui.set_theme_label(theme_name(initial_theme).into());
    apply_theme(&ui, initial_theme);
    ui.set_pin_window(settings.always_on_top);
    preferences::apply_appearance(&ui, &settings);
    let mut glossary_text = String::new();
    if settings.domain_glossary_enabled {
        glossary_text.push_str(&settings.custom_glossary_terms);
        if let Ok(file) =
            std::fs::read_to_string(local_app_data.join("Easydict").join("glossary.txt"))
        {
            glossary_text.push('\n');
            glossary_text.push_str(&file);
        }
    }
    let glossary_terms = Arc::new(easydict_glossary::Glossary::configured(
        settings.domain_glossary_enabled,
        &glossary_text,
    ));
    let history_enabled = settings.history_enabled;
    let history_retention_days = settings.history_retention_days.max(1);
    let history_path = local_app_data.join("Easydict").join("rust-history.json");
    let history_existed = history_path.exists();
    let mut history = HistoryStore::load(&history_path, 1000);
    if !history_existed {
        match import_legacy_history(
            &local_app_data.join("Easydict").join("saved_items.db"),
            1000,
        ) {
            Ok(imported) => {
                for entry in imported.into_iter().rev() {
                    history.add(entry, history_retention_days);
                }
                // An empty result still creates the ledger marker so a one-time
                // migration is not retried after the user clears Rust history.
                let _ = history.save();
            }
            Err(error) => eprintln!("[rust-history] legacy import skipped: {error}"),
        }
    }
    if let Err(error) = history.prune_expired(history_retention_days) {
        eprintln!("[rust-history] could not prune expired history: {error}");
    }
    let history_store = Arc::new(Mutex::new(history));
    let history_selected = Arc::new(saved::Current::default());
    let provider_keys = Arc::new(Mutex::new(ProviderKeys::load(&settings_file)));
    let deepl_use_free_api = Arc::new(AtomicBool::new(settings.deep_l_use_free_api));
    let deepl_use_quality_optimized =
        Arc::new(AtomicBool::new(settings.deep_l_use_quality_optimized));
    let gemini_model = Arc::new(Mutex::new(configured_gemini_model(&settings)));
    let ollama_config = Arc::new(Mutex::new(configured_ollama_config(&settings)));
    let custom_openai_config = Arc::new(Mutex::new(configured_custom_openai_config(&settings)));
    let openai_config = Arc::new(Mutex::new(configured_openai_config(&settings)));
    let auto_play_translation = Arc::new(AtomicBool::new(settings.auto_play_translation));
    let speech_engine = speech::Speech::default();
    speech_engine.configure(&settings);
    let mut hotkey_runtime = HotkeyRuntime::default();
    let startup_hotkey_failures = hotkey_runtime.reload(shortcuts(&settings));
    for failure in &startup_hotkey_failures {
        eprintln!(
            "[rust-hotkey] {} shortcut not registered: {}",
            failure.slot.log_name(),
            failure.error
        );
    }
    let hotkey_state = hotkey_status_suffix(shortcuts(&settings), hotkey_runtime.registered());
    let initial_engine = initial_engine(
        settings_file.raw_string("RustSelectedService"),
        &settings.main_window_enabled_services,
    );
    let engine_index = Arc::new(AtomicU8::new(initial_engine));
    ui.set_engines(slint::ModelRc::new(slint::VecModel::from(
        (0..accounts::count())
            .map(|i| slint::SharedString::from(engine_name(i)))
            .collect::<Vec<_>>(),
    )));
    ui.set_engine_index(initial_engine.into());
    let source_index = Arc::new(AtomicU8::new(0));
    let target_index = Arc::new(AtomicU8::new(0));
    ui.set_service_name(engine_name(engine_index.load(Ordering::Relaxed)).into());
    sync_credential_ui(&ui, initial_engine, &provider_keys);
    ui.set_status_text(hotkey_state.trim_start_matches(" · ").into());
    let hotkey_runtime = Arc::new(Mutex::new(hotkey_runtime));
    let settings_file = Arc::new(Mutex::new(settings_file));
    let notice = hotkey_notice::Notice::new(shortcuts(&settings), &startup_hotkey_failures);
    if startup_hotkey_failures.is_empty() {
        notice.apply(&settings_file);
    } else if !cfg!(debug_assertions) {
        hotkey_runtime.lock().unwrap().pending_notice = Some(notice);
    }
    language_menu::install(
        &ui,
        settings_file.clone(),
        source_index.clone(),
        target_index.clone(),
    );
    let dictionary_cache = Arc::new(Mutex::new(mdx::Cache::default()));
    let timings = diagnostics::Queries::default();
    mdx::install(
        &ui,
        timings.clone(),
        dictionary_cache.clone(),
        speech_engine.clone(),
        settings_file.clone(),
        history_store.clone(),
        history_selected.clone(),
    );
    suggestions::install(
        &ui,
        settings_file.clone(),
        local_app_data.join("Easydict").join("mdx_index"),
    );
    let cache_path = std::env::var_os("LOCALAPPDATA")
        .map(std::path::PathBuf::from)
        .unwrap_or_else(std::env::temp_dir)
        .join("Easydict")
        .join("rust-translation-cache.db");
    let cache = Arc::new(TranslationCache::load_or_create(
        &cache_path,
        DEFAULT_CAPACITY,
        DEFAULT_TTL_SECONDS,
    ));
    let weak = ui.as_weak();
    let mut tray_icon = tray::TrayMonitor::start();
    ui.set_tray_available(tray_icon.available());
    let close_window = ui.as_weak();
    let close_hotkeys = hotkey_runtime.clone();
    let close_file = settings_file.clone();
    ui.window().on_close_requested(move || {
        if let Some(ui) = close_window.upgrade() {
            ui.set_hide_on_blur(false);
            if can_save_size {
                panel::save(&ui, &close_file);
            }
        }
        if let Some(ui) = close_window
            .upgrade()
            .filter(|ui| ui.get_close_to_background())
        {
            if ui.get_tray_available() || close_hotkeys.lock().is_ok_and(|h| h.registered()[0]) {
                return slint::CloseRequestResponse::HideWindow;
            }
            // Keep a taskbar restore path when neither shell nor shortcut is available.
            ui.window().set_minimized(true);
        } else if let Some(ui) = close_window.upgrade() {
            saved::request_exit(&ui);
        }
        slint::CloseRequestResponse::KeepWindowShown
    });
    let hidden = launch.hidden(
        settings.minimize_to_tray,
        settings.minimize_to_tray_on_startup,
        tray_icon.available(),
    );
    let clipboard_monitoring = Arc::new(AtomicBool::new(settings.clipboard_monitoring));
    let auto_translate = Arc::new(AtomicBool::new(settings.auto_translate));
    ui.set_clipboard_monitoring(settings.clipboard_monitoring);
    ui.set_auto_translate(settings.auto_translate);
    let clipboard_sequence = Arc::new(AtomicU32::new(clipboard::sequence_number()));
    let monitor = std::rc::Rc::new(std::cell::RefCell::new(
        clipboard_monitor::Monitor::default(),
    ));
    timings.install(&ui, clipboard_sequence.clone());
    let selection_capture_active = Arc::new(AtomicBool::new(false));
    insertion::install(
        &ui,
        history_selected.clone(),
        clipboard_sequence.clone(),
        selection_capture_active.clone(),
    );
    let ocr_job = std::rc::Rc::new(std::cell::RefCell::new(None::<Arc<vision::Job>>));
    let restore_after_ocr = std::cell::Cell::new(false);
    ui.on_stop_ocr({
        let current = ocr_job.clone();
        let weak = weak.clone();
        move || {
            if let Some(job) = current.borrow_mut().take() {
                job.cancel();
            }
            if let Some(ui) = weak.upgrade() {
                ui.set_ocr_active(false);
                ui.set_status_text("已取消识别。已发送的内容仍可能由服务端处理。".into());
            }
        }
    });
    ui.on_ocr_translate({
        let weak = weak.clone();
        let selection_capture_active = Arc::clone(&selection_capture_active);
        let settings_file = Arc::clone(&settings_file);
        let clipboard_sequence = Arc::clone(&clipboard_sequence);
        move |silent| {
            let Some(ui) = weak.upgrade() else { return };
            if selection_capture_active.load(Ordering::SeqCst) {
                return;
            }
            if !ui.get_ocr_active() {
                if !silent {
                    ui.invoke_capture_return();
                }
                restore_after_ocr.set(ui.window().is_visible());
            }
            let job = Arc::new(vision::Job::default());
            if let Some(previous) = ocr_job.replace(Some(job.clone())) {
                previous.cancel();
            }
            if !silent {
                let view = ui.global::<Saved>();
                if view.get_leaving() {
                    view.invoke_resolve_draft(DraftChoice::Cancel);
                }
                if !saved::dirty(&ui) {
                    saved::dismiss(&ui);
                }
            }
            if !silent && ui.get_guide_open() {
                ui.invoke_leave_guide();
            }
            ui.set_ocr_active(true);
            let visible = restore_after_ocr.get();
            let _ = ui.window().hide();
            let weak = weak.clone();
            let config = settings_file
                .lock()
                .map(|file| file.clone())
                .map_err(|_| "读取 OCR 配置失败".to_owned());
            let clipboard_sequence = Arc::clone(&clipboard_sequence);
            std::thread::spawn(move || {
                let progress = weak.clone();
                let pending = job.clone();
                let result = config.and_then(|file| {
                    vision::capture(
                        &file,
                        move || {
                            if visible || !silent {
                                let _ = progress.upgrade_in_event_loop(move |ui| {
                                    if !pending.cancelled() {
                                        let _ = ui.window().show();
                                        ui.set_status_text("正在识别选区…".into());
                                    }
                                });
                            }
                        },
                        &job,
                    )
                });
                let _ = weak.upgrade_in_event_loop(move |ui| {
                    if job.cancelled() {
                        return;
                    }
                    ui.set_ocr_active(false);
                    if visible || (!silent && !matches!(result, Ok(None))) {
                        let _ = ui.window().show();
                        if let Some(hwnd) = main_handle(&ui) {
                            tray::activate_window(hwnd);
                        }
                    }
                    if silent {
                        finish_silent_ocr(
                            &ui,
                            result,
                            &clipboard_sequence,
                            clipboard::write_text,
                            clipboard::sequence_number,
                        );
                    } else {
                        finish_ocr(&ui, result);
                    }
                });
            });
        }
    });
    let panel = std::rc::Rc::new(std::cell::RefCell::new(panel::Panel::new(initial_size)));
    let _event_timer = {
        let panel = panel.clone();
        let restore_keys = hotkey_runtime.clone();
        let mut check_notice = !startup_hotkey_failures.is_empty();
        let notice_delay = std::time::Instant::now();
        let capture_epoch = Arc::new(AtomicUsize::new(0));
        let monitor = monitor.clone();
        let mut mouse = mouse::Mouse::default();
        let mouse_settings = settings_file.clone();
        let speech = speech_engine.clone();
        let timer = slint::Timer::default();
        let weak = weak.clone();
        let clipboard_sequence = Arc::clone(&clipboard_sequence);
        let selection_capture_active = Arc::clone(&selection_capture_active);
        let clipboard_monitoring = Arc::clone(&clipboard_monitoring);
        let auto_translate = Arc::clone(&auto_translate);
        timer.start(
            slint::TimerMode::Repeated,
            std::time::Duration::from_millis(60),
            move || {
                let Some(ui) = weak.upgrade() else { return };
                if panel.borrow_mut().poll(&ui) {
                    speech.stop();
                    if ui.get_tray_available()
                        || restore_keys.lock().is_ok_and(|h| h.registered()[0])
                    {
                        let _ = ui.window().hide();
                    } else {
                        ui.window().set_minimized(true);
                    }
                }
                if let Some((text, action)) = mouse.poll(
                    &ui,
                    &mouse_settings,
                    &selection_capture_active,
                    &clipboard_sequence,
                ) {
                    if let Some(action) = action {
                        actions::execute(&ui, &mouse_settings, action, text, true);
                    } else {
                        ui.invoke_capture_return();
                        ui.invoke_open_profile(1, text.into());
                    }
                }
                ui.set_selection_active(mouse.active());
                if let Err(e) = tray_icon.poll() {
                    eprintln!("[rust-tray] {e}");
                    if !ui.window().is_visible() && !ui.get_ocr_active() {
                        let _ = ui.window().show();
                        ui.window().set_minimized(false);
                    }
                }
                if ui.get_tray_available() != tray_icon.available() {
                    ui.set_tray_available(tray_icon.available());
                }
                if ui.get_minimize_to_tray()
                    && ui.get_tray_available()
                    && !ui.get_ocr_active()
                    && ui.window().is_visible()
                    && ui.window().is_minimized()
                {
                    let _ = ui.window().hide();
                    ui.window().set_minimized(false);
                }
                if check_notice
                    && notice_delay.elapsed().as_millis() >= 700
                    && !ui.get_ocr_active()
                    && !ui.get_guide_open()
                    && ui.window().is_visible()
                    && !ui.window().is_minimized()
                {
                    check_notice = false;
                    let notice = restore_keys
                        .lock()
                        .ok()
                        .and_then(|mut keys| keys.pending_notice.take());
                    if let Some(notice) = notice {
                        ui.set_hotkey_notice(notice.apply(&mouse_settings).into());
                    }
                }
                let pressed = hotkey::poll_with_source();
                let hotkey_id = pressed.map(|(id, _)| id);
                let tray_clicks = tray::take_clicks();
                if ui.get_ocr_active() {
                    match tray::take_command() {
                        Some(tray::TrayCommand::Exit) => {
                            ui.invoke_stop_ocr();
                            saved::request_exit(&ui);
                        }
                        Some(tray::TrayCommand::OcrTranslate) => ui.invoke_ocr_translate(false),
                        _ if matches!(hotkey_id, Some(3 | 4)) => {
                            ui.invoke_ocr_translate(hotkey_id == Some(4))
                        }
                        _ if primary.poll_ocr() => ui.invoke_ocr_translate(false),
                        _ => {}
                    }
                    return;
                }
                if !selection_capture_active.load(Ordering::SeqCst) {
                    match primary.poll() {
                        Some(Launch::Ocr) => {
                            ui.invoke_ocr_translate(false);
                            return;
                        }
                        Some(Launch::Show) => {
                            ui.set_can_insert(false);
                            let _ = ui.window().show();
                            if let Some(hwnd) = main_handle(&ui) {
                                tray::activate_window(hwnd);
                            }
                            return;
                        }
                        _ => {}
                    }
                }
                if matches!(hotkey_id, Some(3 | 4)) {
                    ui.invoke_ocr_translate(hotkey_id == Some(4));
                    return;
                }
                let toggle_panel = || {
                    capture_epoch.fetch_add(1, Ordering::SeqCst);
                    if ui.window().is_visible() && !ui.window().is_minimized() {
                        speech.stop();
                        let _ = ui.window().hide();
                    } else {
                        let _ = ui.window().show();
                        if let Some(hwnd) = main_handle(&ui) {
                            tray::activate_window(hwnd);
                        }
                    }
                };
                if matches!(hotkey_id, Some(7 | 8)) {
                    toggle_panel();
                    return;
                }
                if hotkey_id == Some(1) {
                    let window = ui.window();
                    if should_hide_on_hotkey(
                        window.is_visible(),
                        main_handle(&ui).is_some_and(tray::is_foreground),
                    ) {
                        let _ = window.hide();
                    } else {
                        if pressed.is_some_and(|(_, source)| source.current()) {
                            ui.invoke_capture_return();
                        } else {
                            ui.set_can_insert(false);
                        }
                        let _ = window.show();
                        if let Some(hwnd) = main_handle(&ui) {
                            tray::activate_window(hwnd);
                        }
                    }
                    return;
                }
                if let Some((slot @ (2 | 5 | 6), source)) = pressed {
                    if !source.current() {
                        return;
                    }
                    let profile = match slot {
                        5 => 1,
                        6 => 2,
                        _ => 0,
                    };
                    if profile != 0
                        && should_hide_on_hotkey(
                            ui.window().is_visible(),
                            main_handle(&ui).is_some_and(tray::is_foreground),
                        )
                    {
                        let _ = ui.window().hide();
                        return;
                    }
                    let weak = weak.clone();
                    let selection_capture_active = Arc::clone(&selection_capture_active);
                    let clipboard_sequence = Arc::clone(&clipboard_sequence);
                    if selection_capture_active
                        .compare_exchange(false, true, Ordering::SeqCst, Ordering::SeqCst)
                        .is_err()
                    {
                        // Match the legacy single-flight capture gate: ignore a
                        // repeated selection hotkey until the active capture
                        // has restored the clipboard and released the monitor.
                        return;
                    }
                    let capture_epoch = capture_epoch.clone();
                    let ticket = capture_epoch.load(Ordering::SeqCst);
                    std::thread::spawn(move || {
                        std::thread::sleep(std::time::Duration::from_millis(150));
                        if ticket != capture_epoch.load(Ordering::SeqCst) {
                            selection_capture_active.store(false, Ordering::SeqCst);
                            return;
                        }
                        let selected = source.capture(std::time::Duration::from_millis(800));
                        clipboard_sequence.store(clipboard::sequence_number(), Ordering::Relaxed);
                        selection_capture_active.store(false, Ordering::SeqCst);
                        let _ = weak.upgrade_in_event_loop(move |ui| {
                            if ticket != capture_epoch.load(Ordering::SeqCst) || !source.current() {
                                return;
                            }
                            ui.invoke_capture_return();
                            if profile != 0 {
                                let text = selected.ok().flatten().unwrap_or_default();
                                ui.invoke_open_profile(profile, text.into());
                                return;
                            }
                            let _ = ui.window().show();
                            if let Some(hwnd) = main_handle(&ui) {
                                tray::activate_window(hwnd);
                            }
                            match selected {
                                Ok(Some(text)) if !text.trim().is_empty() => {
                                    saved::external_text(&ui, text, "选区翻译", false);
                                }
                                Ok(_) => {
                                    ui.set_status_text("未检测到选中文本".into());
                                }
                                Err(error) => {
                                    ui.set_status_text(format!("选区读取失败：{error}").into());
                                }
                            }
                        });
                    });
                    return;
                }
                if tray::left_clicked(tray_clicks) {
                    ui.set_can_insert(false);
                    let _ = ui.window().show();
                    if let Some(hwnd) = main_handle(&ui) {
                        tray::activate_window(hwnd);
                    }
                    return;
                }
                if let Some(command) = tray::take_command() {
                    if matches!(
                        command,
                        tray::TrayCommand::ShowWindow
                            | tray::TrayCommand::TranslateClipboard
                            | tray::TrayCommand::MiniWindow
                            | tray::TrayCommand::FixedWindow
                    ) {
                        ui.set_can_insert(false);
                    }
                    match command {
                        tray::TrayCommand::ShowWindow => {
                            let _ = ui.window().show();
                            if let Some(hwnd) = main_handle(&ui) {
                                tray::activate_window(hwnd);
                            }
                            ui.set_status_text("已从托盘显示 Easydict".into());
                        }
                        tray::TrayCommand::MiniWindow | tray::TrayCommand::FixedWindow => {
                            toggle_panel()
                        }
                        tray::TrayCommand::OcrTranslate => ui.invoke_ocr_translate(false),
                        tray::TrayCommand::TranslateClipboard => {
                            let _ = ui.window().show();
                            if let Some(hwnd) = main_handle(&ui) {
                                tray::activate_window(hwnd);
                            }
                            let result = clipboard::read_text();
                            clipboard_sequence
                                .store(clipboard::sequence_number(), Ordering::Relaxed);
                            match result {
                                Ok(Some(text)) if !text.trim().is_empty() => {
                                    saved::external_text(&ui, text, "托盘翻译剪贴板", false);
                                }
                                Ok(_) => {
                                    ui.set_status_text("剪贴板中没有可翻译的文本".into());
                                }
                                Err(error) => {
                                    ui.set_status_text(format!("读取剪贴板失败：{error}").into());
                                }
                            }
                        }
                        tray::TrayCommand::Chrome | tray::TrayCommand::Firefox => {
                            easydict_windows::activation::browser_support(
                                command == tray::TrayCommand::Firefox,
                                false,
                            )
                        }
                        tray::TrayCommand::QuickStart => ui.invoke_open_guide(),
                        tray::TrayCommand::OpenSettings => {
                            ui.invoke_open_settings();
                        }
                        tray::TrayCommand::Exit => {
                            saved::request_exit(&ui);
                        }
                    }
                    return;
                }
                if selection_capture_active.load(Ordering::SeqCst) {
                    monitor.borrow_mut().cancel();
                    return;
                }
                if !clipboard_monitoring.load(Ordering::Relaxed) {
                    return;
                }
                let text = monitor
                    .borrow_mut()
                    .poll(&ui, &clipboard_sequence, &mouse_settings);
                if let Some(text) = text {
                    clipboard_monitor::apply(&ui, text, auto_translate.load(Ordering::Relaxed));
                }
            },
        );
        Some(timer)
    };
    ui.on_switch_service({
        let weak = weak.clone();
        let engine_state = Arc::clone(&engine_index);
        let settings_file = Arc::clone(&settings_file);
        let provider_keys = Arc::clone(&provider_keys);
        move |choice| {
            let Some(ui) = weak.upgrade() else { return };
            ui.invoke_invalidate_translation();
            ui.set_profile_index(0);
            ui.set_next_profile(0);
            let Ok(next) = u8::try_from(choice) else {
                return;
            };
            if next >= accounts::count() || !accounts::available(next) {
                ui.set_engine_index(engine_state.load(Ordering::Relaxed).into());
                ui.set_status_text("AI 账户已停用或配置无效".into());
                return;
            }
            engine_state.store(next, Ordering::Relaxed);
            ui.set_engine_index(choice);
            let name = engine_name(next);
            ui.set_service_name(name.as_str().into());
            sync_credential_ui(&ui, next, provider_keys.as_ref());
            let saved = settings_file
                .lock()
                .map_err(|_| ())
                .and_then(|mut file| {
                    file.settings_mut().has_user_configured_services = true;
                    file.set_raw_string("RustSelectedService", engine_id(next));
                    file.save().map_err(|_| ())
                })
                .is_ok();
            ui.invoke_refresh_services();
            ui.set_status_text(
                format!(
                    "翻译引擎 · {name}{}",
                    if saved { "" } else { " · 设置未保存" }
                )
                .into(),
            );
        }
    });
    ui.on_save_api_key({
        let weak = weak.clone();
        let engine_state = Arc::clone(&engine_index);
        let settings_file = Arc::clone(&settings_file);
        let provider_keys = Arc::clone(&provider_keys);
        move || {
            let Some(ui) = weak.upgrade() else { return };
            ui.invoke_invalidate_translation();
            let engine = engine_state.load(Ordering::Relaxed);
            let Some(credential) = engine_credential(engine) else {
                ui.set_status_text("当前引擎无需 API 密钥".into());
                return;
            };
            let input = ui.get_api_key_input().to_string();
            let key = input.trim();
            if key.is_empty() {
                ui.set_status_text("请输入要保存的 API 密钥".into());
                return;
            }
            let protected = match credentials::protect(key) {
                Ok(protected) => protected,
                Err(error) => {
                    ui.set_status_text(format!("密钥加密失败：{error}").into());
                    return;
                }
            };
            let saved = settings_file
                .lock()
                .map_err(|_| ())
                .and_then(|mut file| {
                    if engine == 11 && orca::signed(&file) {
                        return Err(());
                    }
                    file.set_raw_string(credential.setting_key, protected);
                    file.save().map_err(|_| ())
                })
                .is_ok();
            if !saved {
                ui.set_status_text("密钥保存失败 · 设置文件未更新".into());
                return;
            }
            let override_key = environment_api_key(credential.environment_key);
            let runtime_key = override_key.clone().unwrap_or_else(|| key.to_owned());
            let updated = provider_keys
                .lock()
                .map(|mut keys| keys.set(engine, runtime_key))
                .unwrap_or(false);
            if !updated {
                ui.set_status_text("密钥已写入设置，但运行时更新失败，请重启".into());
                return;
            }
            sync_credential_ui(&ui, engine, provider_keys.as_ref());
            let name = engine_name(engine);
            if override_key.is_some() {
                ui.set_status_text(
                    format!("{name} 密钥已加密保存；当前及重启后仍优先使用环境变量").into(),
                );
            } else {
                ui.set_status_text(format!("{name} 密钥已通过 DPAPI 保存并生效").into());
            }
        }
    });
    ui.on_clear_api_key({
        let weak = weak.clone();
        let engine_state = Arc::clone(&engine_index);
        let settings_file = Arc::clone(&settings_file);
        let provider_keys = Arc::clone(&provider_keys);
        move || {
            let Some(ui) = weak.upgrade() else { return };
            ui.invoke_invalidate_translation();
            let engine = engine_state.load(Ordering::Relaxed);
            let Some(credential) = engine_credential(engine) else {
                ui.set_status_text("当前引擎无需 API 密钥".into());
                return;
            };
            let saved = settings_file
                .lock()
                .map_err(|_| ())
                .and_then(|mut file| {
                    if engine == 11 && orca::signed(&file) {
                        return Err(());
                    }
                    file.set_raw_string(credential.setting_key, "");
                    file.save().map_err(|_| ())
                })
                .is_ok();
            if !saved {
                ui.set_status_text("清除密钥失败 · 设置文件未更新".into());
                return;
            }
            let runtime_key = environment_api_key(credential.environment_key).unwrap_or_default();
            let override_active = !runtime_key.is_empty();
            let updated = provider_keys
                .lock()
                .map(|mut keys| keys.set(engine, runtime_key))
                .unwrap_or(false);
            if !updated {
                ui.set_status_text("密钥已清除，但运行时更新失败，请重启".into());
                return;
            }
            sync_credential_ui(&ui, engine, provider_keys.as_ref());
            let name = engine_name(engine);
            if override_active {
                ui.set_status_text(
                    format!("{name} 已保存的密钥已清除；当前继续使用环境变量").into(),
                );
            } else {
                ui.set_status_text(format!("{name} 已保存的密钥已清除").into());
            }
        }
    });
    ui.on_toggle_clipboard({
        let monitor = monitor.clone();
        let sequence = clipboard_sequence.clone();
        let weak = weak.clone();
        let settings_file = Arc::clone(&settings_file);
        let clipboard_monitoring = Arc::clone(&clipboard_monitoring);
        move || {
            let Some(ui) = weak.upgrade() else { return };
            let next = !clipboard_monitoring.load(Ordering::Relaxed);
            monitor.borrow_mut().cancel();
            sequence.store(clipboard::sequence_number(), Ordering::Relaxed);
            clipboard_monitoring.store(next, Ordering::Relaxed);
            ui.set_clipboard_monitoring(next);
            let saved = settings_file
                .lock()
                .map_err(|_| ())
                .and_then(|mut file| {
                    file.settings_mut().clipboard_monitoring = next;
                    file.save().map_err(|_| ())
                })
                .is_ok();
            ui.set_status_text(
                format!(
                    "剪贴板监听已{}{}",
                    if next { "开启" } else { "关闭" },
                    if saved { "" } else { " · 设置未保存" }
                )
                .into(),
            );
        }
    });
    ui.on_toggle_auto_translate({
        let weak = weak.clone();
        let settings_file = Arc::clone(&settings_file);
        let auto_translate = Arc::clone(&auto_translate);
        move || {
            let Some(ui) = weak.upgrade() else { return };
            let next = !auto_translate.load(Ordering::Relaxed);
            auto_translate.store(next, Ordering::Relaxed);
            ui.set_auto_translate(next);
            let saved = settings_file
                .lock()
                .map_err(|_| ())
                .and_then(|mut file| {
                    file.settings_mut().auto_translate = next;
                    file.save().map_err(|_| ())
                })
                .is_ok();
            ui.set_status_text(
                format!(
                    "自动翻译已{}{}",
                    if next { "开启" } else { "关闭" },
                    if saved { "" } else { " · 设置未保存" }
                )
                .into(),
            );
        }
    });
    ui.on_change_direction({
        let weak = weak.clone();
        let file = settings_file.clone();
        move |auto| {
            let Some(ui) = weak.upgrade() else { return };
            ui.invoke_invalidate_translation();
            let saved = file.lock().is_ok_and(|mut file| {
                file.settings_mut().rust_auto_direction = auto;
                file.save().is_ok()
            });
            ui.invoke_reload_languages();
            let status = if !saved {
                "语言方向已切换，本次设置未保存"
            } else if auto {
                "按原文文字类型自动选择翻译方向"
            } else {
                "已使用指定的源语言与目标语言"
            };
            ui.set_status_text(status.into());
        }
    });
    ui.on_swap_languages({
        let weak = weak.clone();
        let file = settings_file.clone();
        let source = source_index.clone();
        let target = target_index.clone();
        move || {
            let Some(ui) = weak.upgrade() else { return };
            let first = source_language(source.load(Ordering::Relaxed));
            let second = target_language(target.load(Ordering::Relaxed));
            let input = ui.get_source_text();
            let Some((from, to)) =
                languages::swapped(&input, first, second, ui.get_auto_direction())
            else {
                return;
            };
            let saved = file.lock().is_ok_and(|mut file| {
                let mut updated = file.clone();
                let s = updated.settings_mut();
                s.select_manual(from.code(), to.code());
                if updated.save().is_err() {
                    return false;
                }
                *file = updated;
                true
            });
            if !saved {
                ui.set_status_text("无法保存语言设置，未交换语言".into());
                return;
            }
            let profile = ui.get_profile_index();
            ui.invoke_invalidate_translation();
            ui.invoke_reload_languages();
            ui.set_status_text("已交换语言，使用手动方向".into());
            if !input.trim().is_empty() {
                ui.invoke_submit_profile(profile, false, false);
            }
        }
    });
    ui.on_switch_target({
        let weak = weak.clone();
        let settings_file = Arc::clone(&settings_file);
        let target_index = Arc::clone(&target_index);
        let engine_state = Arc::clone(&engine_index);
        move |choice| {
            let Some(ui) = weak.upgrade() else { return };
            ui.invoke_invalidate_translation();
            let index = if (0..i32::from(LANGUAGE_COUNT)).contains(&choice) {
                choice as u8
            } else {
                next_supported_target(
                    engine_state.load(Ordering::Relaxed),
                    target_index.load(Ordering::Relaxed),
                )
            };
            let next = language_label(index);
            ui.set_target_language(next.into());
            let saved = settings_file
                .lock()
                .map_err(|_| ())
                .and_then(|mut file| {
                    let s = file.settings_mut();
                    let source = if s.rust_auto_direction {
                        "auto"
                    } else {
                        s.active_languages().0
                    }
                    .to_owned();
                    s.select_manual(&source, language_code(index));
                    file.save().map_err(|_| ())
                })
                .is_ok();
            ui.invoke_reload_languages();
            ui.set_status_text(
                format!(
                    "目标语言已切换为：{next}{}",
                    if saved { "" } else { " · 设置未保存" }
                )
                .into(),
            );
        }
    });
    ui.on_cycle_source({
        let weak = weak.clone();
        let settings_file = Arc::clone(&settings_file);
        let source_index = Arc::clone(&source_index);
        let engine_state = Arc::clone(&engine_index);
        move |choice| {
            let Some(ui) = weak.upgrade() else { return };
            ui.invoke_invalidate_translation();
            let index = if (0..i32::from(SOURCE_LANGUAGE_COUNT)).contains(&choice) {
                choice as u8
            } else {
                next_supported_source(
                    engine_state.load(Ordering::Relaxed),
                    source_index.load(Ordering::Relaxed),
                )
            };
            let label = source_language_label(index);
            ui.set_source_language(label.into());
            let saved = settings_file
                .lock()
                .map_err(|_| ())
                .and_then(|mut file| {
                    let s = file.settings_mut();
                    let from = source_language_code(index);
                    let target = if s.rust_auto_direction {
                        if Language::from_code(from) == Language::from_code(&s.first_language) {
                            &s.second_language
                        } else {
                            &s.first_language
                        }
                    } else {
                        s.active_languages().1
                    }
                    .to_owned();
                    s.select_manual(from, &target);
                    file.save().map_err(|_| ())
                })
                .is_ok();
            ui.invoke_reload_languages();
            ui.set_status_text(
                format!(
                    "源语言已切换为：{label}{}",
                    if saved { "" } else { " · 设置未保存" }
                )
                .into(),
            );
        }
    });
    ui.on_paste_source({
        let weak = weak.clone();
        move || {
            let Some(ui) = weak.upgrade() else { return };
            match clipboard::read_text() {
                Ok(Some(text)) => {
                    ui.invoke_invalidate_translation();
                    ui.set_source_text(text.clone().into());
                    ui.set_status_text(
                        format!("已粘贴 {} 个字符 · Win32 clipboard", text.chars().count()).into(),
                    );
                }
                Ok(None) => ui.set_status_text("剪贴板中没有文本".into()),
                Err(error) => ui.set_status_text(format!("粘贴失败：{error}").into()),
            };
        }
    });
    ui.on_copy_source({
        let weak = weak.clone();
        let sequence = clipboard_sequence.clone();
        move || {
            let Some(ui) = weak.upgrade() else { return };
            let text = ui.get_source_text();
            if text.is_empty() {
                return;
            }
            match clipboard::write_text(&text) {
                Ok(()) => {
                    sequence.store(clipboard::sequence_number(), Ordering::Relaxed);
                    ui.set_status_text("原文已复制到剪贴板".into());
                }
                Err(error) => ui.set_status_text(format!("复制失败：{error}").into()),
            }
        }
    });
    ui.on_copy_result({
        let weak = weak.clone();
        let clipboard_sequence = Arc::clone(&clipboard_sequence);
        move || {
            let Some(ui) = weak.upgrade() else { return };
            let text = ui.get_result_text();
            if text.trim().is_empty() || text.as_str() == "翻译结果" {
                ui.set_status_text("没有可复制的结果".into());
                return;
            }
            match clipboard::write_text(text.as_str()) {
                Ok(()) => {
                    clipboard_sequence.store(clipboard::sequence_number(), Ordering::Relaxed);
                    ui.set_status_text("结果已复制到剪贴板 · Win32 clipboard".into());
                }
                Err(error) => ui.set_status_text(format!("复制失败：{error}").into()),
            };
        }
    });
    phonetics::install(&ui, history_selected.clone(), speech_engine.clone());
    ui.on_stop_speech({
        let weak = weak.clone();
        let speech = speech_engine.clone();
        move |row| {
            if let Some(ui) = weak.upgrade()
                && ui.get_speaking_row() == row
            {
                speech.stop_main(&ui);
            }
        }
    });
    ui.on_speak_source({
        let answers = history_selected.clone();
        let weak = weak.clone();
        let speech_engine = speech_engine.clone();
        let source_index = source_index.clone();
        let target_index = target_index.clone();
        move || {
            let Some(ui) = weak.upgrade() else { return };
            let text = ui.get_source_text();
            if text.trim().is_empty() {
                return;
            }
            let first = source_language(source_index.load(Ordering::Relaxed));
            let language = if ui.get_auto_direction() || first.is_auto() {
                speech::detected(&answers, &text).unwrap_or_else(|| {
                    languages::direction(
                        &text,
                        first,
                        target_language(target_index.load(Ordering::Relaxed)),
                    )
                    .0
                })
            } else {
                first
            };
            speech_engine.toggle(&ui, speech::SOURCE, &text, language);
        }
    });
    ui.on_speak_result({
        let answers = history_selected.clone();
        let source_index = source_index.clone();
        let weak = weak.clone();
        let speech_engine = speech_engine.clone();
        let target_index = Arc::clone(&target_index);
        move |row| {
            let Some(ui) = weak.upgrade() else { return };
            let Some(text) = speech::answer(&ui, row) else {
                return;
            };
            if text.trim().is_empty() || text == "翻译结果" {
                ui.set_status_text("没有可朗读的译文".into());
                return;
            }
            let second = target_language(target_index.load(Ordering::Relaxed));
            let language = speech::target(&ui, &answers, row).unwrap_or_else(|| {
                if !ui.get_query_language().is_empty() {
                    Language::from_code(&ui.get_query_language())
                } else if ui.get_auto_direction() {
                    languages::direction(
                        &ui.get_source_text(),
                        source_language(source_index.load(Ordering::Relaxed)),
                        second,
                    )
                    .1
                } else {
                    second
                }
            });
            speech_engine.toggle(&ui, row, &text, language);
        }
    });
    ui.on_toggle_pin({
        let weak = weak.clone();
        let settings_file = Arc::clone(&settings_file);
        move || {
            let Some(ui) = weak.upgrade() else { return };
            let next = !ui.get_pin_window();
            ui.set_pin_window(next);
            let saved = settings_file
                .lock()
                .map_err(|_| ())
                .and_then(|mut file| {
                    file.settings_mut().always_on_top = next;
                    file.save().map_err(|_| ())
                })
                .is_ok();
            ui.set_status_text(
                format!(
                    "窗口置顶已{}{}",
                    if next { "开启" } else { "关闭" },
                    if saved { "" } else { " · 设置未保存" }
                )
                .into(),
            );
        }
    });
    ui.on_cycle_theme({
        let weak = weak.clone();
        let settings_file = Arc::clone(&settings_file);
        let theme_index = Arc::clone(&theme_index);
        move || {
            let Some(ui) = weak.upgrade() else { return };
            let previous = theme_index
                .try_update(Ordering::Relaxed, Ordering::Relaxed, |index| {
                    Some((index + 1) % 3)
                })
                .unwrap_or(0);
            let next = (previous + 1) % 3;
            let label = theme_name(next);
            ui.set_theme_label(label.into());
            apply_theme(&ui, next);
            let saved = settings_file
                .lock()
                .map_err(|_| ())
                .and_then(|mut file| {
                    file.settings_mut().app_theme = label.into();
                    file.save().map_err(|_| ())
                })
                .is_ok();
            ui.set_status_text(
                format!(
                    "主题已切换为：{label}{}",
                    if saved { "" } else { " · 设置未保存" }
                )
                .into(),
            );
        }
    });
    let _daily_cleanup = saved::daily_cleanup(&ui, history_store.clone());
    saved::install(
        &ui,
        history_store.clone(),
        history_selected.clone(),
        clipboard_sequence.clone(),
        history_enabled,
    );
    let providers = Providers {
        presets: Arc::new(Mutex::new(presets::load(&settings_file.lock().unwrap()))),
        provider_keys,
        deepl_use_free_api,
        deepl_use_quality_optimized,
        gemini_model,
        ollama_config,
        custom_openai_config,
        openai_config,
        glossary_terms,
    };
    guide::install(&ui, settings_file.clone(), providers.clone(), cache.clone());
    hover::install(
        &ui,
        dictionary_cache,
        providers.clone(),
        settings_file.clone(),
        selection_capture_active.clone(),
    );
    preferences::install(
        &ui,
        settings_file.clone(),
        providers.clone(),
        auto_play_translation.clone(),
        speech_engine.clone(),
        history_store.clone(),
        hotkey_runtime,
    );
    ui.on_open_documents({
        let main = ui.as_weak();
        let slot = std::cell::OnceCell::new();
        let engine_index = engine_index.clone();
        let source_index = source_index.clone();
        let target_index = target_index.clone();
        let providers = providers.clone();
        let settings_file = settings_file.clone();
        move || {
            if let Some(ui) = main.upgrade() {
                ui.set_hide_on_blur(false);
            }
            let create = || {
                documents::install(
                    providers.clone(),
                    engine_index.clone(),
                    source_index.clone(),
                    target_index.clone(),
                    settings_file.clone(),
                    local_app_data.join("Easydict").join("rust-documents.db"),
                    documents::choose,
                )
            };

            if let Some(window) = lazy_window(&slot, create, &main) {
                window.invoke_present();
            }
        }
    });
    profiles::install(
        &ui,
        settings_file.clone(),
        engine_index.clone(),
        providers.provider_keys.clone(),
    );
    anki::install(&ui, settings_file.clone(), history_selected.clone());
    actions::install(&ui, settings_file.clone());
    ui.invoke_refresh_services();
    ui.invoke_focus_input();
    // Only allocate cancellation state for services that have actually run.
    let requests = std::rc::Rc::new(std::cell::RefCell::new(std::collections::BTreeMap::<
        u8,
        requests::Requests,
    >::new()));
    let queue = requests::Requests::default();
    refinement::install(
        &ui,
        providers.clone(),
        requests.clone(),
        queue.clone(),
        history_store.clone(),
        history_selected.clone(),
    );
    foundry::recovery::install(&ui, providers.provider_keys.clone());
    ui.on_invalidate_translation({
        let monitor = monitor.clone();
        let timings = timings.clone();
        let selected = history_selected.clone();
        let queue = queue.clone();
        let requests = requests.clone();
        let weak = weak.clone();
        move || {
            monitor.borrow_mut().cancel();
            queue.invalidate();
            let mut cancelled = false;
            for request in requests.borrow().values() {
                cancelled |= request.invalidate();
            }
            if let Some(ui) = weak.upgrade() {
                if let Ok(mut active) = selected.lock() {
                    active.clear();
                }
                ui.invoke_reset_recovery();
                ui.set_inserted_row(-2);
                timings.clear(&ui);
                ui.invoke_stop_speech(ui.get_speaking_row());
                ui.invoke_stop_recording();
                saved::reset_query(&ui);
                clear_history_detail(&ui);
                ui.set_result_text("".into());
                ui.set_working(false);
                ui.set_duration(Default::default());
                ui.invoke_dismiss_suggestions();
                ui.set_answer_provider(Default::default());
                ui.set_answer_service(Default::default());
                ui.set_grammar_mode(false);
                ui.set_grammar_fallback(false);
                ui.set_query_language(Default::default());
                ui.set_readings(Default::default());
                ui.set_details(Default::default());
                ui.set_result_order(Default::default());
                ui.set_results(Default::default());
            }
            if cancelled {
                if let Some(ui) = weak.upgrade() {
                    ui.set_status_text("已停止等待翻译".into());
                    ui.set_result_text("".into());
                }
            }
        }
    });
    ui.on_query_service({
        let settings_file = settings_file.clone();
        let cache = Arc::clone(&cache);
        let auto_play_translation = Arc::clone(&auto_play_translation);
        let speech_engine = speech_engine.clone();
        let history_store = Arc::clone(&history_store);
        let history_selected = Arc::clone(&history_selected);
        let target_index = Arc::clone(&target_index);
        let source_index = Arc::clone(&source_index);
        move |selected_engine, row, screenshot| {
            let Ok(selected_engine) = u8::try_from(selected_engine) else {
                return;
            };
            if !accounts::available(selected_engine) {
                return;
            }
            let requests = requests
                .borrow_mut()
                .entry(selected_engine)
                .or_default()
                .clone();
            let Some(ui) = weak.upgrade() else { return };
            if row < 0 || row == ui.get_recovery_row() {
                ui.invoke_reset_recovery();
            }
            let grammar = ui.get_grammar_mode().then(|| ui.get_include_explanations());
            let kind = if grammar.is_some() {
                HistoryKind::Grammar
            } else if screenshot {
                HistoryKind::ScreenshotTranslation
            } else {
                HistoryKind::Translation
            };
            let input = ui.get_source_text().to_string();
            if input.trim().is_empty() {
                ui.invoke_invalidate_translation();
                ui.set_result_text("请先输入要翻译的文本".into());
                return;
            }
            ui.set_hide_on_blur(true);
            let trace = Trace::start(Stage::Routing);
            let engine = engine_name(selected_engine);
            let first = source_language(source_index.load(Ordering::Relaxed));
            let second = target_language(target_index.load(Ordering::Relaxed));
            let (source_language, target_language) = if grammar.is_some() {
                let lang = Language::from_code(&ui.get_query_language());
                (lang, lang)
            } else if ui.get_grammar_fallback() {
                (first, Language::from_code(&ui.get_query_language()))
            } else if ui.get_auto_direction() {
                if selected_engine == LOCAL_AI {
                    languages::direction(&input, first, second)
                } else {
                    // Let the service detect the exact source. Script is only a
                    // hint for selecting the opposite side of the language pair.
                    (
                        Language::Auto,
                        languages::direction(&input, first, second).1,
                    )
                }
            } else {
                (first, second)
            };
            if !engine_supports_language(selected_engine, source_language)
                || !engine_supports_language(selected_engine, target_language)
            {
                timings.track(row, &trace);
                trace.finish(false);
                profiles::set_elapsed(&ui, row, "诊断");
                profiles::display(&ui, row, "不支持当前语言组合".into(), false, false);
                ui.set_status_text(
                    format!("{engine} 不支持当前语言组合，请切换源语言或目标语言").into(),
                );
                return;
            }
            let source = source_language.code();
            let target = target_language.code();
            trace.mark(Stage::Preparation);
            let translator = providers.snapshot(selected_engine);
            let scope = (row >= 0
                && grammar.is_none()
                && refinement::supported(selected_engine)
                && (ui.get_ai_context() || ui.get_ai_words()))
            .then(|| translator.cache_scope());
            let cache_key = match grammar {
                Some(why) => TranslationCache::cache_key(
                    &format!("{}:grammar-v1:{why}", translator.cache_scope()),
                    source,
                    target,
                    &input,
                ),
                None => translator.lookup_key(source, target, &input),
            };
            let Some(ticket) = requests.begin(&cache_key, kind) else {
                return;
            };
            ui.invoke_stop_speech(row);
            if row < 0 {
                saved::reset_query(&ui);
                if let Ok(mut answers) = history_selected.lock() {
                    answers.clear();
                }
            }
            let weak = weak.clone();
            let cache = cache.clone();
            let history_store_for_request = Arc::clone(&history_store);
            let history_selected_for_request = Arc::clone(&history_selected);
            let auto_play_for_request = Arc::clone(&auto_play_translation);
            let speech_engine_for_request = speech_engine.clone();
            let history_source = input.clone();
            let history_target = target.to_owned();
            let stream_requests = requests.clone();
            let stream_ticket = ticket.clone();
            timings.track(row, &trace);
            let completion = trace.clone();
            let recovery = (selected_engine == LOCAL_AI).then(|| translator.keys.foundry.clone());
            let completed_engine = engine.clone();
            let region_file = settings_file.clone();
            let region_keys = providers.provider_keys.clone();
            let service_id = engine_id(selected_engine);
            let complete = move |ui: AppWindow,
                                 result: Result<
                easydict_core::TranslationResult,
                easydict_core::ProviderError,
            >,
                                 status: &'static str| {
                let Some(kind) = requests.finish(&ticket) else {
                    return;
                };
                let duration = completion.finish(result.is_ok());
                let elapsed = if status == "已使用缓存" {
                    "缓存".to_owned()
                } else {
                    format!("{} ms", duration.as_millis())
                };
                profiles::set_elapsed(&ui, row, &elapsed);
                match result {
                    Ok(result) => {
                        if row <= 0 && auto_play_for_request.load(Ordering::Relaxed) {
                            speech_engine_for_request.play(
                                &ui,
                                row,
                                &result.text,
                                Language::from_code(&result.to),
                            );
                        }
                        profiles::display_translation(&ui, row, &result);
                        let entry = HistoryEntry {
                            query: None,
                            kind,
                            created_at: 0,
                            service: result.service,
                            service_id,
                            source: history_source,
                            translation: result.text,
                            dictionary: result.dictionary.map(Arc::from),
                            explanation: result.explanation,
                            from: result.from,
                            to: history_target,
                            favorite: false,
                            hidden: false,
                            pinned: false,
                            tags: Vec::new(),
                            note: String::new(),
                        };
                        let saved = saved::record(
                            &ui,
                            &history_store_for_request,
                            &history_selected_for_request,
                            row,
                            entry,
                        );
                        if let Some(scope) = scope {
                            refinement::attach(&ui, row, scope);
                        }
                        ui.set_status_text(
                            format!(
                                "{completed_engine} · {status}{}",
                                if !saved {
                                    " · 历史记录保存失败"
                                } else {
                                    ""
                                }
                            )
                            .into(),
                        );
                    }
                    Err(error) => {
                        profiles::display(
                            &ui,
                            row,
                            format!(
                                "{}失败：{error}",
                                if grammar.is_some() {
                                    "纠错"
                                } else {
                                    "翻译"
                                }
                            )
                            .into(),
                            false,
                            false,
                        );
                        ui.set_status_text(
                            if let Some(config) = &recovery {
                                foundry::recovery::offer(&ui, row, config, &error)
                            } else if matches!(
                                accounts::get(selected_engine).map_or(selected_engine, |a| a.base),
                                CLAUDE | CODEX | COPILOT
                            ) {
                                "请检查命令行翻译设置和登录状态"
                            } else {
                                "请检查 API 密钥或网络连接后重试"
                            }
                            .into(),
                        );
                        region::failed(&ui, &region_file, &region_keys, selected_engine, &error);
                    }
                }
            };
            if row < 0 {
                ui.set_answer_provider(icons::provider(selected_engine));
                ui.set_answer_service(engine.as_str().into());
            }
            trace.mark(Stage::Memory);
            let allow_cache = translator.allow_cache();
            if allow_cache && let Some(result) = cache.get_hot(&cache_key) {
                complete(ui, Ok(result), "已使用缓存");
                return;
            }
            profiles::display(&ui, row, "".into(), true, false);
            let action = if grammar.is_some() {
                "纠错"
            } else {
                "翻译"
            };
            ui.set_status_text(format!("正在通过 {engine} {action}…").into());
            trace.mark(Stage::Queue);
            let work = move || {
                if !stream_requests.current(&stream_ticket) {
                    return;
                }
                trace.mark(Stage::Cache);
                if allow_cache && let Some(result) = cache.get(&cache_key) {
                    trace.mark(Stage::Publish);
                    let _ = weak
                        .upgrade_in_event_loop(move |ui| complete(ui, Ok(result), "已使用缓存"));
                    return;
                }
                if !stream_requests.current(&stream_ticket) {
                    return;
                }
                let current = stream_requests.clone();
                let id = stream_ticket.clone();
                let mut request = TranslationRequest::new(input, source, target);
                request.grammar = grammar;
                let stream_weak = weak.clone();
                let mut streamed = String::new();
                let mut last_paint = std::time::Instant::now()
                    .checked_sub(std::time::Duration::from_secs(1))
                    .unwrap_or_else(std::time::Instant::now);
                let output = trace.clone();
                let snapshots = translator
                    .keys
                    .registry
                    .plugins
                    .contains_key(&selected_engine);
                let paint_stream = move |delta: &str| {
                    if !stream_requests.current(&stream_ticket) {
                        return;
                    }
                    if streamed.is_empty() && !delta.is_empty() {
                        output.mark(Stage::Streaming);
                    }
                    if snapshots {
                        streamed.clear();
                    }
                    streamed.push_str(delta);
                    if last_paint.elapsed() >= std::time::Duration::from_millis(80) {
                        last_paint = std::time::Instant::now();
                        let snapshot = if grammar.is_some() {
                            easydict_core::grammar::preview(&streamed)
                        } else {
                            streamed.clone()
                        };
                        let q = stream_requests.clone();
                        let t = stream_ticket.clone();
                        let _ = stream_weak.clone().upgrade_in_event_loop(move |ui| {
                            if q.current(&t) {
                                profiles::display(&ui, row, snapshot.into(), true, false);
                            }
                        });
                    }
                };
                trace.mark(Stage::Provider);
                let observer = trace.clone();
                let result = easydict_http::timing::observe(
                    move |e| observer.http(e),
                    || translator.run(request, paint_stream, &|| !current.current(&id)),
                );
                if !current.current(&id) {
                    return;
                }
                if result.is_ok() {
                    trace.mark(Stage::Store);
                }
                let status = match &result {
                    Ok(value) if allow_cache && cache.put(cache_key, value.clone()).is_err() => {
                        "处理完成 · 缓存保存失败"
                    }
                    _ if grammar.is_some() => "纠错完成",
                    _ => "翻译成功",
                };
                trace.mark(Stage::Publish);
                let _ = weak.upgrade_in_event_loop(move |ui| complete(ui, result, status));
            };
            if row < 0 {
                queue.submit(work);
            } else {
                queue.submit_row(work);
            }
        }
    });
    ui.set_start_with_guide(show_guide);
    if !hidden {
        ui.show()?;
        if !show_guide {
            panel.borrow_mut().poll(&ui);
        }
    }
    if show_guide {
        ui.invoke_open_guide();
    }
    if launch == Launch::Ocr {
        let weak = ui.as_weak();
        slint::Timer::single_shot(std::time::Duration::from_millis(500), move || {
            if let Some(ui) = weak.upgrade() {
                ui.invoke_ocr_translate(false);
            }
        });
    }
    let result = slint::run_event_loop_until_quit();
    if can_save_size {
        panel::save(&ui, &settings_file);
    }
    result
}

#[derive(Clone)]
struct Providers {
    presets: Arc<Mutex<presets::Catalog>>,
    provider_keys: Arc<Mutex<ProviderKeys>>,
    deepl_use_free_api: Arc<AtomicBool>,
    deepl_use_quality_optimized: Arc<AtomicBool>,
    gemini_model: Arc<Mutex<String>>,
    ollama_config: Arc<Mutex<OllamaConfig>>,
    custom_openai_config: Arc<Mutex<CustomOpenAiConfig>>,
    openai_config: Arc<Mutex<OpenAiConfig>>,
    glossary_terms: Arc<easydict_glossary::Glossary>,
}

struct Translator {
    preset: Option<Arc<presets::Preset>>,
    selected_engine: u8,
    keys: ProviderKeys,
    deepl_use_free_api: bool,
    deepl_use_quality_optimized: bool,
    gemini_model: String,
    ollama_config: OllamaConfig,
    custom_openai_config: CustomOpenAiConfig,
    openai_config: OpenAiConfig,
    glossary_terms: Arc<easydict_glossary::Glossary>,
}
impl Providers {
    fn snapshot(&self, selected_engine: u8) -> Translator {
        let keys = self
            .provider_keys
            .lock()
            .map(|keys| keys.clone())
            .unwrap_or_default();
        let deepl_use_free_api = self.deepl_use_free_api.load(Ordering::Relaxed);
        let deepl_use_quality_optimized = self.deepl_use_quality_optimized.load(Ordering::Relaxed);
        let gemini_model = self
            .gemini_model
            .lock()
            .map(|model| model.clone())
            .unwrap_or_else(|poisoned| poisoned.into_inner().clone());
        let ollama_config = self
            .ollama_config
            .lock()
            .map(|config| config.clone())
            .unwrap_or_else(|poisoned| poisoned.into_inner().clone());
        let custom_openai_config = self
            .custom_openai_config
            .lock()
            .map(|config| config.clone())
            .unwrap_or_else(|poisoned| poisoned.into_inner().clone());
        let openai_config = self
            .openai_config
            .lock()
            .map(|config| config.clone())
            .unwrap_or_else(|poisoned| poisoned.into_inner().clone());

        Translator {
            preset: self
                .presets
                .lock()
                .unwrap_or_else(|e| e.into_inner())
                .get(selected_engine as usize)
                .cloned()
                .flatten(),
            selected_engine,
            keys,
            deepl_use_free_api,
            deepl_use_quality_optimized,
            gemini_model,
            ollama_config,
            custom_openai_config,
            openai_config,
            glossary_terms: self.glossary_terms.clone(),
        }
    }
}
impl Translator {
    fn lookup_key(&self, source: &str, target: &str, input: &str) -> String {
        let mut scope = self.cache_scope();
        if matches!(self.selected_engine, 0 | 1 | GOOGLE_DICT)
            && easydict_core::dictionary::is_word_query(input)
        {
            scope.push_str(":dictionary-v1");
        }
        TranslationCache::cache_key(&scope, source, target, input)
    }

    fn run(
        &self,
        request: TranslationRequest,
        paint_stream: impl FnMut(&str),
        cancelled: &dyn Fn() -> bool,
    ) -> Result<easydict_core::TranslationResult, easydict_core::ProviderError> {
        self.execute(request, true, paint_stream, cancelled)
    }
    fn translate_span(
        &self,
        request: TranslationRequest,
        cancelled: &dyn Fn() -> bool,
    ) -> Result<easydict_core::TranslationResult, easydict_core::ProviderError> {
        self.execute(request, false, |_| {}, cancelled)
    }
    fn execute(
        &self,
        request: TranslationRequest,
        interactive: bool,
        mut paint_stream: impl FnMut(&str),
        cancelled: &dyn Fn() -> bool,
    ) -> Result<easydict_core::TranslationResult, easydict_core::ProviderError> {
        let Self {
            preset,
            selected_engine,
            keys,
            deepl_use_free_api,
            deepl_use_quality_optimized,
            gemini_model,
            ollama_config,
            custom_openai_config,
            openai_config,
            glossary_terms,
        } = self;
        if cancelled() {
            return Err(easydict_core::ProviderError::Upstream("翻译已取消".into()));
        }
        if !keys.international && international_only(*selected_engine) {
            return Err(easydict_core::ProviderError::Upstream(
                "国际服务已关闭".into(),
            ));
        }
        let account = keys.registry.get(*selected_engine);
        let result = if !keys.registry.available(*selected_engine) {
            return Err(easydict_core::ProviderError::Upstream(
                "AI 账户已停用或配置无效".into(),
            ));
        } else if let Some(p) = keys.registry.plugins.get(selected_engine) {
            let options = keys.bob_options.get(selected_engine).ok_or_else(|| {
                easydict_core::ProviderError::Upstream("无法读取 Bob 插件选项".into())
            })?;
            p.translate(options, &request, |delta| paint_stream(delta), cancelled)
        } else if let Some(account) = account {
            let key = keys.account_keys.get(selected_engine).ok_or_else(|| {
                easydict_core::ProviderError::Upstream("无法解密 AI 账户密钥".into())
            })?;
            account.translate(key, &request, |delta| paint_stream(delta), cancelled)
        } else {
            match *selected_engine {
                0 => {
                    static PROVIDER: std::sync::OnceLock<YoudaoProvider> =
                        std::sync::OnceLock::new();
                    let provider = PROVIDER.get_or_init(YoudaoProvider::new);
                    provider.query(&keys.youdao, &request, interactive, cancelled)
                }
                1 => {
                    static PROVIDER: std::sync::OnceLock<GoogleProvider> =
                        std::sync::OnceLock::new();
                    PROVIDER
                        .get_or_init(GoogleProvider::new)
                        .translate(&request)
                }
                CLAUDE | CODEX | COPILOT => keys.cli[(*selected_engine - CLAUDE) as usize]
                    .translate(
                        *selected_engine,
                        &request,
                        |delta| paint_stream(delta),
                        cancelled,
                    ),
                BING => easydict_mt::bing::translate(keys.international, &request, cancelled),
                GOOGLE_DICT => {
                    static DICT: std::sync::OnceLock<easydict_google::web::GoogleDictionary> =
                        std::sync::OnceLock::new();
                    DICT.get_or_init(Default::default).translate(&request)
                }
                CAIYUN => MachineTranslation::Caiyun.translate(&keys.caiyun, &request),
                LOCAL_AI => {
                    keys.foundry
                        .translate(&request, |delta| paint_stream(delta), cancelled)
                }
                MAGPIE => keys.magpie.translate(&request, |delta| paint_stream(delta)),
                VOLCANO => MachineTranslation::Volcano.translate_with_id(
                    &keys.volcano.id,
                    &keys.volcano.secret,
                    &request,
                ),
                NIUTRANS => MachineTranslation::NiuTrans.translate(&keys.niutrans, &request),
                8 => DeepLProvider::new(keys.deepl.as_str())
                    .with_web_first(*deepl_use_free_api)
                    .with_quality_optimized(*deepl_use_quality_optimized)
                    .translate(&request),
                9 => GeminiProvider::new(keys.gemini.as_str())
                    .with_model(gemini_model.as_str())
                    .translate_stream(&request, |delta| paint_stream(delta)),
                10 => {
                    let config = ollama_config;
                    OpenAiCompatibleProvider::ollama()
                        .with_endpoint(config.endpoint.as_str())
                        .with_model(config.model.as_str())
                        .with_prompt_style(config.prompt_style.clone())
                        .translate_stream(&request, |delta| paint_stream(delta))
                }
                12 => {
                    if custom_openai_config.endpoint.trim().is_empty() {
                        Err(easydict_core::ProviderError::Upstream(
                            "Custom OpenAI endpoint is not configured".into(),
                        ))
                    } else {
                        let provider = OpenAiCompatibleProvider::new(
                            "custom-openai",
                            "Custom OpenAI",
                            custom_openai_config.endpoint.as_str(),
                            keys.get(12).to_owned(),
                            custom_openai_config.model.as_str(),
                        )
                        .with_optional_api_key()
                        .with_api_format(ApiFormat::detect_from_endpoint(
                            custom_openai_config.endpoint.as_str(),
                        ));
                        provider.translate_stream(&request, |delta| paint_stream(delta))
                    }
                }
                13 => OpenAiCompatibleProvider::openai(keys.get(13).to_owned())
                    .with_endpoint(openai_config.endpoint.as_str())
                    .with_model(openai_config.model.as_str())
                    .with_api_format(openai_config.format)
                    .with_temperature(openai_config.temperature)
                    .translate_stream(&request, |delta| paint_stream(delta)),
                engine => {
                    let mut provider = openai_provider(engine, &keys.openai);
                    if let Some(config) = preset {
                        provider = provider
                            .with_model(config.model.as_str())
                            .with_endpoint(config.endpoint.as_str());
                    }
                    provider.translate_stream(&request, |delta| paint_stream(delta))
                }
            }
        };
        result.map(|mut result| {
            if let Some(account) = account {
                result.service = account.label.clone();
            }
            if request.grammar.is_none()
                && request.revision.is_none()
                && !request.document.as_ref().is_some_and(|p| p.analysis)
                && !glossary_terms.is_empty()
                && Language::from_code(&request.to) == Language::SimplifiedChinese
            {
                if let Some(dict) = &mut result.dictionary {
                    for meaning in dict.definitions.iter_mut().flat_map(|d| &mut d.meanings) {
                        *meaning = glossary_terms.replace(meaning);
                    }
                }
                result.text = glossary_terms.replace(&result.text);
            }
            result
        })
    }
}
fn finish_silent_ocr<E: std::fmt::Display>(
    ui: &AppWindow,
    result: Result<Option<String>, String>,
    sequence: &AtomicU32,
    write: impl FnOnce(&str) -> Result<(), E>,
    read_sequence: impl FnOnce() -> u32,
) {
    match result {
        Ok(Some(text)) if !text.trim().is_empty() => match write(&text) {
            Ok(()) => {
                // Suppress our own clipboard update even when auto-translate is enabled.
                sequence.store(read_sequence(), Ordering::Relaxed);
                ui.set_status_text("识别文字已复制".into());
            }
            Err(error) => ui.set_status_text(format!("复制失败：{error}").into()),
        },
        other => finish_ocr(ui, other),
    }
}

fn finish_ocr(ui: &AppWindow, result: Result<Option<String>, String>) {
    match result {
        Ok(Some(text)) if !text.trim().is_empty() => {
            if saved::dirty(ui) {
                ui.set_status_text("识别完成，尚未翻译".into());
            }
            saved::external_text(ui, text, "", true);
        }
        Ok(Some(_)) => ui.set_status_text("未识别到文字".into()),
        Ok(None) => ui.set_status_text("已取消截图".into()),
        Err(error) => ui.set_status_text(format!("截图识别失败：{error}").into()),
    }
    let v = ui.global::<Saved>();
    if v.get_opened() && !v.get_leaving() {
        v.set_message(ui.get_status_text());
    }
}

#[allow(clippy::too_many_arguments)]
fn show_history_detail(ui: &AppWindow, entry: &HistoryEntry) {
    ui.set_history_has_selection(true);
    ui.set_history_favorite(entry.favorite);
}

fn clear_history_detail(ui: &AppWindow) {
    ui.set_history_has_selection(false);
    ui.set_history_favorite(false);
}

fn history_metadata_error_message(error: MetadataError) -> String {
    match error {
        MetadataError::MissingEntry => "所选历史记录已不存在".to_owned(),
        MetadataError::NotFavorited => "请先收藏当前历史再编辑标签/备注".to_owned(),
        MetadataError::NoteTooLong => "备注最多 2000 个字符".to_owned(),
        MetadataError::TooManyTags => "标签最多 20 个".to_owned(),
        MetadataError::TagTooLong(tag) => format!("标签最多 40 个字符：{tag}"),
    }
}

fn engine_name(index: u8) -> String {
    if let Some(p) = accounts::plugin(index) {
        return p.label.clone();
    }
    if !accounts::available(index) && accounts::get(index).is_none() {
        return "AI 账户配置无效".into();
    }
    if let Some(a) = accounts::get(index) {
        return a.label.clone();
    }
    builtin_name(index).into()
}
fn builtin_name(index: u8) -> &'static str {
    match index {
        0 => "Youdao",
        1 => "Google Translate",
        CLAUDE => "Claude Code",
        CODEX => "Codex CLI",
        COPILOT => "GitHub Copilot",
        BING => easydict_mt::bing::NAME,
        GOOGLE_DICT => easydict_google::web::NAME,
        2 => "DeepSeek",
        3 => "Groq",
        4 => "Zhipu (智谱)",
        5 => "Kimi (Moonshot AI)",
        6 => "OpenRouter",
        7 => "GitHub Models",
        8 => "DeepL",
        9 => "Gemini",
        10 => "Ollama",
        11 => "OrcaRouter",
        12 => "Custom OpenAI",
        13 => "OpenAI",
        DOUBAO => "Doubao",
        CAIYUN => MachineTranslation::Caiyun.name(),
        NIUTRANS => MachineTranslation::NiuTrans.name(),
        VOLCANO => MachineTranslation::Volcano.name(),
        LOCAL_AI => "Windows 本地 AI",
        MAGPIE => "Magpie",
        _ => "DeepSeek",
    }
}

const CAIYUN: u8 = 15;
const NIUTRANS: u8 = 16;
const VOLCANO: u8 = 17;
const MAGPIE: u8 = 18;
const GOOGLE_DICT: u8 = 19;
const LOCAL_AI: u8 = 20;
const BING: u8 = 21;
const CLAUDE: u8 = 22;
const CODEX: u8 = 23;
const COPILOT: u8 = 24;
const ENGINE_COUNT: u8 = 25;
fn international_only(engine: u8) -> bool {
    matches!(
        ENGINE_IDS.get(engine as usize).copied(),
        Some(
            "google"
                | "google_web"
                | "deepl"
                | "openai"
                | "gemini"
                | "groq"
                | "github"
                | "openrouter"
                | "orcarouter"
        )
    )
}
const ENGINE_IDS: [&str; ENGINE_COUNT as usize] = [
    "youdao",
    "google",
    "deepseek",
    "groq",
    "zhipu",
    "kimi",
    "openrouter",
    "github",
    "deepl",
    "gemini",
    "ollama",
    "orcarouter",
    "custom-openai",
    "openai",
    "doubao",
    "caiyun",
    "niutrans",
    "volcano",
    "magpie",
    "google_web",
    "windows-local-ai",
    "bing",
    "claude-code",
    "codex",
    "copilot",
];

fn engine_id(index: u8) -> String {
    if let Some(p) = accounts::plugin(index) {
        return p.id.clone();
    }
    accounts::get(index).map_or_else(
        || {
            ENGINE_IDS
                .get(index as usize)
                .copied()
                .unwrap_or_default()
                .to_string()
        },
        |a| a.id().to_owned(),
    )
}

fn initial_engine(preferred: Option<&str>, legacy_services: &[String]) -> u8 {
    preferred
        .and_then(engine_index_for_service)
        .or_else(|| {
            legacy_services
                .iter()
                .find_map(|service| engine_index_for_service(service))
        })
        .unwrap_or(0)
}

const OPENAI_API_KEY_COUNT: usize = 10;

#[derive(Clone, Copy)]
enum CredentialSlot {
    OpenAi(usize),
    DeepL,
    Gemini,
    Caiyun,
    NiuTrans,
}

#[derive(Clone, Copy)]
struct EngineCredential {
    setting_key: &'static str,
    environment_key: &'static str,
    slot: CredentialSlot,
}

fn engine_credential(engine: u8) -> Option<EngineCredential> {
    if accounts::get(engine).is_some() {
        return None;
    }
    let (setting_key, environment_key, slot) = match engine {
        2 => (
            "DeepSeekApiKey",
            "DEEPSEEK_API_KEY",
            CredentialSlot::OpenAi(0),
        ),
        3 => ("GroqApiKey", "GROQ_API_KEY", CredentialSlot::OpenAi(1)),
        4 => ("ZhipuApiKey", "ZHIPU_API_KEY", CredentialSlot::OpenAi(2)),
        5 => ("KimiApiKey", "KIMI_API_KEY", CredentialSlot::OpenAi(3)),
        6 => (
            "OpenRouterApiKey",
            "OPENROUTER_API_KEY",
            CredentialSlot::OpenAi(4),
        ),
        7 => (
            "GitHubModelsToken",
            "GITHUB_MODELS_TOKEN",
            CredentialSlot::OpenAi(5),
        ),
        8 => ("DeepLApiKey", "DEEPL_API_KEY", CredentialSlot::DeepL),
        9 => ("GeminiApiKey", "GEMINI_API_KEY", CredentialSlot::Gemini),
        11 => (
            "OrcaRouterApiKey",
            "ORCAROUTER_API_KEY",
            CredentialSlot::OpenAi(6),
        ),
        12 => (
            "CustomOpenAIApiKey",
            "CUSTOM_OPENAI_API_KEY",
            CredentialSlot::OpenAi(7),
        ),
        CAIYUN => ("CaiyunApiKey", "CAIYUN_API_KEY", CredentialSlot::Caiyun),
        NIUTRANS => (
            "NiuTransApiKey",
            "NIUTRANS_API_KEY",
            CredentialSlot::NiuTrans,
        ),
        DOUBAO => ("DoubaoApiKey", "DOUBAO_API_KEY", CredentialSlot::OpenAi(9)),
        13 => ("OpenAIApiKey", "OPENAI_API_KEY", CredentialSlot::OpenAi(8)),
        _ => return None,
    };
    Some(EngineCredential {
        setting_key,
        environment_key,
        slot,
    })
}

#[derive(Clone)]
struct ProviderKeys {
    orca_signed: bool,
    international: bool,
    openai: [String; OPENAI_API_KEY_COUNT],
    deepl: String,
    gemini: String,
    caiyun: String,
    niutrans: String,
    volcano: mt_settings::AccessPair,
    youdao: easydict_youdao::Official,
    registry: Arc<accounts::Registry>,
    bob_options: Arc<std::collections::BTreeMap<u8, std::collections::BTreeMap<String, String>>>,
    account_keys: Arc<std::collections::BTreeMap<u8, String>>,
    cli: [agent_cli::Config; 3],
    foundry: foundry::Config,
    magpie: easydict_openai::magpie::Gateway,
}

impl Default for ProviderKeys {
    fn default() -> Self {
        Self {
            openai: std::array::from_fn(|_| String::new()),
            caiyun: String::new(),
            niutrans: String::new(),
            registry: accounts::current(),
            account_keys: Default::default(),
            bob_options: Default::default(),
            orca_signed: false,
            international: true,
            cli: Default::default(),
            foundry: Default::default(),
            magpie: Default::default(),
            volcano: Default::default(),
            youdao: Default::default(),
            deepl: String::new(),
            gemini: String::new(),
        }
    }
}

impl ProviderKeys {
    fn load(settings_file: &SettingsFile) -> Self {
        let mut keys = Self {
            orca_signed: orca::signed(settings_file),
            international: settings_file.settings().enable_international_services,
            cli: [CLAUDE, CODEX, COPILOT]
                .map(|engine| agent_cli::Config::load(settings_file, engine)),
            foundry: foundry::Config::load(settings_file),
            magpie: magpie::load(settings_file),
            volcano: mt_settings::AccessPair::load(settings_file),
            youdao: mt_settings::youdao(settings_file),
            ..Self::default()
        };
        keys.bob_options = Arc::new(
            keys.registry
                .plugins
                .iter()
                .filter_map(|(&slot, p)| Some((slot, p.options(settings_file)?)))
                .collect(),
        );
        for engine in 2..accounts::count() {
            if let Some(account) = accounts::get(engine) {
                if account.enabled() {
                    let secret = if matches!(account.base, 10 | CLAUDE | CODEX | COPILOT) {
                        Some(String::new())
                    } else {
                        credentials::unprotect_or_plaintext(
                            settings_file
                                .raw_string(&account.secret_field)
                                .unwrap_or_default(),
                        )
                        .ok()
                    };
                    if let Some(key) = secret {
                        Arc::make_mut(&mut keys.account_keys).insert(engine, key);
                    }
                }
                continue;
            }
            if let Some(credential) = engine_credential(engine) {
                let value = configured_api_key(
                    settings_file,
                    credential.setting_key,
                    credential.environment_key,
                );
                keys.set(engine, value);
            }
        }
        keys
    }

    fn get(&self, engine: u8) -> &str {
        if let Some(key) = self.account_keys.get(&engine) {
            return key;
        }
        match engine_credential(engine).map(|credential| credential.slot) {
            Some(CredentialSlot::OpenAi(index)) => &self.openai[index],
            Some(CredentialSlot::Caiyun) => &self.caiyun,
            Some(CredentialSlot::NiuTrans) => &self.niutrans,
            Some(CredentialSlot::DeepL) => &self.deepl,
            Some(CredentialSlot::Gemini) => &self.gemini,
            None => "",
        }
    }

    fn set(&mut self, engine: u8, value: String) -> bool {
        match engine_credential(engine).map(|credential| credential.slot) {
            Some(CredentialSlot::OpenAi(index)) => self.openai[index] = value,
            Some(CredentialSlot::Caiyun) => self.caiyun = value,
            Some(CredentialSlot::NiuTrans) => self.niutrans = value,
            Some(CredentialSlot::DeepL) => self.deepl = value,
            Some(CredentialSlot::Gemini) => self.gemini = value,
            None => return false,
        }
        true
    }
}

fn openai_provider(
    engine: u8,
    api_keys: &[String; OPENAI_API_KEY_COUNT],
) -> OpenAiCompatibleProvider {
    match engine {
        DOUBAO => OpenAiCompatibleProvider::doubao(api_keys[9].clone()),
        3 => OpenAiCompatibleProvider::groq(api_keys[1].clone()),
        4 => OpenAiCompatibleProvider::zhipu(api_keys[2].clone()),
        5 => OpenAiCompatibleProvider::kimi(api_keys[3].clone()),
        6 => OpenAiCompatibleProvider::openrouter(api_keys[4].clone()),
        7 => OpenAiCompatibleProvider::github_models(api_keys[5].clone()),
        11 => OpenAiCompatibleProvider::orcarouter(api_keys[6].clone()),
        _ => OpenAiCompatibleProvider::deepseek(api_keys[0].clone()),
    }
}

fn environment_api_key(environment_name: &str) -> Option<String> {
    std::env::var(environment_name)
        .ok()
        .filter(|value| !value.trim().is_empty())
}

fn configured_api_key(
    settings_file: &SettingsFile,
    setting_name: &str,
    environment_name: &str,
) -> String {
    if let Some(value) = environment_api_key(environment_name) {
        return value;
    }
    settings_file
        .raw_string(setting_name)
        .and_then(|stored| credentials::unprotect_or_plaintext(stored).ok())
        .unwrap_or_default()
}

fn sync_credential_ui(ui: &AppWindow, engine: u8, provider_keys: &Mutex<ProviderKeys>) {
    let uses_key = engine_credential(engine).is_some();
    let configured = uses_key
        && provider_keys
            .lock()
            .map(|keys| !keys.get(engine).trim().is_empty())
            .unwrap_or(false);
    let managed = engine == 11 && provider_keys.lock().is_ok_and(|k| k.orca_signed);
    ui.set_api_key_enabled(uses_key && !managed);
    ui.set_api_key_input("".into());
    let placeholder = if managed {
        "已登录 OrcaRouter · 在翻译模型中断开"
    } else if accounts::get(engine).is_some() {
        "请在设置中的 AI 账户管理密钥"
    } else if matches!(engine, CLAUDE | CODEX | COPILOT) {
        "请在设置中的命令行翻译分组启用并确认风险"
    } else if engine == LOCAL_AI {
        "请在 Windows 本地 AI 中配置 Foundry Local"
    } else if engine == MAGPIE {
        "请在设置的 Magpie 分组管理网关、模型和密钥"
    } else if engine == 0 {
        if provider_keys.lock().is_ok_and(|k| k.youdao.active()) {
            "使用有道官方 API · 在翻译服务设置中管理"
        } else {
            "使用有道网页版 · 可在翻译服务设置中切换官方 API"
        }
    } else if engine == VOLCANO {
        if provider_keys
            .lock()
            .is_ok_and(|keys| !keys.volcano.id.is_empty() && !keys.volcano.secret.is_empty())
        {
            "火山翻译已配置 · 在翻译服务设置中管理"
        } else {
            "请在翻译服务设置中配置火山翻译的两项密钥"
        }
    } else if !uses_key {
        "当前引擎无需 API 密钥"
    } else if configured {
        "已配置密钥 · 输入新值可覆盖"
    } else if engine == 8 {
        "未配置密钥 · DeepL 仍可使用免密钥模式"
    } else if engine == 12 {
        "未配置密钥 · 自定义端点允许匿名请求"
    } else {
        "未配置密钥 · 输入后保存"
    };
    ui.set_api_key_placeholder(placeholder.into());
}

fn configured_gemini_model(settings: &easydict_core::AppSettings) -> String {
    resolve_gemini_model(
        std::env::var("GEMINI_MODEL").ok().as_deref(),
        &settings.gemini_model,
    )
}

fn resolve_gemini_model(environment: Option<&str>, persisted: &str) -> String {
    if let Some(value) = environment {
        let value = value.trim();
        if !value.is_empty() {
            return value.to_owned();
        }
    }
    let persisted = persisted.trim();
    if persisted.is_empty() {
        easydict_gemini::DEFAULT_MODEL.to_owned()
    } else {
        persisted.to_owned()
    }
}

#[derive(Clone)]
struct OllamaConfig {
    endpoint: String,
    model: String,
    prompt_style: PromptStyle,
}

#[derive(Clone)]
struct CustomOpenAiConfig {
    endpoint: String,
    model: String,
}

#[derive(Clone)]
struct OpenAiConfig {
    endpoint: String,
    model: String,
    format: ApiFormat,
    temperature: f64,
}

fn configured_ollama_config(settings: &easydict_core::AppSettings) -> OllamaConfig {
    let endpoint = environment_value(&["OLLAMA_ENDPOINT", "OLLAMA_BASE_URL", "OLLAMA_HOST"])
        .map(|value| normalize_chat_completions_endpoint(&value))
        .unwrap_or_else(|| nonempty_or(&settings.ollama_endpoint, OLLAMA_DEFAULT_ENDPOINT));
    let model = environment_value(&["OLLAMA_MODEL"])
        .map(|value| value.trim().to_owned())
        .unwrap_or_else(|| nonempty_or(&settings.ollama_model, OLLAMA_DEFAULT_MODEL));
    OllamaConfig {
        endpoint,
        model,
        prompt_style: resolve_ollama_prompt_style(
            &settings.ollama_prompt_style,
            &settings.ollama_custom_prompt,
        ),
    }
}

fn configured_custom_openai_config(settings: &easydict_core::AppSettings) -> CustomOpenAiConfig {
    let endpoint = environment_value(&["CUSTOM_OPENAI_ENDPOINT"])
        .or_else(|| {
            environment_value(&["CUSTOM_OPENAI_BASE_URL", "CUSTOM_OPENAI_API_BASE"])
                .map(|value| normalize_chat_completions_endpoint(&value))
        })
        .unwrap_or_else(|| settings.custom_openai_endpoint.trim().to_owned());
    let model = environment_value(&["CUSTOM_OPENAI_MODEL"])
        .map(|value| value.trim().to_owned())
        .unwrap_or_else(|| nonempty_or(&settings.custom_openai_model, CUSTOM_OPENAI_DEFAULT_MODEL));
    CustomOpenAiConfig { endpoint, model }
}

fn openai_endpoint(saved: &str) -> String {
    environment_value(&["OPENAI_ENDPOINT"])
        .or_else(|| {
            environment_value(&["OPENAI_BASE_URL"])
                .map(|value| normalize_responses_endpoint(&value))
        })
        .unwrap_or_else(|| nonempty_or(saved, OPENAI_DEFAULT_ENDPOINT))
}
fn configured_openai_config(settings: &easydict_core::AppSettings) -> OpenAiConfig {
    let endpoint = openai_endpoint(&settings.open_ai_endpoint);
    let model = environment_value(&["OPENAI_MODEL"])
        .map(|value| value.trim().to_owned())
        .unwrap_or_else(|| nonempty_or(&settings.open_ai_model, OPENAI_DEFAULT_MODEL));
    let format = ApiFormat::resolve(&settings.open_ai_api_format_override, &endpoint);
    let temperature = environment_value(&["OPENAI_TEMPERATURE"])
        .and_then(|v| v.trim().parse::<f64>().ok())
        .filter(|v| v.is_finite())
        .unwrap_or(settings.open_ai_temperature)
        .clamp(0.0, 2.0);
    OpenAiConfig {
        endpoint,
        model,
        format,
        temperature,
    }
}

fn environment_value(names: &[&str]) -> Option<String> {
    names.iter().find_map(|name| environment_api_key(name))
}

fn nonempty_or(value: &str, default: &str) -> String {
    let value = value.trim();
    if value.is_empty() {
        default.to_owned()
    } else {
        value.to_owned()
    }
}

fn normalize_chat_completions_endpoint(endpoint: &str) -> String {
    let trimmed = endpoint.trim().trim_end_matches('/');
    if trimmed.to_ascii_lowercase().ends_with("/chat/completions") {
        trimmed.to_owned()
    } else {
        format!("{trimmed}/chat/completions")
    }
}

fn normalize_responses_endpoint(endpoint: &str) -> String {
    let trimmed = endpoint.trim().trim_end_matches('/');
    let lower = trimmed.to_ascii_lowercase();
    if lower.ends_with("/responses") || lower.ends_with("/chat/completions") {
        trimmed.to_owned()
    } else {
        format!("{trimmed}/responses")
    }
}

fn resolve_ollama_prompt_style(style: &str, custom_prompt: &str) -> PromptStyle {
    match style.trim().to_ascii_lowercase().as_str() {
        "concise" => PromptStyle::Concise,
        "custom" if !custom_prompt.trim().is_empty() => {
            PromptStyle::Custom(custom_prompt.trim().to_owned())
        }
        _ => PromptStyle::Standard,
    }
}

fn prompt_style_name(style: &PromptStyle) -> &'static str {
    match style {
        PromptStyle::Standard => "Standard",
        PromptStyle::Concise => "Concise",
        PromptStyle::Custom(_) => "Custom",
    }
}

fn refresh_runtime_engine_config(
    settings: &easydict_core::AppSettings,
    gemini_model: &Mutex<String>,
    ollama_config: &Mutex<OllamaConfig>,
    custom_openai_config: &Mutex<CustomOpenAiConfig>,
    openai_config: &Mutex<OpenAiConfig>,
    deepl_use_free_api: &AtomicBool,
    deepl_use_quality_optimized: &AtomicBool,
) {
    if let Ok(mut runtime) = gemini_model.lock() {
        *runtime = configured_gemini_model(settings);
    }
    if let Ok(mut runtime) = ollama_config.lock() {
        *runtime = configured_ollama_config(settings);
    }
    if let Ok(mut runtime) = custom_openai_config.lock() {
        *runtime = configured_custom_openai_config(settings);
    }
    if let Ok(mut runtime) = openai_config.lock() {
        *runtime = configured_openai_config(settings);
    }
    deepl_use_free_api.store(settings.deep_l_use_free_api, Ordering::Relaxed);
    deepl_use_quality_optimized.store(settings.deep_l_use_quality_optimized, Ordering::Relaxed);
}

fn engine_index_for_service(service: &str) -> Option<u8> {
    let i = accounts::index(service).or_else(|| builtin_index(service))?;
    accounts::available(i).then_some(i)
}
fn builtin_index(service: &str) -> Option<u8> {
    match service.to_ascii_lowercase().as_str() {
        "youdao" => Some(0),
        "google" => Some(1),
        "claude-code" => Some(CLAUDE),
        "codex" => Some(CODEX),
        "copilot" => Some(COPILOT),
        "bing" => Some(BING),
        "google_web" => Some(GOOGLE_DICT),
        "deepseek" => Some(2),
        "groq" => Some(3),
        "zhipu" => Some(4),
        "kimi" => Some(5),
        "openrouter" => Some(6),
        "github" | "github_models" => Some(7),
        "deepl" => Some(8),
        "gemini" => Some(9),
        "ollama" => Some(10),
        "orcarouter" => Some(11),
        "custom-openai" | "custom_openai" => Some(12),
        "openai" => Some(13),
        "doubao" => Some(DOUBAO),
        "caiyun" => Some(CAIYUN),
        "niutrans" => Some(NIUTRANS),
        "volcano" => Some(VOLCANO),
        "windows-local-ai" | "openvino-local-ai" => Some(LOCAL_AI),
        "magpie" => Some(MAGPIE),
        _ => None,
    }
}

const LANGUAGE_COUNT: u8 = (Language::ALL.len() - 1) as u8;
const SOURCE_LANGUAGE_COUNT: u8 = Language::ALL.len() as u8;

fn target_language(index: u8) -> Language {
    Language::ALL[1 + index as usize % LANGUAGE_COUNT as usize]
}

fn language_label(index: u8) -> &'static str {
    target_language(index).compact_label()
}

fn language_code(index: u8) -> &'static str {
    target_language(index).code()
}

fn language_index(code: &str) -> u8 {
    let language = Language::from_code(code);
    if language.is_auto() {
        0
    } else {
        (language.index() - 1) as u8
    }
}

fn source_language(index: u8) -> Language {
    Language::ALL[index as usize % SOURCE_LANGUAGE_COUNT as usize]
}

fn source_language_label(index: u8) -> &'static str {
    source_language(index).compact_label()
}

fn source_language_code(index: u8) -> &'static str {
    source_language(index).code()
}

fn source_language_index(code: &str) -> u8 {
    Language::from_code(code).index() as u8
}

fn engine_supports_language(engine: u8, language: Language) -> bool {
    if let Some(p) = accounts::plugin(engine) {
        return p.supports(language);
    }
    let engine = accounts::get(engine).map_or(engine, |a| a.base);
    match engine {
        0 => easydict_youdao::supports_language(language),
        BING => easydict_mt::bing::supports(language),
        1 | GOOGLE_DICT => easydict_google::supports_language(language),
        CAIYUN => MachineTranslation::Caiyun.supports(language),
        NIUTRANS => MachineTranslation::NiuTrans.supports(language),
        VOLCANO => MachineTranslation::Volcano.supports(language),
        DOUBAO => easydict_openai::doubao_supports_language(language),
        LOCAL_AI => true,
        CLAUDE | CODEX | COPILOT | MAGPIE | 2..=7 | 11..=13 => {
            easydict_openai::supports_language(language)
        }
        8 => easydict_deepl::supports_language(language),
        9 => easydict_gemini::supports_language(language),
        10 => easydict_openai::ollama_supports_language(language),
        _ => false,
    }
}

fn next_supported_target(engine: u8, current: u8) -> u8 {
    for offset in 1..=LANGUAGE_COUNT {
        let candidate = (current + offset) % LANGUAGE_COUNT;
        if engine_supports_language(engine, target_language(candidate)) {
            return candidate;
        }
    }
    current
}

fn next_supported_source(engine: u8, current: u8) -> u8 {
    for offset in 1..=SOURCE_LANGUAGE_COUNT {
        let candidate = (current + offset) % SOURCE_LANGUAGE_COUNT;
        if engine_supports_language(engine, source_language(candidate)) {
            return candidate;
        }
    }
    current
}

fn theme_code(theme: &str) -> u8 {
    match theme.trim().to_ascii_lowercase().as_str() {
        "light" | "minimal" => 1,
        "dark" => 2,
        _ => 0,
    }
}

fn theme_name(code: u8) -> &'static str {
    match code {
        1 => "Light",
        2 => "Dark",
        _ => "System",
    }
}

fn should_hide_on_hotkey(visible: bool, foreground: bool) -> bool {
    visible && foreground
}

fn apply_theme(ui: &AppWindow, code: u8) {
    ui.global::<Palette>().set_color_scheme(match code {
        1 => i_slint_core::items::ColorScheme::Light,
        2 => i_slint_core::items::ColorScheme::Dark,
        _ => i_slint_core::items::ColorScheme::Unknown,
    });
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
enum HotkeySlot {
    Show,
    Selection,
    Ocr,
    SilentOcr,
    Mini,
    Fixed,
    ToggleMini,
    ToggleFixed,
}

impl HotkeySlot {
    fn label(self) -> &'static str {
        match self {
            Self::Show => "显示",
            Self::Selection => "选区",
            Self::Ocr => "截图翻译",
            Self::SilentOcr => "静默识别",
            Self::Mini => "迷你",
            Self::Fixed => "固定",
            Self::ToggleMini => "迷你窗口显隐",
            Self::ToggleFixed => "固定窗口显隐",
        }
    }

    fn log_name(self) -> &'static str {
        match self {
            Self::Show => "show",
            Self::Selection => "selection",
            Self::Ocr => "ocr",
            Self::SilentOcr => "silent-ocr",
            Self::Mini => "mini",
            Self::Fixed => "fixed",
            Self::ToggleMini => "toggle-mini",
            Self::ToggleFixed => "toggle-fixed",
        }
    }
}

#[derive(Debug)]
struct HotkeyFailure {
    slot: HotkeySlot,
    error: hotkey::HotkeyError,
}

const HOTKEY_SLOTS: [HotkeySlot; 6] = [
    HotkeySlot::Show,
    HotkeySlot::Selection,
    HotkeySlot::Ocr,
    HotkeySlot::SilentOcr,
    HotkeySlot::Mini,
    HotkeySlot::Fixed,
];
type Shortcuts<'a> = [Option<&'a str>; 6];

fn shortcuts(settings: &easydict_core::AppSettings) -> Shortcuts<'_> {
    [
        settings
            .enable_show_window_hotkey
            .then_some(settings.show_window_hotkey.as_str()),
        settings
            .enable_translate_selection_hotkey
            .then_some(settings.translate_selection_hotkey.as_str()),
        settings
            .enable_ocr_translate_hotkey
            .then_some(settings.ocr_translate_hotkey.as_str()),
        settings
            .enable_silent_ocr_hotkey
            .then_some(settings.silent_ocr_hotkey.as_str()),
        settings
            .enable_show_mini_window_hotkey
            .then_some(settings.show_mini_window_hotkey.as_str()),
        settings
            .enable_show_fixed_window_hotkey
            .then_some(settings.show_fixed_window_hotkey.as_str()),
    ]
}

#[derive(Default)]
struct HotkeyRuntime {
    registrations: [Option<hotkey::HotkeyRegistration>; 6],
    toggles: [Option<hotkey::HotkeyRegistration>; 2],
    pending_notice: Option<hotkey_notice::Notice>,
    registered_signature: Option<[Option<String>; 6]>,
}

impl HotkeyRuntime {
    fn reload(&mut self, keys: Shortcuts<'_>) -> Vec<HotkeyFailure> {
        let signature = keys.map(|key| key.map(str::to_owned));
        if self.registered_signature.as_ref() == Some(&signature) {
            return Vec::new();
        }
        // Release all slots first so users can exchange shortcuts in one save.
        self.registrations = Default::default();
        self.toggles = Default::default();
        let mut failures = Vec::new();
        for (index, key) in keys.into_iter().enumerate() {
            let Some(sequence) = key else {
                continue;
            };
            match hotkey::HotkeyRegistration::register(index as i32 + 1, sequence) {
                Ok(token) => self.registrations[index] = Some(token),
                Err(error) => failures.push(HotkeyFailure {
                    slot: HOTKEY_SLOTS[index],
                    error,
                }),
            }
        }
        // Explicit bindings take precedence over generated Shift variants.
        for (index, slot) in [HotkeySlot::ToggleMini, HotkeySlot::ToggleFixed]
            .into_iter()
            .enumerate()
        {
            let Some(base) = keys[4 + index] else {
                continue;
            };
            if !hotkey::HotkeySpec::parse(base).is_ok_and(|spec| !spec.has_shift()) {
                continue;
            }
            match hotkey::HotkeyRegistration::register(7 + index as i32, &format!("{base}+Shift")) {
                Ok(token) => self.toggles[index] = Some(token),
                Err(error) => failures.push(HotkeyFailure { slot, error }),
            }
        }
        self.registered_signature = failures.is_empty().then_some(signature);
        failures
    }

    fn win_space_active(&self) -> bool {
        self.registrations
            .iter()
            .flatten()
            .any(hotkey::HotkeyRegistration::is_win_space)
    }

    fn registered(&self) -> [bool; 6] {
        self.registrations.each_ref().map(Option::is_some)
    }
}

fn hotkey_status_suffix(keys: Shortcuts<'_>, registered: [bool; 6]) -> String {
    let mut labels = Vec::new();
    let mut warnings = Vec::new();
    for (index, key) in keys.into_iter().enumerate() {
        let Some(sequence) = key else {
            continue;
        };
        let label = HOTKEY_SLOTS[index].label();
        if registered[index] {
            labels.push(format!("{label} {sequence}"));
        } else {
            warnings.push(format!("{label}热键注册失败"));
        }
    }
    let mut status = String::new();
    if !labels.is_empty() {
        status.push_str(&format!(" · 热键 {}", labels.join(" / ")));
    }
    if !warnings.is_empty() {
        status.push_str(&format!(" · {}", warnings.join(" / ")));
    }
    status
}

fn hotkey_error_label(error: &hotkey::HotkeyError) -> String {
    match error {
        hotkey::HotkeyError::MissingModifier => {
            "至少需要一个修饰键（Ctrl、Alt、Shift 或 Win），F1–F24 除外".to_owned()
        }
        hotkey::HotkeyError::InvalidKey => "需要且仅需要一个非修饰键".to_owned(),
        hotkey::HotkeyError::UnsupportedKey(key) => format!("不支持的按键：{key}"),
        hotkey::HotkeyError::RegistrationFailed(code) => {
            format!("Windows 注册失败（错误 {code}），可能已被其他程序占用")
        }
    }
}

fn hotkey_failure_summary(failures: &[HotkeyFailure]) -> String {
    failures
        .iter()
        .map(|failure| {
            format!(
                "{}热键注册失败：{}",
                failure.slot.label(),
                hotkey_error_label(&failure.error)
            )
        })
        .collect::<Vec<_>>()
        .join("；")
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn secondary_windows_retry_failures_and_reuse_success() {
        let slot = std::cell::OnceCell::new();
        let main = slint::Weak::<AppWindow>::default();
        assert!(
            lazy_window(
                &slot,
                || Err(slint::PlatformError::Other("fixture".into())),
                &main
            )
            .is_none()
        );
        assert_eq!(lazy_window(&slot, || Ok(42), &main), Some(&42));
        assert_eq!(
            lazy_window(&slot, || panic!("duplicate initialization"), &main),
            Some(&42)
        );
    }
    mod paging {
        use slint::ComponentHandle;
        slint::slint! {
            #[edition = "1.19"]
            import { ResultScroll } from "source.slint";
            export component PagingTest inherits Window {
                in property<int> command;
                out property<float> offset:-results.content-y / 1px;
                out property<float> page:results.visible-height / 1px;
                results := ResultScroll {
                    width:300px;height:140px;
                    page-command:root.command;
                    content-height:360px;
                    content-width:self.visible-width;
                }
            }
        }

        pub fn verify() {
            let window = PagingTest::new().unwrap();
            window.show().unwrap();
            slint::platform::update_timers_and_animations();
            let size = window.get_page();
            assert!(size > 0. && size < 180.);
            assert_eq!(window.get_offset(), 0.);
            for (command, expected) in [
                (1, size),
                (2, 360. - size),
                (3, 360. - size),
                (-4, 360. - 2. * size),
                (-5, 0.),
                (-6, 0.),
            ] {
                window.set_command(command);
                slint::platform::update_timers_and_animations();
                assert!(
                    (window.get_offset() - expected).abs() < 0.1,
                    "command {command} expected {expected} got {}",
                    window.get_offset()
                );
            }
            window.hide().unwrap();
        }
    }
    fn verify_input_and_layout() {
        paging::verify();
        use slint::platform::{Key, WindowEvent};
        use std::{cell::Cell, rc::Rc};
        let ui = AppWindow::new().unwrap();
        install_input(&ui);
        let count = Rc::new(Cell::new(0));
        ui.on_submit_profile({
            let called = count.clone();
            move |profile, ocr, grammar| {
                assert_eq!((profile, ocr, grammar), (0, false, false));
                called.set(called.get() + 1);
            }
        });
        let window = ui.window();
        for (width, wide) in [
            (480., false),
            (959., false),
            (960., true),
            (1200., true),
            (720., false),
        ] {
            window.dispatch_event(WindowEvent::Resized {
                size: slint::LogicalSize::new(width, 760.),
            });
            assert_eq!(ui.get_wide(), wide);
        }
        ui.invoke_focus_input();
        let down = |text| window.dispatch_event(WindowEvent::KeyPressed { text });
        let up = |text| window.dispatch_event(WindowEvent::KeyReleased { text });
        let press = |key: slint::SharedString| {
            down(key.clone());
            up(key);
        };
        // Pre-edit is only a candidate. Committing Chinese must not start
        // translation or leave the phonetic input in the source.
        let mut ime = i_slint_core::input::InternalKeyEvent::default();
        ime.event_type = i_slint_core::input::KeyEventType::UpdateComposition;
        ime.preedit_text = "zhongwen".into();
        window.dispatch_event(WindowEvent::internal(ime));
        assert!(ui.get_source_text().is_empty());
        let mut commit = i_slint_core::input::InternalKeyEvent::default();
        commit.event_type = i_slint_core::input::KeyEventType::CommitComposition;
        commit.key_event.text = "中文".into();
        window.dispatch_event(WindowEvent::internal(commit));
        assert_eq!(ui.get_source_text(), "中文");
        assert_eq!(count.get(), 0);
        down(Key::Control.into());
        press("a".into());
        up(Key::Control.into());
        press("a".into());
        for modifier in [Key::Shift, Key::Control] {
            down(modifier.into());
            press(Key::Return.into());
            up(modifier.into());
            press("b".into());
        }
        assert_eq!(count.get(), 0);
        assert_eq!(ui.get_source_text(), "a\nb\nb");
        press(Key::Return.into());
        assert_eq!(count.get(), 1);
        assert_eq!(ui.get_source_text(), "a\nb\nb");
        press(Key::PageDown.into());
        assert_eq!(ui.get_page_command(), 1);
        press(Key::PageDown.into());
        assert_eq!(ui.get_page_command(), 2);
        press(Key::PageUp.into());
        assert_eq!(ui.get_page_command(), -3);
        down(Key::Shift.into());
        press(Key::PageDown.into());
        up(Key::Shift.into());
        assert_eq!(ui.get_page_command(), -3);
        assert_eq!(ui.get_source_text(), "a\nb\nb");
        press("文".into());
        down(Key::Control.into());
        press("a".into());
        press(Key::Return.into());
        up(Key::Control.into());
        assert_eq!(ui.get_source_text(), "\n");
        assert_eq!(count.get(), 1);
        ui.set_source_text("有 ap".into());
        ui.invoke_position_source(6);
        assert_eq!(ui.get_caret(), 6);
        let chosen = Rc::new(Cell::new(-1));
        ui.on_accept_suggestion({
            let chosen = chosen.clone();
            move |i| chosen.set(i)
        });
        ui.set_suggestions(Rc::new(slint::VecModel::from(vec![Suggestion::default(); 2])).into());
        press(Key::Tab.into());
        assert_eq!(ui.get_suggestion_index(), 0);
        press(Key::DownArrow.into());
        press(Key::DownArrow.into());
        assert_eq!(ui.get_suggestion_index(), 1);
        press(Key::UpArrow.into());
        press(Key::Return.into());
        assert_eq!(chosen.get(), 0);
        assert_eq!(count.get(), 1);
    }

    #[test]
    fn ocr_only_translates_recognized_text() {
        use slint::platform::{
            self,
            software_renderer::{MinimalSoftwareWindow, RepaintBufferType},
        };
        use std::{cell::Cell, rc::Rc};
        struct TestPlatform;
        impl platform::Platform for TestPlatform {
            fn create_window_adapter(
                &self,
            ) -> Result<Rc<dyn platform::WindowAdapter>, slint::PlatformError> {
                Ok(MinimalSoftwareWindow::new(RepaintBufferType::NewBuffer))
            }
        }
        platform::set_platform(Box::new(TestPlatform)).unwrap();
        let config = SettingsWindow::new().unwrap();
        preferences::verify_ocr_languages(&config);
        preferences::bind_win_space(&config);
        config.set_ocr_hotkey("Win＋Space".into());
        config.set_ocr_hotkey_enabled(true);
        assert!(config.get_uses_win_space());
        config.set_ocr_hotkey_enabled(false);
        assert!(!config.get_uses_win_space());
        config.set_ocr_hotkey("Ctrl+Alt+S".into());
        agent_cli::verify(&config);
        presets::verify(&config);
        actions::verify(&config);
        let mut file = SettingsFile::defaults(std::path::Path::new("test"));
        let mut hover_settings = easydict_core::AppSettings::default();
        hover_settings.hover_word_lookup_service_id = "mdx::local".into();
        hover::load(&config, &hover_settings);
        assert!(config.get_mouse_enabled());
        assert_eq!(config.get_mouse_delay(), 220);
        assert_eq!(config.get_mouse_excluded(), "code");
        config.set_mouse_enabled(false);
        config.set_mouse_delay(700);
        config.set_mouse_excluded("app1，app2".into());
        config.set_mouse_copy_apps("demo; sample".into());
        assert_eq!(config.get_hover_delay(), 350);
        assert!(config.get_hover_ocr());
        config.set_hover_enabled(true);
        config.set_hover_key(1);
        config.set_hover_delay(800);
        hover::save(&config, &mut hover_settings);
        assert!(!hover_settings.mouse_selection_translate);
        assert_eq!(hover_settings.mouse_selection_pop_delay_ms, 600);
        assert_eq!(
            hover_settings.mouse_selection_excluded_apps,
            ["app1", "app2"]
        );
        assert_eq!(
            hover_settings.mouse_selection_copy_allowed_apps,
            ["demo", "sample"]
        );
        assert!(
            hover_settings
                .mouse_selection_game_excluded_apps
                .iter()
                .any(|s| s == "cs2")
        );
        assert_eq!(hover_settings.hover_word_lookup_modifier, "Shift");
        assert_eq!(hover_settings.hover_word_lookup_delay_ms, 600);
        assert_eq!(hover_settings.hover_word_lookup_service_id, "mdx::local");
        config.set_hover_service(11);
        hover::save(&config, &mut hover_settings);
        assert_eq!(hover_settings.hover_word_lookup_service_id, "ollama");
        vision::verify_probe(&config);
        vision::populate(&config, file.settings());
        config.set_vision_engine(2);
        config.set_vision_endpoint("https://example.org/v1/responses".into());
        config.set_allow_image(true);
        config.set_vision_key("test-only".into());
        vision::apply(&config, &mut file).unwrap();
        let protected = file.raw_string("OcrApiKey").unwrap();
        assert!(protected.starts_with("edcred1:"));
        assert_eq!(
            credentials::unprotect_or_plaintext(protected).unwrap(),
            "test-only"
        );
        vision::populate(&config, file.settings());
        assert!(config.get_vision_key().is_empty());
        assert!(config.get_allow_image());
        config.set_vision_endpoint("https://example.net/ocr".into());
        config.set_allow_image(false);
        vision::apply(&config, &mut file).unwrap();
        assert_eq!(file.raw_string("OcrApiKey"), Some(""));
        assert!(file.settings().rust_ocr_allowed_endpoint.is_empty());
        orca::verify(&config);
        preferences::verify_appearance(&config);
        preferences::verify_openai_options(&config);
        mt_settings::verify(&config);
        bob::manage::verify(&config);
        language_menu::verify(&config);
        foundry::verify(&config);
        foundry::recovery::verify();
        magpie::verify(&config);
        speech::verify(&config);
        speech::verify_playback();
        accounts::verify(&config);
        profiles::tests::routing_and_controls(&config);
        verify_input_and_layout();
        let ui = AppWindow::new().unwrap();
        diagnostics::verify(&ui);
        ui.set_profile_index(2);
        ui.set_next_profile(2);
        ui.set_can_insert(true);
        let copied = Rc::new(Cell::new(0));
        let copy_count = copied.clone();
        ui.on_translate(move |ocr| {
            assert!(!ocr);
            copy_count.set(copy_count.get() + 1);
        });
        clipboard_monitor::apply(&ui, "first".into(), false);
        assert_eq!(ui.get_source_text(), "first");
        assert_eq!(copied.get(), 0);
        assert!(!ui.get_can_insert());
        assert_eq!((ui.get_profile_index(), ui.get_next_profile()), (0, 0));
        clipboard_monitor::apply(&ui, "second".into(), true);
        assert_eq!(ui.get_source_text(), "second");
        assert_eq!(copied.get(), 1);
        ui.set_source_text("original".into());
        let calls = Rc::new(Cell::new(0));
        let count = calls.clone();
        let weak = ui.as_weak();
        ui.on_translate(move |screenshot| {
            assert!(screenshot);
            assert_eq!(weak.unwrap().get_source_text(), "hello\nworld");
            count.set(count.get() + 1);
        });
        let sequence = AtomicU32::new(7);
        finish_silent_ocr(
            &ui,
            Ok(Some("private".into())),
            &sequence,
            |text| {
                assert_eq!(text, "private");
                Ok::<(), &str>(())
            },
            || 8,
        );
        assert_eq!(sequence.load(Ordering::Relaxed), 8);
        for result in [Ok(None), Ok(Some(" ".into())), Err("cancelled".into())] {
            finish_silent_ocr(
                &ui,
                result,
                &sequence,
                |_| -> Result<(), &str> { panic!() },
                || panic!(),
            );
        }
        finish_silent_ocr(
            &ui,
            Ok(Some("private".into())),
            &sequence,
            |_| Err("busy"),
            || panic!(),
        );
        assert_eq!(sequence.load(Ordering::Relaxed), 8);
        finish_ocr(&ui, Ok(None));
        finish_ocr(&ui, Err("failed".into()));
        finish_ocr(&ui, Ok(Some("  ".into())));
        assert_eq!(calls.get(), 0);
        assert_eq!(ui.get_source_text(), "original");
        finish_ocr(&ui, Ok(Some("hello\nworld".into())));
        assert_eq!(calls.get(), 1);
    }

    #[test]
    fn language_cycle_covers_every_supported_code() {
        for index in 0..LANGUAGE_COUNT {
            assert_eq!(language_index(language_code(index)), index);
            assert!(!language_label(index).is_empty());
        }
        assert_eq!(language_index("SimplifiedChinese"), 0);
        assert_eq!(language_index("jp"), 2);
        assert_eq!(language_index("zh-classical"), 42);
        assert_eq!(language_index("unknown"), 0);
        assert_eq!(language_code(0), "zh");
        assert_eq!(language_label(0), "简体中文");
    }

    #[test]
    fn engine_aliases_select_expected_provider() {
        assert_eq!(engine_index_for_service("youdao"), Some(0));
        assert_eq!(engine_index_for_service("google_web"), Some(GOOGLE_DICT));
        assert_eq!(engine_index_for_service("DeepSeek"), Some(2));
        assert_eq!(engine_index_for_service("groq"), Some(3));
        assert_eq!(engine_index_for_service("zhipu"), Some(4));
        assert_eq!(engine_index_for_service("kimi"), Some(5));
        assert_eq!(engine_index_for_service("openrouter"), Some(6));
        assert_eq!(engine_index_for_service("github_models"), Some(7));
        assert_eq!(engine_index_for_service("github"), Some(7));
        assert_eq!(engine_index_for_service("deepl"), Some(8));
        assert_eq!(engine_index_for_service("gemini"), Some(9));
        assert_eq!(engine_index_for_service("ollama"), Some(10));
        assert_eq!(engine_index_for_service("orcarouter"), Some(11));
        assert_eq!(engine_index_for_service("custom-openai"), Some(12));
        assert_eq!(engine_index_for_service("openai"), Some(13));
        for index in 0..ENGINE_COUNT {
            assert!(!engine_name(index).is_empty());
        }
        assert_eq!(engine_index_for_service("custom_openai"), Some(12));
        assert_eq!(engine_index_for_service("doubao"), Some(DOUBAO));
        assert_eq!(engine_index_for_service("Doubao"), Some(DOUBAO));
        assert_eq!(engine_name(DOUBAO), "Doubao");
        assert!(engine_supports_language(
            DOUBAO,
            Language::TraditionalChinese
        ));
        assert!(!engine_supports_language(DOUBAO, Language::Persian));
        assert_eq!(engine_index_for_service("unknown"), None);
    }

    #[test]
    fn source_language_cycle_includes_auto_and_all_legacy_codes() {
        for index in 0..SOURCE_LANGUAGE_COUNT {
            assert_eq!(source_language_index(source_language_code(index)), index);
        }
        assert_eq!(source_language_index("zh"), 1);
        assert_eq!(source_language_code(0), "auto");
        assert_eq!(source_language_code(1), "zh");
        assert_eq!(source_language_label(0), "自动");
        assert_eq!(source_language_index("zh-classical"), 43);
    }

    #[test]
    fn gemini_model_resolution_prefers_env_then_setting_with_default() {
        assert_eq!(
            resolve_gemini_model(Some(" gemini-2.5-pro "), "gemini-2.5-flash"),
            "gemini-2.5-pro"
        );
        assert_eq!(
            resolve_gemini_model(Some("  "), " gemini-2.5-flash-lite "),
            "gemini-2.5-flash-lite"
        );
        assert_eq!(
            resolve_gemini_model(None, "  "),
            easydict_gemini::DEFAULT_MODEL
        );
    }

    #[test]
    fn every_engine_id_roundtrips_for_persistent_selection() {
        for index in 0..ENGINE_COUNT {
            assert_eq!(engine_index_for_service(&engine_id(index)), Some(index));
        }
    }

    #[test]
    fn runtime_credentials_cover_every_keyed_engine() {
        let mut keys = ProviderKeys::default();
        assert!(!keys.set(0, "not-used".into()));
        assert!(!keys.set(1, "not-used".into()));
        for engine in 2..ENGINE_COUNT {
            let Some(credential) = engine_credential(engine) else {
                assert!(matches!(
                    engine,
                    10 | VOLCANO
                        | MAGPIE
                        | GOOGLE_DICT
                        | LOCAL_AI
                        | BING
                        | CLAUDE
                        | CODEX
                        | COPILOT
                ));
                continue;
            };
            assert!(!credential.setting_key.is_empty());
            assert!(!credential.environment_key.is_empty());
            let value = format!("runtime-key-{engine}");
            assert!(keys.set(engine, value.clone()));
            assert_eq!(keys.get(engine), value);
        }
    }

    #[test]
    fn rust_engine_preference_wins_and_falls_back_to_legacy_services() {
        let legacy = vec!["youdao".to_owned(), "deepl".to_owned()];
        assert_eq!(initial_engine(Some("gemini"), &legacy), 9);
        assert_eq!(initial_engine(Some("unknown"), &legacy), 0);
        assert_eq!(initial_engine(None, &["deepl".to_owned()]), 8);
        assert_eq!(initial_engine(None, &legacy), 0);
        assert_eq!(initial_engine(None, &[]), 0);
    }

    #[test]
    fn ollama_config_normalizes_endpoint_and_prompt_style() {
        assert_eq!(
            normalize_chat_completions_endpoint("http://localhost:11434/v1/chat/completions/"),
            "http://localhost:11434/v1/chat/completions"
        );
        assert_eq!(
            normalize_chat_completions_endpoint("http://localhost:11434/v1"),
            "http://localhost:11434/v1/chat/completions"
        );
        assert_eq!(
            resolve_ollama_prompt_style("Concise", ""),
            PromptStyle::Concise
        );
        assert_eq!(
            resolve_ollama_prompt_style("Custom", "Use {from} to {to}"),
            PromptStyle::Custom("Use {from} to {to}".into())
        );
        assert_eq!(
            resolve_ollama_prompt_style("Custom", "   "),
            PromptStyle::Standard
        );
        assert_eq!(
            resolve_ollama_prompt_style("unknown", "ignored"),
            PromptStyle::Standard
        );
        assert_eq!(nonempty_or("  ", "fallback"), "fallback");
    }

    #[test]
    fn responses_endpoint_normalization_preserves_explicit_routes() {
        assert_eq!(
            normalize_responses_endpoint("https://api.openai.com/v1"),
            "https://api.openai.com/v1/responses"
        );
        assert_eq!(
            normalize_responses_endpoint("https://gateway.example/v1/chat/completions/"),
            "https://gateway.example/v1/chat/completions"
        );
        assert_eq!(
            normalize_responses_endpoint("https://gateway.example/v1/responses"),
            "https://gateway.example/v1/responses"
        );
    }

    pub(super) fn verify_saved_items(pump: impl Fn()) {
        let nonce = std::time::SystemTime::now()
            .duration_since(std::time::UNIX_EPOCH)
            .unwrap()
            .as_nanos();
        let path = std::env::temp_dir().join(format!(
            "easydict-history-label-{}-{nonce}.json",
            std::process::id()
        ));
        let mut store = HistoryStore::load(&path, 1000);
        store.add(
            HistoryEntry {
                query: None,
                kind: HistoryKind::Translation,
                explanation: None,
                dictionary: None,
                created_at: 1,
                service: "DeepL".into(),
                service_id: String::new(),
                source: "hello".into(),
                translation: "你好".into(),
                from: "en".into(),
                to: "zh".into(),
                favorite: false,
                hidden: false,
                pinned: false,
                tags: Vec::new(),
                note: String::new(),
            },
            30,
        );
        store.add(
            HistoryEntry {
                query: None,
                kind: HistoryKind::Translation,
                explanation: None,
                dictionary: None,
                created_at: 2,
                service: "Youdao".into(),
                service_id: String::new(),
                source: "bonjour".into(),
                translation: "你好".into(),
                from: "fr".into(),
                to: "zh".into(),
                favorite: false,
                hidden: false,
                pinned: false,
                tags: Vec::new(),
                note: String::new(),
            },
            30,
        );
        saved::verify(store, pump);
        std::fs::remove_file(path).unwrap();
    }

    #[test]
    fn history_metadata_errors_are_localized() {
        assert_eq!(
            history_metadata_error_message(MetadataError::MissingEntry),
            "所选历史记录已不存在"
        );
        assert_eq!(
            history_metadata_error_message(MetadataError::NotFavorited),
            "请先收藏当前历史再编辑标签/备注"
        );
        assert_eq!(
            history_metadata_error_message(MetadataError::NoteTooLong),
            "备注最多 2000 个字符"
        );
        assert_eq!(
            history_metadata_error_message(MetadataError::TooManyTags),
            "标签最多 20 个"
        );
        assert_eq!(
            history_metadata_error_message(MetadataError::TagTooLong("tag".into())),
            "标签最多 40 个字符：tag"
        );
    }

    #[test]
    fn show_hotkey_hides_only_a_visible_foreground_window() {
        assert!(should_hide_on_hotkey(true, true));
        assert!(!should_hide_on_hotkey(true, false));
        assert!(!should_hide_on_hotkey(false, true));
        assert!(!should_hide_on_hotkey(false, false));
    }

    #[test]
    fn prompt_style_names_and_deepl_runtime_refresh_are_consistent() {
        assert_eq!(prompt_style_name(&PromptStyle::Standard), "Standard");
        assert_eq!(prompt_style_name(&PromptStyle::Concise), "Concise");
        assert_eq!(
            prompt_style_name(&PromptStyle::Custom("prompt".into())),
            "Custom"
        );
        let mut settings = easydict_core::AppSettings::default();
        settings.deep_l_use_free_api = false;
        settings.deep_l_use_quality_optimized = true;
        let gemini = Mutex::new(String::new());
        let ollama = Mutex::new(OllamaConfig {
            endpoint: OLLAMA_DEFAULT_ENDPOINT.into(),
            model: OLLAMA_DEFAULT_MODEL.into(),
            prompt_style: PromptStyle::Standard,
        });
        let free = AtomicBool::new(true);
        let quality = AtomicBool::new(false);
        let custom = Mutex::new(CustomOpenAiConfig {
            endpoint: String::new(),
            model: CUSTOM_OPENAI_DEFAULT_MODEL.into(),
        });
        let openai = Mutex::new(OpenAiConfig {
            endpoint: OPENAI_DEFAULT_ENDPOINT.into(),
            model: OPENAI_DEFAULT_MODEL.into(),
            format: ApiFormat::Responses,
            temperature: 0.3,
        });
        refresh_runtime_engine_config(
            &settings, &gemini, &ollama, &custom, &openai, &free, &quality,
        );
        assert!(!free.load(Ordering::Relaxed));
        assert!(quality.load(Ordering::Relaxed));
    }

    #[test]
    fn language_cycles_only_choose_languages_supported_by_current_engine() {
        assert!(engine_supports_language(0, Language::Hindi));
        assert!(!engine_supports_language(0, Language::Romanian));
        assert!(engine_supports_language(1, Language::Romanian));
        assert!(!engine_supports_language(1, Language::ClassicalChinese));
        assert!(engine_supports_language(2, Language::Persian));
        assert!(!engine_supports_language(2, Language::Malay));
        assert!(engine_supports_language(8, Language::Filipino));
        assert!(!engine_supports_language(8, Language::ClassicalChinese));
        assert!(engine_supports_language(9, Language::Persian));
        assert!(engine_supports_language(10, Language::English));
        assert!(!engine_supports_language(10, Language::Hindi));
        assert!(engine_supports_language(11, Language::Persian));
        assert!(engine_supports_language(12, Language::Persian));
        assert!(engine_supports_language(13, Language::Persian));

        for engine in 0..ENGINE_COUNT {
            for current in 0..LANGUAGE_COUNT {
                let next = next_supported_target(engine, current);
                assert!(engine_supports_language(engine, target_language(next)));
            }
            let next_source = next_supported_source(engine, 0);
            assert!(engine_supports_language(
                engine,
                source_language(next_source)
            ));
        }
        assert_eq!(
            next_supported_target(0, language_index("it")),
            language_index("ru")
        );
        assert_eq!(next_supported_target(1, language_index("zh-classical")), 0);
        assert_eq!(
            next_supported_source(0, source_language_index("it")),
            source_language_index("ru")
        );
    }

    #[test]
    fn protected_deepseek_key_roundtrips_through_settings_and_provider_keys() {
        let nonce = std::time::SystemTime::now()
            .duration_since(std::time::UNIX_EPOCH)
            .unwrap()
            .as_nanos();
        let path = std::env::temp_dir().join(format!(
            "easydict-credential-{}-{nonce}.json",
            std::process::id()
        ));
        let mut file = SettingsFile::load_or_default(&path).unwrap();
        let protected = credentials::protect("sk-ui-test-secret").unwrap();
        assert!(protected.starts_with("edcred1:user:"));
        file.set_raw_string("DeepSeekApiKey", &protected);
        for idx in [CAIYUN, NIUTRANS] {
            let slot = engine_credential(idx).unwrap();
            file.set_raw_string(
                slot.setting_key,
                credentials::protect(&engine_id(idx)).unwrap(),
            );
        }
        file.save().unwrap();

        let reloaded = SettingsFile::load_or_default(&path).unwrap();
        assert_eq!(
            configured_api_key(
                &reloaded,
                "DeepSeekApiKey",
                "EASYDICT_RUST_UNIT_TEST_ABSENT_KEY_9F2C"
            ),
            "sk-ui-test-secret"
        );
        assert_eq!(ProviderKeys::load(&reloaded).get(2), "sk-ui-test-secret");
        for idx in [CAIYUN, NIUTRANS] {
            let slot = engine_credential(idx).unwrap();
            assert_eq!(
                configured_api_key(
                    &reloaded,
                    slot.setting_key,
                    "EASYDICT_RUST_UNIT_TEST_ABSENT_KEY_9F2C"
                ),
                engine_id(idx)
            );
        }
        std::fs::remove_file(path).unwrap();
    }

    #[test]
    fn shortcuts_track_enabled_settings_only() {
        let mut settings = easydict_core::AppSettings::default();
        settings.show_window_hotkey = "disabled".into();
        assert_eq!(shortcuts(&settings), [None; 6]);
        settings.enable_ocr_translate_hotkey = true;
        settings.enable_silent_ocr_hotkey = true;
        assert_eq!(
            shortcuts(&settings),
            [
                None,
                None,
                Some("Ctrl+Alt+S"),
                Some("Ctrl+Alt+Shift+S"),
                None,
                None
            ]
        );
        settings.ocr_translate_hotkey = "Ctrl+Q".into();
        assert_eq!(shortcuts(&settings)[2], Some("Ctrl+Q"));
        assert_eq!(
            hotkey_status_suffix(
                shortcuts(&settings),
                [false, false, true, false, false, false]
            ),
            " · 热键 截图翻译 Ctrl+Q · 静默识别热键注册失败"
        );
    }

    #[test]
    fn hotkey_status_lists_registered_and_failed_slots() {
        assert_eq!(
            hotkey_status_suffix(
                [
                    Some("Ctrl+Alt+T"),
                    Some("Ctrl+Alt+D"),
                    None,
                    None,
                    None,
                    None
                ],
                [true, true, false, false, false, false]
            ),
            " · 热键 显示 Ctrl+Alt+T / 选区 Ctrl+Alt+D"
        );
        assert_eq!(
            hotkey_status_suffix(
                [Some("T"), None, None, None, None, None],
                [false, false, false, false, false, false]
            ),
            " · 显示热键注册失败"
        );
        assert_eq!(
            hotkey_status_suffix(
                [None, Some("Ctrl+Alt+D"), None, None, None, None],
                [false, true, false, false, false, false]
            ),
            " · 热键 选区 Ctrl+Alt+D"
        );
        assert_eq!(
            hotkey_status_suffix(
                [
                    Some("Ctrl+Alt+T"),
                    Some("Ctrl+Alt+D"),
                    None,
                    None,
                    None,
                    None
                ],
                [true, false, false, false, false, false]
            ),
            " · 热键 显示 Ctrl+Alt+T · 选区热键注册失败"
        );
        assert_eq!(
            hotkey_status_suffix(
                [None, None, None, None, None, None],
                [false, false, false, false, false, false]
            ),
            ""
        );
    }

    #[test]
    fn hotkey_failure_summary_explains_parse_and_registration_errors() {
        let failures = vec![
            HotkeyFailure {
                slot: HotkeySlot::Show,
                error: hotkey::HotkeyError::MissingModifier,
            },
            HotkeyFailure {
                slot: HotkeySlot::Selection,
                error: hotkey::HotkeyError::RegistrationFailed(1409),
            },
        ];
        let summary = hotkey_failure_summary(&failures);
        assert!(summary.contains("显示热键注册失败：至少需要一个修饰键"));
        assert!(summary.contains("选区热键注册失败：Windows 注册失败（错误 1409）"));
        assert_eq!(
            hotkey_error_label(&hotkey::HotkeyError::UnsupportedKey("Nope".into())),
            "不支持的按键：Nope"
        );
        assert_eq!(
            hotkey_error_label(&hotkey::HotkeyError::InvalidKey),
            "需要且仅需要一个非修饰键"
        );
    }

    #[test]
    #[ignore = "temporarily registers Win+Space without injecting keys"]
    fn hotkey_win_space_reload_moves_owner_and_restores_default() {
        let mut runtime = HotkeyRuntime::default();
        let mut keys = [None; 6];
        keys[2] = Some("Win＋Space");
        assert!(runtime.reload(keys).is_empty());
        assert!(runtime.win_space_active());
        keys[3] = Some("windows space");
        let failures = runtime.reload(keys);
        assert_eq!(failures.len(), 1);
        assert_eq!(failures[0].slot, HotkeySlot::SilentOcr);
        assert!(runtime.registered()[2] && !runtime.registered()[3]);
        keys[2] = None;
        assert!(runtime.reload(keys).is_empty());
        assert!(runtime.registered()[3]);
        assert!(runtime.reload([None; 6]).is_empty());
        assert!(!runtime.win_space_active());
    }

    #[test]
    #[ignore = "temporarily registers global hotkeys Ctrl+Alt+Shift+F19..F24"]
    fn hotkey_runtime_reloads_and_releases_registrations() {
        let mut runtime = HotkeyRuntime::default();
        assert!(
            runtime
                .reload([
                    Some("Ctrl+Alt+Shift+F24"),
                    Some("Ctrl+Alt+Shift+F23"),
                    None,
                    None,
                    None,
                    None
                ])
                .is_empty()
        );
        assert!(runtime.registered()[0]);
        assert!(runtime.registered()[1]);

        // Re-saving the same successful configuration is a no-op.
        assert!(
            runtime
                .reload([
                    Some("Ctrl+Alt+Shift+F24"),
                    Some("Ctrl+Alt+Shift+F23"),
                    None,
                    None,
                    None,
                    None
                ])
                .is_empty()
        );
        assert!(runtime.registered()[0]);
        assert!(runtime.registered()[1]);

        let all = [
            Some("Ctrl+Alt+Shift+F24"),
            Some("Ctrl+Alt+Shift+F23"),
            Some("Ctrl+Alt+Shift+F22"),
            Some("Ctrl+Alt+Shift+F21"),
            Some("Ctrl+Alt+Shift+F20"),
            Some("Ctrl+Alt+Shift+F19"),
        ];
        assert!(runtime.reload(all).is_empty());
        assert_eq!(runtime.registered(), [true; 6]);
        assert!(runtime.toggles.iter().all(Option::is_none));
        let profiles = [
            None,
            None,
            None,
            None,
            Some("Ctrl+Alt+F20"),
            Some("Ctrl+Alt+F19"),
        ];
        assert!(runtime.reload(profiles).is_empty());
        assert!(runtime.toggles.iter().all(Option::is_some));
        let mut conflict = profiles;
        conflict[3] = Some("Ctrl+Alt+Shift+F20");
        let failures = runtime.reload(conflict);
        assert_eq!(failures.len(), 1);
        assert_eq!(failures[0].slot, HotkeySlot::ToggleMini);
        assert!(runtime.registered()[3] && runtime.registered()[4]);
        assert!(runtime.toggles[0].is_none() && runtime.toggles[1].is_some());
        assert!(runtime.reload(all).is_empty());
        assert!(runtime.toggles.iter().all(Option::is_none));
        let duplicate = [None, None, all[2], all[2], None, None];
        assert_eq!(runtime.reload(duplicate)[0].slot, HotkeySlot::SilentOcr);
        assert_eq!(runtime.reload(duplicate)[0].slot, HotkeySlot::SilentOcr);
        // Both old registrations are released before the new ones are added.
        assert!(
            runtime
                .reload([
                    Some("Ctrl+Alt+Shift+F22"),
                    Some("Ctrl+Alt+Shift+F21"),
                    None,
                    None,
                    None,
                    None
                ])
                .is_empty()
        );
        assert!(runtime.registered()[0]);
        assert!(runtime.registered()[1]);

        // A duplicate combination leaves the first slot registered and reports
        // the second slot as failed, matching the legacy partial-success reload.
        let failures = runtime.reload([
            Some("Ctrl+Alt+Shift+F20"),
            Some("Ctrl+Alt+Shift+F20"),
            None,
            None,
            None,
            None,
        ]);
        assert_eq!(failures.len(), 1);
        assert_eq!(failures[0].slot, HotkeySlot::Selection);
        assert!(matches!(
            &failures[0].error,
            hotkey::HotkeyError::RegistrationFailed(_)
        ));
        assert!(runtime.registered()[0]);
        assert!(!runtime.registered()[1]);

        // Disabling both slots drops every registration.
        assert!(
            runtime
                .reload([None, None, None, None, None, None])
                .is_empty()
        );
        assert!(!runtime.registered()[0]);
        assert!(!runtime.registered()[1]);

        // Invalid input fails and is retried instead of being cached as success.
        let failures = runtime.reload([Some("T"), None, None, None, None, None]);
        assert_eq!(failures.len(), 1);
        assert_eq!(failures[0].slot, HotkeySlot::Show);
        assert!(matches!(
            &failures[0].error,
            hotkey::HotkeyError::MissingModifier
        ));
        assert_eq!(
            runtime
                .reload([Some("T"), None, None, None, None, None])
                .len(),
            1
        );
    }
}
