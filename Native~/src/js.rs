//! Tout ce qui touche V8 et ne vit que sur le thread de l'isolate : contexte thread-local,
//! `console`, timers, résolution des modules ES, exécution de scripts et d'appels.

use crate::shared::*;
use std::cell::RefCell;
use std::collections::{HashMap, HashSet};
use std::sync::Arc;
use std::time::{Duration, Instant};

pub struct Timer {
    pub id: u32,
    pub due: Instant,
    pub interval: Option<Duration>,
    pub func: rv8::Global<rv8::Function>,
    pub args: Vec<rv8::Global<rv8::Value>>,
}

pub struct Pending {
    pub ticket: u64,
    pub promise: rv8::Global<rv8::Promise>,
    pub started: Instant,
}

/// État d'un objet `EventListener` natif (un par nom d'événement).
/// Contexte propre au thread (donc à l'isolate). Les `Global` doivent être détruits AVANT l'isolate.
pub struct ThreadCtx {
    pub shared: Arc<Shared>,
    pub modules: HashMap<String, rv8::Global<rv8::Module>>,
    pub sources: HashMap<String, String>,
    pub timers: Vec<Timer>,
    pub cancelled: HashSet<u32>,
    pub next_timer: u32,
    pub pending: Vec<Pending>,
    /// Promises en attente : id → (resolve, reject) posés par le constructeur `Promise`.
    pub promises: HashMap<u64, (rv8::Global<rv8::Function>, rv8::Global<rv8::Function>)>,
    pub functions: HashMap<u64, rv8::Global<rv8::Function>>,
    pub next_function: u64,
    pub host_objects: HashMap<String, rv8::Global<rv8::Value>>,
    /// Modules synthétiques (liaisons écrites par l'hôte, vues en direct par les scripts).
    pub synthetic: HashMap<String, rv8::Global<rv8::Module>>,
}

thread_local! {
    pub static TL: RefCell<Option<ThreadCtx>> = const { RefCell::new(None) };
}

pub fn shared() -> Option<Arc<Shared>> {
    TL.with(|t| t.borrow().as_ref().map(|c| c.shared.clone()))
}

const CONSOLE_MODULE: &str = "const c = globalThis.console;\n\
export const log = (...a) => c.log(...a);\n\
export const info = (...a) => c.info(...a);\n\
export const warn = (...a) => c.warn(...a);\n\
export const error = (...a) => c.error(...a);\n\
export const debug = (...a) => c.debug(...a);\n\
export default c;\n";

pub fn install_ctx(shared: Arc<Shared>) {
    let mut sources = HashMap::new();
    sources.insert("console".to_string(), CONSOLE_MODULE.to_string());
    TL.with(|t| {
        *t.borrow_mut() = Some(ThreadCtx {
            shared,
            modules: HashMap::new(),
            sources,
            timers: Vec::new(),
            cancelled: HashSet::new(),
            next_timer: 1,
            pending: Vec::new(),
            promises: HashMap::new(),
            functions: HashMap::new(),
            next_function: 1,
            host_objects: HashMap::new(),
            synthetic: HashMap::new(),
        })
    });
}

/// À appeler avant de détruire l'isolate : libère tous les `Global`.
pub fn drop_ctx() {
    let ctx = TL.with(|t| t.borrow_mut().take());
    drop(ctx);
}

// ---- formatage ----------------------------------------------------------------------------------
fn fmt_value(scope: &mut rv8::PinScope, v: rv8::Local<rv8::Value>) -> String {
    if v.is_string() {
        return v.to_rust_string_lossy(scope);
    }
    if v.is_native_error() {
        if let Some(obj) = v.to_object(scope) {
            let key = rv8::String::new(scope, "stack").unwrap();
            if let Some(stack) = obj.get(scope, key.into()) {
                if stack.is_string() {
                    return stack.to_rust_string_lossy(scope);
                }
            }
        }
    }
    if v.is_object() && !v.is_function() {
        if let Some(s) = rv8::json::stringify(scope, v) {
            return s.to_rust_string_lossy(scope);
        }
    }
    v.to_detail_string(scope)
        .map(|s| s.to_rust_string_lossy(scope))
        .unwrap_or_else(|| "<?>".to_string())
}

fn log_with(level: u32, scope: &mut rv8::PinScope, args: &rv8::FunctionCallbackArguments) {
    let mut out = String::new();
    for i in 0..args.length() {
        if i > 0 {
            out.push(' ');
        }
        out.push_str(&fmt_value(scope, args.get(i)));
    }
    if let Some(s) = shared() {
        s.log(level, out);
    }
}

macro_rules! console_fn {
    ($name:ident, $lvl:expr) => {
        fn $name(
            scope: &mut rv8::PinScope,
            args: rv8::FunctionCallbackArguments,
            _rv: rv8::ReturnValue,
        ) {
            log_with($lvl, scope, &args);
        }
    };
}
console_fn!(console_log, LVL_LOG);
console_fn!(console_info, LVL_INFO);
console_fn!(console_warn, LVL_WARN);
console_fn!(console_error, LVL_ERROR);
console_fn!(console_debug, LVL_DEBUG);

