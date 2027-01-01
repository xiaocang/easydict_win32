//! The worker owns document structure and ordering. The parent brokers provider
//! calls, credentials and journal updates. No settings file or API key crosses
//! the pipe. A request ID allows a slow span to finish after later spans.
use super::supervised;
use crate::worker_pipe::{receive, send};
use easydict_document::{self as document, Completed, Format, Progress, context::Guide};
use serde::{Deserialize, Serialize};
use std::{
    collections::HashMap,
    io::{self, Read, Write},
    sync::{
        Mutex,
        atomic::{AtomicBool, AtomicU64, Ordering},
        mpsc,
    },
};

pub const FLAG: &str = "--rust-document-translate";
const FRAME: usize = 32 * 1024 * 1024;
type Answer = Result<String, String>;
type Reply = (u64, Answer);
type Waiting = (u64, mpsc::Sender<Answer>);

#[derive(Serialize, Deserialize)]
struct Header {
    analyze: bool,
    markdown: bool,
    concurrency: usize,
    source_len: u64,
    completed: usize,
    protected: document::Protected,
    disable_retry: bool,
}
#[derive(Serialize, Deserialize)]
enum Event {
    Request(u64, bool, String),
    Progress(Progress, Option<(String, String)>),
    Guide(Guide),
    Finished(Progress, Option<String>, Vec<usize>, u64),
}
pub struct Translation {
    pub text: String,
    pub progress: Progress,
    pub first_error: Option<String>,
    pub failed_indices: Vec<usize>,
}
enum Output {
    Guide(Guide),
    Translation(Translation),
}

fn read_text(input: &mut impl Read, len: u64) -> io::Result<String> {
    let mut text = String::new();
    input.take(len).read_to_string(&mut text)?;
    if text.len() as u64 != len {
        return Err(io::Error::other("truncated document"));
    }
    Ok(text)
}

// A registration is queued before its request is written. Only read when
// there is outstanding work so the reply loop can exit without waiting for EOF.
fn replies(mut input: impl Read, queue: mpsc::Receiver<Waiting>) -> io::Result<()> {
    let mut pending = HashMap::new();
    while let Ok((id, tx)) = queue.recv() {
        pending.insert(id, tx);
        while !pending.is_empty() {
            let (id, result): Reply = receive(&mut input, FRAME)?;
            pending.extend(queue.try_iter());
            let tx = pending
                .remove(&id)
                .ok_or_else(|| io::Error::other("unknown document request"))?;
            let _ = tx.send(result);
        }
    }
    Ok(())
}

