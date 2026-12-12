using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading.Tasks;
using Nox.CCK.Utils;
using Nox.V8.Runtime;
using UnityEditor;
using Debug = UnityEngine.Debug;

namespace Nox.V8.Editor {
	/// <summary>
	/// Test unitaire exécutable depuis l'éditeur : <b>Nox ▸ Tests ▸ V8 ▸ Run Example</b>.
	/// Joue un code JS d'exemple dans de vrais isolates natifs et vérifie : exécution, console/Logger, modules
	/// injectés, async/timers, freeze sans bloquer le thread principal, pause/reprise, profil, dispose.
	/// </summary>
	public static class V8IsolateTests {
		private const string EXAMPLE_MODULE = @"
export const add = (a, b) => a + b;
export function greet(name) { console.log('hello ' + name); return 'Hello, ' + name + '!'; }
";

		private const string EXAMPLE_MAIN = @"
import { add, greet } from 'math';
import { log } from 'console';

log('1 + 2 =', add(1, 2));
globalThis.state = { counter: 0 };
globalThis.tick = (n) => { globalThis.state.counter += n; return globalThis.state.counter; };
";

		private static bool _running;
		private static readonly List<string> Failures = new();
		private static int _passed;

		[MenuItem("Nox/Tests/V8/Run Example")]
		public static async void RunExample() {
			if (_running) {
				Debug.LogWarning("[V8 tests] already running");
				return;
			}
			_running = true;
			Failures.Clear();
			_passed = 0;
			var sw = Stopwatch.StartNew();
			try {
				Debug.Log($"[V8 tests] platform={PlatformExtensions.CurrentPlatform} arch={ArchitectureExtensions.CurrentArchitecture}");
				await Execute();
			} catch (Exception e) {
				Failures.Add($"unhandled exception: {e}");
			} finally {
				_running = false;
				V8Runtime.DisposeAll(2000);
			}

			var summary = $"[V8 tests] {_passed} passed, {Failures.Count} failed in {sw.ElapsedMilliseconds} ms";
			if (Failures.Count == 0) {
				Debug.Log(summary);
			} else {
				Debug.LogError(summary + "\n - " + string.Join("\n - ", Failures));
			}
		}