// ---- timers -------------------------------------------------------------------------------------
fn add_timer(
    scope: &mut rv8::PinScope,
    args: &rv8::FunctionCallbackArguments,
    mut rv: rv8::ReturnValue,
    repeat: bool,
) {
    let Ok(func) = rv8::Local::<rv8::Function>::try_from(args.get(0)) else {
        return;
    };
    let delay = args.get(1).number_value(scope).unwrap_or(0.0);
    let delay = Duration::from_millis(
        if delay.is_finite() && delay > 0.0 {
            delay as u64
        } else {
            0
        }
        .max(if repeat { 1 } else { 0 }),
    );
    let extra: Vec<_> = (2..args.length())
        .map(|i| rv8::Global::new(scope, args.get(i)))
        .collect();
    let func = rv8::Global::new(scope, func);
    let id = TL.with(|t| {
        let mut b = t.borrow_mut();
        let ctx = b.as_mut()?;
        let id = ctx.next_timer;
        ctx.next_timer += 1;
        ctx.timers.push(Timer {
            id,
            due: Instant::now() + delay,
            interval: repeat.then_some(delay),
            func,
            args: extra,
        });
        Some(id)
    });
    if let Some(id) = id {
        rv.set_uint32(id);
    }
}

fn set_timeout(
    scope: &mut rv8::PinScope,
    args: rv8::FunctionCallbackArguments,
    rv: rv8::ReturnValue,
) {
    add_timer(scope, &args, rv, false)
}
fn set_interval(
    scope: &mut rv8::PinScope,
    args: rv8::FunctionCallbackArguments,
    rv: rv8::ReturnValue,
) {
    add_timer(scope, &args, rv, true)
}
fn clear_timer(
    scope: &mut rv8::PinScope,
    args: rv8::FunctionCallbackArguments,
    _rv: rv8::ReturnValue,
) {
    if let Some(id) = args.get(0).uint32_value(scope) {
        TL.with(|t| {
            if let Some(ctx) = t.borrow_mut().as_mut() {
                ctx.timers.retain(|x| x.id != id);
                ctx.cancelled.insert(id);
            }
        });
    }
}

/// Échéance du prochain timer (pour dimensionner l'attente de la boucle).
pub fn next_timer_due() -> Option<Instant> {
    TL.with(|t| {
        t.borrow()
            .as_ref()
            .and_then(|c| c.timers.iter().map(|x| x.due).min())
    })
}

pub fn has_pending() -> bool {
    TL.with(|t| {
        t.borrow()
            .as_ref()
            .map(|c| !c.pending.is_empty())
            .unwrap_or(false)
    })
}

/// `__nox_emit(name, ...args)` : remonte un événement JS vers l'hôte (payload = `name\n[args JSON]`).
fn nox_emit(
    scope: &mut rv8::PinScope,
    args: rv8::FunctionCallbackArguments,
    _rv: rv8::ReturnValue,
) {
    if args.length() == 0 {
        return;
    }
    let name = args
        .get(0)
        .to_string(scope)
        .map(|s| s.to_rust_string_lossy(scope))
        .unwrap_or_default();
    if name.is_empty() {
        return;
    }
    let mut json = String::from("[");
    for i in 1..args.length() {
        if i > 1 {
            json.push(',');
        }
        json.push_str(&value_to_json(scope, args.get(i)));
    }
    json.push(']');
    if let Some(s) = shared() {
        s.emit(&name, json);
    }
}

pub fn value_to_json(scope: &mut rv8::PinScope, v: rv8::Local<rv8::Value>) -> String {
    let ctx = scope.get_current_context();
    let json = rv8::String::new(scope, "JSON").unwrap();
    let Some(global) = ctx.global(scope).get(scope, json.into()) else {
        return "null".to_string();
    };
    let Ok(obj) = rv8::Local::<rv8::Object>::try_from(global) else {
        return "null".to_string();
    };
    let stringify = rv8::String::new(scope, "stringify").unwrap();
    let Some(f) = obj.get(scope, stringify.into()) else {
        return "null".to_string();
    };
    let Ok(f) = rv8::Local::<rv8::Function>::try_from(f) else {
        return "null".to_string();
    };
    let Some(result) = f.call(scope, global, &[v]) else {
        return "null".to_string();
    };
    result
        .to_string(scope)
        .map(|s| s.to_rust_string_lossy(scope))
        .unwrap_or_else(|| "null".to_string())
}

