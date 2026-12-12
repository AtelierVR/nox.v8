//! Vérifie qu'un module synthétique rempli par l'hôte est bien visible des imports ES.
use std::time::{Duration, Instant};
use v8::codec::{encode_value, V8Value};
use v8::*;

struct Iso(u64);

impl Iso {
    fn new() -> Iso {
        let n = b"sync";
        let id =
            unsafe { v8_isolate_create(16 * 1024 * 1024, 5000, 0, n.as_ptr(), n.len() as u32) };
        assert!(id > 0);
        Iso(id)
    }

    fn define_module(&self, module: &str, names: &[&str]) {
        let blob = encode_value(&V8Value::Array(
            names
                .iter()
                .map(|n| V8Value::String((*n).to_string()))
                .collect(),
        ))
        .unwrap();
        let r = unsafe {
            v8_isolate_define_module(
                self.0,
                module.as_ptr(),
                module.len() as u32,
                blob.as_ptr(),
                blob.len() as u32,
            )
        };
        assert_eq!(r, 1, "define_module a échoué");
    }

    fn set_export(&self, module: &str, name: &str, value: V8Value) {
        let blob = encode_value(&value).unwrap();
        let r = unsafe {
            v8_isolate_set_export(
                self.0,
                module.as_ptr(),
                module.len() as u32,
                name.as_ptr(),
                name.len() as u32,
                blob.as_ptr(),
                blob.len() as u32,
            )
        };
        assert_eq!(r, 1, "set_export a échoué");
    }

    fn eval(&self, src: &str, module: bool) -> (bool, String) {
        let t = unsafe {
            v8_isolate_eval(
                self.0,
                src.as_ptr(),
                src.len() as u32,
                std::ptr::null(),
                0,
                module as u32,
                -1,
            )
        };
        assert!(t > 0);

        let end = Instant::now() + Duration::from_secs(20);
        let mut buf = vec![0u8; 64 * 1024];
        while Instant::now() < end {
            let mut h = V8EventHeader::default();
            let r = unsafe { v8_isolate_poll(self.0, &mut h, buf.as_mut_ptr(), buf.len() as u32) };
            if r == 1 && h.kind == 2 && h.ticket == t {
                let s = String::from_utf8_lossy(&buf[..h.len as usize]).into_owned();
                return (h.ok == 1, s);
            }
            std::thread::sleep(Duration::from_millis(2));
        }
        panic!("timeout");
    }
}

#[test]
fn default_export_is_visible_to_import() {
    let iso = Iso::new();
    iso.define_module("time", &["deltaTime"]);
    iso.set_export("time", "deltaTime", V8Value::Number(0.5));
    iso.set_export(
        "time",
        "default",
        V8Value::new_object(vec![("deltaTime".to_string(), V8Value::Number(0.5))]),
    );

    let (ok, out) = iso.eval(
        "import time from 'time';\n\
         if (time === undefined) throw new Error('default is undefined');\n\
         if (time.deltaTime !== 0.5) throw new Error('deltaTime = ' + time.deltaTime);\n\
         export const v = 1;\n",
        true,
    );
    assert!(ok, "{out}");
}

#[test]
fn named_export_is_visible_to_import() {
    let iso = Iso::new();
    iso.define_module("time", &["deltaTime"]);
    iso.set_export("time", "deltaTime", V8Value::Number(0.25));

    let (ok, out) = iso.eval(
        "import { deltaTime } from 'time';\n\
         if (deltaTime !== 0.25) throw new Error('deltaTime = ' + deltaTime);\n\
         export const v = 1;\n",
        true,
    );
    assert!(ok, "{out}");
}

#[test]
fn export_can_be_written_after_evaluation() {
    let iso = Iso::new();
    iso.define_module("time", &["deltaTime"]);

    let (ok, out) = iso.eval("import 'time';\nexport const v = 1;\n", true);
    assert!(ok, "évaluation initiale: {out}");

    iso.set_export("time", "deltaTime", V8Value::Number(0.75));

    let (ok, out) = iso.eval(
        "import { deltaTime } from 'time';\n\
         if (deltaTime !== 0.75) throw new Error('deltaTime = ' + deltaTime);\n\
         export const v = 1;\n",
        true,
    );
    assert!(ok, "{out}");
}
