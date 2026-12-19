using System;
using System.Buffers;
using System.Collections.Generic;
using System.Reflection;
using System.Text;
using Nox.CCK.Utils;
using UnityEngine;
using Logger = Nox.CCK.Utils.Logger;

#if UNITY_EDITOR
using UnityEditor;
#endif

namespace Nox.V8.Runtime {
	/// <summary>
	/// Singleton statique : initialise V8 (une fois), décide du mode <c>--jitless</c> et fait tourner la
	/// « pompe » qui ramène les événements des threads natifs sur le thread principal.
	/// </summary>
	public static class V8Runtime {
		private static readonly List<V8Isolate> Live    = new();
		private static readonly List<ulong>     Zombies = new();
		private static bool _initialized;

		private static readonly Dictionary<ulong, Func<object[], object>> HostHandlers = new();
		private static ulong _nextHostId = 1;

		/// <summary>Enregistre un handler d'appel hôte (ClrFunction) et renvoie son id.</summary>
		public static ulong RegisterHost(Func<object[], object> handler) {
			if (handler == null)
				return 0;
			var id = _nextHostId++;
			HostHandlers[id] = handler;
			return id;
		}

		public static void UnregisterHost(ulong id)
			=> HostHandlers.Remove(id);

		/// <summary>
		/// Expose un objet C# au script comme objet hôte : chaque propriété publique devient un accesseur
		/// (<see cref="V8Value.Property"/>), chaque méthode publique une fonction (<see cref="V8Value.Method"/>)
		/// et chaque champ une valeur. Aucun proxy : les trois natures de membre sont posées à la
		/// construction, comme pour les objets d'un converter.
		/// </summary>
		public static V8Value CreateLiveObject(object target) {
			if (target == null)
				return V8Value.Null;

			const BindingFlags flags = BindingFlags.Public | BindingFlags.Instance;

			var type    = target.GetType();
			var getter  = RegisterHost(args => ReadMember(target, type, args));
			var setter  = RegisterHost(args => WriteMember(target, type, args));
			var entries = new List<KeyValuePair<string, V8Value>> {
				new("name", V8Value.StringValue(target is UnityEngine.Object unityObject ? unityObject.name : type.Name)),
			};

			foreach (var property in type.GetProperties(flags)) {
				if (!property.CanRead || property.GetIndexParameters().Length > 0)
					continue;

				entries.Add(new(property.Name, V8Value.Property(getter, property.CanWrite ? setter : 0)));
			}

			foreach (var field in type.GetFields(flags))
				entries.Add(new(field.Name, V8Value.From(field.GetValue(target))));

			foreach (var method in type.GetMethods(flags)) {
				if (method.IsSpecialName)
					continue;

				var definition = method;
				entries.Add(new(definition.Name, V8Value.Method(RegisterHost(args => InvokeMethod(definition, target, args)))));
			}

			return V8Value.HostObject(entries);
		}

		private static object InvokeMethod(MethodInfo method, object target, object[] args) {
			var parameters = method.GetParameters();
			if (parameters.Length != (args?.Length ?? 0))
				return null;

			var managed = new object[parameters.Length];
			for (var i = 0; i < managed.Length; i++)
				managed[i] = ConvertTo(ToManaged(args[i], null), parameters[i].ParameterType);

			try {
				return method.Invoke(target, managed);
			} catch (Exception e) {
				Debug.LogException(e);
				return null;
			}
		}

		private static object ReadMember(object target, Type type, object[] args) {
			var name = MemberName(args, 0);
			if (string.IsNullOrEmpty(name))
				return V8Value.Null;

			var flags = BindingFlags.Public | BindingFlags.Instance;
			var property = type.GetProperty(name, flags);
			if (property != null && property.CanRead)
				return V8Value.From(property.GetValue(target));

			var field = type.GetField(name, flags);
			return field != null ? V8Value.From(field.GetValue(target)) : V8Value.Null;
		}

		private static object WriteMember(object target, Type type, object[] args) {
			var name = MemberName(args, 0);
			if (string.IsNullOrEmpty(name) || args.Length < 2)
				return null;

