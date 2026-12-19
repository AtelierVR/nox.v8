using System;
using System.Buffers;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using UnityEngine.Events;

namespace Nox.V8.Runtime {
	public enum V8IsolateState {
		Starting = 0,
		Idle     = 1,
		Running  = 2,
		Paused   = 3,
		Disposing = 4,
		Disposed = 5,
		Faulted  = 6,
	}

	public struct V8IsolateOptions {
		/// <summary>Nom du thread natif (debug).</summary>
		public string Name;
		/// <summary>Limite du tas JS en octets (0 = défaut V8). Au-delà, le script est tué, pas le jeu.</summary>
		public long   MaxHeapBytes;
		/// <summary>Timeout par défaut de chaque exécution, en ms (0 = aucun).</summary>
		public int    DefaultTimeoutMs;

		public static V8IsolateOptions Default => new() {
			Name             = null,
			MaxHeapBytes     = 128L * 1024 * 1024,
			DefaultTimeoutMs = 5000,
		};
	}

	public readonly struct V8Result {
		public bool        Ok    { get; }
		/// <summary>Valeur de retour sérialisée (chaîne telle quelle, objets en JSON, <c>undefined</c> = vide).</summary>
		public string      Value { get; }
		public string      Error { get; }
		/// <summary>Nature de l'erreur, fournie par le moteur (jamais devinée depuis le message).</summary>
		public V8ErrorKind Kind  { get; }
		/// <summary>Valeur associée au type d'erreur (délai dépassé en ms pour un timeout, 0 sinon).</summary>
		public long        Code  { get; }

		private V8Result(bool ok, string value, string error, V8ErrorKind kind, long code) {
			Ok    = ok;
			Value = value;
			Error = error;
			Kind  = kind;
			Code  = code;
		}

		internal static V8Result Success(string value)
			=> new(true, value, null, V8ErrorKind.Unknown, 0);

		internal static V8Result Fail(string error)
			=> new(false, null, error, V8ErrorKind.Runtime, 0);

		internal static V8Result Fail(V8ErrorKind kind, long code, string error)
			=> new(false, null, error, kind, code);

		public override string ToString() => Ok ? Value : $"Error: {Error}";
	}

	/// <summary>Nature d'une erreur V8. Valeurs dupliquées côté natif (<c>ERR_*</c> dans <c>shared.rs</c>).</summary>
	public enum V8ErrorKind {
		Unknown = 0,
		/// <summary>Exception JavaScript ou erreur interne du moteur.</summary>
		Runtime = 1,
		/// <summary>La cible appelée n'existe pas (export absent, propriété absente, handle expiré).</summary>
		Missing = 2,
		/// <summary>Entrée refusée par le codec ou le moteur (payload binaire, taille, nom vide...).</summary>
		Invalid = 3,
		/// <summary>Le watchdog a interrompu l'exécution.</summary>
		Timeout = 4,
	}

	/// <summary>Erreur remontée par un isolate V8. Le type dérivé porte les détails exploitables.</summary>
	public abstract class V8Exception : Exception {
		public V8ErrorKind Kind   { get; }

		/// <summary>Cible de l'appel fautif (<c>"module::export"</c>, <c>"obj.method"</c> ou nom de script).</summary>
		public string      Target { get; }

		protected V8Exception(V8ErrorKind kind, string target, string message, Exception inner = null)
			: base(message, inner) {
			Kind   = kind;
			Target = target;
		}

		public static V8Exception From(string target, V8Result result)
			=> result.Kind switch {
				V8ErrorKind.Missing => new V8MissingException(target, result.Error),
				V8ErrorKind.Invalid => new V8InvalidException(target, result.Error),
				V8ErrorKind.Timeout => new V8TimeoutException(target, result.Error, result.Code),
				V8ErrorKind.Runtime => new V8ScriptException(target, result.Error),
				_                   => new V8UnknownException(target, result.Error),
			};
	}

	/// <summary>L'export demandé n'existe pas dans le module : cas normal d'un hook non implémenté.</summary>
	public sealed class V8MissingException : V8Exception {
		/// <summary>Module visé (<c>"__main__"</c>), ou <c>null</c> pour une cible globale.</summary>
		public string Module { get; }

		/// <summary>Dernier segment du chemin visé (nom de l'export ou de la méthode).</summary>
		public string Member { get; }