/// Installe `console`, `setTimeout`, `setInterval`, `clearTimeout`, `clearInterval`, `globalThis`.
pub fn install_globals(scope: &mut rv8::PinScope) {
    let ctx = scope.get_current_context();
    let global = ctx.global(scope);

    let console = rv8::Object::new(scope);
    set_fn(scope, console, "log", console_log);
    set_fn(scope, console, "info", console_info);
    set_fn(scope, console, "warn", console_warn);
    set_fn(scope, console, "error", console_error);
    set_fn(scope, console, "debug", console_debug);
    let k = rv8::String::new(scope, "console").unwrap();
    global.set(scope, k.into(), console.into());

    set_fn(scope, global, "setTimeout", set_timeout);
    set_fn(scope, global, "setInterval", set_interval);
    set_fn(scope, global, "clearTimeout", clear_timer);
    set_fn(scope, global, "clearInterval", clear_timer);
    set_fn(scope, global, "__nox_emit", nox_emit);
    install_event_constructor(scope);
}

fn install_event_constructor(scope: &mut rv8::PinScope) {
    let ctx = scope.get_current_context();
    let global = ctx.global(scope);
    let Some(ctor) = rv8::Function::builder(
        |scope: &mut rv8::PinScope,
         args: rv8::FunctionCallbackArguments,
         mut rv: rv8::ReturnValue| {
            let name = args.get(0).to_rust_string_lossy(scope);
            let found = TL.with(|t| {
                t.borrow()
                    .as_ref()
                    .and_then(|c| c.host_objects.get(&name))
                    .map(|g| rv8::Local::new(scope, g))
            });
            if let Some(obj) = found {
                rv.set(obj);
            }
        },
    )
    .build(scope) else {
        return;
    };
    if let Some(k) = rv8::String::new(scope, "EventListener") {
        global.set(scope, k.into(), ctor.into());
    }
}

fn set_fn(
    scope: &mut rv8::PinScope,
    target: rv8::Local<rv8::Object>,
    name: &str,
    cb: impl rv8::MapFnTo<rv8::FunctionCallback>,
) {
    let k = rv8::String::new(scope, name).unwrap();
    let f = rv8::Function::new(scope, cb).unwrap();
    target.set(scope, k.into(), f.into());
}

/// Ajoute une « classe » JS : un constructeur (callable et `new`-able) portant des statiques,
/// exposé sur `globalThis[name]`.
pub fn add_class(scope: &mut rv8::PinScope, name: &str, ctor_id: u64, statics: &[(String, u64)]) {
    let Some(ctor) = crate::adapt::host_function(scope, ctor_id) else {
        return;
    };
    for (method, host_id) in statics {
        crate::adapt::define_method(
            scope,
            ctor.into(),
            method,
            crate::adapt::ClrFunction::new(*host_id),
        );
    }
    let ctx = scope.get_current_context();
    let global = ctx.global(scope);
    if let Some(k) = rv8::String::new(scope, name) {
        global.set(scope, k.into(), ctor.into());
    }
    let value: rv8::Local<rv8::Value> = ctor.into();
    let g = rv8::Global::new(scope, value);
    TL.with(|t| {
        let mut b = t.borrow_mut();
        if let Some(c) = b.as_mut() {
            c.host_objects.insert(name.to_string(), g);
        }
    });
}

/// Retire une classe JS de `globalThis` et du registre.
pub fn remove_class(scope: &mut rv8::PinScope, name: &str) {
    let ctx = scope.get_current_context();
    let global = ctx.global(scope);
    if let Some(k) = rv8::String::new(scope, name) {
        let undef = rv8::undefined(scope);
        global.set(scope, k.into(), undef.into());
    }
    TL.with(|t| {
        let mut b = t.borrow_mut();
        if let Some(c) = b.as_mut() {
            c.host_objects.remove(name);
        }
    });
}

/// Décode les arguments binaires (un `V8Value::Array` = liste d'arguments) en valeurs JS.
fn decode_argv<'s>(
    scope: &mut rv8::PinScope<'s, '_>,
    args: &[u8],
) -> Result<Vec<rv8::Local<'s, rv8::Value>>, JsError> {
    let mut argv: Vec<rv8::Local<rv8::Value>> = Vec::new();
    match crate::codec::decode_value(args) {
        Ok(crate::adapt::V8Value::Array(items)) => {
            for item in items.iter() {
                argv.push(crate::adapt::to_local(scope, item));
            }
        }
        Ok(crate::adapt::V8Value::Undefined) | Ok(crate::adapt::V8Value::Null) => {}
        Ok(other) => argv.push(crate::adapt::to_local(scope, &other)),
        Err(e) => return Err(JsError::invalid(format!("invalid binary arguments: {e}"))),
    }
    Ok(argv)
}

/// Appelle une fonction JS retenue par un handle (UnityEvent → callback JS).
pub fn run_call_handle(
    scope: &mut rv8::PinScope,
    shared: &Shared,
    handle: u64,
    args: &[u8],
) -> Outcome {
    rv8::tc_scope!(let tc, scope);
    let Some(f) = crate::adapt::load_function(tc, handle) else {
        return Outcome::Done(Err(JsError::invalid(format!(
            "unknown function handle {handle}"
        ))));
    };

    let argv = match decode_argv(tc, args) {
        Ok(argv) => argv,
        Err(e) => return Outcome::Done(Err(e)),
    };

    let recv = rv8::Object::new(tc);
    match f.call(tc, recv.into(), &argv) {
        Some(v) => settle(tc, v),
        None => Outcome::Done(Err(describe_exception(tc, shared))),
    }
}

