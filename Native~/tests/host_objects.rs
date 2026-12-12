//! Objets hôtes et promesses, sans Unity : un module synthétique est injecté avec
//! une valeur, un accesseur et une méthode, puis on vérifie ce que voit le script.
use std::collections::HashMap;
use std::time::{Duration, Instant};
use v8::codec::{encode_value, V8Value};
use v8::*;

type Responder = Box<dyn FnMut() -> V8Value>;

struct Iso(u64);

impl Iso {
    fn new() -> Iso {
        let n = b"host";
        let id =
            unsafe { v8_isolate_create(16 * 1024 * 1024, 5000, 0, n.as_ptr(), n.len() as u32) };
        assert!(id > 0, "isolate create failed");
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
        assert_eq!(r, 1, "define_module({module}) failed");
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
        assert_eq!(r, 1, "set_export({module}.{name}) failed");
    }

    fn resolve(&self, promise_id: u64, value: V8Value) {
        let blob = encode_value(&value).unwrap();
        let r =
            unsafe { v8_isolate_resolve(self.0, promise_id, 1, blob.as_ptr(), blob.len() as u32) };
        assert_eq!(r, 1, "resolve({promise_id}) failed");
    }

    /// Évalue un module et sert les appels hôtes tant qu'ils arrivent.
    fn eval(&self, src: &str, responders: &mut HashMap<u64, Responder>) -> (bool, String) {
        let t = unsafe {
            v8_isolate_eval(
                self.0,
                src.as_ptr(),
                src.len() as u32,
                std::ptr::null(),
                0,
                1,
                -1,
            )
        };
        assert!(t > 0, "eval rejected");

        let end = Instant::now() + Duration::from_secs(20);
        let mut buf = vec![0u8; 64 * 1024];

        while Instant::now() < end {
            let mut call_id = 0u64;
            let mut len = 0u32;
            let served = unsafe {
                v8_isolate_poll_host(
                    self.0,
                    &mut call_id,
                    buf.as_mut_ptr(),
                    buf.len() as u32,
                    &mut len,
                )
            };
            if served == 1 {
                let answer = match responders.get_mut(&call_id) {
                    Some(responder) => responder(),
                    None => V8Value::Undefined,
                };
                let payload = encode_value(&answer).unwrap();
                unsafe {
                    v8_isolate_host_respond(self.0, call_id, payload.as_ptr(), payload.len() as u32)
                };
                continue;
            }

            let mut h = V8EventHeader::default();
            let r = unsafe { v8_isolate_poll(self.0, &mut h, buf.as_mut_ptr(), buf.len() as u32) };
            if r == 1 && h.kind == 2 && h.ticket == t {
                return (
                    h.ok == 1,
                    String::from_utf8_lossy(&buf[..h.len as usize]).into_owned(),
                );
            }

            std::thread::sleep(Duration::from_millis(1));
        }

        panic!("timeout waiting for result");
    }

    fn dispose(self) {
        unsafe { v8_isolate_dispose(self.0, 5000) };
    }
}

fn host(entries: Vec<(&str, V8Value)>) -> V8Value {
    V8Value::class_object(
        "Host",
        entries
            .into_iter()
            .map(|(k, v)| (k.to_string(), v))
            .collect(),
    )
}

fn method(id: u64) -> V8Value {
    V8Value::class_object(
        "Method",
        vec![("id".to_string(), V8Value::Number(id as f64))],
    )
}

fn property(get: u64, set: u64) -> V8Value {
    V8Value::class_object(
        "Property",
        vec![
            ("get".to_string(), V8Value::Number(get as f64)),
            ("set".to_string(), V8Value::Number(set as f64)),
        ],
    )
}

fn no_responders() -> HashMap<u64, Responder> {
    HashMap::new()
}

