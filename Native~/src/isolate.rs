//! Cycle de vie d'un isolate : thread dédié, boucle d'événements, watchdog, pause, profil.

use crate::js::{self, Outcome};
use crate::shared::*;
use cpu_time::ThreadTime;
use std::ffi::c_void;
use std::sync::atomic::Ordering;
use std::sync::mpsc::{channel, RecvTimeoutError};
use std::sync::{Arc, Once};
use std::time::{Duration, Instant};

pub const FLAG_FORCE_JITLESS: u32 = 1;

static INIT: Once = Once::new();
static JITLESS: std::sync::atomic::AtomicBool = std::sync::atomic::AtomicBool::new(false);

pub fn jitless_active() -> bool {
    JITLESS.load(Ordering::SeqCst)
}

/// Initialise V8 une seule fois par processus. `--jitless` est un flag GLOBAL : obligatoire sur
/// iOS / visionOS (pas de pages RWX), optionnel ailleurs. Il doit être posé avant `V8::initialize`.
pub fn init_v8(force_jitless: bool) {
    INIT.call_once(|| {
        let jitless = force_jitless
            || cfg!(any(
                target_os = "ios",
                target_os = "tvos",
                target_os = "visionos"
            ));
        if jitless {
            rv8::V8::set_flags_from_string("--jitless");
        }
        // Le flag --stack-size n'est pas touché : le thread isolate a sa propre pile (voir spawn).
        let platform = rv8::new_default_platform(0, false).make_shared();
        rv8::V8::initialize_platform(platform);
        rv8::V8::initialize();
        JITLESS.store(jitless, Ordering::SeqCst);
    });
}

// ---- profil -------------------------------------------------------------------------------------
fn sample(shared: &Shared, cpu: &ThreadTime, isolate: Option<&mut rv8::Isolate>) {
    let cpu_ns = cpu.elapsed().as_nanos() as u64;
    shared.stats.cpu_time_ns.store(cpu_ns, Ordering::Relaxed);
    {
        let mut w = lock(&shared.stats.window);
        let now = Instant::now();
        match *w {
            Some((t0, c0)) if now.duration_since(t0) >= Duration::from_millis(500) => {
                let wall = now.duration_since(t0).as_nanos().max(1) as f64;
                let usage = (cpu_ns.saturating_sub(c0) as f64 / wall) * 10_000.0;
                shared
                    .stats
                    .cpu_usage_x100
                    .store(usage as u64, Ordering::Relaxed);
                *w = Some((now, cpu_ns));
            }
            None => *w = Some((now, cpu_ns)),
            _ => {}
        }
    }
    if let Some(iso) = isolate {
        let h = iso.get_heap_statistics();
        let s = &shared.stats;
        s.heap_used
            .store(h.used_heap_size() as u64, Ordering::Relaxed);
        s.heap_total
            .store(h.total_heap_size() as u64, Ordering::Relaxed);
        s.heap_limit
            .store(h.heap_size_limit() as u64, Ordering::Relaxed);
        s.heap_physical
            .store(h.total_physical_size() as u64, Ordering::Relaxed);
        s.external
            .store(h.external_memory() as u64, Ordering::Relaxed);
        s.malloced
            .store(h.malloced_memory() as u64, Ordering::Relaxed);
        s.peak_malloced
            .store(h.peak_malloced_memory() as u64, Ordering::Relaxed);
        s.contexts
            .store(h.number_of_native_contexts() as u64, Ordering::Relaxed);
    }
}

thread_local! {
    static CPU: std::cell::RefCell<Option<ThreadTime>> = const { std::cell::RefCell::new(None) };
}

// ---- interruptions (pause « dure » + échantillonnage pendant un script) --------------------------
unsafe extern "C" fn on_interrupt(mut isolate: rv8::UnsafeRawIsolatePtr, data: *mut c_void) {
    // `data` est un `Arc<Shared>` prêté par `request_interrupt`.
    let shared: Arc<Shared> = Arc::from_raw(data as *const Shared);
    let iso = rv8::Isolate::ref_from_raw_isolate_ptr_mut(&mut isolate);
    CPU.with(|c| {
        if let Some(cpu) = c.borrow().as_ref() {
            sample(&shared, cpu, Some(iso));
        }
    });
    // Bloque ici (au milieu du JS, même dans un `while(true){}`) tant que la pause est active.
    shared.wait_while_paused();
}

pub fn request_interrupt(shared: &Arc<Shared>) -> bool {
    let h = lock(&shared.handle);
    match h.as_ref() {
        Some(h) => {
            let raw = Arc::into_raw(shared.clone()) as *mut c_void;
            if !h.request_interrupt(on_interrupt, raw) {
                // Isolate déjà détruit : on reprend la référence prêtée.
                unsafe { drop(Arc::from_raw(raw as *const Shared)) };
                return false;
            }
            true
        }
        None => false,
    }
}

