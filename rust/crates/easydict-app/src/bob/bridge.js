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

// Keep host queues local. A plugin may declare its own requests or timers.
(function (host) {
    const requests = new Map();
    function __ed_http(_, request, stream, complete) {
        const id = __rust("http", request, stream ? "stream" : "body");
        if (id) requests.set(id, { stream, complete });
        else Promise.resolve().then(() => complete('{"error":"HTTPS disabled or request failed"}'));
    }
    function dispatchHttp(message) {
        const end = message.indexOf(":");
        const id = message.slice(0, end);
        const callback = requests.get(id);
        const payload = message.slice(end + 3);
        if (message[end + 1] === "1") {
            requests.delete(id);
            callback.complete(payload);
        } else {
            callback.stream(payload);
        }
    }
    let nextTimer = 0;
    const timers = new Map();
    function __ed_setTimeout(fn, ms) {
        timers.set(++nextTimer, { fn, at: Date.now() + Math.max(0, ms) });
        return nextTimer;
    }
    function __ed_clearTimeout(id) { timers.delete(id); }
    let servedHttp = false;
    function __tick() {
        let id;
        for (const [key, timer] of timers) {
            if (!id || timer.at < timers.get(id).at) id = key;
        }
        const delay = id ? Math.max(0, Math.ceil(timers.get(id).at - Date.now())) : 30000;
        if (requests.size && !(servedHttp && delay === 0)) {
            const message = __rust("poll", String(Math.min(delay, 30000)));
            if (message) {
                servedHttp = true;
                dispatchHttp(message);
                return true;
            }
            if (!id) return false;
        } else if (!id) return false;
        else if (delay) __rust("wait", String(delay));
        servedHttp = false;
        const { fn } = timers.get(id);
        timers.delete(id);
        fn();
        return true;
    }
    host.__ed_http = __ed_http;
    host.__ed_setTimeout = __ed_setTimeout;
    host.__ed_clearTimeout = __ed_clearTimeout;
    host.__tick = __tick;
})(globalThis);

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