// ---- erreurs ------------------------------------------------------------------------------------
pub fn describe_exception(
    tc: &mut rv8::PinnedRef<'_, rv8::TryCatch<rv8::HandleScope>>,
    shared: &Shared,
) -> JsError {
    if tc.has_terminated() {
        let (reason, timeout_ms) = {
            let exec = lock(&shared.exec);
            (
                exec.reason
                    .clone()
                    .unwrap_or_else(|| "terminated".to_string()),
                exec.timeout_ms,
            )
        };
        let message = format!("Execution terminated: {reason}");
        return match timeout_ms {
            Some(ms) => JsError::timeout(message, ms),
            None => JsError::runtime(message),
        };
    }
    let Some(exc) = tc.exception() else {
        return JsError::runtime("unknown error");
    };
    let mut text = exc.to_rust_string_lossy(tc);
    if let Some(stack) = tc.stack_trace() {
        if stack.is_string() {
            text = stack.to_rust_string_lossy(tc);
        }
    } else if let Some(msg) = tc.message() {
        let line = msg.get_line_number(tc).unwrap_or_default();
        let origin = msg
            .get_script_resource_name(tc)
            .map(|v| v.to_rust_string_lossy(tc))
            .unwrap_or_default();
        text = format!("{origin}:{line}: {text}");
    }
    JsError::runtime(text)
}

// ---- modules ES ---------------------------------------------------------------------------------
fn candidates(name: &str) -> Vec<String> {
    let n = name.strip_prefix("node:").unwrap_or(name);
    // `nox` est le namespace par défaut : `nox:time` et `time` désignent le même module.
    let n = n
        .strip_prefix("nox:")
        .or_else(|| n.strip_prefix("nox/"))
        .unwrap_or(n);
    let n = n.strip_prefix("./").unwrap_or(n);
    let mut v = vec![n.to_string()];
    if let Some(s) = n.strip_suffix(".js").or_else(|| n.strip_suffix(".mjs")) {
        v.push(s.to_string());
    } else {
        v.push(format!("{n}.js"));
    }
    v
}

fn compile_named<'s>(
    scope: &mut rv8::PinScope<'s, '_>,
    name: &str,
    source: &str,
) -> Option<rv8::Local<'s, rv8::Module>> {
    let src = rv8::String::new(scope, source)?;
    let res = rv8::String::new(scope, name)?;
    let origin = rv8::ScriptOrigin::new(
        scope,
        res.into(),
        0,
        0,
        false,
        0,
        None,
        false,
        false,
        true,
        None,
    );
    let mut s = rv8::script_compiler::Source::new(src, Some(&origin));
    rv8::script_compiler::compile_module(scope, &mut s)
}

fn resolve_module<'s>(
    scope: &mut rv8::PinScope<'s, '_>,
    specifier: &str,
) -> Option<rv8::Local<'s, rv8::Module>> {
    for cand in candidates(specifier) {
        let cached = TL.with(|t| {
            t.borrow()
                .as_ref()
                .and_then(|c| c.modules.get(&cand).map(|g| rv8::Local::new(scope, g)))
        });
        if cached.is_some() {
            return cached;
        }
        let src = TL.with(|t| {
            t.borrow()
                .as_ref()
                .and_then(|c| c.sources.get(&cand).cloned())
        });
        if let Some(src) = src {
            let m = compile_named(scope, &cand, &src)?;
            let g = rv8::Global::new(scope, m);
            TL.with(|t| {
                if let Some(c) = t.borrow_mut().as_mut() {
                    c.modules.insert(cand.clone(), g);
                }
            });
            return Some(m);
        }
    }
    let msg = rv8::String::new(scope, &format!("Cannot find module '{specifier}'")).unwrap();
    let exc = rv8::Exception::error(scope, msg);
    scope.throw_exception(exc);
    None
}

fn module_resolver<'s>(
    context: rv8::Local<'s, rv8::Context>,
    specifier: rv8::Local<'s, rv8::String>,
    _attributes: rv8::Local<'s, rv8::FixedArray>,
    _referrer: rv8::Local<'s, rv8::Module>,
) -> Option<rv8::Local<'s, rv8::Module>> {
    rv8::callback_scope!(unsafe scope, context);
    let name = specifier.to_rust_string_lossy(scope);
    resolve_module(scope, &name)
}

