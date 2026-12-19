//! Nox V8 : isolates V8 auto-gérés, un thread dédié chacun, exposés en C ABI pour Unity (P/Invoke).
//!
//! Principe : aucune fonction d'ici ne bloque sur le JS. Unity envoie des commandes (`eval`, `call`,
//! `add_module`...) qui renvoient immédiatement un *ticket*, puis relève les événements (logs,
//! résultats, changements d'état) avec `v8_isolate_poll` depuis son thread principal.

mod adapt;
pub mod codec;
mod isolate;
mod js;
pub mod shared;

pub use shared::*;
use std::collections::HashMap;
use std::panic::{catch_unwind, AssertUnwindSafe};
use std::sync::atomic::{AtomicU64, Ordering};
use std::sync::{Arc, Mutex, OnceLock};
use std::time::Duration;

static NEXT_ID: AtomicU64 = AtomicU64::new(1);
static REGISTRY: OnceLock<Registry> = OnceLock::new();

fn registry() -> &'static Registry {
    REGISTRY.get_or_init(|| Mutex::new(HashMap::new()))
}

fn get(id: u64) -> Option<Arc<Shared>> {
    lock(registry()).get(&id).cloned()
}

fn guard<T>(default: T, f: impl FnOnce() -> T) -> T {
    catch_unwind(AssertUnwindSafe(f)).unwrap_or(default)
}

unsafe fn str_arg(ptr: *const u8, len: u32) -> String {
    if ptr.is_null() || len == 0 {
        return String::new();
    }
    String::from_utf8_lossy(std::slice::from_raw_parts(ptr, len as usize)).into_owned()
}

/// Lit un buffer d'octets brut (transport binaire, sans passer par UTF-8).
unsafe fn bytes_arg(ptr: *const u8, len: u32) -> Vec<u8> {
    if ptr.is_null() || len == 0 {
        return Vec::new();
    }
    std::slice::from_raw_parts(ptr, len as usize).to_vec()
}

fn timeout_arg(shared: &Shared, ms: i32) -> Option<Duration> {
    match ms {
        m if m < 0 => shared.default_timeout,
        0 => None,
        m => Some(Duration::from_millis(m as u64)),
    }
}

/// Lit une liste de noms (tableau de chaînes encodé par le codec binaire).
unsafe fn binding_names(ptr: *const u8, len: u32) -> Vec<String> {
    let bytes = bytes_arg(ptr, len);
    if bytes.is_empty() {
        return Vec::new();
    }
    match crate::codec::decode_value(&bytes) {
        Ok(crate::adapt::V8Value::Array(items)) => items
            .iter()
            .filter_map(|v| v.as_string().map(|s| s.to_string()))
            .collect(),
        _ => Vec::new(),
    }
}

/// Lit `[u32 nameLen][name][u64 hostId]` répété (méthodes d'un objet typé).
unsafe fn read_methods(ptr: *const u8, len: u32) -> Vec<(String, u64)> {
    let mut out = Vec::new();
    if ptr.is_null() || len == 0 {
        return out;
    }
    let bytes = std::slice::from_raw_parts(ptr, len as usize);
    let mut pos = 0usize;
    while pos + 4 <= bytes.len() {
        let name_len =
            u32::from_le_bytes([bytes[pos], bytes[pos + 1], bytes[pos + 2], bytes[pos + 3]])
                as usize;
        pos += 4;
        if pos + name_len + 8 > bytes.len() {
            break;
        }
        let name = String::from_utf8_lossy(&bytes[pos..pos + name_len]).into_owned();
        pos += name_len;
        let host_id = u64::from_le_bytes([
            bytes[pos],
            bytes[pos + 1],
            bytes[pos + 2],
            bytes[pos + 3],
            bytes[pos + 4],
            bytes[pos + 5],
            bytes[pos + 6],
            bytes[pos + 7],
        ]);
        pos += 8;
        out.push((name, host_id));
    }
    out
}

// ---- global -------------------------------------------------------------------------------------

/// Initialise V8 (idempotent). `flags & 1` force `--jitless`. Renvoie 1 si jitless est actif, 0 sinon.
/// iOS / visionOS : toujours jitless, quel que soit `flags`.
#[no_mangle]
pub extern "C" fn v8_init(flags: u32) -> i32 {
    guard(-1, || {
        isolate::init_v8(flags & isolate::FLAG_FORCE_JITLESS != 0);
        isolate::jitless_active() as i32
    })
}