		public V8MissingException(string target, string message)
			: base(V8ErrorKind.Missing, target, message) {
			var separator = target?.IndexOf("::", StringComparison.Ordinal) ?? -1;
			if (separator < 0) {
				Module = null;
				Member = target;
				return;
			}

			Module   = target[..separator];
			var path = target[(separator + 2)..];
			var dot  = path.LastIndexOf('.');
			Member   = dot < 0 ? path : path[(dot + 1)..];
		}
	}

	/// <summary>Entrée refusée avant exécution (payload binaire, handle expiré, nom vide...).</summary>
	public sealed class V8InvalidException : V8Exception {
		/// <summary>Raison technique renvoyée par le codec ou le moteur.</summary>
		public string Reason { get; }

		public V8InvalidException(string target, string message)
			: base(V8ErrorKind.Invalid, target, message)
			=> Reason = message;
	}

	/// <summary>Le watchdog a interrompu le script.</summary>
	public sealed class V8TimeoutException : V8Exception {
		/// <summary>Délai dépassé, en millisecondes.</summary>
		public int TimeoutMs { get; }

		public V8TimeoutException(string target, string message, long timeoutMs)
			: base(V8ErrorKind.Timeout, target, message)
			=> TimeoutMs = (int)Math.Max(0, Math.Min(int.MaxValue, timeoutMs));
	}

	/// <summary>Exception levée par le script lui-même (TypeError, throw, rejet de promesse...).</summary>
	public sealed class V8ScriptException : V8Exception {
		/// <summary>Pile ou message brut fourni par V8.</summary>
		public string ScriptError { get; }

		public V8ScriptException(string target, string message)
			: base(V8ErrorKind.Runtime, target, message)
			=> ScriptError = message;
	}

	/// <summary>Erreur non classée (isolate détruit, réponse vide...).</summary>
	public sealed class V8UnknownException : V8Exception {
		public V8UnknownException(string target, string message)
			: base(V8ErrorKind.Unknown, target, string.IsNullOrEmpty(message) ? "unknown V8 error" : message) { }
	}

	/// <summary>
	/// Un isolate V8 qui vit dans son propre thread natif et s'auto-gère (boucle d'événements, timers,
	/// watchdog de timeout, limite mémoire). Le jeu n'attend jamais le JS : chaque appel renvoie une
	/// <see cref="Task{V8Result}"/> complétée sur le thread principal.
	/// <para>À utiliser depuis le thread principal Unity.</para>
	/// </summary>
	public sealed class V8Isolate : IDisposable, IV8Promise, IV8FunctionBinder {
		private const int MaxEventBytes = 8 * 1024 * 1024;

		private readonly Dictionary<ulong, TaskCompletionSource<V8Result>> _pending = new();
		private byte[] _buffer    = new byte[16 * 1024];
		private V8IsolateState _lastState = V8IsolateState.Starting;
		private bool           _disposed;

		public ulong Handle { get; private set; }

		public string Name { get; }

		public V8Logger Logger { get; } = new();

		/// <summary>Historique de <see cref="Logger"/> (<c>console.*</c>, erreurs non rattrapées).</summary>
		public IReadOnlyList<V8Log> Logs => Logger.Logs;

		/// <summary>Déclenché (thread principal) à chaque changement d'état.</summary>
		public readonly UnityEvent<V8IsolateState> OnStateChanged = new();

		/// <summary>Déclenché (thread principal) quand le JS appelle <c>__nox_emit(name, ...args)</c>.</summary>
		public UnityEvent<string, string> OnEvent { get; } = new();

		public bool IsDisposed => _disposed;

		public V8Isolate() : this(V8IsolateOptions.Default) { }

		public V8Isolate(V8IsolateOptions options) {
			V8Runtime.EnsureInitialized();
			Name     = options.Name;
			var name = Utf8(options.Name);
			Handle = V8Native.v8_isolate_create(
				(ulong)Math.Max(0, options.MaxHeapBytes),
				(uint)Math.Max(0, options.DefaultTimeoutMs),
				V8Runtime.ForceJitless ? 1u : 0u,
				name, (uint)name.Length
			);
			if (Handle == 0)
				throw new InvalidOperationException("Unable to create a V8 isolate (see the native library).");
			Global = new V8Object(this, 0);
			V8Runtime.Register(this);
		}

		/// <summary>Objet global JS (<c>globalThis</c>), manipulable comme un objet.</summary>
		public V8Object Global { get; }

		// ---- état ---------------------------------------------------------------------------------------
		public V8IsolateState State => _disposed ? V8IsolateState.Disposed : (V8IsolateState)V8Native.v8_isolate_state(Handle);

