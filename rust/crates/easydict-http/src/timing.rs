//! Observe only blocking provider calls made by the current query worker.
use reqwest::blocking::{RequestBuilder, Response};
use std::cell::RefCell;

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum Event {
    Sending,
    Headers,
}

type Observer = Box<dyn Fn(Event)>;
thread_local! {
    static CURRENT: RefCell<Option<Observer>> = const { RefCell::new(None) };
}

/// Restore the previous observer even if a provider panics on a pool thread.
pub fn observe<T>(observer: impl Fn(Event) + 'static, run: impl FnOnce() -> T) -> T {
    struct Restore(Option<Observer>);
    impl Drop for Restore {
        fn drop(&mut self) {
            CURRENT.set(self.0.take());
        }
    }
    let _guard = Restore(CURRENT.replace(Some(Box::new(observer))));
    run()
}

fn emit(event: Event) {
    CURRENT.with_borrow(|observer| {
        if let Some(f) = observer {
            f(event)
        }
    });
}

pub trait TimedSend {
    fn send_timed(self) -> reqwest::Result<Response>;
}
impl TimedSend for RequestBuilder {
    fn send_timed(self) -> reqwest::Result<Response> {
        emit(Event::Sending);
        let response = self.send()?;
        emit(Event::Headers);
        Ok(response)
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::{
        io::{Read, Write},
        net::TcpListener,
        rc::Rc,
    };

    #[test]
    fn headers_are_observed_only_in_the_active_scope() {
        let server = TcpListener::bind("127.0.0.1:0").unwrap();
        let url = format!("http://{}", server.local_addr().unwrap());
        let worker = std::thread::spawn(move || {
            let (mut stream, _) = server.accept().unwrap();
            let mut b = [0; 1024];
            assert!(stream.read(&mut b).unwrap() > 0);
            stream
                .write_all(b"HTTP/1.1 503 Busy\r\nContent-Length: 0\r\n\r\n")
                .unwrap();
        });
        let client = reqwest::blocking::Client::builder()
            .no_proxy()
            .build()
            .unwrap();
        let events = Rc::new(RefCell::new(Vec::new()));
        let captured = events.clone();
        observe(
            move |e| captured.borrow_mut().push(e),
            || {
                observe(|_| {}, || emit(Event::Headers));
                assert_eq!(client.get(url).send_timed().unwrap().status(), 503);
                assert!(client.get("invalid url").send_timed().is_err());
            },
        );
        emit(Event::Headers);
        worker.join().unwrap();
        assert_eq!(
            &*events.borrow(),
            &[Event::Sending, Event::Headers, Event::Sending]
        );
    }
}