/// Une méthode d'objet hôte doit être une fonction JS, une propriété un accesseur, une valeur une valeur.
#[test]
fn host_object_exposes_values_accessors_and_methods() {
    let iso = Iso::new();
    iso.define_module("fake", &["res"]);
    iso.set_export(
        "fake",
        "res",
        host(vec![
            ("code", V8Value::Number(7.0)),
            ("status", property(101, 0)),
            ("ok", method(102)),
        ]),
    );

    let mut answers = no_responders();
    answers.insert(101, Box::new(|| V8Value::Number(200.0)));

    let (ok, out) = iso.eval(
        "import { res } from 'fake';\n\
         globalThis.__r = typeof res.code + '|' + typeof res.ok + '|' + typeof res.status + '|' + res.status + '|' + res.code;\n\
         export const v = 1;\n",
        &mut answers,
    );
    assert!(ok, "{out}");

    let (ok, out) = iso.eval(
        "if (globalThis.__r !== 'number|function|number|200|7') throw new Error('got ' + globalThis.__r);\n\
         export const v = 1;\n",
        &mut no_responders(),
    );
    assert!(ok, "{out}");
    iso.dispose();
}

/// Tous les kinds cohabitent : export nommé valeur, méthode sync, méthode async,
/// et un objet hôte portant valeur, accesseur (get + set) et méthode.
#[test]
fn fake_module_mixes_every_binding_kind() {
    use std::sync::{Arc, Mutex};

    let iso = Iso::new();
    iso.define_module("fake", &["version", "ping", "fetch", "api"]);
    iso.set_export("fake", "version", V8Value::String("1.2.3".to_string()));
    iso.set_export("fake", "ping", method(203));
    iso.set_export("fake", "fetch", method(204));
    iso.set_export(
        "fake",
        "api",
        host(vec![
            ("code", V8Value::Number(7.0)),
            ("counter", property(201, 202)),
            ("ok", method(205)),
        ]),
    );

    let writes = Arc::new(Mutex::new(Vec::new()));
    let seen = writes.clone();

    let mut answers = no_responders();
    answers.insert(201, Box::new(|| V8Value::Number(41.0)));
    answers.insert(
        202,
        Box::new(move || {
            seen.lock().unwrap().push(202u64);
            V8Value::Undefined
        }),
    );
    answers.insert(203, Box::new(|| V8Value::String("pong".to_string())));
    answers.insert(
        204,
        Box::new(|| {
            V8Value::class_object("Promise", vec![("id".to_string(), V8Value::Number(9001.0))])
        }),
    );
    answers.insert(205, Box::new(|| V8Value::Boolean(true)));

    let (ok, out) = iso.eval(
        "import { version, ping, fetch, api } from 'fake';\n\
         const pong    = ping();\n\
         const pending = fetch();\n\
         const first   = api.counter;\n\
         api.counter   = 9;\n\
         const second  = api.counter;\n\
         globalThis.__k = [\n\
             version, first, second, pong,\n\
             typeof pending.then, typeof api.ok, api.ok(),\n\
             Object.getOwnPropertyNames(api).join(','), api.code,\n\
         ].join('|');\n\
         export const v = 1;\n",
        &mut answers,
    );
    assert!(ok, "{out}");

    assert_eq!(
        *writes.lock().unwrap(),
        vec![202u64],
        "le setter doit avoir été appelé une fois"
    );

    let (ok, out) = iso.eval(
        "const want = '1.2.3|41|41|pong|function|function|true|code,counter,ok|7';\n\
         if (globalThis.__k !== want) throw new Error('got ' + globalThis.__k);\n\
         export const v = 1;\n",
        &mut no_responders(),
    );
    assert!(ok, "{out}");
    iso.dispose();
}

/// Le scénario météo : `const res = await get(...)` doit rendre un objet hôte dont `ok` est une fonction.
#[test]
fn awaited_host_object_keeps_its_methods() {
    let iso = Iso::new();
    iso.define_module("http", &["get"]);

    let id = iso.0;
    iso.set_export("http", "get", method(301));

    let mut answers = no_responders();
    answers.insert(
        301,
        Box::new(move || {
            let promise =
                V8Value::class_object("Promise", vec![("id".to_string(), V8Value::Number(77.0))]);
            let response = host(vec![("statusCode", property(302, 0)), ("ok", method(303))]);
            let blob = encode_value(&response).unwrap();
            unsafe { v8_isolate_resolve(id, 77, 1, blob.as_ptr(), blob.len() as u32) };
            promise
        }),
    );
    answers.insert(302, Box::new(|| V8Value::Number(200.0)));
    answers.insert(303, Box::new(|| V8Value::Boolean(true)));

    let (ok, out) = iso.eval(
        "import { get } from 'http';\n\
         const res = await get('https://example.invalid');\n\
         globalThis.__w = typeof res + '|' + typeof res.ok + '|' + typeof res.statusCode + '|' + res.statusCode + '|' + res.ok();\n\
         export const v = 1;\n",
        &mut answers,
    );
    assert!(ok, "{out}");

    let (ok, out) = iso.eval(
        "if (globalThis.__w !== 'object|function|number|200|true') throw new Error('got ' + globalThis.__w);\n\
         export const v = 1;\n",
        &mut no_responders(),
    );
    assert!(ok, "{out}");
    iso.dispose();
}

