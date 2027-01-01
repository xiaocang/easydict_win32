// Native capabilities exposed to the Bob SDK inside the isolated Boa worker.
function __ed_log() {}
function __ed_onCompletion(_, json) { __rust("done", json); }
function __ed_onStream(_, json) { __rust("stream", json); }
function __ed_readModule(name) { return __rust("module", name); }
function __ed_utf8ToB64(s) { return __rust("encode", s); }
function __ed_b64ToUtf8(s) { return __rust("decode", s); }
function __ed_b64ToHex(s) { return __rust("hex", s); }
function __ed_hexToB64(s) { return __rust("unhex", s); }
function __ed_b64Length(s) { return Number(__rust("length", s)); }
function __ed_http(_, request, stream, complete) {
    Promise.resolve().then(function () {
        const data = __rust("http", request);
        if (data && stream) stream(data);
        complete(data || '{"error":"HTTPS disabled or request failed"}');
    });
}
let nextTimer = 0;
const timers = new Map();
function __ed_setTimeout(fn, ms) {
    timers.set(++nextTimer, { fn, at: Date.now() + Math.max(0, ms) });
    return nextTimer;
}
function __ed_clearTimeout(id) { timers.delete(id); }
function __tick() {
    let id;
    for (const [key, timer] of timers) {
        if (!id || timer.at < timers.get(id).at) id = key;
    }
    if (!id) return false;
    const { fn, at } = timers.get(id);
    timers.delete(id);
    __rust("wait", String(Math.max(0, Math.floor(at - Date.now()))));
    fn();
    return true;
}

function __ed_fileRead(path) { return __rust("read", path); }
function __ed_fileExists(path) { return __rust("exists", path) === "yes"; }
function __ed_fileList(path) { return __rust("list", path) || "[]"; }
function __ed_fileWrite(path, data) { return __rust("write", path, data) === "yes"; }
function __ed_fileDelete(path) { return __rust("delete", path) === "yes"; }
function __ed_fileMkdir(path) { return __rust("mkdir", path) === "yes"; }

function __ed_latin1ToB64(s) { return __rust("latin1", s); }
function __ed_b64ToLatin1(s) { return __rust("unlatin1", s); }
function checkedCrypto(result) {
    if (result === null) throw Error("Invalid CryptoJS input");
    return result;
}
function __ed_hash(algorithm, data) { return checkedCrypto(__rust(algorithm, data)); }
function __ed_hmac(algorithm, key, data) { return checkedCrypto(__rust(algorithm, data, key)); }
function __ed_aes(encrypt, key, iv, data) {
    return checkedCrypto(__rust(encrypt ? "encrypt" : "decrypt", data, key, iv));
}
