use super::*;
use base64::{Engine, engine::general_purpose::STANDARD as B64};
use boa_engine::{Context, JsString, JsValue, NativeFunction, Source, js_string};
use std::os::windows::io::{AsRawHandle, FromRawHandle, OwnedHandle};

pub(super) fn limit(child: &std::process::Child) -> Option<OwnedHandle> {
    use windows_sys::Win32::System::JobObjects::*;
    // No plugin code can be read until the parent sends the first frame.
    unsafe {
        let raw = CreateJobObjectW(std::ptr::null(), std::ptr::null());
        if raw.is_null() {
            return None;
        }
        let job = OwnedHandle::from_raw_handle(raw);
        let mut limits: JOBOBJECT_EXTENDED_LIMIT_INFORMATION = std::mem::zeroed();
        limits.BasicLimitInformation.LimitFlags =
            JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE | JOB_OBJECT_LIMIT_PROCESS_MEMORY;
        limits.ProcessMemoryLimit = 384 << 20;
        if SetInformationJobObject(
            raw,
            JobObjectExtendedLimitInformation,
            (&limits as *const JOBOBJECT_EXTENDED_LIMIT_INFORMATION).cast(),
            size_of::<JOBOBJECT_EXTENDED_LIMIT_INFORMATION>() as u32,
        ) == 0
            || AssignProcessToJobObject(raw, child.as_raw_handle()) == 0
        {
            return None;
        }
        Some(job)
    }
}

fn read(path: &Path, root: &Path) -> Option<String> {
    let p = path.canonicalize().ok()?;
    if !p.starts_with(root) || !p.is_file() {
        return None;
    }
    let mut s = String::new();
    std::fs::File::open(p)
        .ok()?
        .take((MAX + 1) as u64)
        .read_to_string(&mut s)
        .ok()?;
    (s.len() <= MAX).then_some(s)
}

struct Bridge {
    root: PathBuf,
    client: Option<reqwest::blocking::Client>,
    calls: u8,
    done: Option<Value>,
    stream: Box<dyn FnMut(Event)>,
    snapshots: usize,
}
thread_local! {static STATE:std::cell::RefCell<Option<Bridge>>=const{std::cell::RefCell::new(None)};}

fn http(client: &reqwest::blocking::Client, s: &str) -> Option<Value> {
    let req: Value = serde_json::from_str(s).ok()?;
    let url = reqwest::Url::parse(req["url"].as_str()?).ok()?;
    if url.scheme() != "https" || !url.username().is_empty() || url.password().is_some() {
        return None;
    }
    let method = match req["method"].as_str()? {
        "GET" => reqwest::Method::GET,
        "POST" => reqwest::Method::POST,
        _ => return None,
    };
    let mut request = client.request(method, url);
    for (k, v) in req["header"].as_object()? {
        if !matches!(
            k.to_ascii_lowercase().as_str(),
            "host" | "connection" | "content-length" | "transfer-encoding" | "proxy-authorization"
        ) {
            request = request.header(k, v.as_str()?);
        }
    }
    if let Some(ms) = req["timeoutMs"].as_u64() {
        request = request.timeout(Duration::from_millis(ms.clamp(1, 20000)))
    }
    if let Some(b) = req["body"].as_str() {
        request = request.body(b.to_owned())
    } else if let Some(b) = req["bodyBase64"].as_str() {
        request = request.body(B64.decode(b).ok()?)
    }
    let mut response = request.send().ok()?;
    let mut bytes = vec![];
    (&mut response)
        .take(4 * 1024 * 1024 + 1)
        .read_to_end(&mut bytes)
        .ok()?;
    if bytes.len() > 4 * 1024 * 1024 {
        return None;
    }
    let headers: Options = response
        .headers()
        .iter()
        .filter_map(|(k, v)| Some((k.to_string(), v.to_str().ok()?.into())))
        .collect();
    Some(
        json!({"statusCode":response.status().as_u16(),"url":response.url().as_str(),"contentType":headers.get("content-type"),"headers":headers,"text":String::from_utf8_lossy(&bytes),"rawDataBase64":B64.encode(bytes.as_slice())}),
    )
}
impl Bridge {
    fn invoke(&mut self, op: &str, arg: &str) -> Option<String> {
        if arg.len() > MAX {
            return None;
        }
        match op {
            "done" if self.done.is_none() => {
                self.done = serde_json::from_str(arg).ok();
                None
            }
            "stream" if self.snapshots < 256 && self.done.is_none() && arg.len() < 65536 => {
                self.snapshots += 1;
                (self.stream)(Event::Stream(serde_json::from_str(arg).ok()?));
                None
            }
            "read" | "exists" | "list" => {
                let name = arg.strip_prefix("./").unwrap_or(arg);
                if name.contains([':', '\\', '\0'])
                    || name.starts_with('/')
                    || name
                        .split('/')
                        .any(|p| p == ".." || p.ends_with(' ') || p.ends_with('.') && p != ".")
                {
                    return None;
                }
                let path = self.root.join(name).canonicalize().ok()?;
                if !path.starts_with(&self.root) {
                    return None;
                }
                if op == "exists" {
                    return Some("yes".to_owned());
                }
                if op == "list" {
                    let names = std::fs::read_dir(path)
                        .ok()?
                        .take(1024)
                        .filter_map(|e| e.ok()?.file_name().into_string().ok())
                        .collect::<Vec<_>>();
                    return serde_json::to_string(&names).ok();
                }
                if !path.is_file() {
                    return None;
                }
                let mut data = vec![];
                std::fs::File::open(path)
                    .ok()?
                    .take(MAX as u64 + 1)
                    .read_to_end(&mut data)
                    .ok()?;
                (data.len() <= MAX).then(|| B64.encode(data))
            }
            "module" => {
                let name = arg.trim_start_matches("./");
                if !name.split('/').all(|s| {
                    !s.is_empty()
                        && s != "."
                        && s != ".."
                        && s.bytes()
                            .all(|b| b.is_ascii_alphanumeric() || b"._-".contains(&b))
                }) {
                    return None;
                }
                let mut path = self.root.join(name);
                if !name.ends_with(".js") {
                    path.as_mut_os_string().push(".js")
                }
                read(&path, &self.root)
            }
            "http" if self.calls < 16 => {
                self.calls += 1;
                Some(http(self.client.as_ref()?, arg)?.to_string())
            }
            "encode" => Some(B64.encode(arg)),
            "decode" => Some(String::from_utf8_lossy(&B64.decode(arg).ok()?).into_owned()),
            "hex" => Some(
                B64.decode(arg)
                    .ok()?
                    .iter()
                    .map(|v| format!("{v:02x}"))
                    .collect(),
            ),
            "length" => Some(B64.decode(arg).ok()?.len().to_string()),
            "unhex" if arg.is_ascii() && arg.len() % 2 == 0 => {
                let data = (0..arg.len())
                    .step_by(2)
                    .map(|i| u8::from_str_radix(&arg[i..i + 2], 16))
                    .collect::<Result<Vec<_>, _>>()
                    .ok()?;
                Some(B64.encode(data))
            }
            "wait" => {
                std::thread::sleep(Duration::from_millis(arg.parse::<u64>().ok()?.min(30000)));
                None
            }
            _ => None,
        }
    }
}