// ---- limite mémoire -----------------------------------------------------------------------------
unsafe extern "C" fn near_heap_limit(data: *mut c_void, current: usize, _initial: usize) -> usize {
    let shared = &*(data as *const Shared);
    shared.terminate("heap limit exceeded (out of memory)");
    // On laisse un peu d'air pour que V8 déroule proprement au lieu d'abort() tout le processus.
    current + 16 * 1024 * 1024
}

// ---- watchdog -----------------------------------------------------------------------------------
fn watchdog(shared: Arc<Shared>) {
    let mut last_sample = Instant::now();
    loop {
        let mut e = lock(&shared.exec);
        let (g, _) = shared
            .wd_cv
            .wait_timeout(e, Duration::from_millis(5))
            .unwrap_or_else(|x| x.into_inner());
        e = g;
        if shared.shutdown.load(Ordering::SeqCst) {
            return;
        }
        if !e.active {
            continue;
        }
        if let Some(t) = e.timeout {
            if e.active_elapsed() > t && e.reason.is_none() {
                e.reason = Some(format!("timeout after {} ms", t.as_millis()));
                e.timeout_ms = Some(t.as_millis() as u64);
                shared.stats.timeouts.fetch_add(1, Ordering::Relaxed);
                if let Some(h) = lock(&shared.handle).as_ref() {
                    h.terminate_execution();
                }
            }
        }
        drop(e);
        // Échantillonnage du profil pendant un script long (le thread est occupé).
        if last_sample.elapsed() >= Duration::from_millis(250) {
            last_sample = Instant::now();
            request_interrupt(&shared);
        }
    }
}

// ---- boucle de l'isolate ------------------------------------------------------------------------
fn finish_exec(
    shared: &Shared,
    isolate: &mut rv8::Isolate,
    started: Instant,
    cpu0: u64,
    cpu: &ThreadTime,
    ok: bool,
) {
    {
        let mut e = lock(&shared.exec);
        e.active = false;
    }
    // Plus aucun terminate() ne peut arriver (le watchdog vérifie `active` sous verrou) : on purge.
    isolate.cancel_terminate_execution();
    shared.running.store(false, Ordering::SeqCst);
    let s = &shared.stats;
    s.evals_total.fetch_add(1, Ordering::Relaxed);
    if !ok {
        s.evals_failed.fetch_add(1, Ordering::Relaxed);
    }
    s.last_eval_ns
        .store(started.elapsed().as_nanos() as u64, Ordering::Relaxed);
    s.last_eval_cpu_ns.store(
        (cpu.elapsed().as_nanos() as u64).saturating_sub(cpu0),
        Ordering::Relaxed,
    );
    shared.refresh_state();
}

