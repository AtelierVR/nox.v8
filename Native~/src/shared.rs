//! État partagé entre le thread appelant (Unity), le thread de l'isolate et son watchdog.
//! Tout ce qui est ici est `Send + Sync` ; rien ne touche V8 directement.

use std::collections::{HashMap, VecDeque};
use std::sync::atomic::{AtomicBool, AtomicU32, AtomicU64, Ordering};
use std::sync::mpsc::{Receiver, Sender};
use std::sync::{Arc, Condvar, Mutex, MutexGuard};
use std::time::{Duration, Instant, SystemTime, UNIX_EPOCH};

// ---- états (miroir de V8IsolateState côté C#) ---------------------------------------------------
pub const STATE_STARTING: u32 = 0;
pub const STATE_IDLE: u32 = 1;
pub const STATE_RUNNING: u32 = 2;
pub const STATE_PAUSED: u32 = 3;
pub const STATE_DISPOSING: u32 = 4;
pub const STATE_DISPOSED: u32 = 5;
pub const STATE_FAULTED: u32 = 6;

// ---- événements ---------------------------------------------------------------------------------
pub const EV_LOG: u32 = 1;
pub const EV_RESULT: u32 = 2;
pub const EV_STATE: u32 = 3;
pub const EV_EVENT: u32 = 4;

pub const LVL_LOG: u32 = 0;
pub const LVL_INFO: u32 = 1;
pub const LVL_WARN: u32 = 2;
pub const LVL_ERROR: u32 = 3;
pub const LVL_DEBUG: u32 = 4;

pub const ERR_NONE: u32 = 0;
pub const ERR_RUNTIME: u32 = 1;
pub const ERR_MISSING: u32 = 2;
pub const ERR_INVALID: u32 = 3;
pub const ERR_TIMEOUT: u32 = 4;

/// Nature d'une erreur remontée à l'hôte. Les valeurs sont dupliquées côté C# (`V8ErrorKind`).
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum ErrKind {
    /// Exception JavaScript (TypeError, RangeError...) ou erreur interne.
    Runtime,
    /// La cible appelée n'existe pas (export absent, propriété absente, handle expiré).
    Missing,
    /// Valeur d'entrée refusée par le codec ou le moteur (payload binaire, taille, nom vide...).
    Invalid,
    /// Le watchdog a interrompu l'exécution.
    Timeout,
}

impl ErrKind {
    pub fn code(self) -> u32 {
        match self {
            ErrKind::Runtime => ERR_RUNTIME,
            ErrKind::Missing => ERR_MISSING,
            ErrKind::Invalid => ERR_INVALID,
            ErrKind::Timeout => ERR_TIMEOUT,
        }
    }
}

/// Erreur typée : le type permet à l'hôte de filtrer sans lire le message.
#[derive(Clone, Debug)]
pub struct JsError {
    pub kind: ErrKind,
    /// Valeur associée au type (délai dépassé en ms pour un timeout, 0 sinon).
    pub code: i64,
    pub message: String,
}

impl JsError {
    pub fn runtime(message: impl Into<String>) -> Self {
        Self {
            kind: ErrKind::Runtime,
            code: 0,
            message: message.into(),
        }
    }

    pub fn missing(message: impl Into<String>) -> Self {
        Self {
            kind: ErrKind::Missing,
            code: 0,
            message: message.into(),
        }
    }

    pub fn invalid(message: impl Into<String>) -> Self {
        Self {
            kind: ErrKind::Invalid,
            code: 0,
            message: message.into(),
        }
    }

    pub fn timeout(message: impl Into<String>, timeout_ms: u64) -> Self {
        Self {
            kind: ErrKind::Timeout,
            code: timeout_ms as i64,
            message: message.into(),
        }
    }
}

impl From<String> for JsError {
    fn from(message: String) -> Self {
        JsError::runtime(message)
    }
}

impl From<&str> for JsError {
    fn from(message: &str) -> Self {
        JsError::runtime(message)
    }
}

impl std::fmt::Display for JsError {
    fn fmt(&self, f: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        f.write_str(&self.message)
    }
}

/// Nombre maximal d'événements en attente (les plus vieux logs sont jetés, jamais les résultats).
const MAX_EVENTS: usize = 20_000;

#[derive(Clone, Debug)]
pub struct Event {
    pub kind: u32,
    pub level: u32,
    pub ticket: u64,
    pub ok: i32,
    pub time_ms: u64,
    pub err: u32,
    pub code: i64,
    pub payload: String,
}

pub fn now_ms() -> u64 {
    SystemTime::now()
        .duration_since(UNIX_EPOCH)
        .map(|d| d.as_millis() as u64)
        .unwrap_or(0)
}

