//! `cargo xtask` : compile v8 pour chaque cible et range le binaire dans
//! `<out>/<os>/<arch>/` (ex. windows/x64, linux/x64).
//!
//!   cargo xtask list
//!   cargo xtask build windows-x64
//!   cargo xtask build host
//!
//! Pourquoi pas un build.rs ? Un build.rs s'exécute AVANT la compilation de la lib : il copierait
//! le binaire de la compilation précédente (et rien du tout au premier build).

use std::env;
use std::fs;
use std::path::{Path, PathBuf};
use std::process::{exit, Command};

const LIB: &str = "v8";
/// Relatif à la racine du workspace (le dossier `native/`). Surchargeable avec --out ou V8_OUT.
const DEFAULT_OUT: &str = "../Plugins";

#[derive(Clone, Copy, PartialEq)]
enum Kind {
    Dll,
    So,
    Dylib,
    Static,
}

impl Kind {
    fn file(self) -> String {
        match self {
            Kind::Dll => format!("{LIB}.dll"),
            Kind::So => format!("lib{LIB}.so"),
            Kind::Dylib => format!("lib{LIB}.dylib"),
            Kind::Static => format!("lib{LIB}.a"),
        }
    }

    /// Nom du fichier copié dans Plugins : toujours `v8` + extension (sans préfixe « lib »),
    /// pour que le loader n'ait pas besoin de conditions par plateforme.
    fn out_file(self) -> String {
        match self {
            Kind::Dll => format!("{LIB}.dll"),
            Kind::So => format!("{LIB}.so"),
            Kind::Dylib => format!("{LIB}.dylib"),
            Kind::Static => format!("{LIB}.a"),
        }
    }

    fn crate_type(self) -> &'static str {
        if self == Kind::Static {
            "staticlib"
        } else {
            "cdylib"
        }
    }
}

#[derive(Clone, Copy)]
enum Tool {
    /// `cargo rustc --crate-type …`
    Cargo,
    /// Linux : `cargo rustc` depuis Linux, sinon `cargo zigbuild` (cargo-zigbuild + Zig) depuis Windows/macOS.
    Linux,
    /// `cargo ndk` (ABI Android). Nécessite `cargo install cargo-ndk` et ANDROID_NDK_HOME.
    Ndk(&'static str),
    /// Stable si la cible est disponible via rustup, sinon nightly + -Zbuild-std.
    VisionOs,
}

struct Target {
    name: &'static str,
    os: &'static str,
    arch: &'static str,
    triple: &'static str,
    kind: Kind,
    tool: Tool,
    /// Systèmes hôtes depuis lesquels la cible peut être compilée.
    hosts: &'static [&'static str],
}

const WIN: &[&str] = &["windows"];
const MAC: &[&str] = &["macos"];
const ANY: &[&str] = &["windows", "linux", "macos"];