/// Écrit la version de V8 (UTF-8, sans NUL) ; renvoie la longueur écrite.
#[no_mangle]
pub unsafe extern "C" fn v8_version(buf: *mut u8, cap: u32) -> i32 {
    guard(-1, || {
        let v = rv8::V8::get_version();
        let n = v.len().min(cap as usize);
        if !buf.is_null() {
            std::ptr::copy_nonoverlapping(v.as_ptr(), buf, n);
        }
        n as i32
    })
}

// ---- cycle de vie -------------------------------------------------------------------------------

/// Crée un isolate + son thread. `max_heap_bytes == 0` : défaut V8. `default_timeout_ms == 0` : aucun.
/// Renvoie un handle (> 0) ou 0 en cas d'échec.
#[no_mangle]
pub unsafe extern "C" fn v8_isolate_create(
    max_heap_bytes: u64,
    default_timeout_ms: u32,
    flags: u32,
    name: *const u8,
    name_len: u32,
) -> u64 {
    guard(0, || {
        let id = NEXT_ID.fetch_add(1, Ordering::SeqCst);
        let name = str_arg(name, name_len);
        match isolate::spawn(id, &name, max_heap_bytes, default_timeout_ms, flags) {
            Ok(s) => {
                lock(registry()).insert(id, s);
                id
            }
            Err(_) => 0,
        }
    })
}

/// Libère l'isolate. Non bloquant si `wait_ms == 0`. Renvoie 1 si le thread est terminé, 0 sinon, <0 si handle inconnu.
/// Le handle reste valable jusqu'à ce que l'isolate soit réellement détruit (événements de fin lisibles).
#[no_mangle]
pub extern "C" fn v8_isolate_dispose(id: u64, wait_ms: u32) -> i32 {
    guard(-1, || {
        let Some(s) = get(id) else { return -1 };
        isolate::dispose(&s);
        let mut done = lock(&s.done);
        if !*done && wait_ms > 0 {
            let (g, _) = s
                .done_cv
                .wait_timeout_while(done, Duration::from_millis(wait_ms as u64), |d| !*d)
                .unwrap_or_else(|e| e.into_inner());
            done = g;
        }
        let finished = *done;
        drop(done);
        if finished {
            lock(registry()).remove(&id);
            adapt::clear_instance_cache(id);
        }
        finished as i32
    })
}

/// Retire de la table les isolates finis dont Unity n'a plus besoin (après lecture de leurs derniers événements).
#[no_mangle]
pub extern "C" fn v8_isolate_release(id: u64) -> i32 {
    guard(-1, || {
        let Some(s) = get(id) else { return -1 };
        if *lock(&s.done) {
            lock(registry()).remove(&id);
            adapt::clear_instance_cache(id);
            1
        } else {
            0
        }
    })
}

#[no_mangle]
pub extern "C" fn v8_isolate_state(id: u64) -> i32 {
    guard(-1, || {
        get(id)
            .map(|s| s.state.load(Ordering::SeqCst) as i32)
            .unwrap_or(-1)
    })
}

#[no_mangle]
pub extern "C" fn v8_isolate_pause(id: u64) -> i32 {
    guard(-1, || {
        get(id)
            .map(|s| {
                isolate::pause(&s);
                1
            })
            .unwrap_or(-1)
    })
}

#[no_mangle]
pub extern "C" fn v8_isolate_resume(id: u64) -> i32 {
    guard(-1, || {
        get(id)
            .map(|s| {
                isolate::resume(&s);
                1
            })
            .unwrap_or(-1)
    })
}

/// Interrompt le script en cours (l'isolate reste utilisable).
#[no_mangle]
pub extern "C" fn v8_isolate_terminate(id: u64) -> i32 {
    guard(-1, || {
        get(id)
            .map(|s| {
                // Si le script est en pause dure, on le réveille pour qu'il puisse mourir.
                s.terminate("terminated by host");
                isolate::resume(&s);
                1
            })
            .unwrap_or(-1)
    })
}

// ---- commandes ----------------------------------------------------------------------------------

/// `kind` : 0 = script classique, 1 = module ES. Renvoie un ticket (> 0) ou 0.
#[no_mangle]
pub unsafe extern "C" fn v8_isolate_eval(
    id: u64,
    src: *const u8,
    src_len: u32,
    origin: *const u8,
    origin_len: u32,
    kind: u32,
    timeout_ms: i32,
) -> u64 {
    guard(0, || {
        let Some(s) = get(id) else { return 0 };
        let ticket = s.next_ticket.fetch_add(1, Ordering::SeqCst);
        let mut origin = str_arg(origin, origin_len);
        if origin.is_empty() {
            origin = if kind == 1 {
                format!("module-{ticket}")
            } else {
                format!("eval-{ticket}")
            };
        }
        let timeout = timeout_arg(&s, timeout_ms);
        let ok = s.send(Command::Eval {
            ticket,
            source: str_arg(src, src_len),
            origin,
            module: kind == 1,
            timeout,
        });
        if ok {
            ticket
        } else {
            0
        }
    })
}

