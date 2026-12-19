//! Adaptateur JS↔.NET pour V8, calqué sur `JintTypeAdapter`.
//!
//! Expose les mêmes briques que Jint (`V8Value`, `PropertyDescriptor`,
//! `GetSetPropertyDescriptor`, `ClrFunction`) mais construit des objets V8 natifs au lieu
//! d'objets Jint. Les valeurs échangées avec l'hôte passent par un codec binaire (`codec.rs`),
//! jamais du JSON. Les callbacks (méthodes, getters, setters) renvoient vers C# par le pont
//! hôte synchrone (`HostCall`).

use crate::codec;
use std::collections::HashMap;
use std::sync::atomic::Ordering;
use std::sync::Arc;
use std::time::Duration;

pub use crate::codec::V8Value;

// ================================================================================================
// Descripteurs de propriété (miroir de Jint)
// ================================================================================================

/// Décrit une propriété exposée sur un objet JS, comme `Jint.Runtime.Descriptors.PropertyDescriptor`.
#[derive(Clone, Debug)]
pub struct PropertyDescriptor {
    pub value: Option<V8Value>,
    pub getter: Option<ClrFunction>,
    pub setter: Option<ClrFunction>,
    pub writable: bool,
    pub enumerable: bool,
    pub configurable: bool,
}

impl PropertyDescriptor {
    pub fn data(value: V8Value) -> Self {
        Self {
            value: Some(value),
            getter: None,
            setter: None,
            writable: true,
            enumerable: true,
            configurable: true,
        }
    }
    pub fn readonly(value: V8Value) -> Self {
        Self {
            value: Some(value),
            getter: None,
            setter: None,
            writable: false,
            enumerable: true,
            configurable: false,
        }
    }
    pub fn accessor(getter: ClrFunction, setter: Option<ClrFunction>) -> Self {
        Self {
            value: None,
            getter: Some(getter),
            setter,
            writable: false,
            enumerable: true,
            configurable: true,
        }
    }
}

/// Alias utilisé par le portage Jint (`GetSetPropertyDescriptor`).
pub type GetSetPropertyDescriptor = PropertyDescriptor;

/// Retient une fonction JS dans le registre du thread et renvoie son handle.
pub fn store_function(scope: &mut rv8::PinScope, f: rv8::Local<rv8::Function>) -> u64 {
    let g = rv8::Global::new(scope, f);
    crate::js::TL.with(|t| {
        let mut b = t.borrow_mut();
        let Some(c) = b.as_mut() else {
            return 0;
        };
        let id = c.next_function;
        c.next_function += 1;
        c.functions.insert(id, g);
        id
    })
}

/// Relit une fonction JS à partir de son handle.
pub fn load_function<'s>(
    scope: &mut rv8::PinScope<'s, '_>,
    id: u64,
) -> Option<rv8::Local<'s, rv8::Function>> {
    crate::js::TL.with(|t| {
        t.borrow()
            .as_ref()
            .and_then(|c| c.functions.get(&id))
            .map(|g| rv8::Local::new(scope, g))
    })
}

// ================================================================================================
// ClrFunction : fonction JS qui rappelle l'hôte (miroir de Jint ClrFunction)
// ================================================================================================

/// Fonction exposée à JS. Quand le script l'appelle, ses arguments sont encodés (codec
/// binaire) et envoyés à C# via le pont hôte; la réponse est décodée et renvoyée à JS.
#[derive(Clone, Copy, Debug)]
pub struct ClrFunction {
    /// ID de callback enregistré côté hôte.
    pub host_callback: u64,
}

impl ClrFunction {
    pub fn new(host_callback: u64) -> Self {
        Self { host_callback }
    }
}

// ================================================================================================
// Conversions Local<Value> ↔ V8Value (sans JSON)
// ================================================================================================