/// `import()` dynamique (await import) : compile, instancie et évalue le module demandé.
pub fn dynamic_import<'s>(
    scope: &mut rv8::PinScope<'s, '_>,
    _options: rv8::Local<'s, rv8::Data>,
    _resource: rv8::Local<'s, rv8::Value>,
    specifier: rv8::Local<'s, rv8::String>,
    _attributes: rv8::Local<'s, rv8::FixedArray>,
) -> Option<rv8::Local<'s, rv8::Promise>> {
    use rv8::*;
    let name = specifier.to_rust_string_lossy(scope);
    let resolver = PromiseResolver::new(scope)?;
    let promise = resolver.get_promise(scope);

    let Some(module) = resolve_module(scope, &name) else {
        if let Some(msg) = String::new(scope, &format!("Cannot find module '{name}'")) {
            let err = Exception::error(scope, msg);
            resolver.reject(scope, err.into());
        }
        return Some(promise);
    };

    if module.instantiate_module(scope, module_resolver).is_none()
        || module.evaluate(scope).is_none()
    {
        if let Some(msg) = String::new(scope, &format!("Cannot load module '{name}'")) {
            let err = Exception::error(scope, msg);
            resolver.reject(scope, err.into());
        }
        return Some(promise);
    }

    let ns = module.get_module_namespace();
    resolver.resolve(scope, ns);
    Some(promise)
}

pub fn add_module(name: String, source: String) {
    TL.with(|t| {
        if let Some(c) = t.borrow_mut().as_mut() {
            // Un module déjà instancié garde son ancienne version ; seuls les imports futurs voient la nouvelle.
            c.modules.remove(&name);
            c.sources.insert(name, source);
        }
    });
}

fn exports_eval_steps<'s>(
    context: rv8::Local<'s, rv8::Context>,
    _module: rv8::Local<'s, rv8::Module>,
) -> Option<rv8::Local<'s, rv8::Value>> {
    rv8::callback_scope!(unsafe scope, context);
    let resolver = rv8::PromiseResolver::new(scope)?;
    let promise = resolver.get_promise(scope);
    resolver.resolve(scope, rv8::undefined(scope).into());
    Some(promise.into())
}

/// Crée un module synthétique et l'évalue immédiatement : V8 n'accepte `set_synthetic_module_export`
/// qu'une fois le module évalué, ce qui permet à l'hôte de remplir ses exports quand il veut.
pub fn define_module(scope: &mut rv8::PinScope, name: &str, names: &[String]) {
    use rv8::*;

    let mut export_names: Vec<Local<String>> = Vec::with_capacity(names.len() + 1);
    if let Some(default_key) = String::new(scope, "default") {
        export_names.push(default_key);
    }
    for name in names {
        if name == "default" {
            continue;
        }
        if let Some(key) = String::new(scope, name) {
            export_names.push(key);
        }
    }

    let Some(module_name) = String::new(scope, name) else {
        return;
    };
    let module =
        Module::create_synthetic_module(scope, module_name, &export_names, exports_eval_steps);

    rv8::tc_scope!(let tc, scope);
    if module.instantiate_module(tc, module_resolver).is_some() && module.evaluate(tc).is_some() {
        tc.perform_microtask_checkpoint();
    }
    if tc.has_caught() {
        tc.reset();
    }

    let global = Global::new(tc, module);
    let resolver_global = Global::new(tc, module);
    TL.with(|t| {
        if let Some(c) = t.borrow_mut().as_mut() {
            // Registre du résolveur (imports) + registre des modules pilotés par l'hôte.
            c.modules.insert(name.to_string(), resolver_global);
            c.synthetic.insert(name.to_string(), global);
        }
    });
}

/// Écrit la valeur d'un export de module synthétique (le module est déjà évalué).
pub fn set_module_export(
    scope: &mut rv8::PinScope,
    shared: &Shared,
    module_name: &str,
    name: &str,
    payload: &[u8],
) {
    let module = TL.with(|t| {
        t.borrow().as_ref().and_then(|c| {
            c.synthetic
                .get(module_name)
                .map(|g| rv8::Local::new(&*scope, g))
        })
    });
    let Some(module) = module else {
        return;
    };

    let value = crate::codec::decode_value(payload).unwrap_or(crate::codec::V8Value::Undefined);
    let local = crate::adapt::to_local(scope, &value);

    rv8::tc_scope!(let tc, scope);
    let Some(key) = rv8::String::new(tc, name) else {
        return;
    };
    if module.set_synthetic_module_export(tc, key, local).is_some() {
        return;
    }
    let error = describe_exception(tc, shared);
    tc.reset();
    shared.log(
        LVL_WARN,
        format!("set_module_export({module_name}.{name}): {error}"),
    );
}