const TARGETS: &[Target] = &[
    Target {
        name: "windows-x64",
        os: "windows",
        arch: "x64",
        triple: "x86_64-pc-windows-msvc",
        kind: Kind::Dll,
        tool: Tool::Cargo,
        hosts: WIN,
    },
    Target {
        name: "windows-x86",
        os: "windows",
        arch: "x86",
        triple: "i686-pc-windows-msvc",
        kind: Kind::Dll,
        tool: Tool::Cargo,
        hosts: WIN,
    },
    Target {
        name: "windows-arm64",
        os: "windows",
        arch: "arm64",
        triple: "aarch64-pc-windows-msvc",
        kind: Kind::Dll,
        tool: Tool::Cargo,
        hosts: WIN,
    },
    Target {
        name: "linux-x64",
        os: "linux",
        arch: "x64",
        triple: "x86_64-unknown-linux-gnu",
        kind: Kind::So,
        tool: Tool::Linux,
        hosts: ANY,
    },
    Target {
        name: "linux-arm64",
        os: "linux",
        arch: "arm64",
        triple: "aarch64-unknown-linux-gnu",
        kind: Kind::So,
        tool: Tool::Linux,
        hosts: ANY,
    },
    Target {
        name: "android-arm64",
        os: "android",
        arch: "arm64",
        triple: "aarch64-linux-android",
        kind: Kind::So,
        tool: Tool::Ndk("arm64-v8a"),
        hosts: ANY,
    },
    Target {
        name: "android-armv7",
        os: "android",
        arch: "armv7",
        triple: "armv7-linux-androideabi",
        kind: Kind::So,
        tool: Tool::Ndk("armeabi-v7a"),
        hosts: ANY,
    },
    Target {
        name: "android-x64",
        os: "android",
        arch: "x64",
        triple: "x86_64-linux-android",
        kind: Kind::So,
        tool: Tool::Ndk("x86_64"),
        hosts: ANY,
    },
    Target {
        name: "android-x86",
        os: "android",
        arch: "x86",
        triple: "i686-linux-android",
        kind: Kind::So,
        tool: Tool::Ndk("x86"),
        hosts: ANY,
    },
    Target {
        name: "macos-arm64",
        os: "macos",
        arch: "arm64",
        triple: "aarch64-apple-darwin",
        kind: Kind::Dylib,
        tool: Tool::Cargo,
        hosts: MAC,
    },
    Target {
        name: "macos-x64",
        os: "macos",
        arch: "x64",
        triple: "x86_64-apple-darwin",
        kind: Kind::Dylib,
        tool: Tool::Cargo,
        hosts: MAC,
    },
    Target {
        name: "ios-arm64",
        os: "ios",
        arch: "arm64",
        triple: "aarch64-apple-ios",
        kind: Kind::Static,
        tool: Tool::Cargo,
        hosts: MAC,
    },
    Target {
        name: "ios-sim-arm64",
        os: "ios",
        arch: "sim-arm64",
        triple: "aarch64-apple-ios-sim",
        kind: Kind::Static,
        tool: Tool::Cargo,
        hosts: MAC,
    },
    Target {
        name: "ios-sim-x64",
        os: "ios",
        arch: "sim-x64",
        triple: "x86_64-apple-ios",
        kind: Kind::Static,
        tool: Tool::Cargo,
        hosts: MAC,
    },
    Target {
        name: "visionos-arm64",
        os: "visionos",
        arch: "arm64",
        triple: "aarch64-apple-visionos",
        kind: Kind::Static,
        tool: Tool::VisionOs,
        hosts: MAC,
    },
    Target {
        name: "visionos-sim-arm64",
        os: "visionos",
        arch: "sim-arm64",
        triple: "aarch64-apple-visionos-sim",
        kind: Kind::Static,
        tool: Tool::VisionOs,
        hosts: MAC,
    },
];

struct Ctx {
    root: PathBuf,
    out: PathBuf,
    release: bool,
    rustup: bool,
}

fn die(msg: &str) -> ! {
    eprintln!("erreur : {msg}");
    exit(1)
}

fn host() -> &'static str {
    env::consts::OS
}

fn can_build(t: &Target) -> bool {
    t.hosts.contains(&host())
}

fn find(name: &str) -> Option<&'static Target> {
    TARGETS.iter().find(|t| t.name == name)
}

fn workspace_root() -> PathBuf {
    Path::new(env!("CARGO_MANIFEST_DIR"))
        .parent()
        .expect("racine du workspace introuvable")
        .to_path_buf()
}

fn target_dir(root: &Path) -> PathBuf {
    env::var_os("CARGO_TARGET_DIR")
        .map(PathBuf::from)
        .unwrap_or_else(|| root.join("target"))
}

fn cargo() -> Command {
    Command::new(env::var_os("CARGO").unwrap_or_else(|| "cargo".into()))
}

fn run(mut c: Command) -> Result<(), String> {
    eprintln!("$ {c:?}");
    match c.status() {
        Ok(s) if s.success() => Ok(()),
        Ok(s) => Err(format!("échec ({s})")),
        Err(e) => Err(format!("lancement impossible : {e}")),
    }
}

fn rustup_target_add(triple: &str) -> Result<(), String> {
    let mut c = Command::new("rustup");
    c.args(["target", "add", triple]);
    run(c)
}

fn main() {
    let mut args: Vec<String> = env::args().skip(1).collect();
    let cmd = if args.is_empty() {
        "help".to_string()
    } else {
        args.remove(0)
    };
    match cmd.as_str() {
        "list" => list(),
        "build" => build_cmd(args),
        _ => help(),
    }
}