/// `target` : `"fn"`, `"a.b.fn"` ou `"module::export"` ; `args` : arguments encodés par le
/// codec binaire (`V8Value::Array` = liste d'arguments). Renvoie un ticket (> 0) ou 0.
#[no_mangle]
pub unsafe extern "C" fn v8_isolate_call(
    id: u64,
    target: *const u8,
    target_len: u32,
    args: *const u8,
    args_len: u32,
    timeout_ms: i32,
) -> u64 {
    guard(0, || {
        let Some(s) = get(id) else { return 0 };
        let ticket = s.next_ticket.fetch_add(1, Ordering::SeqCst);
        let timeout = timeout_arg(&s, timeout_ms);
        let ok = s.send(Command::Call {
            ticket,
            target: str_arg(target, target_len),
            args: bytes_arg(args, args_len),
            timeout,
        });
        if ok {
            ticket
        } else {
            0
        }
    })
}

#[no_mangle]
pub unsafe extern "C" fn v8_isolate_add_module(
    id: u64,
    name: *const u8,
    name_len: u32,
    src: *const u8,
    src_len: u32,
) -> i32 {
    guard(-1, || match get(id) {
        Some(s) => s.send(Command::AddModule {
            name: str_arg(name, name_len),
            source: str_arg(src, src_len),
        }) as i32,
        None => -1,
    })
}

/// Ajoute une classe JS (constructeur `ctor_id` + statiques) sur `globalThis`.
#[no_mangle]
pub unsafe extern "C" fn v8_isolate_add_class(
    id: u64,
    name: *const u8,
    name_len: u32,
    ctor_id: u64,
    statics: *const u8,
    statics_len: u32,
) -> i32 {
    guard(-1, || match get(id) {
        Some(s) => s.send(Command::AddClass {
            name: str_arg(name, name_len),
            ctor_id,
            statics: read_methods(statics, statics_len),
        }) as i32,
        None => -1,
    })
}

/// Déclare un module synthétique (noms des exports = tableau de chaînes du codec).
#[no_mangle]
pub unsafe extern "C" fn v8_isolate_define_module(
    id: u64,
    name: *const u8,
    name_len: u32,
    names: *const u8,
    names_len: u32,
) -> i32 {
    guard(-1, || match get(id) {
        Some(s) => s.send(Command::DefineModule {
            name: str_arg(name, name_len),
            names: binding_names(names, names_len),
        }) as i32,
        None => -1,
    })
}

/// Met à jour un export d'un module synthétique (`value` = codec binaire).
#[no_mangle]
pub unsafe extern "C" fn v8_isolate_set_export(
    id: u64,
    module: *const u8,
    module_len: u32,
    name: *const u8,
    name_len: u32,
    value: *const u8,
    value_len: u32,
) -> i32 {
    guard(-1, || match get(id) {
        Some(s) => s.send(Command::SetExport {
            module: str_arg(module, module_len),
            name: str_arg(name, name_len),
            value: bytes_arg(value, value_len),
        }) as i32,
        None => -1,
    })
}

/// Lit un export d'un module synthétique. Renvoie un ticket (> 0) ou 0.
#[no_mangle]
pub unsafe extern "C" fn v8_isolate_get_export(
    id: u64,
    module: *const u8,
    module_len: u32,
    name: *const u8,
    name_len: u32,
    timeout_ms: i32,
) -> u64 {
    guard(0, || {
        let Some(s) = get(id) else { return 0 };
        let ticket = s.next_ticket.fetch_add(1, Ordering::SeqCst);
        let timeout = timeout_arg(&s, timeout_ms);
        let ok = s.send(Command::GetExport {
            ticket,
            module: str_arg(module, module_len),
            name: str_arg(name, name_len),
            timeout,
        });
        if ok {
            ticket
        } else {
            0
        }
    })
}

/// Retire une classe JS de `globalThis`.
#[no_mangle]
pub unsafe extern "C" fn v8_isolate_remove_class(id: u64, name: *const u8, name_len: u32) -> i32 {
    guard(-1, || match get(id) {
        Some(s) => s.send(Command::RemoveClass {
            name: str_arg(name, name_len),
        }) as i32,
        None => -1,
    })
}