/// Construit un `rv8::Local<rv8::Value>` dans la portée courante.
pub fn to_local<'s>(
    scope: &mut rv8::PinScope<'s, '_>,
    value: &V8Value,
) -> rv8::Local<'s, rv8::Value> {
    use rv8::*;
    match value {
        V8Value::Undefined => undefined(scope).into(),
        V8Value::Null => null(scope).into(),
        V8Value::Boolean(b) => Boolean::new(scope, *b).into(),
        V8Value::Number(n) => Number::new(scope, *n).into(),
        V8Value::String(s) => String::new(scope, s)
            .unwrap_or_else(|| String::empty(scope))
            .into(),
        V8Value::Function(id) => load_function(scope, *id)
            .map(|f| f.into())
            .unwrap_or_else(|| undefined(scope).into()),
        V8Value::Array(items) => {
            let arr = Array::new(scope, items.len() as i32);
            for (i, item) in items.iter().enumerate() {
                let v = to_local(scope, item);
                arr.set_index(scope, i as u32, v);
            }
            arr.into()
        }
        V8Value::Object { class, entries } => match class.as_str() {
            crate::codec::CLASS_DATE => {
                let ms = entries
                    .iter()
                    .find(|(k, _)| k == "time")
                    .and_then(|(_, v)| v.as_f64())
                    .unwrap_or(0.0);
                Date::new(scope, ms)
                    .map(|d| d.into())
                    .unwrap_or_else(|| undefined(scope).into())
            }
            crate::codec::CLASS_ERROR => {
                let field = |key: &str| {
                    entries
                        .iter()
                        .find(|(k, _)| k == key)
                        .and_then(|(_, v)| v.as_string())
                };
                let name = field("name").unwrap_or("Error");
                let message = field("message").unwrap_or("");
                let stack = field("stack");
                let msg = String::new(scope, message).unwrap_or_else(|| String::empty(scope));
                let err = Exception::error(scope, msg);
                if let Some(obj) = err.to_object(scope) {
                    if let Some(key) = String::new(scope, "name") {
                        if let Some(val) = String::new(scope, name) {
                            obj.set(scope, key.into(), val.into());
                        }
                    }
                    if let Some(stack_text) = stack {
                        if let Some(key) = String::new(scope, "stack") {
                            if let Some(val) = String::new(scope, stack_text) {
                                obj.set(scope, key.into(), val.into());
                            }
                        }
                    }
                }
                err.into()
            }
            crate::codec::CLASS_PROMISE => {
                let id = entries
                    .iter()
                    .find(|(k, _)| k == "id")
                    .and_then(|(_, v)| v.as_f64())
                    .unwrap_or(0.0) as u64;
                crate::js::create_promise(scope, id).unwrap_or_else(|| undefined(scope).into())
            }
            crate::codec::CLASS_CALLBACK => {
                let id = entries
                    .iter()
                    .find(|(k, _)| k == "id")
                    .and_then(|(_, v)| v.as_f64())
                    .unwrap_or(0.0) as u64;
                host_function(scope, id)
                    .map(|f| f.into())
                    .unwrap_or_else(|| undefined(scope).into())
            }
            crate::codec::CLASS_METHOD => {
                let id = entries
                    .iter()
                    .find(|(k, _)| k == "id")
                    .and_then(|(_, v)| v.as_f64())
                    .unwrap_or(0.0) as u64;
                host_function(scope, id)
                    .map(|f| f.into())
                    .unwrap_or_else(|| undefined(scope).into())
            }
            crate::codec::CLASS_HOST => {
                let obj = Object::new(scope);
                let mut proxy_id: u64 = 0;
                for (k, v) in entries {
                    if k == crate::codec::HOST_METHODS_KEY {
                        if let V8Value::Array(methods) = v {
                            for m in methods {
                                if let V8Value::Array(pair) = m {
                                    if pair.len() == 2 {
                                        let name = pair[0].as_string().unwrap_or("");
                                        let id = pair[1].as_f64().unwrap_or(0.0) as u64;
                                        define_method(scope, obj, name, ClrFunction::new(id));
                                    }
                                }
                            }
                        }
                        continue;
                    }
                    if k == crate::codec::HOST_PROXY_KEY {
                        proxy_id = v.as_f64().unwrap_or(0.0) as u64;
                        continue;
                    }
                    if let V8Value::Object {
                        class,
                        entries: desc,
                    } = &v
                    {
                        if class == crate::codec::CLASS_PROPERTY {
                            let id = |key: &str| {
                                desc.iter()
                                    .find(|(k, _)| k == key)
                                    .and_then(|(_, v)| v.as_f64())
                                    .unwrap_or(0.0) as u64
                            };
                            define_host_accessor(scope, obj, &k, id("get"), id("set"));
                            continue;
                        }
                    }
                    if let Some(key) = String::new(scope, k) {
                        let val = to_local(scope, v);
                        obj.set(scope, key.into(), val);
                    }
                }
                if proxy_id != 0 {
                    if let Some(proxy) = live_proxy(scope, obj, proxy_id) {
                        return proxy.into();
                    }
                }
                obj.into()
            }
            _ => {
                let obj = Object::new(scope);
                for (k, v) in entries {
                    if let Some(key) = String::new(scope, k) {
                        let val = to_local(scope, v);
                        obj.set(scope, key.into(), val);
                    }
                }
                obj.into()
            }
        },
        V8Value::BigInt(text) => {
            let s = String::new(scope, text).unwrap_or_else(|| String::empty(scope));
            let v: Local<Value> = s.into();
            v.to_big_int(scope)
                .map(|b| b.into())
                .unwrap_or_else(|| undefined(scope).into())
        }
        V8Value::Symbol(description) => {
            let desc = String::new(scope, description);
            Symbol::new(scope, desc).into()
        }
    }
}