// ---- commandes envoyées au thread ---------------------------------------------------------------
/// Commande envoyée au thread de l'isolate. Les valeurs d'échange (arguments, globals) sont
/// encodées par le codec binaire (`codec.rs`), jamais du JSON.
pub enum Command {
    /// Exécute un script classique ou un module ES (`module == true`).
    Eval {
        ticket: u64,
        source: String,
        origin: String,
        module: bool,
        timeout: Option<Duration>,
    },
    /// Déclare un module synthétique (liaisons écrites par l'hôte).
    DefineModule {
        name: String,
        names: Vec<String>,
    },
    /// Met à jour la valeur d'un export d'un module synthétique (`codec` binaire).
    SetExport {
        module: String,
        name: String,
        value: Vec<u8>,
    },
    /// Lit la valeur courante d'un export d'un module synthétique.
    GetExport {
        ticket: u64,
        module: String,
        name: String,
        timeout: Option<Duration>,
    },
    /// Appelle une fonction (`"fn"`, `"a.b.fn"` ou `"module::export"`) avec des arguments
    /// encodés en binaire (un `V8Value::Array` = liste d'arguments).
    Call {
        ticket: u64,
        target: String,
        args: Vec<u8>,
        timeout: Option<Duration>,
    },
    /// Enregistre (ou remplace) le source d'un module importable par `import ... from "name"`.
    AddModule {
        name: String,
        source: String,
    },
    /// `obj[name] = value` sur l'objet JS `handle` (handle `0` = `globalThis`).
    SetProperty {
        handle: u64,
        name: String,
        value: Vec<u8>,
    },
    /// Lit `obj[name]` sur l'objet JS `handle` et renvoie la valeur via le ticket.
    GetProperty {
        ticket: u64,
        handle: u64,
        name: String,
        timeout: Option<Duration>,
    },
    /// Résout (`ok = true`) ou rejette une Promise JS créée pour une Task/UniTask C#.
    ResolvePromise {
        promise_id: u64,
        ok: bool,
        payload: Vec<u8>,
    },
    /// Crée une classe JS (constructeur + statiques) sur `globalThis`.
    AddClass {
        name: String,
        ctor_id: u64,
        statics: Vec<(String, u64)>,
    },
    /// Retire une classe JS de `globalThis`.
    RemoveClass {
        name: String,
    },
    /// Appelle une fonction JS retenue par un handle (UnityEvent → callback JS).
    CallHandle {
        ticket: u64,
        handle: u64,
        args: Vec<u8>,
        timeout: Option<Duration>,
    },
    Shutdown,
}

// ---- chrono d'exécution (watchdog) --------------------------------------------------------------
#[derive(Default)]
pub struct Exec {
    pub active: bool,
    pub started: Option<Instant>,
    pub timeout: Option<Duration>,
    /// Temps cumulé passé en pause depuis la création de l'isolate (hors pause en cours).
    pub paused_total: Duration,
    pub paused_since: Option<Instant>,
    pub paused_at_start: Duration,
    /// Pourquoi on a demandé la terminaison (timeout, terminate(), heap limit...).
    pub reason: Option<String>,
    /// Délai effectif quand la terminaison vient du watchdog (ms).
    pub timeout_ms: Option<u64>,
}

impl Exec {
    fn paused_now(&self) -> Duration {
        self.paused_total + self.paused_since.map(|s| s.elapsed()).unwrap_or_default()
    }
    /// Durée d'exécution « utile » : le temps passé en pause ne compte pas dans le timeout.
    pub fn active_elapsed(&self) -> Duration {
        match self.started {
            Some(s) => s
                .elapsed()
                .saturating_sub(self.paused_now().saturating_sub(self.paused_at_start)),
            None => Duration::ZERO,
        }
    }
    pub fn begin(&mut self, timeout: Option<Duration>) {
        self.active = true;
        self.started = Some(Instant::now());
        self.timeout = timeout;
        self.paused_at_start = self.paused_now();
        self.reason = None;
        self.timeout_ms = None;
    }
}

// ---- statistiques -------------------------------------------------------------------------------
#[derive(Default)]
pub struct Stats {
    pub cpu_time_ns: AtomicU64,
    pub heap_used: AtomicU64,
    pub heap_total: AtomicU64,
    pub heap_limit: AtomicU64,
    pub heap_physical: AtomicU64,
    pub external: AtomicU64,
    pub malloced: AtomicU64,
    pub peak_malloced: AtomicU64,
    pub contexts: AtomicU64,
    pub evals_total: AtomicU64,
    pub evals_failed: AtomicU64,
    pub timeouts: AtomicU64,
    pub last_eval_ns: AtomicU64,
    pub last_eval_cpu_ns: AtomicU64,
    /// cpu_usage * 100 (pourcentage d'un cœur, fenêtre glissante).
    pub cpu_usage_x100: AtomicU64,
    pub window: Mutex<Option<(Instant, u64)>>,
}

// ---- l'isolate vu de l'extérieur ----------------------------------------------------------------
pub struct Shared {
    pub id: u64,
    pub created: Instant,
    pub jitless: bool,
    pub default_timeout: Option<Duration>,

    pub state: AtomicU32,
    pub shutdown: AtomicBool,
    pub running: AtomicBool,
    pub next_ticket: AtomicU64,

    pub events: Mutex<VecDeque<Event>>,
    pub tx: Mutex<Option<Sender<Command>>>,
    pub pending_commands: AtomicU64,