/// Appelle une fonction JS retenue par un handle. Renvoie un ticket (> 0) ou 0.
#[no_mangle]
pub unsafe extern "C" fn v8_isolate_call_handle(
    id: u64,
    handle: u64,
    args: *const u8,
    args_len: u32,
    timeout_ms: i32,
) -> u64 {
    guard(0, || {
        let Some(s) = get(id) else { return 0 };
        let ticket = s.next_ticket.fetch_add(1, Ordering::SeqCst);
        let timeout = timeout_arg(&s, timeout_ms);
        let ok = s.send(Command::CallHandle {
            ticket,
            handle,
            args: bytes_arg(args, args_len),
            timeout,
        });
        if ok {
            ticket
        } else {
            0
        }
    })
}

/// `obj[name] = value` sur l'objet JS `handle` (`0` = `globalThis`). `value` = codec binaire.
#[no_mangle]
pub unsafe extern "C" fn v8_isolate_set_property(
    id: u64,
    handle: u64,
    name: *const u8,
    name_len: u32,
    value: *const u8,
    value_len: u32,
) -> i32 {
    guard(-1, || match get(id) {
        Some(s) => s.send(Command::SetProperty {
            handle,
            name: str_arg(name, name_len),
            value: bytes_arg(value, value_len),
        }) as i32,
        None => -1,
    })
}

/// Lit `obj[name]` sur l'objet JS `handle` (`0` = `globalThis`). Renvoie un ticket (> 0) ou 0.
#[no_mangle]
pub unsafe extern "C" fn v8_isolate_get_property(
    id: u64,
    handle: u64,
    name: *const u8,
    name_len: u32,
    timeout_ms: i32,
) -> u64 {
    guard(0, || {
        let Some(s) = get(id) else { return 0 };
        let ticket = s.next_ticket.fetch_add(1, Ordering::SeqCst);
        let timeout = timeout_arg(&s, timeout_ms);
        let ok = s.send(Command::GetProperty {
            ticket,
            handle,
            name: str_arg(name, name_len),
            timeout,
        });
        if ok {
            ticket
        } else {
            0
        }
    })
}

/// Résout (`ok != 0`) ou rejette une Promise JS créée pour une Task/UniTask C#.
/// `value` = valeur encodée par le codec binaire. Renvoie 1 si la commande est envoyée, 0 sinon, -1 si handle inconnu.
#[no_mangle]
pub unsafe extern "C" fn v8_isolate_resolve(
    id: u64,
    promise_id: u64,
    ok: u32,
    value: *const u8,
    value_len: u32,
) -> i32 {
    guard(-1, || match get(id) {
        Some(s) => s.send(Command::ResolvePromise {
            promise_id,
            ok: ok != 0,
            payload: bytes_arg(value, value_len),
        }) as i32,
        None => -1,
    })
}

// ---- événements ---------------------------------------------------------------------------------

#[repr(C)]
#[derive(Default, Clone, Copy)]
pub struct V8EventHeader {
    pub kind: u32,
    pub level: u32,
    pub ticket: u64,
    pub time_ms: u64,
    pub ok: i32,
    pub len: u32,
    pub err: u32,
    pub code: i64,
}

/// Dépile un événement. 0 = file vide, 1 = événement copié, -2 = buffer trop petit (`header.len` = taille requise,
/// l'événement reste en file), -1 = handle inconnu.
#[no_mangle]
pub unsafe extern "C" fn v8_isolate_poll(
    id: u64,
    header: *mut V8EventHeader,
    buf: *mut u8,
    cap: u32,
) -> i32 {
    guard(-1, || {
        let Some(s) = get(id) else { return -1 };
        let mut q = lock(&s.events);
        let Some(ev) = q.front() else { return 0 };
        let n = ev.payload.len();
        if n > cap as usize {
            (*header).len = n as u32;
            return -2;
        }
        let ev = q.pop_front().unwrap();
        *header = V8EventHeader {
            kind: ev.kind,
            level: ev.level,
            ticket: ev.ticket,
            time_ms: ev.time_ms,
            ok: ev.ok,
            len: n as u32,
            err: ev.err,
            code: ev.code,
        };
        if n > 0 && !buf.is_null() {
            std::ptr::copy_nonoverlapping(ev.payload.as_ptr(), buf, n);
        }
        1
    })
}