pub fn run() -> io::Result<()> {
    serve(io::stdin(), io::stdout())
}
fn serve(mut input: impl Read + Send, output: impl Write + Send) -> io::Result<()> {
    let header: Header = receive(&mut input, FRAME)?;
    let source = read_text(&mut input, header.source_len)?;
    let format = if header.markdown {
        Format::Markdown
    } else {
        Format::Text
    };
    let mut completed = (0..header.completed)
        .map(|_| receive::<(String, String)>(&mut input, FRAME))
        .collect::<io::Result<Completed>>()?;
    completed.protected = header.protected;
    completed.disable_retry = header.disable_retry;
    let cancel = AtomicBool::new(false);
    let output = Mutex::new(output);
    let emit = |event| -> io::Result<()> {
        let mut out = output.lock().unwrap();
        send(&mut *out, &event, FRAME)?;
        out.flush()
    };
    std::thread::scope(|scope| {
        let (register, queue) = mpsc::channel();
        let reader = scope.spawn(move || replies(input, queue));
        let sequence = AtomicU64::new(0);
        let ask = |merge: bool, part: &str| -> Answer {
            let id = sequence.fetch_add(1, Ordering::Relaxed);
            let (tx, rx) = mpsc::channel();
            if register.send((id, tx)).is_err()
                || emit(Event::Request(id, merge, part.to_owned())).is_err()
            {
                cancel.store(true, Ordering::Release);
                return Err("文档请求中断".into());
            }
            rx.recv().unwrap_or_else(|_| {
                cancel.store(true, Ordering::Release);
                Err("文档响应中断".into())
            })
        };
        let progress = |state, span: Option<(&str, &str)>| {
            if emit(Event::Progress(
                state,
                span.map(|(a, b)| (a.to_owned(), b.to_owned())),
            ))
            .is_err()
            {
                cancel.store(true, Ordering::Release);
            }
        };
        let result = if header.analyze {
            let guide = document::context::extract(
                &source,
                format,
                header.concurrency,
                &cancel,
                |merge, text| ask(merge, text).ok(),
                |done, total| {
                    progress(
                        Progress {
                            done,
                            total,
                            failed: 0,
                        },
                        None,
                    )
                },
            );
            emit(Event::Guide(guide))
        } else if let Some(report) = document::translate(
            &source,
            format,
            &cancel,
            header.concurrency,
            completed,
            |part| ask(false, part),
            progress,
        ) {
            emit(Event::Finished(
                report.progress,
                report.first_error,
                report.failed_indices,
                report.text.len() as u64,
            ))?;
            let mut out = output.lock().unwrap();
            out.write_all(report.text.as_bytes())?;
            out.flush()
        } else {
            Err(io::Error::other("document interrupted"))
        };
        drop(register);
        reader
            .join()
            .map_err(|_| io::Error::other("document reply thread failed"))??;
        result
    })
}

struct Job<'a> {
    source: &'a str,
    format: Format,
    concurrency: usize,
    cancel: &'a AtomicBool,
    analyze: bool,
    completed: Completed,
}
impl Job<'_> {
    fn execute(
        self,
        request: impl Fn(bool, &str) -> Answer + Sync,
        mut progress: impl FnMut(Progress, Option<(&str, &str)>),
    ) -> Result<Output, String> {
        let Self {
            source,
            format,
            concurrency,
            cancel,
            analyze,
            completed,
        } = self;
        let limit = concurrency.clamp(1, 16);
        if cancel.load(Ordering::Acquire) {
            return Err("已取消翻译".into());
        }
        let exchange = |mut input: &mut (dyn Write + Send),
                        mut output: &mut dyn Read,
                        heartbeat: &dyn Fn()|
         -> Result<Output, String> {
            let mut completed = completed;
            let disable_retry = completed.disable_retry;
            let protected = std::mem::take(&mut completed.protected);
            let completed = completed.into_iter();
            let header = Header {
                analyze,
                markdown: format == Format::Markdown,
                concurrency: limit,
                source_len: source.len() as u64,
                completed: completed.len(),
                protected,
                disable_retry,
            };
            send(&mut input, &header, FRAME)
                .and_then(|_| input.write_all(source.as_bytes()))
                .map_err(|e| e.to_string())?;
            for pair in completed {
                send(&mut input, &pair, FRAME).map_err(|e| e.to_string())?
            }
            input.flush().map_err(|e| e.to_string())?;
            let input = Mutex::new(input);
            let (tx, rx) = mpsc::sync_channel::<(u64, bool, String)>(limit);
            let rx = Mutex::new(rx);
            std::thread::scope(|scope| {
                for _ in 0..limit {
                    let (rx, input, request) = (&rx, &input, &request);
                    scope.spawn(move || {
                        loop {
                            let job = rx.lock().unwrap().recv();
                            let Ok((id, merge, text)) = job else { break };
                            let result = if cancel.load(Ordering::Acquire) {
                                Err("已取消翻译".into())
                            } else {
                                std::panic::catch_unwind(std::panic::AssertUnwindSafe(|| {
                                    request(merge, &text)
                                }))
                                .unwrap_or_else(|_| Err("翻译线程异常".into()))
                            };
                            let mut writer = input.lock().unwrap();
                            let reply = if result.as_ref().map_or_else(|e| e.len(), |s| s.len())
                                > FRAME / 8
                            {
                                Err("翻译结果过长".to_owned())
                            } else {
                                result
                            };
                            if send(&mut *writer, &(id, reply), FRAME)
                                .and_then(|_| writer.flush())
                                .is_err()
                            {
                                break;
                            }
                        }
                    });
                }
                let result = (|| loop {
                    let event: Event = receive(&mut output, FRAME)
                        .map_err(|e| format!("文档翻译进程通信失败：{e}"))?;
                    heartbeat();
                    match event {
                        Event::Request(id, merge, text) => {
                            tx.send((id, merge, text)).map_err(|_| "文档请求中断")?
                        }
                        Event::Progress(state, pair) => {
                            progress(state, pair.as_ref().map(|(a, b)| (a.as_str(), b.as_str())))
                        }
                        Event::Guide(g) if analyze => return Ok(Output::Guide(g)),
                        Event::Finished(state, first_error, failed_indices, len) if !analyze => {
                            let text = read_text(&mut output, len).map_err(|e| e.to_string())?;
                            return Ok(Output::Translation(Translation {
                                text,
                                progress: state,
                                first_error,
                                failed_indices,
                            }));
                        }
                        _ => return Err("文档翻译进程响应无效".into()),
                    }
                })();
                drop(tx);
                if cancel.load(Ordering::Acquire) {
                    return Err("已取消翻译".into());
                }
                result
            })
        };
        #[cfg(test)]
        if std::env::var_os("EASYDICT_TEST_BINARY").is_none() {
            let (input, mut tx) = io::pipe().map_err(|e| e.to_string())?;
            let (mut rx, output) = io::pipe().map_err(|e| e.to_string())?;
            let thread = std::thread::spawn(move || serve(input, output));
            let result = exchange(&mut tx, &mut rx, &|| {});
            drop((tx, rx));
            thread
                .join()
                .map_err(|_| "文档测试进程异常")?
                .map_err(|e| e.to_string())?;
            return result;
        }
        supervised(FLAG, "翻译", cancel, |mut input, mut output, tx| {
            exchange(&mut input, &mut output, &|| {
                let _ = tx.try_send(());
            })
        })
    }
}

