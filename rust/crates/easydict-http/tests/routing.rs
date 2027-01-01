use easydict_core::AppSettings;
use std::{
    io::{Read, Write},
    net::TcpListener,
    thread,
    time::Duration,
};

fn server(expected: &'static str) -> (String, thread::JoinHandle<()>) {
    let listener = TcpListener::bind("127.0.0.1:0").unwrap();
    let url = format!("http://{}", listener.local_addr().unwrap());
    let handle = thread::spawn(move || {
        let (mut stream, _) = listener.accept().unwrap();
        stream
            .set_read_timeout(Some(Duration::from_secs(3)))
            .unwrap();
        let mut request = Vec::new();
        for byte in (&mut stream).bytes().take(4096) {
            request.push(byte.unwrap());
            if request.ends_with(b"\r\n\r\n") {
                break;
            }
        }
        assert!(request.starts_with(expected.as_bytes()));
        stream
            .write_all(b"HTTP/1.1 200 OK\r\nContent-Length: 2\r\nConnection: close\r\n\r\nOK")
            .unwrap();
    });
    (url, handle)
}

#[test]
fn local_direct_and_remote_proxy_share_startup_settings() {
    let (proxy, proxied) = server("GET http://translator.invalid/sample HTTP/1.1");
    let (local, direct) = server("GET /sample HTTP/1.1");
    easydict_http::init(&AppSettings {
        proxy_enabled: true,
        proxy_uri: proxy,
        ..Default::default()
    });
    let timeout = Duration::from_secs(5);
    let blocking = easydict_http::blocking().timeout(timeout).build().unwrap();
    assert_eq!(
        blocking
            .get(format!("{local}/sample"))
            .send()
            .unwrap()
            .text()
            .unwrap(),
        "OK"
    );
    direct.join().unwrap();
    tokio::runtime::Builder::new_current_thread()
        .enable_all()
        .build()
        .unwrap()
        .block_on(async {
            let client = easydict_http::asynchronous()
                .timeout(timeout)
                .build()
                .unwrap();
            assert_eq!(
                client
                    .get("http://translator.invalid/sample")
                    .send()
                    .await
                    .unwrap()
                    .text()
                    .await
                    .unwrap(),
                "OK"
            );
        });
    proxied.join().unwrap();
}