/// Convertit un `rv8::Local<rv8::Value>` en `V8Value` (parcours récursif, sans JSON).
pub fn from_local(scope: &mut rv8::PinScope, value: rv8::Local<rv8::Value>) -> V8Value {
    use rv8::*;
    if value.is_undefined() {
        return V8Value::Undefined;
    }
    if value.is_null() {
        return V8Value::Null;
    }
    if value.is_boolean() {
        return V8Value::Boolean(value.boolean_value(scope));
    }
    if value.is_number() {
        return V8Value::Number(value.number_value(scope).unwrap_or(0.0));
    }
    if value.is_string() {
        return V8Value::String(value.to_rust_string_lossy(scope));
    }
    if value.is_date() {
        if let Ok(date) = Local::<Date>::try_from(value) {
            return V8Value::date(date.value_of());
        }
    }
    if value.is_big_int() {
        return V8Value::BigInt(value.to_rust_string_lossy(scope));
    }
    if value.is_symbol() {
        if let Ok(symbol) = Local::<Symbol>::try_from(value) {
            let description = symbol.description(scope);
            let text = if description.is_undefined() {
                std::string::String::new()
            } else {
                description.to_rust_string_lossy(scope)
            };
            return V8Value::Symbol(text);
        }
    }
    if value.is_function() {
        if let Ok(f) = Local::<Function>::try_from(value) {
            return V8Value::Function(store_function(scope, f));
        }
    }
    if value.is_native_error() {
        if let Some(obj) = value.to_object(scope) {
            let mut name = std::string::String::from("Error");
            let mut message = std::string::String::new();
            let mut stack: Option<std::string::String> = None;
            if let Some(key) = String::new(scope, "name") {
                if let Some(v) = obj.get(scope, key.into()) {
                    if v.is_string() {
                        name = v.to_rust_string_lossy(scope);
                    }
                }
            }
            if let Some(key) = String::new(scope, "message") {
                if let Some(v) = obj.get(scope, key.into()) {
                    if v.is_string() {
                        message = v.to_rust_string_lossy(scope);
                    }
                }
            }
            if let Some(key) = String::new(scope, "stack") {
                if let Some(v) = obj.get(scope, key.into()) {
                    if v.is_string() {
                        stack = Some(v.to_rust_string_lossy(scope));
                    }
                }
            }
            return V8Value::error(name, message, stack);
        }
    }
    if value.is_array() {
        if let Ok(arr) = Local::<Array>::try_from(value) {
            let len = arr.length();
            let mut items = Vec::with_capacity(len as usize);
            for i in 0..len {
                match arr.get_index(scope, i) {
                    Some(item) => items.push(from_local(scope, item)),
                    None => items.push(V8Value::Undefined),
                }
            }
            return V8Value::Array(items);
        }
    }
    if value.is_object() {
        if let Some(obj) = value.to_object(scope) {
            let mut entries = Vec::new();
            if let Some(names) = obj.get_property_names(scope, GetPropertyNamesArgs::default()) {
                let count = names.length();
                for i in 0..count {
                    if let Some(key) = names.get_index(scope, i) {
                        let name = key.to_rust_string_lossy(scope);
                        if let Some(prop) = obj.get(scope, key) {
                            entries.push((name, from_local(scope, prop)));
                        }
                    }
                }
            }
            return V8Value::new_object(entries);
        }
    }
    V8Value::Undefined
}