		public bool IsPaused => State == V8IsolateState.Paused;

		/// <summary>Consommation CPU / RAM de l'isolate (lecture instantanée, non bloquante).</summary>
		public V8Profile Profile {
			get {
				if (_disposed || V8Native.v8_isolate_profile(Handle, out var p) != 1)
					return default;
				return new V8Profile(in p);
			}
		}

		/// <summary>Force un échantillon du profil même si l'isolate est occupé par un long script.</summary>
		public void RequestProfileSample() {
			if (!_disposed)
				V8Native.v8_isolate_sample(Handle);
		}

		// ---- exécution ---------------------------------------------------------------------------------
		/// <summary>Exécute un script classique. <paramref name="timeoutMs"/> : -1 = défaut, 0 = aucun.</summary>
		public Task<V8Result> EvalAsync(string source, string origin = null, int timeoutMs = -1) {
			ThrowIfDisposed();
			var src = Utf8(source);
			var org = Utf8(origin);
			return Track(V8Native.v8_isolate_eval(Handle, src, (uint)src.Length, org, (uint)org.Length, 0, timeoutMs));
		}

		/// <summary>Exécute un module ES (<c>import</c>/<c>export</c>, top-level await). Il reste importable ensuite sous <paramref name="name"/>.</summary>
		public Task<V8Result> RunModuleAsync(string name, string source, int timeoutMs = -1) {
			ThrowIfDisposed();
			var src = Utf8(source);
			var org = Utf8(name);
			return Track(V8Native.v8_isolate_eval(Handle, src, (uint)src.Length, org, (uint)org.Length, 1, timeoutMs));
		}

		/// <summary>
		/// Déclare un module synthétique : ses liaisons sont écrites par <see cref="SetExport"/> et
		/// lues en direct par les scripts qui l'importent (aucune copie).
		/// </summary>
		public void DefineModule(string name, IEnumerable<string> exports) {
			ThrowIfDisposed();
			var n    = Utf8(name);
			var blob = V8Codec.Encode(V8Value.ArrayValue((exports ?? Array.Empty<string>()).Select(V8Value.StringValue)));
			V8Native.v8_isolate_define_module(Handle, n, (uint)n.Length, blob, (uint)blob.Length);
		}

		/// <summary>Fixe la valeur d'un export du module (relue en direct par les hooks).</summary>
		public void SetExport(string module, string name, object value) {
			ThrowIfDisposed();
			var m = Utf8Cached(module);
			var n = Utf8Cached(name);
			V8Codec.Encode(value, this, out var v, out var length);
			try {
				V8Native.v8_isolate_set_export(
					Handle,
					m,
					(uint)m.Length,
					n,
					(uint)n.Length,
					v,
					(uint)length
				);
			} finally {
				ArrayPool<byte>.Shared.Return(v);
			}
		}

		/// <summary>Lit la valeur courante d'un export de module (<c>Value</c> = texte/JSON).</summary>
		public Task<V8Result> GetExportAsync(string module, string name, int timeoutMs = -1) {
			ThrowIfDisposed();
			var m = Utf8(module);
			var n = Utf8(name);
			return Track(V8Native.v8_isolate_get_export(Handle, m, (uint)m.Length, n, (uint)n.Length, timeoutMs));
		}

		/// <summary>
		/// Appelle une fonction : <c>"maFonction"</c>, <c>"obj.methode"</c> ou <c>"module::export"</c>.
		/// <paramref name="args"/> : arguments C# encodés par <see cref="V8Codec"/> (binaire, pas de JSON).
		/// </summary>
		public Task<V8Result> CallAsync(string target, object[] args = null, int timeoutMs = -1) {
			ThrowIfDisposed();
			var t = Utf8(target);
			var a = V8Codec.EncodeArgs(args, this);
			return Track(V8Native.v8_isolate_call(Handle, t, (uint)t.Length, a, (uint)a.Length, timeoutMs));
		}

		/// <summary>
		/// Appelle une fonction sans attendre son résultat : aucune <see cref="Task"/> ni continuation.
		/// Une erreur remonte par l'événement de résultat non réclamé (voir <see cref="Drain"/>).
		/// <para><paramref name="target"/> est le chemin déjà encodé en UTF-8 (<c>module::export</c>) :
		/// l'appelant le mémorise, sinon on réencoderait une chaîne à chaque appel.</para>
		/// </summary>
		public void Post(byte[] target, object[] args = null, int timeoutMs = -1) {
			ThrowIfDisposed();
			var t = target ?? Array.Empty<byte>();

			V8Codec.EncodeArgs(args, this, out var a, out var length);
			try {
				V8Native.v8_isolate_call(Handle, t, (uint)t.Length, a, (uint)length, timeoutMs);
			} finally {
				ArrayPool<byte>.Shared.Return(a);
			}
		}