			var value = ToManaged(args[1], null);
			var flags = BindingFlags.Public | BindingFlags.Instance;

			var property = type.GetProperty(name, flags);
			if (property != null) {
				if (!property.CanWrite)
					return null;
				property.SetValue(target, ConvertTo(value, property.PropertyType));
				return null;
			}

			var field = type.GetField(name, flags);
			if (field != null)
				field.SetValue(target, ConvertTo(value, field.FieldType));
			return null;
		}

		private static string MemberName(object[] args, int index)
			=> args != null && args.Length > index && args[index] is V8Value value && value.Kind == V8ValueKind.String
				? value.Text
				: null;

		private static object ToManaged(object value, Type fallback) {
			if (value is not V8Value)
				return value ?? fallback;
			return V8Value.ToManaged(value) ?? fallback;
		}

		private static object ConvertTo(object value, Type type) {
			if (value == null)
				return type.IsValueType
					? Activator.CreateInstance(type)
					: null;
			if (type.IsInstanceOfType(value))
				return value;
			if (type.IsEnum)
				return Enum.ToObject(type, Convert.ToInt64(value));
			try {
				return Convert.ChangeType(value, type);
			} catch {
				return null;
			}
		}

		/// <summary>Exécute un handler d'appel hôte et renvoie la réponse encodée (codec binaire).</summary>
		internal static byte[] InvokeHost(ulong hostId, byte[] payload, IV8Promise binder = null)
			=> InvokeHost(hostId, payload, 0, payload?.Length ?? 0, binder);

		/// <summary>Idem en décodant une tranche du buffer de réception (aucune copie de la charge).</summary>
		internal static byte[] InvokeHost(ulong hostId, byte[] payload, int offset, int length, IV8Promise binder = null) {
			if (!TryInvokeHost(hostId, payload, offset, length, binder, out var buffer, out var responseLength))
				return Array.Empty<byte>();

			try {
				return buffer.AsSpan(0, responseLength).ToArray();
			} finally {
				ArrayPool<byte>.Shared.Return(buffer);
			}
		}

		/// <summary>
		/// Exécute un handler d'appel hôte et rend la réponse dans un buffer loué au <see cref="ArrayPool{T}"/> :
		/// l'encodage écrit la valeur directement, sans arbre <see cref="V8Value"/> intermédiaire ni tableau à
		/// rendre. L'appelant rend <paramref name="buffer"/> au pool ; <c>false</c> = réponse vide.
		/// </summary>
		internal static bool TryInvokeHost(
			ulong hostId,
			byte[] payload,
			int offset,
			int length,
			IV8Promise binder,
			out byte[] buffer,
			out int responseLength
		) {
			buffer         = null;
			responseLength = 0;
			if (!HostHandlers.TryGetValue(hostId, out var handler)) {
				Logger.LogWarning(
					$"host call {hostId} has no handler registered",
					tag: nameof(V8Runtime)
				);
				return false;
			}

			var decoded = V8Codec.Decode(payload, offset, length);
			var args    = decoded.Kind == V8ValueKind.Array
				? Arguments(decoded)
				: new[] { decoded };
			try {
				var result = handler(args);
				V8Codec.Encode(result, binder, out buffer, out responseLength);
				return true;
			} catch (Exception e) {
				Debug.LogException(e);
				return false;
			}
		}

		/// <summary>Copie les items décodés dans un tableau d'arguments, sans passer par LINQ.</summary>
		private static object[] Arguments(V8Value array) {
			var items = array.Items;
			if (items == null || items.Count == 0)
				return Array.Empty<object>();

			var args = new object[items.Count];
			for (var i = 0; i < args.Length; i++)
				args[i] = items[i];
			return args;
		}

		/// <summary>
		/// Force <c>--jitless</c> sur toutes les plateformes. Flag GLOBAL à V8 : à régler avant le premier
		/// isolate. Sur iOS / visionOS il est toujours actif (le système interdit le JIT).
		/// </summary>
		public static bool ForceJitless;

		public static bool IsInitialized => _initialized;