/// Convertit les arguments d'un callback V8 en `V8Value::Array`.
fn from_callback_args(scope: &mut rv8::PinScope, args: &rv8::FunctionCallbackArguments) -> V8Value {
    let mut items = Vec::with_capacity(args.length() as usize);
    for i in 0..args.length() {
        items.push(from_local(scope, args.get(i)));
    }
    V8Value::Array(items)
}

// ================================================================================================
// Pont hôte : appels synchrones JS→C# (transport binaire)
// ================================================================================================

struct HostCall {
    owner: u64,
    args: std::sync::Mutex<Vec<u8>>,
    request_cv: std::sync::Condvar,
    response_cv: std::sync::Condvar,
    response: std::sync::Mutex<Option<Vec<u8>>>,
    done: std::sync::atomic::AtomicBool,
    ready: std::sync::atomic::AtomicBool,
}

static HOST_CALLS: once_cell::sync::Lazy<std::sync::Mutex<HashMap<u64, Arc<HostCall>>>> =
    once_cell::sync::Lazy::new(|| std::sync::Mutex::new(HashMap::new()));

static READY_HOST_CALLS: once_cell::sync::Lazy<std::sync::Mutex<HashMap<u64, std::collections::VecDeque<u64>>>> =
    once_cell::sync::Lazy::new(|| std::sync::Mutex::new(HashMap::new()));

static NEXT_HOST_CALL_ID: std::sync::atomic::AtomicU64 = std::sync::atomic::AtomicU64::new(1);

/// Alloue un nouvel ID de callback hôte.
pub fn next_host_call_id() -> u64 {
    NEXT_HOST_CALL_ID.fetch_add(1, Ordering::SeqCst)
}

/// Construit un `Proxy` JS dont les traps `get`/`set` renvoient tout accès de propriété à l'hôte.
///
/// Un seul id hôte suffit : le payload est `[clé]` en lecture et `[clé, valeur]` en écriture.
fn live_proxy<'s>(
    scope: &mut rv8::PinScope<'s, '_>,
    target: rv8::Local<'s, rv8::Object>,
    host_id: u64,
) -> Option<rv8::Local<'s, rv8::Value>> {
    use rv8::*;

    register_host_call(host_id);

    let id = Number::new(scope, host_id as f64);
    let get = Function::builder(
        |scope: &mut PinScope, args: FunctionCallbackArguments, mut rv: ReturnValue<Value>| {
            let host = args.data().number_value(scope).unwrap_or(0.0) as u64;
            let key = args.get(1).to_rust_string_lossy(scope);
            let request = crate::codec::encode_value(&V8Value::Array(vec![V8Value::String(key)]))
                .unwrap_or_default();
            let response = wait_for_host(host, &request);
            let value = crate::codec::decode_value(&response).unwrap_or(V8Value::Undefined);
            let local = to_local(scope, &value);
            rv.set(local);
        },
    )
    .data(id.into())
    .build(scope)?;

    let set = Function::builder(
        |scope: &mut PinScope, args: FunctionCallbackArguments, mut rv: ReturnValue<Value>| {
            let host = args.data().number_value(scope).unwrap_or(0.0) as u64;
            let key = args.get(1).to_rust_string_lossy(scope);
            let value = from_local(scope, args.get(2));
            let request =
                crate::codec::encode_value(&V8Value::Array(vec![V8Value::String(key), value]))
                    .unwrap_or_default();
            wait_for_host(host, &request);
            rv.set(Boolean::new(scope, true).into());
        },
    )
    .data(id.into())
    .build(scope)?;

    let handler = Object::new(scope);
    if let Some(key) = String::new(scope, "get") {
        handler.set(scope, key.into(), get.into());
    }
    if let Some(key) = String::new(scope, "set") {
        handler.set(scope, key.into(), set.into());
    }

    let proxy = Proxy::new(scope, target, handler)?;
    Some(proxy.into())
}