		/// <summary>
		/// Même chose pour un appel dont le seul argument est un nombre (tick, index) : le nombre est
		/// encodé directement en octets, sans boxe ni <see cref="V8Value"/> intermédiaire.
		/// </summary>
		public void PostNumber(byte[] target, double number, int timeoutMs = -1) {
			ThrowIfDisposed();
			var t = target ?? Array.Empty<byte>();

			V8Codec.EncodeSingleNumberArgument(number, out var a, out var length);
			try {
				V8Native.v8_isolate_call(Handle, t, (uint)t.Length, a, (uint)length, timeoutMs);
			} finally {
				ArrayPool<byte>.Shared.Return(a);
			}
		}

		/// <summary>Injecte un module ES importable par <c>import ... from "name"</c> (effet sur les imports futurs).</summary>
		public void AddModule(string name, string source) {
			ThrowIfDisposed();
			var n = Utf8(name);
			var s = Utf8(source);
			V8Native.v8_isolate_add_module(Handle, n, (uint)n.Length, s, (uint)s.Length);
		}

		internal void AddClass(
			string name,
			Func<object[], object> ctor,
			params (string Name, Func<object[], object> Handler)[] statics
		) {
			ThrowIfDisposed();
			var ctorId = V8Runtime.RegisterHost(ctor);
			var pairs  = new List<(string Name, ulong HostId)>();
			if (statics != null)
				foreach (var (statName, handler) in statics)
					pairs.Add((statName, V8Runtime.RegisterHost(handler)));

			var n    = Utf8(name);
			var blob = BuildMethods(pairs.ToArray());
			V8Native.v8_isolate_add_class(Handle, n, (uint)n.Length, ctorId, blob, (uint)blob.Length);
		}

		internal void RemoveClass(string name) {
			ThrowIfDisposed();
			var n = Utf8(name);
			V8Native.v8_isolate_remove_class(Handle, n, (uint)n.Length);
		}

		/// <summary>Appelle une fonction JS retenue par un handle.</summary>
		internal ulong InvokeHandle(ulong handle, object[] args = null, int timeoutMs = -1) {
			ThrowIfDisposed();
			var a = V8Codec.EncodeArgs(args, this);
			return V8Native.v8_isolate_call_handle(Handle, handle, a, (uint)a.Length, timeoutMs);
		}

		private static byte[] BuildMethods((string Name, ulong HostId)[] methods) {
			using var stream = new MemoryStream();
			using var w      = new BinaryWriter(stream);
			foreach (var (name, hostId) in methods ?? Array.Empty<(string, ulong)>()) {
				var bytes = Utf8(name ?? string.Empty);
				w.Write((uint)bytes.Length);
				w.Write(bytes);
				w.Write(hostId);
			}
			w.Flush();
			return stream.ToArray();
		}

		/// <summary><c>globalThis[name] = value</c> (raccourci de <see cref="V8Object.Set"/> sur <see cref="Global"/>).</summary>
		public void SetGlobal(string name, object value)
			=> Global.Set(name, value);

		/// <summary><c>obj[name] = value</c> sur l'objet JS <paramref name="handle"/> (codec binaire, sans JSON).</summary>
		internal void SetProperty(ulong handle, string name, object value) {
			ThrowIfDisposed();
			var n = Utf8Cached(name);
			V8Codec.Encode(value, this, out var v, out var length);
			try {
				V8Native.v8_isolate_set_property(Handle, handle, n, (uint)n.Length, v, (uint)length);
			} finally {
				ArrayPool<byte>.Shared.Return(v);
			}
		}

		/// <summary>Lit <c>globalThis[name]</c> (raccourci de <see cref="V8Object.Get"/> sur <see cref="Global"/>).</summary>
		public Task<V8Result> Get(string name, int timeoutMs = -1)
			=> GetProperty(0, name, timeoutMs);

		/// <summary>Lit <c>obj[name]</c> sur l'objet JS <paramref name="handle"/>.</summary>
		internal Task<V8Result> GetProperty(ulong handle, string name, int timeoutMs = -1) {
			ThrowIfDisposed();
			var n = Utf8(name);
			return Track(V8Native.v8_isolate_get_property(Handle, handle, n, (uint)n.Length, timeoutMs));
		}