fn help() {
    println!(
        "cargo xtask list                      liste les cibles et ce qui est compilable depuis cet OS
cargo xtask build <cible>...          compile et copie dans <out>/<os>/<arch>/
cargo xtask build host                toutes les cibles compilables depuis cet OS

options :
  --out <dossier>    dossier de sortie (défaut : {DEFAULT_OUT}, ou variable V8_OUT)
  --debug            profil debug au lieu de release
  --no-rustup        ne lance pas `rustup target add`

exemples :
  cargo xtask build windows-x64
  cargo xtask build linux-x64
  cargo xtask build android-arm64 android-armv7
  cargo xtask build macos-universal
  cargo xtask build ios-arm64 visionos-arm64
  cargo xtask build linux-x64 --out ../autre/dossier"
    );
}

fn list() {
    println!(
        "{:<20} {:<18} {:<28} {}",
        "CIBLE", "SORTIE", "TRIPLE RUST", "COMPILABLE ICI ?"
    );
    for t in TARGETS {
        let here = if can_build(t) {
            if matches!(t.tool, Tool::Linux) && host() != "linux" {
                "oui (via cargo-zigbuild + zig)".to_string()
            } else {
                "oui".to_string()
            }
        } else {
            format!("non (requiert {})", t.hosts.join("/"))
        };
        println!(
            "{:<20} {:<18} {:<28} {}",
            t.name,
            format!("{}/{}", t.os, t.arch),
            t.triple,
            here
        );
    }
    println!("\nhôte actuel : {}", host());
}

fn build_cmd(args: Vec<String>) {
    let mut release = true;
    let mut rustup = true;
    let mut out: Option<PathBuf> = env::var_os("V8_OUT").map(PathBuf::from);
    let mut names: Vec<String> = Vec::new();

    let mut it = args.into_iter();
    while let Some(a) = it.next() {
        match a.as_str() {
            "--debug" => release = false,
            "--no-rustup" => rustup = false,
            "--out" => match it.next() {
                Some(p) => out = Some(PathBuf::from(p)),
                None => die("--out attend un dossier"),
            },
            _ => names.push(a),
        }
    }
    if names.is_empty() {
        die("indique au moins une cible (voir : cargo xtask list)");
    }

    let root = workspace_root();
    let out = match out {
        Some(p) if p.is_absolute() => p,
        Some(p) => env::current_dir().unwrap_or_else(|_| root.clone()).join(p),
        None => root.join(DEFAULT_OUT),
    };
    let ctx = Ctx {
        root,
        out,
        release,
        rustup,
    };

    // Expansion de « host » : les cibles compilables ici.
    let mut jobs: Vec<String> = Vec::new();
    for n in names {
        if n == "host" {
            for t in TARGETS.iter().filter(|t| can_build(t)) {
                jobs.push(t.name.to_string());
            }
        } else {
            jobs.push(n);
        }
    }
    let mut seen = std::collections::HashSet::new();
    jobs.retain(|j| seen.insert(j.clone()));

    let mut failed: Vec<String> = Vec::new();
    for j in &jobs {
        let res = match find(j) {
            Some(t) => build_one(t, &ctx).and_then(|src| install(&src, &ctx, t.os, t.arch, t.kind)),
            None => Err(format!("cible inconnue « {j} » (voir : cargo xtask list)")),
        };
        match res {
            Ok(p) => println!("✓ {j} → {}", p.display()),
            Err(e) => {
                eprintln!("✗ {j} : {e}");
                failed.push(j.clone());
            }
        }
    }

    if !failed.is_empty() {
        eprintln!("\néchecs : {}", failed.join(", "));
        exit(1);
    }
}