pub fn translate(
    source: &str,
    format: Format,
    cancel: &AtomicBool,
    concurrency: usize,
    completed: Completed,
    request: impl Fn(&str) -> Answer + Sync,
    progress: impl FnMut(Progress, Option<(&str, &str)>),
) -> Result<Translation, String> {
    let job = Job {
        source,
        format,
        cancel,
        concurrency,
        completed,
        analyze: false,
    };
    match job.execute(|_, text| request(text), progress)? {
        Output::Translation(t) => Ok(t),
        _ => Err("未收到译文".into()),
    }
}
pub fn analyze(
    source: &str,
    format: Format,
    concurrency: usize,
    cancel: &AtomicBool,
    ask: impl Fn(bool, &str) -> Option<String> + Sync,
    mut progress: impl FnMut(usize, usize),
) -> Result<Guide, String> {
    let job = Job {
        source,
        format,
        cancel,
        concurrency,
        completed: Completed::default(),
        analyze: true,
    };
    match job.execute(
        |merge, text| ask(merge, text).ok_or_else(|| "上下文请求失败".into()),
        |state, _| progress(state.done, state.total),
    )? {
        Output::Guide(g) => Ok(g),
        _ => Err("未收到文档上下文".into()),
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::{sync::atomic::AtomicUsize, time::Duration};
    #[test]
    fn bob_can_forbid_document_retries() {
        let mut completed = Completed::default();
        completed.disable_retry = true;
        let count = AtomicU64::new(0);
        let result = translate(
            "example",
            Format::Text,
            &AtomicBool::new(false),
            1,
            completed,
            |_| {
                count.fetch_add(1, Ordering::Relaxed);
                Err("test".to_owned())
            },
            |_, _| {},
        )
        .unwrap();
        assert_eq!(result.progress.failed, 1);
        assert_eq!(count.load(Ordering::Relaxed), 1);
    }
    #[test]
    fn reordered_replies_retry_resume_and_protected_markdown() {
        let cancel = AtomicBool::new(false);
        let (tx, rx) = mpsc::channel();
        let rx = Mutex::new(rx);
        let attempts = AtomicUsize::new(0);
        let mut saved = vec![];
        let mut states = vec![];
        let source = "# saved\n\nslow\n\nfast\n\nslow\n\nretry\n\n```\nprotected\n```\n";
        let done = [("saved".to_owned(), "earlier".to_owned())]
            .into_iter()
            .collect();
        let result = translate(
            source,
            Format::Markdown,
            &cancel,
            3,
            done,
            |part| match part {
                "fast" => Ok("FAST".into()),
                "slow" => rx
                    .lock()
                    .unwrap()
                    .recv_timeout(Duration::from_secs(5))
                    .map(|_| "SLOW".into())
                    .map_err(|e| e.to_string()),
                "retry" => {
                    attempts.fetch_add(1, Ordering::Relaxed);
                    Err("offline".into())
                }
                _ => panic!("unexpected span"),
            },
            |state, pair| {
                states.push(state.done);
                if let Some((part, text)) = pair {
                    saved.push((part.to_owned(), text.to_owned()));
                    if part == "fast" {
                        tx.send(()).unwrap()
                    }
                }
            },
        )
        .unwrap();
        assert_eq!(
            result.text,
            source
                .replace("saved", "earlier")
                .replace("slow", "SLOW")
                .replace("fast", "FAST")
        );
        assert_eq!(
            saved,
            [
                ("fast".into(), "FAST".into()),
                ("slow".into(), "SLOW".into())
            ]
        );
        assert_eq!(states, [1, 2, 3, 4]);
        assert_eq!(result.progress.failed, 1);
        assert_eq!(result.first_error.as_deref(), Some("offline"));
        assert_eq!(attempts.load(Ordering::Relaxed), 2);
    }

    #[test]
    fn many_out_of_order_spans_and_large_result() {
        let parts = (0..400).map(|n| format!("source{n}")).collect::<Vec<_>>();
        let input = parts.join("\n\n");
        let mut checkpoints = 0;
        let output = translate(
            &input,
            Format::Text,
            &AtomicBool::new(false),
            16,
            Completed::default(),
            |s| Ok(s.replace("source", &"译文".repeat(128))),
            |_, span| checkpoints += usize::from(span.is_some()),
        )
        .unwrap();
        assert_eq!(output.text, input.replace("source", &"译文".repeat(128)));
        assert_eq!(checkpoints, 400);
    }

    #[test]
    #[ignore = "requires the compiled application in EASYDICT_TEST_BINARY"]
    fn isolated_translation_cancels_and_restarts() {
        assert!(std::env::var_os("EASYDICT_TEST_BINARY").is_some());
        let cancel = AtomicBool::new(false);
        let mut saved = vec![];
        let source = "first\n\nsecond\n\nthird";
        let result = translate(
            source,
            Format::Text,
            &cancel,
            1,
            Completed::default(),
            |s| Ok(s.to_uppercase()),
            |_, span| {
                if let Some((part, value)) = span {
                    saved.push((part.to_owned(), value.to_owned()));
                    cancel.store(true, Ordering::Release)
                }
            },
        );
        assert_eq!(result.err().unwrap(), "已取消翻译");
        assert_eq!(saved.first().unwrap().0, "first");
        cancel.store(false, Ordering::Release);
        let output = translate(
            source,
            Format::Text,
            &cancel,
            2,
            saved.into_iter().collect(),
            |s| {
                assert_ne!(s, "first");
                Ok(s.to_uppercase())
            },
            |_, _| {},
        )
        .unwrap();
        assert_eq!(output.text, source.to_uppercase());
    }
}