		// ---- Task/UniTask -> Promise ---------------------------------------------------------------
		/// <summary>Compteur global : un id de promesse ne peut jamais désigner deux promesses, même entre isolates.</summary>
		private static long s_nextPromiseId;

		/// <summary>Ids de promesse émis par cet isolate et pas encore résolus.</summary>
		private readonly HashSet<ulong> _pendingPromises = new();

		/// <summary>
		/// Résolutions de promesses en attente de la prochaine pompe : la Task C# est observée depuis le pool
		/// (aucun appel Unity hors thread principal), seule la pompe de l'isolate envoie la résolution.
		/// </summary>
		private readonly ConcurrentQueue<(ulong Id, bool Ok, object Value)> _resolutions = new();

		Func<object[], object> IV8FunctionBinder.BindFunction(ulong handle) {
			var function = new V8Function(this, handle);
			return args => {
				function.Invoke(args);
				return null;
			};
		}

		bool IV8Promise.TryBind(object value, out ulong promiseId) {
			promiseId = 0;
			var task  = V8Value.ToTask(value);
			if (task == null)
				return false;

			promiseId = (ulong)Interlocked.Increment(ref s_nextPromiseId);
			var id = promiseId;
			lock (_pendingPromises)
				_pendingPromises.Add(id);

			task.ContinueWith(
				t => {
					if (t.IsFaulted || t.IsCanceled)
						_resolutions.Enqueue((
							id,
							false,
							t.Exception?.GetBaseException()
								?? (object)new Exception("task canceled")
							));
					else
						_resolutions.Enqueue((id, true, TaskResult(t)));
				},
				CancellationToken.None,
				TaskContinuationOptions.ExecuteSynchronously,
				TaskScheduler.Default
			);
			return true;
		}

		/// <summary>
		/// Envoie les résolutions de promesses en attente. Appelé par la pompe : l'encodage de la valeur et
		/// l'appel natif restent ainsi sur le thread principal, sans dépendre du synchroniseur Unity
		/// (une promesse résolue par une Task C# ne se résolvait jamais pendant une attente sur l'isolate).
		/// </summary>
		private void FlushResolutions() {
			while (_resolutions.TryDequeue(out var pending))
				Resolve(pending.Id, pending.Ok, pending.Value);
		}

		private static object TaskResult(Task task) {
			var type = task.GetType();
			if (!type.IsGenericType)
				return null;
			var result = type.GetProperty("Result");
			if (result == null)
				return null;
			try {
				return result.GetValue(task);
			} catch {
				return null;
			}
		}

		/// <summary>
		/// Résout la promesse <paramref name="promiseId"/>. Un id inconnu (déjà résolu, ou émis par un
		/// autre isolate) est ignoré : aucune valeur ne peut plus atterrir dans la mauvaise promesse.
		/// </summary>
		private void Resolve(ulong promiseId, bool ok, object value) {
			try {
				lock (_pendingPromises)
					if (!_pendingPromises.Remove(promiseId))
						return;

				var payload = value is V8Value encoded ? encoded : V8Value.From(value);
				var bytes   = V8Codec.Encode(payload);
				V8Native.v8_isolate_resolve(Handle, promiseId, ok ? 1u : 0u, bytes, (uint)bytes.Length);
			} catch (Exception e) {
				UnityEngine.Debug.LogException(e);
			}
		}

		// ---- contrôle ----------------------------------------------------------------------------------
		/// <summary>Gèle l'isolate, même au milieu d'un script (le timeout ne court pas pendant la pause).</summary>
		public void Pause() {
			ThrowIfDisposed();
			V8Native.v8_isolate_pause(Handle);
		}

		public void Resume() {
			ThrowIfDisposed();
			V8Native.v8_isolate_resume(Handle);
		}

		/// <summary>Interrompt le script en cours ; l'isolate reste utilisable.</summary>
		public void Terminate() {
			ThrowIfDisposed();
			V8Native.v8_isolate_terminate(Handle);
		}

		// ---- pompe par frame ---------------------------------------------------------------------------
		private long   _hostCalls;
		private int    _hostCallsLastTick;
		private double _tickMsLast;
		private double _tickMsMax;

		/// <summary>Appels hôte servis depuis le démarrage de l'isolate.</summary>
		public long HostCalls
			=> Interlocked.Read(ref _hostCalls);