fn thread_main(shared: Arc<Shared>, rx: CommandRx, max_heap: u64, force_jitless: bool) {
    let cpu = ThreadTime::now();
    CPU.with(|c| *c.borrow_mut() = Some(ThreadTime::now()));
    init_v8(force_jitless);

    let mut params = rv8::CreateParams::default();
    if max_heap > 0 {
        params = params.heap_limits(0, max_heap as usize);
    }
    let mut isolate = rv8::Isolate::new(params);
    *lock(&shared.handle) = Some(isolate.thread_safe_handle());
    isolate.add_near_heap_limit_callback(near_heap_limit, Arc::as_ptr(&shared) as *mut c_void);
    isolate.set_host_import_module_dynamically_callback(js::dynamic_import);

    js::install_ctx(shared.clone());

    let context: rv8::Global<rv8::Context> = {
        rv8::scope!(let hs, &mut isolate);
        let ctx = rv8::Context::new(hs, Default::default());
        let cs = &mut rv8::ContextScope::new(hs, ctx);
        js::install_globals(cs);
        rv8::Global::new(cs, ctx)
    };

    // Watchdog dédié (timeouts + échantillonnage pendant un script).
    let wd = {
        let s = shared.clone();
        std::thread::Builder::new()
            .name(format!("v8-watchdog-{}", shared.id))
            .spawn(move || watchdog(s))
            .ok()
    };

    shared.refresh_state();
    sample(&shared, &cpu, Some(&mut isolate));
    let mut last_idle_sample = Instant::now();

    'main: loop {
        shared.wait_while_paused();
        if shared.shutdown.load(Ordering::SeqCst) {
            break;
        }

        // Attend une commande, un timer ou 100 ms (échantillonnage du profil à vide).
        let mut wait = Duration::from_millis(100);
        if let Some(due) = js::next_timer_due() {
            wait = wait.min(due.saturating_duration_since(Instant::now()));
        }
        if js::has_pending() {
            wait = wait.min(Duration::from_millis(2));
        }
        let cmd = match rx.recv_timeout(wait) {
            Ok(c) => {
                shared.pending_commands.fetch_sub(1, Ordering::SeqCst);
                Some(c)
            }
            Err(RecvTimeoutError::Timeout) => None,
            Err(RecvTimeoutError::Disconnected) => break 'main,
        };

        if let Some(cmd) = cmd {
            match cmd {
                Command::Shutdown => break 'main,
                Command::AddModule { name, source } => js::add_module(name, source),
                Command::SetProperty {
                    handle,
                    name,
                    value,
                } => {
                    with_scope(&mut isolate, &context, |s| {
                        js::set_property(s, &shared, handle, &name, &value)
                    });
                }
                Command::GetProperty {
                    ticket,
                    handle,
                    name,
                    timeout,
                } => {
                    run_command(
                        &shared,
                        &mut isolate,
                        &context,
                        &cpu,
                        ticket,
                        timeout,
                        |s, sh| js::run_get_property(s, sh, handle, &name),
                    );
                }
                Command::ResolvePromise {
                    promise_id,
                    ok,
                    payload,
                } => {
                    let started = Instant::now();
                    let cpu0 = cpu.elapsed().as_nanos() as u64;
                    begin(&shared, shared.default_timeout);
                    with_scope(&mut isolate, &context, |s| {
                        js::resolve_promise(s, promise_id, ok, &payload);
                    });
                    finish_exec(&shared, &mut isolate, started, cpu0, &cpu, true);
                }
                Command::AddClass {
                    name,
                    ctor_id,
                    statics,
                } => {
                    with_scope(&mut isolate, &context, |s| {
                        js::add_class(s, &name, ctor_id, &statics);
                    });
                }
                Command::RemoveClass { name } => {
                    with_scope(&mut isolate, &context, |s| {
                        js::remove_class(s, &name);
                    });
                }
                Command::DefineModule { name, names } => {
                    with_scope(&mut isolate, &context, |s| {
                        js::define_module(s, &name, &names);
                    });
                }
                Command::SetExport {
                    module,
                    name,
                    value,
                } => {
                    with_scope(&mut isolate, &context, |s| {
                        js::set_module_export(s, &shared, &module, &name, &value);
                    });
                }
                Command::GetExport {
                    ticket,
                    module,
                    name,
                    timeout,
                } => {
                    run_command(
                        &shared,
                        &mut isolate,
                        &context,
                        &cpu,
                        ticket,
                        timeout,
                        |s, sh| js::get_module_export(s, sh, &module, &name),
                    );
                }
                Command::CallHandle {
                    ticket,
                    handle,
                    args,
                    timeout,
                } => {
                    run_command(
                        &shared,
                        &mut isolate,
                        &context,
                        &cpu,
                        ticket,
                        timeout,
                        |s, sh| js::run_call_handle(s, sh, handle, &args),
                    );
                }
                Command::Eval {
                    ticket,
                    source,
                    origin,
                    module,
                    timeout,
                } => {
                    run_command(
                        &shared,
                        &mut isolate,
                        &context,
                        &cpu,
                        ticket,
                        timeout,
                        |s, sh| js::run_script(s, sh, &source, &origin, module),
                    );
                }
                Command::Call {
                    ticket,
                    target,
                    args,
                    timeout,
                } => {
                    run_command(
                        &shared,
                        &mut isolate,
                        &context,
                        &cpu,
                        ticket,
                        timeout,
                        |s, sh| js::run_call(s, sh, &target, &args),
                    );
                }
            }
        }

        // Timers échus + promesses en attente.
        if js::next_timer_due()
            .map(|d| d <= Instant::now())
            .unwrap_or(false)
        {
            let started = Instant::now();
            let cpu0 = cpu.elapsed().as_nanos() as u64;
            begin(&shared, shared.default_timeout);
            with_scope(&mut isolate, &context, |s| {
                js::run_due_timers(s, &shared);
            });
            finish_exec(&shared, &mut isolate, started, cpu0, &cpu, true);
        }
        if js::has_pending() {
            let done = with_scope(&mut isolate, &context, |s| {
                s.perform_microtask_checkpoint();
                js::poll_pending(s)
            });
            for (ticket, _t0, r) in done {
                match r {
                    Ok(p) => shared.result(ticket, true, p),
                    Err(e) => shared.fail(ticket, e),
                }
            }
        }

        if last_idle_sample.elapsed() >= Duration::from_millis(100) {
            last_idle_sample = Instant::now();
            sample(&shared, &cpu, Some(&mut isolate));
        }
    }

    // ---- teardown : Global -> contexte -> isolate -------------------------------------------------
    shared.set_state(STATE_DISPOSING);
    shared.shutdown.store(true, Ordering::SeqCst);
    shared.wd_cv.notify_all();
    js::drop_ctx();
    drop(context);
    *lock(&shared.handle) = None;
    drop(isolate);
    if let Some(w) = wd {
        let _ = w.join();
    }
    shared.set_state(STATE_DISPOSED);
    *lock(&shared.done) = true;
    shared.done_cv.notify_all();
}