    pub paused: Mutex<bool>,
    pub pause_cv: Condvar,

    pub exec: Mutex<Exec>,
    pub wd_cv: Condvar,
    pub handle: Mutex<Option<rv8::IsolateHandle>>,

    pub stats: Stats,
    pub done: Mutex<bool>,
    pub done_cv: Condvar,
}

pub fn lock<T>(m: &Mutex<T>) -> MutexGuard<'_, T> {
    m.lock().unwrap_or_else(|e| e.into_inner())
}

impl Shared {
    pub fn new(
        id: u64,
        jitless: bool,
        default_timeout: Option<Duration>,
        tx: Sender<Command>,
    ) -> Arc<Self> {
        Arc::new(Shared {
            id,
            created: Instant::now(),
            jitless,
            default_timeout,
            state: AtomicU32::new(STATE_STARTING),
            shutdown: AtomicBool::new(false),
            running: AtomicBool::new(false),
            next_ticket: AtomicU64::new(1),
            events: Mutex::new(VecDeque::new()),
            tx: Mutex::new(Some(tx)),
            pending_commands: AtomicU64::new(0),
            paused: Mutex::new(false),
            pause_cv: Condvar::new(),
            exec: Mutex::new(Exec::default()),
            wd_cv: Condvar::new(),
            handle: Mutex::new(None),
            stats: Stats::default(),
            done: Mutex::new(false),
            done_cv: Condvar::new(),
        })
    }

    pub fn push(&self, ev: Event) {
        let mut q = lock(&self.events);
        if q.len() >= MAX_EVENTS {
            if let Some(i) = q.iter().position(|e| e.kind == EV_LOG) {
                q.remove(i);
            }
        }
        q.push_back(ev);
    }

    pub fn log(&self, level: u32, msg: impl Into<String>) {
        self.push(Event {
            kind: EV_LOG,
            level,
            ticket: 0,
            ok: 1,
            time_ms: now_ms(),
            err: ERR_NONE,
            code: 0,
            payload: msg.into(),
        });
    }

    pub fn result(&self, ticket: u64, ok: bool, payload: String) {
        self.push(Event {
            kind: EV_RESULT,
            level: 0,
            ticket,
            ok: ok as i32,
            time_ms: now_ms(),
            err: ERR_NONE,
            code: 0,
            payload,
        });
    }

    /// Remonte une erreur typée pour le ticket donné.
    pub fn fail(&self, ticket: u64, err: JsError) {
        self.push(Event {
            kind: EV_RESULT,
            level: 0,
            ticket,
            ok: 0,
            time_ms: now_ms(),
            err: err.kind.code(),
            code: err.code,
            payload: err.message,
        });
    }

    pub fn emit(&self, name: &str, args_json: String) {
        self.push(Event {
            kind: EV_EVENT,
            level: 0,
            ticket: 0,
            ok: 1,
            time_ms: now_ms(),
            err: ERR_NONE,
            code: 0,
            payload: format!("{name}\n{args_json}"),
        });
    }

    pub fn set_state(&self, s: u32) {
        if self.state.swap(s, Ordering::SeqCst) != s {
            self.push(Event {
                kind: EV_STATE,
                level: 0,
                ticket: 0,
                ok: 1,
                time_ms: now_ms(),
                err: ERR_NONE,
                code: 0,
                payload: s.to_string(),
            });
        }
    }

    /// Recalcule l'état « vivant » (Idle / Running / Paused) sans écraser Disposing/Disposed/Faulted.
    pub fn refresh_state(&self) {
        let cur = self.state.load(Ordering::SeqCst);
        if cur >= STATE_DISPOSING {
            return;
        }
        let s = if *lock(&self.paused) {
            STATE_PAUSED
        } else if self.running.load(Ordering::SeqCst) {
            STATE_RUNNING
        } else {
            STATE_IDLE
        };
        self.set_state(s);
    }

    pub fn send(&self, cmd: Command) -> bool {
        let tx = lock(&self.tx);
        match tx.as_ref() {
            Some(tx) if tx.send(cmd).is_ok() => {
                self.pending_commands.fetch_add(1, Ordering::SeqCst);
                true
            }
            _ => false,
        }
    }

    /// Bloque le thread courant tant que l'isolate est en pause (ou jusqu'au shutdown).
    pub fn wait_while_paused(&self) {
        let mut p = lock(&self.paused);
        while *p && !self.shutdown.load(Ordering::SeqCst) {
            p = self.pause_cv.wait(p).unwrap_or_else(|e| e.into_inner());
        }
    }

    pub fn set_reason(&self, reason: &str) {
        let mut e = lock(&self.exec);
        if e.reason.is_none() {
            e.reason = Some(reason.to_string());
        }
    }

    pub fn terminate(&self, reason: &str) {
        self.set_reason(reason);
        if let Some(h) = lock(&self.handle).as_ref() {
            h.terminate_execution();
        }
    }
}

pub type Registry = Mutex<HashMap<u64, Arc<Shared>>>;
pub type CommandRx = Receiver<Command>;
