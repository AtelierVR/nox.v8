//! Process dédié : `--jitless` est un flag global, il doit être posé avant le premier isolate.
use std::time::{Duration, Instant};
use v8::*;

#[test]
fn jitless_runs_javascript() {
    assert_eq!(v8_init(1), 1, "jitless doit être actif");
    let id = unsafe { v8_isolate_create(0, 5000, 0, std::ptr::null(), 0) };
    let src = b"const fib=n=>n<2?n:fib(n-1)+fib(n-2); `fib=${fib(22)}`";
    let t = unsafe {
        v8_isolate_eval(
            id,
            src.as_ptr(),
            src.len() as u32,
            std::ptr::null(),
            0,
            0,
            -1,
        )
    };
    let end = Instant::now() + Duration::from_secs(10);
    let mut got = None;
    while got.is_none() && Instant::now() < end {
        let mut h = V8EventHeader::default();
        let mut buf = vec![0u8; 1024];
        if unsafe { v8_isolate_poll(id, &mut h, buf.as_mut_ptr(), 1024) } == 1
            && h.kind == 2
            && h.ticket == t
        {
            got = Some(String::from_utf8_lossy(&buf[..h.len as usize]).into_owned());
        }
        std::thread::sleep(Duration::from_millis(2));
    }
    assert_eq!(got.as_deref(), Some("fib=17711"));
    let mut p = V8Profile::default();
    unsafe { v8_isolate_profile(id, &mut p) };
    assert_eq!(p.jitless, 1);
    assert_eq!(v8_isolate_dispose(id, 5000), 1);
}