/// Enregistre un slot de callback (le host_id est fourni par l'appelant).
pub fn register_host_call(id: u64) {
    let owner = crate::js::shared().map(|s| s.id).unwrap_or(0);
    HOST_CALLS.lock().unwrap().insert(
        id,
        Arc::new(HostCall {
            owner,
            args: std::sync::Mutex::new(Vec::new()),
            request_cv: std::sync::Condvar::new(),
            response_cv: std::sync::Condvar::new(),
            response: std::sync::Mutex::new(None),
            done: std::sync::atomic::AtomicBool::new(false),
            ready: std::sync::atomic::AtomicBool::new(false),
        }),
    );
}

fn wait_for_host(id: u64, payload: &[u8]) -> Vec<u8> {
    let call = HOST_CALLS.lock().unwrap().get(&id).cloned();
    let Some(call) = call else {
        return Vec::new();
    };

    {
        let mut args = call.args.lock().unwrap();
        *args = payload.to_vec();
    }
    {
        let mut r = call.response.lock().unwrap();
        *r = None;
    }
    call.done.store(false, Ordering::SeqCst);
    call.ready.store(true, Ordering::SeqCst);
    READY_HOST_CALLS
        .lock()
        .unwrap()
        .entry(call.owner)
        .or_default()
        .push_back(id);
    call.request_cv.notify_all();

    let deadline = std::time::Instant::now() + Duration::from_secs(30);
    loop {
        let mut guard = call.response.lock().unwrap();
        if let Some(resp) = guard.as_ref() {
            return resp.clone();
        }
        if call.done.load(Ordering::SeqCst) {
            return guard.clone().unwrap_or_default();
        }
        if std::time::Instant::now() > deadline {
            return Vec::new();
        }
        let (next, _) = call
            .response_cv
            .wait_timeout(guard, Duration::from_millis(5))
            .unwrap_or_else(|e| e.into_inner());
        guard = next;
        if let Some(resp) = guard.as_ref() {
            return resp.clone();
        }
    }
}

/// Prend le prochain appel hôte en attente (côté C#). Renvoie `(id, payload binaire)`.
///
/// Seuls les appels marqués prêts par `wait_for_host` sont dans la file de l'isolate : un slot
/// enregistré (`host_function`) mais jamais invoqué reste vide et ne doit jamais bloquer l'appelant.
pub fn take_pending_host_call(owner: u64) -> Option<(u64, Vec<u8>)> {
    let id = {
        let mut ready = READY_HOST_CALLS.lock().unwrap();
        let queue = ready.get_mut(&owner)?;
        let id = queue.pop_front()?;
        if queue.is_empty() {
            ready.remove(&owner);
        }
        id
    };
    let call = HOST_CALLS.lock().unwrap().get(&id).cloned()?;
    call.ready.store(false, Ordering::SeqCst);
    let args = call.args.lock().unwrap().clone();
    Some((id, args))
}

/// Dépose la réponse d'un appel hôte (côté C#).
pub fn host_respond(id: u64, result: &[u8]) -> bool {
    let map = HOST_CALLS.lock().unwrap();
    let Some(call) = map.get(&id) else {
        return false;
    };
    {
        let mut r = call.response.lock().unwrap();
        *r = Some(result.to_vec());
    }
    call.done.store(true, Ordering::SeqCst);
    call.response_cv.notify_all();
    true
}

// ================================================================================================
// Construction d'objets V8 avec descripteurs
// ================================================================================================

/// Définit une propriété de données sur un objet V8 (`PropertyDescriptor`).
pub fn define_data_property(
    scope: &mut rv8::PinScope,
    target: rv8::Local<rv8::Object>,
    name: &str,
    desc: &PropertyDescriptor,
) {
    use rv8::*;
    let Some(key) = String::new(scope, name) else {
        return;
    };
    let Some(value) = desc.value.as_ref() else {
        return;
    };
    let local = to_local(scope, value);
    let attr = property_attribute(desc.writable, desc.enumerable, desc.configurable);
    target.define_own_property(scope, key.into(), local, attr);
}