		/// <summary>Appels hôte servis pendant le dernier <see cref="Tick"/>.</summary>
		public int HostCallsLastTick
			=> _hostCallsLastTick;

		/// <summary>Durée du dernier <see cref="Tick"/>, et son maximum observé.</summary>
		public double TickMillisecondsLast
			=> _tickMsLast;
		public double TickMillisecondsMax
			=> _tickMsMax;

		/// <summary>Résultats en attente et promesses JS non résolues.</summary>
		public int PendingResults
			=> _pending.Count;

		public int PendingPromises {
			get {
				lock (_pendingPromises)
					return _pendingPromises.Count;
			}
		}

		/// <summary>Point d'entrée unique par frame : résultats natifs (logs/résultats/état) puis appels hôte.</summary>
		public void Tick(int maxEvents = 2000) {
			var budget = (long)(HOST_PUMP_BUDGET_MS * Stopwatch.Frequency / 1000.0);
			Tick(maxEvents, Stopwatch.GetTimestamp() + budget);
		}

		internal void Tick(int maxEvents, long hostDeadline) {
			if (_disposed)
				return;

			var started = Stopwatch.GetTimestamp();
			FlushResolutions();
			Drain(maxEvents);
			DrainHost(hostDeadline);

			_tickMsLast = (Stopwatch.GetTimestamp() - started) * 1000.0 / Stopwatch.Frequency;
			if (_tickMsLast > _tickMsMax)
				_tickMsMax = _tickMsLast;
		}

		/// <summary>Attente par défaut d'un résultat synchrone de l'isolate, en ms.</summary>
		public const int DEFAULT_WAIT_MS = 1000;

		/// <summary>
		/// Attend la fin d'une tâche de l'isolate en continuant à pomper l'isolate : la pompe vide aussi les
		/// résolutions de promesses, donc un script qui attend une Task C# progresse pendant l'attente.
		/// Une attente sèche laissait la frame bloquée jusqu'au timeout du script.
		/// Renvoie <c>false</c> quand le délai ou le jeton coupe l'attente.
		/// </summary>
		public bool Wait(Task task, int timeoutMs = DEFAULT_WAIT_MS, CancellationToken token = default) {
			var deadline = Stopwatch.GetTimestamp()
				+ (long)(Math.Max(0, timeoutMs) * Stopwatch.Frequency / 1000.0);

			while (task != null && !task.IsCompleted) {
				if (token.IsCancellationRequested || Stopwatch.GetTimestamp() >= deadline)
					return false;

				V8Runtime.Tick();
			}

			return true;
		}

		private byte[] _hostBuffer = new byte[16 * 1024];

		/// <summary>Budget d'attente du prochain appel hôte pour un tick appelé isolément.</summary>
		private const double HOST_PUMP_BUDGET_MS = 1.5;

		/// <summary>Traite les appels hôte en attente (ClrFunction) : exécute le handler puis répond.</summary>
		private void DrainHost(long deadline, int maxCalls = 512) {
			if (_disposed || !V8Native.IsBound)
				return;

			var served = 0;

			while (served < maxCalls) {
				var r = V8Native.v8_isolate_poll_host(
					Handle,
					out var callId,
					_hostBuffer,
					(uint)_hostBuffer.Length,
					out var len
				);
				if (r == -2) {
					if (len <= 0 || len > 8 * 1024 * 1024)
						break;
					_hostBuffer = new byte[Math.Max((int)len, _hostBuffer.Length * 2)];
					continue;
				}
				if (r != 1) {
					if (served == 0
						|| Stopwatch.GetTimestamp() >= deadline
						|| V8Native.v8_isolate_state(Handle) != (int)V8IsolateState.Running)
						break;

					Thread.SpinWait(64);
					continue;
				}

				RespondHost(callId, len);
				served++;
			}

			if (served > 0) {
				Interlocked.Add(ref _hostCalls, served);
				_hostCallsLastTick = served;
			}
		}

		private void RespondHost(ulong callId, uint len) {
			if (!V8Runtime.TryInvokeHost(callId, _hostBuffer, 0, (int)len, this, out var buffer, out var responseLength)) {
				Nox.CCK.Utils.Logger.LogWarning($"{Name}: host call {callId} answered empty (handler missing or threw), the script receives undefined", tag: nameof(V8Isolate));
				V8Native.v8_isolate_host_respond(Handle, callId, Array.Empty<byte>(), 0);
				return;
			}

			try {
				V8Native.v8_isolate_host_respond(Handle, callId, buffer, (uint)responseLength);
			} finally {
				ArrayPool<byte>.Shared.Return(buffer);
			}
		}