/// La surface complète du convertisseur `Request` du module http, accesseurs imbriqués compris.
#[test]
fn converter_shaped_host_object_exposes_the_whole_surface() {
    let iso = Iso::new();
    let id = iso.0;

    iso.define_module("http2", &["get"]);
    iso.set_export("http2", "get", method(401));

    let mut answers = no_responders();
    answers.insert(
        401,
        Box::new(move || {
            let response = host(vec![
                ("statusCode", V8Value::Number(200.0)),
                ("statusText", V8Value::String("OK".to_string())),
                (
                    "headers",
                    host(vec![(
                        "content-type",
                        V8Value::String("application/json".to_string()),
                    )]),
                ),
                ("body", property(402, 0)),
                ("certificate", V8Value::Undefined),
                ("ok", method(404)),
            ]);
            let blob = encode_value(&response).unwrap();
            unsafe { v8_isolate_resolve(id, 88, 1, blob.as_ptr(), blob.len() as u32) };
            V8Value::class_object("Promise", vec![("id".to_string(), V8Value::Number(88.0))])
        }),
    );
    answers.insert(402, Box::new(|| host(vec![("json", method(403))])));
    answers.insert(
        403,
        Box::new(move || {
            let payload = host(vec![("city", V8Value::String("Paris".to_string()))]);
            let blob = encode_value(&payload).unwrap();
            unsafe { v8_isolate_resolve(id, 89, 1, blob.as_ptr(), blob.len() as u32) };
            V8Value::class_object("Promise", vec![("id".to_string(), V8Value::Number(89.0))])
        }),
    );
    answers.insert(404, Box::new(|| V8Value::Boolean(true)));

    let (ok, out) = iso.eval(
        "import { get } from 'http2';\n\
         const res  = await get('https://example.invalid');\n\
         const body = await res.body.json();\n\
         globalThis.__c = [\n\
             res.statusCode, res.statusText, res.headers['content-type'],\n\
             res.ok(), body.city, typeof res.certificate,\n\
         ].join('|');\n\
         export const v = 1;\n",
        &mut answers,
    );
    assert!(ok, "{out}");

    let (ok, out) = iso.eval(
        "if (globalThis.__c !== '200|OK|application/json|true|Paris|undefined') throw new Error('got ' + globalThis.__c);\n\
         export const v = 1;\n",
        &mut no_responders(),
    );
    assert!(ok, "{out}");
    iso.dispose();
}

/// Un `Callback` exporté doit être une fonction appelable qui atteint l'hôte.
#[test]
fn callback_export_is_a_callable_function() {
    let iso = Iso::new();
    iso.define_module("events", &["cb"]);

    let mut answers = no_responders();
    answers.insert(451, Box::new(|| V8Value::Number(7.0)));

    iso.set_export(
        "events",
        "cb",
        V8Value::class_object("Callback", vec![("id".to_string(), V8Value::Number(451.0))]),
    );

    let (ok, out) = iso.eval(
        "import { cb } from 'events';\n\
         globalThis.__f = [typeof cb, cb(), cb(1, 2), typeof cb.call].join('|');\n\
         export const v = 1;\n",
        &mut answers,
    );
    assert!(ok, "{out}");

    let (ok, out) = iso.eval(
        "if (globalThis.__f !== 'function|7|7|function') throw new Error('got ' + globalThis.__f);\n\
         export const v = 1;\n",
        &mut no_responders(),
    );
    assert!(ok, "{out}");
    iso.dispose();
}