		private static async Task Execute() {
			// V8 doit être initialisé avant de lire Version/IsJitless.
			V8Runtime.EnsureInitialized();
			Debug.Log($"[V8 tests] V8 {V8Runtime.Version}, jitless={V8Runtime.IsJitless}");
			Check(!V8Runtime.PlatformRequiresJitless || V8Runtime.IsJitless, "iOS/visionOS => --jitless");

			var options = V8IsolateOptions.Default;
			options.Name             = "unit-test";
			options.MaxHeapBytes     = 64L * 1024 * 1024;
			options.DefaultTimeoutMs = 3000;
			using var isolate = new V8Isolate(options);

			// 1. Eval de base --------------------------------------------------------------------------
			var r = await isolate.EvalAsync("6 * 7");
			Check(r.Ok && r.Value == "42", $"eval 6*7 => 42 (got {r})");

			r = await isolate.EvalAsync("({a: 1, b: [1, 2]})");
			Check(r.Ok && r.Value == "{\"a\":1,\"b\":[1,2]}", $"objects are serialized to JSON (got {r})");

			r = await isolate.EvalAsync("throw new Error('boom')");
			Check(!r.Ok && r.Error.Contains("boom"), $"exceptions are reported (got {r})");

			// 2. Logger + UnityEvent -------------------------------------------------------------------
			var onLogCount = 0;
			isolate.Logger.OnLog.AddListener(() => onLogCount++);
			await isolate.EvalAsync("console.log('from js'); console.warn('careful'); console.error('bad')");
			await Pump();
			Check(onLogCount == 3, $"Logger.OnLog fired 3 times (got {onLogCount})");
			Check(isolate.Logs.Count >= 3 && isolate.Logs[^1].Type == UnityEngine.LogType.Error, "Logs getter keeps the entries");
			Check(isolate.Logs.Any(l => l.Message == "from js"), "console.log message is captured");

			// 3. Modules injectés + import + appel d'un export -----------------------------------------
			isolate.AddModule("math", EXAMPLE_MODULE);
			r = await isolate.RunModuleAsync("main", EXAMPLE_MAIN);
			Check(r.Ok, $"module with imports runs (got {r})");
			await Pump();
			Check(isolate.Logs.Any(l => l.Message == "1 + 2 = 3"), "imported 'console' + 'math' modules work");
			r = await isolate.CallAsync("math::add", new object[] { 40, 2 });
			Check(r.Ok && r.Value == "42", $"call module export (got {r})");
			r = await isolate.CallAsync("tick", new object[] { 5 });
			Check(r.Ok && r.Value == "5", $"call global function (got {r})");
			isolate.SetGlobal("config", new Dictionary<string, object> { ["level"] = 3 });
			r = await isolate.EvalAsync("config.level * 2");
			Check(r.Ok && r.Value == "6", $"SetGlobal (got {r})");

			isolate.Global.Set("viaObject", 5);
			r = await isolate.EvalAsync("viaObject * 3");
			Check(r.Ok && r.Value == "15", $"Global object Set (got {r})");

			r = await isolate.Get("viaObject");
			Check(r.Ok && r.Value == "5", $"Get on global (got {r})");
			r = await isolate.Global["viaObject"];
			Check(r.Ok && r.Value == "5", $"Global indexer read (got {r})");

			// 3b. Task -> Promise (résolue quand la Task C# se termine)
			var pending = new TaskCompletionSource<object>();
			isolate.SetGlobal("pending", pending.Task);
			r = await isolate.EvalAsync("globalThis.promiseResult = null; pending.then(v => { globalThis.promiseResult = v; }); 'armed'");
			Check(r.Ok && r.Value == "armed", $"Task exposed as a Promise (got {r})");
			pending.SetResult("done");
			await Delay(60);
			r = await isolate.EvalAsync("globalThis.promiseResult");
			Check(r.Ok && r.Value == "done", $"Task -> Promise resolves with the result (got {r})");

			// 4. Async : promesse + timers -------------------------------------------------------------
			r = await isolate.EvalAsync("new Promise(res => setTimeout(() => res('done'), 50))");
			Check(r.Ok && r.Value == "done", $"promise + setTimeout (got {r})");

			// 5. Freeze : le script boucle à l'infini, le jeu continue ---------------------------------
			var frames = 0;
			var maxGap = 0L;
			var gap = Stopwatch.StartNew();
			EditorApplication.CallbackFunction onTick = () => {
				frames++;
				maxGap = Math.Max(maxGap, gap.ElapsedMilliseconds);
				gap.Restart();
			};
			EditorApplication.update += onTick;
			var freeze = Stopwatch.StartNew();
			r = await isolate.EvalAsync("while (true) {}", "freeze.js", timeoutMs: 600);
			freeze.Stop();
			EditorApplication.update -= onTick;
			Check(!r.Ok && r.Error.Contains("terminated"), $"infinite loop is killed by the watchdog (got {r})");
			Check(frames >= 3, $"main thread kept ticking while JS was frozen ({frames} frames)");
			Check(maxGap < 400, $"main thread never blocked (max gap {maxGap} ms)");
			r = await isolate.EvalAsync("'still alive'");
			Check(r.Ok && r.Value == "still alive", "isolate is reusable after a timeout");

			// 6. Pause / reprise au milieu d'un script ----------------------------------------------------
			var busy = isolate.EvalAsync("const s = Date.now(); while (Date.now() - s < 500) {} 'finished'", "busy.js", timeoutMs: 0);
			await Delay(100);
			isolate.Pause();
			await Delay(100);
			Check(isolate.State == V8IsolateState.Paused, $"State == Paused (got {isolate.State})");
			await Delay(700); // plus que la durée restante du script : il ne doit pas finir
			Check(!busy.IsCompleted, "script does not progress while paused");
			isolate.Resume();
			r = await busy;
			Check(r.Ok && r.Value == "finished", $"script completes after Resume (got {r})");

			// 7. Profil ----------------------------------------------------------------------------------
			await Delay(150);
			var p = isolate.Profile;
			Debug.Log($"[V8 tests] profile: {p}");
			Check(p.CpuTime.TotalMilliseconds > 0, "Profile.CpuTime > 0");
			Check(p.HeapUsedBytes > 0 && p.MemoryBytes > 0, "Profile.HeapUsed / MemoryBytes > 0");
			Check(p.Timeouts >= 1 && p.EvalsTotal >= 8, $"Profile counters (evals={p.EvalsTotal}, timeouts={p.Timeouts})");
			Check(p.IsJitless == V8Runtime.IsJitless, "Profile.IsJitless matches the runtime");

			// 8. Limite mémoire : le script meurt, pas le jeu ---------------------------------------------
			r = await isolate.EvalAsync("const a = []; while (true) a.push(new Array(100000).fill(1));", "oom.js", timeoutMs: 0);
			Check(!r.Ok && r.Error.Contains("heap limit"), $"heap limit kills the script (got {r})");

			// 9. Dispose avec une tâche en vol ---------------------------------------------------------------
			var inflight = isolate.EvalAsync("while (true) {}", "inflight.js", timeoutMs: 0);
			await Delay(50);
			isolate.Dispose(3000);
			r = await inflight;
			Check(!r.Ok, $"pending task is completed on Dispose (got {r})");
			Check(isolate.State == V8IsolateState.Disposed, "State == Disposed");
		}

		// ---- helpers -------------------------------------------------------------------------------------
		private static void Check(bool condition, string name) {
			if (condition) {
				_passed++;
				Debug.Log($"[V8 tests] PASS  {name}");
			} else {
				Failures.Add(name);
				Debug.LogError($"[V8 tests] FAIL  {name}");
			}
		}

		/// <summary>Attend <paramref name="ms"/> sans bloquer l'éditeur (reprise sur le thread principal).</summary>
		private static Task Delay(int ms) {
			var tcs = new TaskCompletionSource<bool>();
			var sw = Stopwatch.StartNew();
			EditorApplication.CallbackFunction cb = null;
			cb = () => {
				if (sw.ElapsedMilliseconds < ms)
					return;
				EditorApplication.update -= cb;
				tcs.TrySetResult(true);
			};
			EditorApplication.update += cb;
			return tcs.Task;
		}

		private static Task Pump() => Delay(30);
	}
}