		private void Drain(int maxEvents) {
			if (!V8Native.IsBound)
				return;
			for (var i = 0; i < maxEvents; i++) {
				var r = V8Native.v8_isolate_poll(Handle, out var h, _buffer, (uint)_buffer.Length);
				if (r == -2) {
					var needed = (int)h.len;
					if (needed <= 0 || needed > MaxEventBytes || _buffer.Length >= MaxEventBytes)
						break;
					_buffer = new byte[Math.Max(needed, _buffer.Length * 2)];
					continue;
				}
				if (r != 1)
					break;
				var text = h.len == 0 ? string.Empty : Encoding.UTF8.GetString(_buffer, 0, (int)h.len);
				switch (h.kind) {
					case V8Native.EV_LOG:
						Logger.Add((V8LogLevel)h.level, text, DateTimeOffset.FromUnixTimeMilliseconds((long)h.timeMs).LocalDateTime);
						break;
					case V8Native.EV_RESULT:
						if (_pending.Remove(h.ticket, out var tcs))
							tcs.TrySetResult(h.ok == 1
								? V8Result.Success(text)
								: V8Result.Fail((V8ErrorKind)h.err, h.code, text));
						else if (h.ok != 1)
							UnityEngine.Debug.LogError("[V8 " + Name + "] " + text);
						break;
					case V8Native.EV_STATE:
						if (uint.TryParse(text, out var s)) {
							_lastState = (V8IsolateState)s;
							try { OnStateChanged?.Invoke(_lastState); } catch (Exception e) { UnityEngine.Debug.LogException(e); }
						}
						break;
					case V8Native.EV_EVENT: {
						var sep = text.IndexOf('\n');
						if (sep > 0) {
							var eventName = text.Substring(0, sep);
							var eventArgs = text.Substring(sep + 1);
							try { OnEvent?.Invoke(eventName, eventArgs); }
							catch (Exception e) { UnityEngine.Debug.LogException(e); }
						}
						break;
					}
				}
			}
		}

		// ---- fin de vie --------------------------------------------------------------------------------
		/// <summary>Non bloquant : le thread natif se démonte seul (termine le script en cours, libère V8).</summary>
		public void Dispose() => Dispose(0);

		/// <summary>Idem, mais attend (au plus <paramref name="waitMs"/> ms) que le thread soit réellement terminé.</summary>
		public void Dispose(int waitMs) {
			if (_disposed)
				return;
			var handle = Handle;
			V8Native.v8_isolate_dispose(handle, (uint)Math.Max(0, waitMs));
			Drain(10_000); // derniers logs / résultats
			_disposed = true;
			foreach (var tcs in _pending.Values)
				tcs.TrySetResult(V8Result.Fail("isolate disposed"));
			_pending.Clear();
			V8Runtime.Unregister(this, handle);
		}

		private Task<V8Result> Track(ulong ticket) {
			if (ticket == 0)
				return Task.FromResult(V8Result.Fail("isolate is not accepting commands"));
			// Pas de RunContinuationsAsynchronously : les `await` reprennent sur le thread principal (dans Pump).
			var tcs = new TaskCompletionSource<V8Result>();
			_pending[ticket] = tcs;
			return tcs.Task;
		}

		private void ThrowIfDisposed() {
			if (_disposed)
				throw new ObjectDisposedException(nameof(V8Isolate));
		}

		private static byte[] Utf8(string s)
			=> string.IsNullOrEmpty(s) ? Array.Empty<byte>() : Encoding.UTF8.GetBytes(s);

		/// <summary>
		/// UTF-8 d'un nom déjà vu (module, export, propriété) : le même nom revient à chaque frame et
		/// l'encodage allouait un tableau par appel.
		/// </summary>
		private byte[] Utf8Cached(string s) {
			if (string.IsNullOrEmpty(s))
				return Array.Empty<byte>();
			if (!_utf8.TryGetValue(s, out var bytes)) {
				bytes = Encoding.UTF8.GetBytes(s);
				_utf8[s] = bytes;
			}

			return bytes;
		}

		private readonly Dictionary<string, byte[]> _utf8 = new(StringComparer.Ordinal);
	}

	public sealed class V8Function {
		private readonly V8Isolate _isolate;

		internal V8Function(V8Isolate isolate, ulong handle) {
			_isolate = isolate;
			Handle   = handle;
		}

