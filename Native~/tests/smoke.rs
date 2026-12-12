//! Test d'intégration : pilote la lib exactement comme le fait Unity (C ABI + polling).
use std::time::{Duration, Instant};
use v8::*;

struct Iso(u64);

#[derive(Debug)]
enum Ev {
    Log(u32, String),
    Result(u64, bool, String),
    State(u32),
}

impl Iso {
    fn new(heap: u64, timeout: u32) -> Iso {
        let n = b"test";
        let id = unsafe { v8_isolate_create(heap, timeout, 0, n.as_ptr(), n.len() as u32) };
        assert!(id > 0);
        Iso(id)
    }
    fn eval(&self, src: &str, module: bool, timeout: i32) -> u64 {
        let t = unsafe {
            v8_isolate_eval(
                self.0,
                src.as_ptr(),
                src.len() as u32,
                std::ptr::null(),
                0,
                module as u32,
                timeout,
            )
        };
        assert!(t > 0);
        t
    }
    fn poll(&self) -> Option<Ev> {
        let mut h = V8EventHeader::default();
        let mut buf = vec![0u8; 64 * 1024];
        let r = unsafe { v8_isolate_poll(self.0, &mut h, buf.as_mut_ptr(), buf.len() as u32) };
        if r != 1 {
            return None;
        }
        let s = String::from_utf8_lossy(&buf[..h.len as usize]).into_owned();
        Some(match h.kind {
            1 => Ev::Log(h.level, s),
            2 => Ev::Result(h.ticket, h.ok == 1, s),
            _ => Ev::State(s.parse().unwrap_or(0)),
        })
    }
    fn wait_result(&self, ticket: u64, logs: &mut Vec<String>) -> (bool, String) {
        let end = Instant::now() + Duration::from_secs(20);
        while Instant::now() < end {
            while let Some(e) = self.poll() {
                match e {
                    Ev::Result(t, ok, s) if t == ticket => return (ok, s),
                    Ev::Log(_, m) => logs.push(m),
                    _ => {}
                }
            }
            std::thread::sleep(Duration::from_millis(2));
        }
        panic!("timeout waiting for ticket {ticket}");
    }
    fn profile(&self) -> V8Profile {
        let mut p = V8Profile::default();
        assert_eq!(unsafe { v8_isolate_profile(self.0, &mut p) }, 1);
        p
    }
}

#[test]
fn full_scenario() {
    v8_init(0);
    let iso = Iso::new(64 * 1024 * 1024, 2000);
    let mut logs = vec![];

    // 1. eval simple + console
    let t = iso.eval("console.log('hello', {a:1}); 6*7", false, -1);
    assert_eq!(iso.wait_result(t, &mut logs), (true, "42".into()));
    assert_eq!(logs, vec!["hello {\"a\":1}"]);

    // 2. erreur de syntaxe / exception
    let t = iso.eval("throw new Error('boom')", false, -1);
    let (ok, msg) = iso.wait_result(t, &mut logs);
    assert!(!ok && msg.contains("boom"), "{msg}");

    // 3. modules injectés + import
    let m = b"export const add = (a,b)=>a+b; export function hi(n){ console.log('hi '+n); return 'ok'; }";
    unsafe { v8_isolate_add_module(iso.0, b"math".as_ptr(), 4, m.as_ptr(), m.len() as u32) };
    let t = iso.eval(
        "import {add} from 'math'; import {log} from 'console'; log('sum', add(2,3));",
        true,
        -1,
    );
    assert!(iso.wait_result(t, &mut logs).0);
    assert!(logs.contains(&"sum 5".to_string()));
    let args = codec::encode_value(&codec::V8Value::Array(vec![
        codec::V8Value::String("nox".to_string()),
    ]))
    .unwrap();
    let t = unsafe {
        v8_isolate_call(
            iso.0,
            b"math::hi".as_ptr(),
            8,
            args.as_ptr(),
            args.len() as u32,
            -1,
        )
    };
    assert_eq!(iso.wait_result(t, &mut logs), (true, "ok".into()));

    // 4. promesse + timers (top-level await)
    let t = iso.eval(
        "new Promise(r => setTimeout(() => r('later'), 30))",
        false,
        -1,
    );
    assert_eq!(iso.wait_result(t, &mut logs), (true, "later".into()));

    // 5. boucle infinie : le watchdog tue le script, l'isolate reste utilisable
    let start = Instant::now();
    let t = iso.eval("while(true){}", false, 150);
    let (ok, msg) = iso.wait_result(t, &mut logs);
    assert!(!ok && msg.contains("terminated"), "{msg}");
    assert!(start.elapsed() < Duration::from_secs(3));
    let t = iso.eval("1+1", false, -1);
    assert_eq!(iso.wait_result(t, &mut logs), (true, "2".into()));

    // 6. pause « dure » au milieu d'un script, puis resume
    let t = iso.eval(
        "let n=0; const s=Date.now(); while(Date.now()-s<400){n++}; n>0",
        false,
        0,
    );
    std::thread::sleep(Duration::from_millis(50));
    v8_isolate_pause(iso.0);
    std::thread::sleep(Duration::from_millis(100));
    assert_eq!(v8_isolate_state(iso.0), STATE_PAUSED as i32);
    let t0 = Instant::now();
    while t0.elapsed() < Duration::from_millis(600) {
        while let Some(Ev::Result(x, _, _)) = iso.poll() {
            assert_ne!(x, t, "le script a fini pendant la pause");
        }
        std::thread::sleep(Duration::from_millis(10));
    }
    v8_isolate_resume(iso.0);
    assert_eq!(iso.wait_result(t, &mut logs), (true, "true".into()));

    // 7. profil
    let p = iso.profile();
    assert!(
        p.cpu_time_ns > 0 && p.heap_used > 0 && p.evals_total >= 6 && p.timeouts >= 1,
        "{p:?}"
    );
    println!(
        "profile: cpu={}ms heap={}KB",
        p.cpu_time_ns / 1_000_000,
        p.heap_used / 1024
    );

    // 8. dispose bloquant
    assert_eq!(v8_isolate_dispose(iso.0, 5000), 1);
}

#[test]
fn heap_limit_does_not_abort_process() {
    v8_init(0);
    let iso = Iso::new(24 * 1024 * 1024, 20000);
    let mut logs = vec![];
    let t = iso.eval(
        "const a=[]; while(true){ a.push(new Array(100000).fill(1)); }",
        false,
        0,
    );
    let (ok, msg) = iso.wait_result(t, &mut logs);
    assert!(!ok, "{msg}");
    println!("oom -> {msg}");
    assert_eq!(v8_isolate_dispose(iso.0, 5000), 1);
}