/// Lit la valeur courante d'un export d'un module synthétique.
pub fn get_module_export(
    scope: &mut rv8::PinScope,
    shared: &Shared,
    module: &str,
    name: &str,
) -> Outcome {
    rv8::tc_scope!(let tc, scope);

    let module = TL.with(|t| {
        t.borrow()
            .as_ref()
            .and_then(|c| c.synthetic.get(module).map(|g| rv8::Local::new(&*tc, g)))
    });
    let Some(module) = module else {
        return Outcome::Done(Err(JsError::missing("module is not defined")));
    };

    let namespace = module.get_module_namespace();
    let Ok(obj) = rv8::Local::<rv8::Object>::try_from(namespace) else {
        return Outcome::Done(Err(JsError::missing("module is not instantiated")));
    };

    let Some(key) = rv8::String::new(tc, name) else {
        return Outcome::Done(Err(JsError::invalid("invalid export name")));
    };

    match obj.get(tc, key.into()) {
        Some(value) => settle(tc, value),
        None => Outcome::Done(Err(describe_exception(tc, shared))),
    }
}

// ---- résultat -----------------------------------------------------------------------------------
pub enum Outcome {
    Done(Result<String, JsError>),
    Pending(rv8::Global<rv8::Promise>),
}

fn value_to_payload(scope: &mut rv8::PinScope, v: rv8::Local<rv8::Value>) -> String {
    if v.is_undefined() {
        return String::new();
    }
    fmt_value(scope, v)
}

fn settle<'s>(scope: &mut rv8::PinScope<'s, '_>, v: rv8::Local<'s, rv8::Value>) -> Outcome {
    let Ok(p) = rv8::Local::<rv8::Promise>::try_from(v) else {
        return Outcome::Done(Ok(value_to_payload(scope, v)));
    };
    if p.state() == rv8::PromiseState::Pending {
        scope.perform_microtask_checkpoint();
    }
    match p.state() {
        rv8::PromiseState::Fulfilled => {
            let r = p.result(scope);
            Outcome::Done(Ok(value_to_payload(scope, r)))
        }
        rv8::PromiseState::Rejected => {
            p.mark_as_handled();
            let r = p.result(scope);
            Outcome::Done(Err(JsError::runtime(fmt_value(scope, r))))
        }
        rv8::PromiseState::Pending => Outcome::Pending(rv8::Global::new(scope, p)),
    }
}

/// Teste les promesses en attente ; renvoie celles qui sont réglées.
pub fn poll_pending(scope: &mut rv8::PinScope) -> Vec<(u64, Instant, Result<String, JsError>)> {
    let list: Vec<Pending> = TL.with(|t| {
        t.borrow_mut()
            .as_mut()
            .map(|c| std::mem::take(&mut c.pending))
            .unwrap_or_default()
    });
    let mut done = Vec::new();
    let mut keep = Vec::new();
    for p in list {
        let local = rv8::Local::new(scope, &p.promise);
        match local.state() {
            rv8::PromiseState::Pending => keep.push(p),
            rv8::PromiseState::Fulfilled => {
                let r = local.result(scope);
                done.push((p.ticket, p.started, Ok(value_to_payload(scope, r))));
            }
            rv8::PromiseState::Rejected => {
                local.mark_as_handled();
                let r = local.result(scope);
                done.push((
                    p.ticket,
                    p.started,
                    Err(JsError::runtime(fmt_value(scope, r))),
                ));
            }
        }
    }
    TL.with(|t| {
        if let Some(c) = t.borrow_mut().as_mut() {
            c.pending.extend(keep);
        }
    });
    done
}

pub fn push_pending(ticket: u64, promise: rv8::Global<rv8::Promise>) {
    TL.with(|t| {
        if let Some(c) = t.borrow_mut().as_mut() {
            c.pending.push(Pending {
                ticket,
                promise,
                started: Instant::now(),
            });
        }
    });
}

// ---- promises pilotées par l'hôte (Task/UniTask C# -> Promise JS) ------------------------------

/// Crée une `Promise` JS dont `resolve`/`reject` sont mémorisés sous `id` (résolus via
/// `v8_isolate_resolve`). Le constructeur `Promise` exécute l'executor immédiatement.
/// L'id voyage dans la "data" associée à la fonction (les callbacks rv8 doivent être sans capture).
pub fn create_promise<'s>(
    scope: &mut rv8::PinScope<'s, '_>,
    id: u64,
) -> Option<rv8::Local<'s, rv8::Value>> {
    let ctx = scope.get_current_context();
    let global = ctx.global(scope);
    let Some(key) = rv8::String::new(scope, "Promise") else {
        return None;
    };
    let Some(ctor_value) = global.get(scope, key.into()) else {
        return None;
    };
    let Ok(ctor) = rv8::Local::<rv8::Function>::try_from(ctor_value) else {
        return None;
    };

    let data = rv8::Number::new(scope, id as f64);
    let executor_fn = rv8::Function::builder(
        |scope: &mut rv8::PinScope, args: rv8::FunctionCallbackArguments, _rv: rv8::ReturnValue| {
            let promise_id = args.data().number_value(scope).unwrap_or(0.0) as u64;
            let resolve = args.get(0);
            let reject = args.get(1);
            if let (Ok(r), Ok(j)) = (
                rv8::Local::<rv8::Function>::try_from(resolve),
                rv8::Local::<rv8::Function>::try_from(reject),
            ) {
                let rg = rv8::Global::new(scope, r);
                let jg = rv8::Global::new(scope, j);
                TL.with(|t| {
                    if let Some(c) = t.borrow_mut().as_mut() {
                        c.promises.insert(promise_id, (rg, jg));
                    }
                });
            }
        },
    )
    .data(data.into())
    .build(scope)?;

    let Some(promise) = ctor.new_instance(scope, &[executor_fn.into()]) else {
        return None;
    };
    Some(promise.into())
}