pub(super) fn execute(job: Job, emit: impl FnMut(Event) + 'static) -> Option<Value> {
    let parent = job.directory.parent()?.parent()?.canonicalize().ok()?;
    let root = job.directory.canonicalize().ok()?;
    if !root.starts_with(&parent) || root == parent {
        return None;
    }
    let manifest = read(&root.join("info.json"), &root)?;
    let info: Value = serde_json::from_str(manifest.trim_start_matches('\u{feff}')).ok()?;
    if info["identifier"] != job.identifier
        || info["version"] != job.version
        || !info["category"].as_str()?.eq_ignore_ascii_case("translate")
    {
        return None;
    }
    let main = read(&root.join("main.js"), &root)?;
    let client = if job.network {
        Some(
            easydict_http::blocking()
                .redirect(reqwest::redirect::Policy::none())
                .timeout(Duration::from_secs(20))
                .build()
                .ok()?,
        )
    } else {
        None
    };
    STATE.set(Some(Bridge {
        root,
        client,
        calls: 0,
        done: None,
        stream: Box::new(emit),
        snapshots: 0,
    }));
    let mut ctx = Context::default();
    ctx.runtime_limits_mut().set_loop_iteration_limit(2_000_000);
    ctx.runtime_limits_mut().set_recursion_limit(256);
    ctx.register_global_builtin_callable(
        js_string!("__rust"),
        2,
        NativeFunction::from_fn_ptr(|_, args, _| {
            let get = |i: usize| args.get(i)?.as_string()?.to_std_string().ok();
            let result = STATE.with_borrow_mut(|b| b.as_mut()?.invoke(&get(0)?, &get(1)?));
            Ok(result.map_or_else(JsValue::null, |s| JsString::from(s.as_str()).into()))
        }),
    )
    .ok()?;
    let eval = |ctx: &mut Context, src: &str| ctx.eval(Source::from_bytes(src)).ok();
    eval(&mut ctx, include_str!("bridge.js"))?;
    eval(&mut ctx, include_str!("bob-prelude.js"))?;
    let encode = |v: &Value| serde_json::to_string(&v.to_string()).unwrap();
    eval(
        &mut ctx,
        &format!(
            "var $option=JSON.parse({}),$info=JSON.parse({}),$env={{platform:'windows',host:'easydict',locale:'zh-CN'}};",
            encode(&json!(job.options)),
            encode(&info)
        ),
    )?;
    eval(&mut ctx, &main)?;
    eval(
        &mut ctx,
        &format!("__ed_callTranslate(1,{})", encode(&job.query)),
    )?;
    for _ in 0..256 {
        ctx.run_jobs().ok()?;
        let done = STATE.with_borrow_mut(|state| {
            let b = state.as_mut()?;
            b.done.take()
        });
        if done.is_some() {
            return done;
        }
        if !eval(&mut ctx, "__tick()")?.to_boolean() {
            break;
        }
    }
    None
}
pub fn run() -> io::Result<()> {
    let job = worker_pipe::receive(&mut io::stdin(), MAX)?;
    fn emit(e: Event) -> io::Result<()> {
        let mut out = io::stdout().lock();
        worker_pipe::send(&mut out, &e, MAX)?;
        out.flush()
    }
    let result = execute(job, |e| {
        let _ = emit(e);
    });
    emit(result.map_or(Event::Failed, Event::Done))
}