		/// <summary>Vrai si V8 tourne sans JIT dans ce processus.</summary>
		public static bool IsJitless { get; private set; }

		public static string Version { get; private set; } = "?";

		/// <summary>Plateformes qui interdisent le JIT (pages exécutables) : V8 doit y être lancé en --jitless.</summary>
		public static bool PlatformRequiresJitless {
			get {
				var p = PlatformExtensions.RuntimePlatform;
				return p == Platform.IOS || p == Platform.VisionOS;
			}
		}

		public static void EnsureInitialized() {
			if (_initialized)
				return;
			if (!V8Native.IsBound)
				throw new InvalidOperationException("V8 native library is not bound (V8Native.Bind failed); cannot initialize isolates.");
			if (PlatformExtensions.RuntimePlatform == Platform.WebGL)
				throw new NotSupportedException("V8 native isolates are not available on WebGL (use the browser's own engine).");

			var jitless = ForceJitless || PlatformRequiresJitless;
			// v8_init renvoie le mode effectif (si V8 était déjà initialisé, c'est celui du premier appel).
			var r = V8Native.v8_init(jitless ? 1u : 0u);
			if (r < 0)
				throw new InvalidOperationException("v8_init failed");
			IsJitless = r == 1;
			if (PlatformRequiresJitless && !IsJitless)
				throw new InvalidOperationException("V8 must run with --jitless on this platform.");

			var buf = new byte[64];
			var n = V8Native.v8_version(buf, (uint)buf.Length);
			if (n > 0)
				Version = Encoding.UTF8.GetString(buf, 0, n);

			_initialized = true;
#if UNITY_EDITOR
			EditorApplication.update += Tick;
			AssemblyReloadEvents.beforeAssemblyReload += OnBeforeReload;
			EditorApplication.quitting += OnQuit;
#else
			Application.quitting += OnQuit;
			var go = new GameObject("[V8Runtime]") { hideFlags = HideFlags.HideAndDontSave };
			UnityEngine.Object.DontDestroyOnLoad(go);
			go.AddComponent<V8Pump>();
#endif
		}

		internal static void Register(V8Isolate isolate) => Live.Add(isolate);

		internal static void Unregister(V8Isolate isolate, ulong handle) {
			Live.Remove(isolate);
			Zombies.Add(handle); // libéré (v8_isolate_release) dès que le thread natif est fini
		}

		public static IReadOnlyList<V8Isolate> Isolates => Live;

		/// <summary>Budget total d'attente des appels hôte par frame, tous isolates confondus.</summary>
		private const double HOST_PUMP_BUDGET_MS = 0.5;

		/// <summary>Relève les événements de tous les isolates. Appelé chaque frame.</summary>
		public static void Tick() {
			if (!V8Native.IsBound)
				return;

			var deadline = System.Diagnostics.Stopwatch.GetTimestamp()
				+ (long)(HOST_PUMP_BUDGET_MS * System.Diagnostics.Stopwatch.Frequency / 1000.0);
			for (var i = Live.Count - 1; i >= 0; i--)
				if (i < Live.Count)
					Live[i].Tick(2000, deadline);

			for (var i = Zombies.Count - 1; i >= 0; i--)
				if (V8Native.v8_isolate_release(Zombies[i]) != 0)
					Zombies.RemoveAt(i);
		}

		/// <summary>Détruit tous les isolates (rechargement de domaine, fermeture de l'app, démontage du mod).</summary>
		public static void DisposeAll(int waitMs = 2000) {
			for (var i = Live.Count - 1; i >= 0; i--)
				if (i < Live.Count)
					Live[i].Dispose(waitMs);
			Tick();
		}

		// Sans ça, un rechargement de scripts laisserait des threads V8 orphelins dans l'éditeur.
		private static void OnBeforeReload() => DisposeAll(3000);
		private static void OnQuit() => DisposeAll(3000);
	}

#if !UNITY_EDITOR
	internal sealed class V8Pump : MonoBehaviour {
		private void Update() => V8Runtime.Tick();
		private void OnApplicationQuit() => V8Runtime.DisposeAll(3000);
	}
#endif
}