/// Résout (`ok = true`) ou rejette la Promise enregistrée sous `id`.
pub fn resolve_promise(scope: &mut rv8::PinScope, id: u64, ok: bool, payload: &[u8]) {
    let resolvers = TL.with(|t| t.borrow_mut().as_mut().and_then(|c| c.promises.remove(&id)));
    let Some((resolve, reject)) = resolvers else {
        return;
    };

    rv8::tc_scope!(let tc, scope);
    let value_v = crate::codec::decode_value(payload).unwrap_or(crate::codec::V8Value::Undefined);
    let value = crate::adapt::to_local(tc, &value_v);
    let recv: rv8::Local<rv8::Value> = rv8::undefined(tc).into();
    let func = rv8::Local::new(tc, if ok { &resolve } else { &reject });
    func.call(tc, recv, &[value]);
    tc.perform_microtask_checkpoint();
}

// ---- exécution ----------------------------------------------------------------------------------
pub fn run_script(
    scope: &mut rv8::PinScope,
    shared: &Shared,
    source: &str,
    origin: &str,
    module: bool,
) -> Outcome {
    rv8::tc_scope!(let tc, scope);
    if module {
        let name = origin.strip_prefix("./").unwrap_or(origin).to_string();
        add_module(name.clone(), source.to_string());
        let Some(m) = compile_named(tc, &name, source) else {
            return Outcome::Done(Err(describe_exception(tc, shared)));
        };
        let g = rv8::Global::new(tc, m);
        TL.with(|t| {
            if let Some(c) = t.borrow_mut().as_mut() {
                c.modules.insert(name.clone(), g);
            }
        });
        if m.instantiate_module(tc, module_resolver).is_none() {
            return Outcome::Done(Err(describe_exception(tc, shared)));
        }
        return match m.evaluate(tc) {
            Some(v) => {
                if let Ok(p) = rv8::Local::<rv8::Promise>::try_from(v) {
                    // Les modules renvoient toujours une promesse (top-level await) ; leur valeur est `undefined`.
                    return match settle(tc, p.into()) {
                        Outcome::Done(Ok(_)) => Outcome::Done(Ok(String::new())),
                        o => o,
                    };
                }
                Outcome::Done(Ok(String::new()))
            }
            None => Outcome::Done(Err(describe_exception(tc, shared))),
        };
    }

    let Some(src) = rv8::String::new(tc, source) else {
        return Outcome::Done(Err(JsError::invalid("source too large")));
    };
    let name = rv8::String::new(tc, origin).unwrap();
    let org = rv8::ScriptOrigin::new(
        tc,
        name.into(),
        0,
        0,
        false,
        0,
        None,
        false,
        false,
        false,
        None,
    );
    let Some(script) = rv8::Script::compile(tc, src, Some(&org)) else {
        return Outcome::Done(Err(describe_exception(tc, shared)));
    };
    match script.run(tc) {
        Some(v) => settle(tc, v),
        None => Outcome::Done(Err(describe_exception(tc, shared))),
    }
}

/// Appelle une fonction avec des arguments encodés par le codec binaire (pas de JSON).
pub fn run_call(scope: &mut rv8::PinScope, shared: &Shared, target: &str, args: &[u8]) -> Outcome {
    rv8::tc_scope!(let tc, scope);
    let (holder, f) = match resolve_target(tc, target) {
        Ok(v) => v,
        Err(e) => return Outcome::Done(Err(e)),
    };

    let argv = match decode_argv(tc, args) {
        Ok(argv) => argv,
        Err(e) => return Outcome::Done(Err(e)),
    };

    match f.call(tc, holder.into(), &argv) {
        Some(v) => settle(tc, v),
        None => Outcome::Done(Err(describe_exception(tc, shared))),
    }
}