/// Définit une propriété accesseur sur un objet V8 (`GetSetPropertyDescriptor`).
pub fn define_accessor_property(
    scope: &mut rv8::PinScope,
    target: rv8::Local<rv8::Object>,
    name: &str,
    desc: &PropertyDescriptor,
) {
    use rv8::*;
    let Some(key) = String::new(scope, name) else {
        return;
    };
    let Some(getter) = desc.getter else {
        return;
    };
    let getter_id = getter.host_callback;
    let setter_id = desc.setter.map(|s| s.host_callback);

    let getter_cb = move |scope: &mut PinScope,
                          name: Local<Name>,
                          _args: PropertyCallbackArguments,
                          mut rv: ReturnValue<Value>| {
        let key = name.to_rust_string_lossy(scope);
        let request =
            codec::encode_value(&V8Value::Array(vec![V8Value::String(key)])).unwrap_or_default();
        let response = wait_for_host(getter_id, &request);
        let value = codec::decode_value(&response).unwrap_or(V8Value::Undefined);
        let local = to_local(scope, &value);
        rv.set(local);
    };

    match setter_id {
        Some(setter_id) => {
            let setter_cb = move |scope: &mut PinScope,
                                  name: Local<Name>,
                                  value: Local<Value>,
                                  _args: PropertyCallbackArguments,
                                  _rv: ReturnValue<()>| {
                let key = name.to_rust_string_lossy(scope);
                let request = codec::encode_value(&V8Value::Array(vec![
                    V8Value::String(key),
                    from_local(scope, value),
                ]))
                .unwrap_or_default();
                wait_for_host(setter_id, &request);
            };
            target.set_accessor_with_setter(scope, key.into(), getter_cb, setter_cb);
        }
        None => {
            target.set_accessor(scope, key.into(), getter_cb);
        }
    }
}

/// Définit une propriété accesseur sur un objet hôte : `get` / `set` rappellent leurs handlers
/// (payload `[clé]` en lecture, `[clé, valeur]` en écriture). Les callbacks V8 ne peuvent pas
/// capturer d'état : les deux ids voyagent dans la donnée de l'accesseur, un seul nombre.
/// `setter_id` à 0 = lecture seule.
fn define_host_accessor(
    scope: &mut rv8::PinScope,
    target: rv8::Local<rv8::Object>,
    name: &str,
    getter_id: u64,
    setter_id: u64,
) {
    use rv8::*;
    let Some(key) = String::new(scope, name) else {
        return;
    };
    register_host_call(getter_id);
    if setter_id != 0 {
        register_host_call(setter_id);
    }

    let data = Number::new(scope, pack_ids(getter_id, setter_id));

    let getter_cb = |scope: &mut PinScope,
                     name: Local<Name>,
                     args: PropertyCallbackArguments,
                     mut rv: ReturnValue<Value>| {
        let (getter_id, _) = unpack_ids(args.data().number_value(scope).unwrap_or(0.0));
        let key = name.to_rust_string_lossy(scope);
        let request =
            codec::encode_value(&V8Value::Array(vec![V8Value::String(key)])).unwrap_or_default();
        let response = wait_for_host(getter_id, &request);
        let value = codec::decode_value(&response).unwrap_or(V8Value::Undefined);
        let local = to_local(scope, &value);
        rv.set(local);
    };

    let setter_cb = |scope: &mut PinScope,
                     name: Local<Name>,
                     value: Local<Value>,
                     args: PropertyCallbackArguments,
                     _rv: ReturnValue<()>| {
        let (_, setter_id) = unpack_ids(args.data().number_value(scope).unwrap_or(0.0));
        if setter_id == 0 {
            return;
        }
        let key = name.to_rust_string_lossy(scope);
        let request = codec::encode_value(&V8Value::Array(vec![
            V8Value::String(key),
            from_local(scope, value),
        ]))
        .unwrap_or_default();
        wait_for_host(setter_id, &request);
    };

    let configuration = AccessorConfiguration::new(getter_cb).data(data.into());
    if setter_id != 0 {
        target.set_accessor_with_configuration(scope, key.into(), configuration.setter(setter_cb));
    } else {
        target.set_accessor_with_configuration(scope, key.into(), configuration);
    }
}