/// Prend l'appel d'hôte en attente le plus ancien (côté C# : `v8_isolate_poll_host`).
/// Écrit l'id dans `out_id` et le payload binaire (codec) dans `out_buf`.
/// Renvoie 1 si un appel a été pris, 0 si aucun, -2 si le buffer est trop petit, -1 si handle inconnu.
#[no_mangle]
pub unsafe extern "C" fn v8_isolate_poll_host(
    id: u64,
    out_id: *mut u64,
    out_buf: *mut u8,
    out_cap: u32,
    out_len: *mut u32,
) -> i32 {
    guard(-1, || {
        let Some(_s) = get(id) else { return -1 };
        let Some((call_id, payload)) = adapt::take_pending_host_call(id) else {
            return 0;
        };
        if payload.len() > out_cap as usize {
            if !out_len.is_null() {
                *out_len = payload.len() as u32;
            }
            return -2;
        }
        if !out_id.is_null() {
            *out_id = call_id;
        }
        if !out_buf.is_null() && !payload.is_empty() {
            std::ptr::copy_nonoverlapping(payload.as_ptr(), out_buf, payload.len());
        }
        if !out_len.is_null() {
            *out_len = payload.len() as u32;
        }
        1
    })
}

/// Répond à un appel d'hôte en attente (côté C# : `v8_isolate_host_respond`).
/// `result` est un payload binaire (codec). Renvoie 1 si la réponse est déposée, 0 sinon, -1 si handle inconnu.
#[no_mangle]
pub unsafe extern "C" fn v8_isolate_host_respond(
    id: u64,
    call_id: u64,
    result: *const u8,
    result_len: u32,
) -> i32 {
    guard(-1, || {
        let Some(_s) = get(id) else { return -1 };
        let bytes = bytes_arg(result, result_len);
        if adapt::host_respond(call_id, &bytes) {
            1
        } else {
            0
        }
    })
}

/// Alloue un nouvel ID d'appel d'hôte (côté C# : `v8_isolate_host_call_id`).
#[no_mangle]
pub extern "C" fn v8_isolate_host_call_id() -> u64 {
    adapt::next_host_call_id()
}

// ---- profil -------------------------------------------------------------------------------------

#[repr(C)]
#[derive(Default, Clone, Copy, Debug)]
pub struct V8Profile {
    pub state: u32,
    pub jitless: u32,
    pub uptime_ms: u64,
    /// Temps CPU cumulé du thread de l'isolate (nanosecondes).
    pub cpu_time_ns: u64,
    /// Part d'un cœur utilisée sur la dernière fenêtre (~500 ms), en % (100.0 = un cœur plein).
    pub cpu_usage: f64,
    pub heap_used: u64,
    pub heap_total: u64,
    pub heap_limit: u64,
    pub heap_physical: u64,
    pub external_memory: u64,
    pub malloced_memory: u64,
    pub peak_malloced_memory: u64,
    pub native_contexts: u64,
    pub evals_total: u64,
    pub evals_failed: u64,
    pub timeouts: u64,
    pub last_eval_ns: u64,
    pub last_eval_cpu_ns: u64,
    pub pending_commands: u64,
}

#[no_mangle]
pub unsafe extern "C" fn v8_isolate_profile(id: u64, out: *mut V8Profile) -> i32 {
    guard(-1, || {
        let Some(s) = get(id) else { return -1 };
        if out.is_null() {
            return -1;
        }
        let st = &s.stats;
        let r = |a: &AtomicU64| a.load(Ordering::Relaxed);
        *out = V8Profile {
            state: s.state.load(Ordering::SeqCst),
            jitless: s.jitless as u32,
            uptime_ms: s.created.elapsed().as_millis() as u64,
            cpu_time_ns: r(&st.cpu_time_ns),
            cpu_usage: r(&st.cpu_usage_x100) as f64 / 100.0,
            heap_used: r(&st.heap_used),
            heap_total: r(&st.heap_total),
            heap_limit: r(&st.heap_limit),
            heap_physical: r(&st.heap_physical),
            external_memory: r(&st.external),
            malloced_memory: r(&st.malloced),
            peak_malloced_memory: r(&st.peak_malloced),
            native_contexts: r(&st.contexts),
            evals_total: r(&st.evals_total),
            evals_failed: r(&st.evals_failed),
            timeouts: r(&st.timeouts),
            last_eval_ns: r(&st.last_eval_ns),
            last_eval_cpu_ns: r(&st.last_eval_cpu_ns),
            pending_commands: s.pending_commands.load(Ordering::SeqCst),
        };
        1
    })
}

/// Demande un échantillon immédiat (utile si le thread est occupé par un long script).
#[no_mangle]
pub extern "C" fn v8_isolate_sample(id: u64) -> i32 {
    guard(-1, || {
        get(id)
            .map(|s| isolate::request_interrupt(&s) as i32)
            .unwrap_or(-1)
    })
}