/// Résout `target` (`"fn"`, `"a.b.fn"` ou `"module::export"`) en (receiver, fonction).
fn resolve_target<'s>(
    tc: &mut rv8::PinScope<'s, '_>,
    target: &str,
) -> Result<(rv8::Local<'s, rv8::Object>, rv8::Local<'s, rv8::Function>), JsError> {
    let ctx = tc.get_current_context();

    let (root, path): (rv8::Local<rv8::Object>, &str) =
        if let Some((m, f)) = target.split_once("::") {
            let g = TL.with(|t| {
                t.borrow().as_ref().and_then(|c| {
                    c.modules
                        .get(m.strip_prefix("./").unwrap_or(m))
                        .map(|g| rv8::Local::new(tc, g))
                })
            });
            let Some(module) = g else {
                return Err(JsError::missing(format!("module '{m}' is not loaded")));
            };
            let ns = module.get_module_namespace();
            let Ok(obj) = rv8::Local::<rv8::Object>::try_from(ns) else {
                return Err(JsError::missing(format!("module '{m}' is not evaluated")));
            };
            (obj, f)
        } else {
            (ctx.global(tc), target)
        };

    let mut holder = root;
    let mut func: Option<rv8::Local<rv8::Value>> = None;
    let parts: Vec<&str> = path.split('.').collect();
    for (i, p) in parts.iter().enumerate() {
        let k = rv8::String::new(tc, p).unwrap();
        let Some(v) = holder.get(tc, k.into()) else {
            return Err(JsError::missing(format!("cannot read '{p}' in '{target}'")));
        };
        if i + 1 == parts.len() {
            func = Some(v);
        } else {
            match rv8::Local::<rv8::Object>::try_from(v) {
                Ok(o) => holder = o,
                Err(_) => {
                    return Err(JsError::missing(format!(
                        "'{p}' is not an object in '{target}'"
                    )))
                }
            }
        }
    }
    let Some(Ok(f)) = func.map(rv8::Local::<rv8::Function>::try_from) else {
        return Err(JsError::missing(format!("'{target}' is not a function")));
    };
    Ok((holder, f))
}

/// Définit `obj[name]` sur l'objet JS `handle` (handle `0` = `globalThis`), valeur décodée du codec.
pub fn set_property(
    scope: &mut rv8::PinScope,
    shared: &Shared,
    handle: u64,
    name: &str,
    bytes: &[u8],
) {
    rv8::tc_scope!(let tc, scope);
    if handle != 0 {
        shared.log(
            LVL_WARN,
            format!("set_property: unsupported object handle {handle}"),
        );
        return;
    }
    match crate::codec::decode_value(bytes) {
        Ok(value) => {
            let local = crate::adapt::to_local(tc, &value);
            let g = tc.get_current_context().global(tc);
            if let Some(k) = rv8::String::new(tc, name) {
                g.set(tc, k.into(), local);
            }
        }
        Err(e) => shared.log(LVL_ERROR, format!("set_property('{name}'): {e}")),
    }
}

/// Lit `obj[name]` sur l'objet JS `handle` (handle `0` = `globalThis`).
pub fn run_get_property(
    scope: &mut rv8::PinScope,
    shared: &Shared,
    handle: u64,
    name: &str,
) -> Outcome {
    rv8::tc_scope!(let tc, scope);
    if handle != 0 {
        return Outcome::Done(Err(JsError::invalid(format!(
            "unsupported object handle {handle}"
        ))));
    }
    let global = tc.get_current_context().global(tc);
    let Some(key) = rv8::String::new(tc, name) else {
        return Outcome::Done(Err(JsError::invalid("invalid property name")));
    };
    match global.get(tc, key.into()) {
        Some(v) => settle(tc, v),
        None => Outcome::Done(Err(describe_exception(tc, shared))),
    }
}

/// Exécute les timers échus. Renvoie le nombre exécuté.
pub fn run_due_timers(scope: &mut rv8::PinScope, shared: &Shared) -> usize {
    let now = Instant::now();
    let due: Vec<Timer> = TL.with(|t| {
        let mut b = t.borrow_mut();
        let Some(c) = b.as_mut() else {
            return Vec::new();
        };
        let (due, rest): (Vec<_>, Vec<_>) = std::mem::take(&mut c.timers)
            .into_iter()
            .partition(|x| x.due <= now);
        c.timers = rest;
        due
    });
    let n = due.len();
    for mut t in due {
        {
            rv8::tc_scope!(let tc, scope);
            let f = rv8::Local::new(tc, &t.func);
            let recv: rv8::Local<rv8::Value> = rv8::undefined(tc).into();
            let args: Vec<_> = t.args.iter().map(|a| rv8::Local::new(tc, a)).collect();
            if f.call(tc, recv, &args).is_none() {
                let e = describe_exception(tc, shared);
                shared.log(LVL_ERROR, format!("Uncaught (timer): {e}"));
            }
        }
        if let Some(iv) = t.interval {
            let alive = TL.with(|c| {
                c.borrow_mut()
                    .as_mut()
                    .map(|c| !c.cancelled.remove(&t.id))
                    .unwrap_or(false)
            });
            if alive {
                t.due = Instant::now() + iv;
                TL.with(|c| {
                    if let Some(c) = c.borrow_mut().as_mut() {
                        c.timers.push(t);
                    }
                });
            }
        } else {
            TL.with(|c| {
                if let Some(c) = c.borrow_mut().as_mut() {
                    c.cancelled.remove(&t.id);
                }
            });
        }
    }
    n
}