fn begin(shared: &Shared, timeout: Option<Duration>) {
    lock(&shared.exec).begin(timeout);
    shared.running.store(true, Ordering::SeqCst);
    shared.refresh_state();
}

fn with_scope<R>(
    isolate: &mut rv8::Isolate,
    ctx: &rv8::Global<rv8::Context>,
    f: impl FnOnce(&mut rv8::PinScope) -> R,
) -> R {
    rv8::scope!(let hs, isolate);
    let local = rv8::Local::new(hs, ctx);
    let mut cs = rv8::ContextScope::new(hs, local);
    f(&mut cs)
}

fn run_command(
    shared: &Arc<Shared>,
    isolate: &mut rv8::Isolate,
    ctx: &rv8::Global<rv8::Context>,
    cpu: &ThreadTime,
    ticket: u64,
    timeout: Option<Duration>,
    f: impl FnOnce(&mut rv8::PinScope, &Shared) -> Outcome,
) {
    let started = Instant::now();
    let cpu0 = cpu.elapsed().as_nanos() as u64;
    begin(shared, timeout);
    let out = with_scope(isolate, ctx, |s| f(s, shared));
    let ok = match out {
        Outcome::Done(Ok(p)) => {
            shared.result(ticket, true, p);
            true
        }
        Outcome::Done(Err(e)) => {
            shared.fail(ticket, e);
            false
        }
        Outcome::Pending(p) => {
            js::push_pending(ticket, p);
            true
        }
    };
    finish_exec(shared, isolate, started, cpu0, cpu, ok);
    sample(shared, cpu, Some(isolate));
}

// ---- création -----------------------------------------------------------------------------------
pub fn spawn(
    id: u64,
    name: &str,
    max_heap: u64,
    default_timeout_ms: u32,
    flags: u32,
) -> Result<Arc<Shared>, String> {
    let (tx, rx) = channel();
    let force = flags & FLAG_FORCE_JITLESS != 0;
    // Si V8 est déjà initialisé, le mode jitless effectif est celui du premier isolate.
    let jitless = if INIT.is_completed() {
        jitless_active()
    } else {
        force
            || cfg!(any(
                target_os = "ios",
                target_os = "tvos",
                target_os = "visionos"
            ))
    };
    let timeout =
        (default_timeout_ms > 0).then(|| Duration::from_millis(default_timeout_ms as u64));
    let shared = Shared::new(id, jitless, timeout, tx);
    let s2 = shared.clone();
    std::thread::Builder::new()
        .name(if name.is_empty() {
            format!("v8-isolate-{id}")
        } else {
            format!("v8-{name}")
        })
        .stack_size(8 * 1024 * 1024)
        .spawn(move || {
            let guard = s2.clone();
            let r = std::panic::catch_unwind(std::panic::AssertUnwindSafe(|| {
                thread_main(s2, rx, max_heap, force)
            }));
            if r.is_err() {
                guard.log(LVL_ERROR, "isolate thread panicked");
                guard.set_state(STATE_FAULTED);
                guard.shutdown.store(true, Ordering::SeqCst);
                *lock(&guard.done) = true;
                guard.done_cv.notify_all();
            }
        })
        .map_err(|e| e.to_string())?;
    Ok(shared)
}

pub fn pause(shared: &Arc<Shared>) {
    {
        let mut p = lock(&shared.paused);
        if *p {
            return;
        }
        *p = true;
        let mut e = lock(&shared.exec);
        if e.paused_since.is_none() {
            e.paused_since = Some(Instant::now());
        }
    }
    shared.refresh_state();
    // Si un script tourne, on l'interrompt « de force » : la callback bloque sur la condvar.
    if shared.running.load(Ordering::SeqCst) {
        request_interrupt(shared);
    }
}

pub fn resume(shared: &Arc<Shared>) {
    {
        let mut p = lock(&shared.paused);
        if !*p {
            return;
        }
        *p = false;
        let mut e = lock(&shared.exec);
        if let Some(s) = e.paused_since.take() {
            e.paused_total += s.elapsed();
        }
    }
    shared.pause_cv.notify_all();
    shared.refresh_state();
}

pub fn dispose(shared: &Arc<Shared>) {
    shared.set_state(STATE_DISPOSING);
    shared.shutdown.store(true, Ordering::SeqCst);
    {
        let mut p = lock(&shared.paused);
        *p = false;
    }
    shared.pause_cv.notify_all();
    shared.wd_cv.notify_all();
    shared.terminate("isolate disposed");
    shared.send(Command::Shutdown);
    *lock(&shared.tx) = None;
}