/// Empaquette deux ids hôte dans un flottant exact (chacun < 2^32).
fn pack_ids(getter_id: u64, setter_id: u64) -> f64 {
    getter_id as f64 + setter_id as f64 * 4_294_967_296.0
}

fn unpack_ids(packed: f64) -> (u64, u64) {
    let getter = (packed % 4_294_967_296.0).round() as u64;
    let setter = (packed / 4_294_967_296.0).floor() as u64;
    (getter, setter)
}

/// Construit une fonction JS qui rappelle l'hôte sous `id` (ClrFunction).
pub fn host_function<'s>(
    scope: &mut rv8::PinScope<'s, '_>,
    id: u64,
) -> Option<rv8::Local<'s, rv8::Function>> {
    use rv8::*;
    register_host_call(id);
    let cb = |scope: &mut PinScope, args: FunctionCallbackArguments, mut rv: ReturnValue<Value>| {
        let host_id = args.data().number_value(scope).unwrap_or(0.0) as u64;
        let packed = from_callback_args(scope, &args);
        let encoded = codec::encode_value(&packed).unwrap_or_default();
        let response = wait_for_host(host_id, &encoded);
        let value = codec::decode_value(&response).unwrap_or_default();
        let local = to_local(scope, &value);
        rv.set(local);
    };
    Function::builder(cb)
        .data(Number::new(scope, id as f64).into())
        .build(scope)
}

/// Définit une méthode (fonction qui rappelle l'hôte) sur un objet V8 (`ClrFunction`).
pub fn define_method(
    scope: &mut rv8::PinScope,
    target: rv8::Local<rv8::Object>,
    name: &str,
    function: ClrFunction,
) {
    use rv8::*;
    let Some(key) = String::new(scope, name) else {
        return;
    };
    if let Some(func) = host_function(scope, function.host_callback) {
        target.set(scope, key.into(), func.into());
    }
}

fn property_attribute(
    writable: bool,
    enumerable: bool,
    configurable: bool,
) -> rv8::PropertyAttribute {
    use rv8::PropertyAttribute;
    let mut attr = PropertyAttribute::NONE;
    if !writable {
        attr = attr | PropertyAttribute::READ_ONLY;
    }
    if !enumerable {
        attr = attr | PropertyAttribute::DONT_ENUM;
    }
    if !configurable {
        attr = attr | PropertyAttribute::DONT_DELETE;
    }
    attr
}

// ================================================================================================
// Cache de façades (miroir de ConditionalWeakTable<object, List<Facade>>)
// ================================================================================================

pub struct Facade {
    pub handle: rv8::Global<rv8::Object>,
}

static FACADES: once_cell::sync::Lazy<std::sync::Mutex<HashMap<(u64, u64), Vec<Facade>>>> =
    once_cell::sync::Lazy::new(|| std::sync::Mutex::new(HashMap::new()));

pub fn try_get_facade(instance_id: u64, isolate_id: u64) -> Option<rv8::Global<rv8::Object>> {
    FACADES
        .lock()
        .unwrap()
        .get(&(instance_id, isolate_id))
        .and_then(|list| list.first())
        .map(|f| f.handle.clone())
}

pub fn store_facade(instance_id: u64, isolate_id: u64, handle: rv8::Global<rv8::Object>) {
    FACADES
        .lock()
        .unwrap()
        .entry((instance_id, isolate_id))
        .or_default()
        .push(Facade { handle });
}

pub fn clear_instance_cache(isolate_id: u64) {
    FACADES.lock().unwrap().retain(|&(_, i), _| i != isolate_id);
    HOST_CALLS.lock().unwrap().retain(|_, call| call.owner != isolate_id);
    READY_HOST_CALLS.lock().unwrap().remove(&isolate_id);
}