/// Compile une cible et retourne le chemin de l'artefact produit dans `target/`.
fn build_one(t: &Target, ctx: &Ctx) -> Result<PathBuf, String> {
    if !can_build(t) {
        return Err(format!(
            "{} se compile depuis {} (hôte actuel : {})",
            t.name,
            t.hosts.join("/"),
            host()
        ));
    }
    let profile = if ctx.release { "release" } else { "debug" };

    match t.tool {
        Tool::Cargo => {
            if ctx.rustup {
                if let Err(e) = rustup_target_add(t.triple) {
                    eprintln!("avertissement rustup : {e}");
                }
            }
            let mut c = cargo();
            c.current_dir(&ctx.root).args([
                "rustc",
                "--lib",
                "--target",
                t.triple,
                "--crate-type",
                t.kind.crate_type(),
            ]);
            if ctx.release {
                c.arg("--release");
            }
            run(c)?;
        }
        Tool::Linux => {
            if host() == "linux" {
                cargo_rustc(t, ctx)?;
            } else {
                cargo_zigbuild(t, ctx)?;
            }
        }
        Tool::Ndk(abi) => {
            if env::var_os("ANDROID_NDK_HOME").is_none()
                && env::var_os("ANDROID_NDK_ROOT").is_none()
            {
                eprintln!("astuce : définis ANDROID_NDK_HOME (NDK r27+ recommandé, r28+ aligne sur 16 Ko par défaut)");
            }
            if ctx.rustup {
                if let Err(e) = rustup_target_add(t.triple) {
                    eprintln!("avertissement rustup : {e}");
                }
            }
            let mut c = cargo();
            c.current_dir(&ctx.root).args([
                "ndk",
                "--target",
                abi,
                "--platform",
                "24",
                "build",
                "--lib",
            ]);
            if ctx.release {
                c.arg("--release");
            }
            run(c).map_err(|e| format!("{e} (cargo-ndk installé ? `cargo install cargo-ndk`)"))?;
        }
        Tool::VisionOs => {
            let stable = !ctx.rustup || rustup_target_add(t.triple).is_ok();
            let mut c: Command;
            if stable {
                c = cargo();
                c.args([
                    "rustc",
                    "--lib",
                    "--target",
                    t.triple,
                    "--crate-type",
                    "staticlib",
                ]);
            } else {
                eprintln!(
                    "{} indisponible via rustup stable : repli sur nightly + -Zbuild-std",
                    t.triple
                );
                let mut comp = Command::new("rustup");
                comp.args(["component", "add", "rust-src", "--toolchain", "nightly"]);
                if let Err(e) = run(comp) {
                    eprintln!("avertissement rustup : {e}");
                }
                c = Command::new("rustup");
                c.args([
                    "run",
                    "nightly",
                    "cargo",
                    "rustc",
                    "-Zbuild-std=std,panic_abort",
                    "--lib",
                    "--target",
                    t.triple,
                    "--crate-type",
                    "staticlib",
                ]);
            }
            c.current_dir(&ctx.root);
            if ctx.release {
                c.arg("--release");
            }
            run(c)?;
        }
    }

    let src = target_dir(&ctx.root)
        .join(t.triple)
        .join(profile)
        .join(t.kind.file());
    if src.exists() {
        Ok(src)
    } else {
        Err(format!("artefact introuvable : {}", src.display()))
    }
}

fn cargo_rustc(t: &Target, ctx: &Ctx) -> Result<(), String> {
    if ctx.rustup {
        if let Err(e) = rustup_target_add(t.triple) {
            eprintln!("avertissement rustup : {e}");
        }
    }
    let mut c = cargo();
    c.current_dir(&ctx.root).args([
        "rustc",
        "--lib",
        "--target",
        t.triple,
        "--crate-type",
        t.kind.crate_type(),
    ]);
    if ctx.release {
        c.arg("--release");
    }
    run(c)
}

/// Cross-compilation Linux depuis Windows/macOS. Le suffixe `.2.17` fixe la glibc minimale visée.
fn cargo_zigbuild(t: &Target, ctx: &Ctx) -> Result<(), String> {
    if ctx.rustup {
        if let Err(e) = rustup_target_add(t.triple) {
            eprintln!("avertissement rustup : {e}");
        }
    }
    let mut c = cargo();
    c.current_dir(&ctx.root)
        .args(["zigbuild", "--lib", "--target"])
        .arg(format!("{}.2.17", t.triple));
    if ctx.release {
        c.arg("--release");
    }
    run(c).map_err(|e| {
        format!("{e} (prérequis : `cargo install cargo-zigbuild` et Zig, ex. `winget install zig.zig` ou `pip install ziglang`)")
    })
}

fn install(src: &Path, ctx: &Ctx, os: &str, arch: &str, kind: Kind) -> Result<PathBuf, String> {
    let dir = ctx.out.join(os).join(arch);
    fs::create_dir_all(&dir).map_err(|e| format!("création de {} : {e}", dir.display()))?;
    let dst = dir.join(kind.out_file());
    fs::copy(src, &dst).map_err(|e| format!("copie vers {} : {e}", dst.display()))?;
    Ok(dst)
}