		public ulong Handle { get; }

		public ulong Invoke(params object[] args)
			=> _isolate.InvokeHandle(Handle, args);
	}

	public sealed class V8EventListener {
		private readonly V8Isolate       _isolate;
		private readonly UnityEventBase  _target;
		private readonly Dictionary<ulong, object> _actions    = new();
		private readonly List<ulong> _registered = new();
		private (string Name, ulong HostId)[]       _bound;

		public V8EventListener(V8Isolate isolate, UnityEventBase target) {
			_isolate = isolate;
			_target  = target;
		}

		public (string Name, ulong HostId)[] Bind() {
			if (_bound != null)
				return _bound;

			var on   = V8Runtime.RegisterHost(On);
			var off  = V8Runtime.RegisterHost(Off);
			var emit = V8Runtime.RegisterHost(Emit);
			_registered.Add(on);
			_registered.Add(off);
			_registered.Add(emit);
			_bound = new[] { ("on", on), ("off", off), ("emit", emit) };
			return _bound;
		}

		public void Unbind() {
			foreach (var id in _registered)
				V8Runtime.UnregisterHost(id);
			_registered.Clear();

			foreach (var action in _actions.Values)
				RemoveListener(_target, action);
			_actions.Clear();
		}

		private object On(object[] args) {
			if (args == null || args.Length == 0)
				return null;
			if (args[0] is not V8Value fn || fn.Kind != V8ValueKind.Function)
				return null;
			if (_actions.ContainsKey(fn.Handle))
				return null;

			var action = CreateAction(_target, fn.Handle);
			if (action == null)
				return null;

			_actions[fn.Handle] = action;
			AddListener(_target, action);
			return null;
		}

		private object Off(object[] args) {
			if (args == null || args.Length == 0)
				return null;
			if (args[0] is not V8Value fn || fn.Kind != V8ValueKind.Function)
				return null;
			if (!_actions.TryGetValue(fn.Handle, out var action))
				return null;

			RemoveListener(_target, action);
			_actions.Remove(fn.Handle);
			return null;
		}

		private object Emit(object[] args) {
			InvokeEvent(_target, args);
			return null;
		}

		private object CreateAction(UnityEventBase target, ulong handle) {
			var type = target.GetType();
			var fn   = new V8Function(_isolate, handle);
			if (type == typeof(UnityEvent))
				return (UnityAction)(() => fn.Invoke());
			if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(UnityEvent<>)) {
				var method = typeof(V8EventListener)
					.GetMethod(nameof(Action1), BindingFlags.NonPublic | BindingFlags.Instance)
					.MakeGenericMethod(type.GetGenericArguments()[0]);
				return method.Invoke(this, new object[] { fn });
			}
			if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(UnityEvent<,>)) {
				var method = typeof(V8EventListener)
					.GetMethod(nameof(Action2), BindingFlags.NonPublic | BindingFlags.Instance)
					.MakeGenericMethod(type.GetGenericArguments());
				return method.Invoke(this, new object[] { fn });
			}
			return null;
		}

		private UnityAction<T> Action1<T>(V8Function fn)
			=> arg => fn.Invoke(arg);

		private UnityAction<T1, T2> Action2<T1, T2>(V8Function fn)
			=> (a, b) => fn.Invoke(a, b);

		private static void AddListener(object target, object handler)
			=> target.GetType().GetMethod("AddListener")?.Invoke(target, new[] { handler });

		private static void RemoveListener(object target, object handler)
			=> target.GetType().GetMethod("RemoveListener")?.Invoke(target, new[] { handler });

		private static void InvokeEvent(object target, object[] args) {
			var method = target.GetType().GetMethod("Invoke");
			if (method == null)
				return;

			var parameters = method.GetParameters();
			var values     = new object[parameters.Length];
			for (var i = 0; i < parameters.Length && i < (args?.Length ?? 0); i++)
				values[i] = args[i] is V8Value value ? ToManaged(value, parameters[i].ParameterType) : args[i];
			method.Invoke(target, values);
		}

		private static object ToManaged(V8Value value, Type type) {
			if (type == typeof(bool))
				return value.Kind == V8ValueKind.Boolean && value.Boolean;
			if (type == typeof(int))
				return (int)value.Number;
			if (type == typeof(float))
				return (float)value.Number;
			if (type == typeof(double))
				return value.Number;
			if (type == typeof(string))
				return value.Text;
			return null;
		}
	}
}
