using System;
using System.Collections.Generic;
using System.Dynamic;
using System.Globalization;
using System.Linq;
using System.Linq.Expressions;
using System.Reflection;
using Nox.CCK.Scripting;
using Nox.V8;
using Newtonsoft.Json.Linq;
using UnityEngine;
using Logger = Nox.CCK.Utils.Logger;
using Object = UnityEngine.Object;

namespace Nox.CCK.V8 {
	[Serializable]
	public class ExportEntry {
		/// <summary>The export's key/name as seen from the script.</summary>
		public string key;

		/// <summary>
		/// JSON payload for non-Object values (raw text for strings, JSON for
		/// value types and for arrays of value types).
		/// </summary>
		public string value;

		/// <summary>
		/// Object reference(s). Length 1 for a scalar UnityEngine.Object-derived
		/// type, length N for an array of such a type.
		/// </summary>
		public Object[] references;

		/// <summary>AssemblyQualifiedName of the exported type (may itself be an array type).</summary>
		public string type;

		/// <summary>
		/// Serialized UnityEvent(s) for event exports. Length 1 for a scalar
		/// event (null/empty for value exports), like <see cref="references"/>.
		/// SerializeReference is required: UnityEventBase is abstract and Unity
		/// silently skips fields whose element type is abstract without it.
		/// </summary>
		[SerializeReference]
		public UnityEngine.Events.UnityEventBase[] events;

		public object GetUnityEvent()
			=> events is { Length: > 0 } ? events[0] : null;

		public void SetUnityEvent(object value) {
			events = value is UnityEngine.Events.UnityEventBase evt
				? new[] { evt }
				: Array.Empty<UnityEngine.Events.UnityEventBase>();
		}
	}

	[Serializable, DisallowMultipleComponent]
	public class V8Script : MonoBehaviour, IV8Script, IDynamicMetaObjectProvider {
		/// <summary>
		/// The V8 script asset that this script is based on.
		/// Is a .js file.
		/// </summary>
		public V8File asset;

		/// <summary>
		/// The exports of the V8 script, made available to the script by key.
		/// </summary>
		[SerializeField]
		private ExportEntry[] exports = Array.Empty<ExportEntry>();

		private IV8Backing _backing;

		private DynamicObject _dynamic;

		/// <summary>Proxy dynamique : <c>v8.Dynamic.OnAwake()</c> → <c>InvokeFunction("onAwake")</c>.</summary>
		public DynamicObject Dynamic
			=> _dynamic ??= new ScriptDynamic(this);

		public DynamicMetaObject GetMetaObject(Expression parameter)
			=> new ScriptMetaObject(parameter, this);

		private sealed class ScriptMetaObject : DynamicMetaObject {
			private static readonly MethodInfo InvokeMethod = typeof(V8Script)
				.GetMethod(nameof(InvokeDynamic), BindingFlags.Instance | BindingFlags.NonPublic);

			private static readonly MethodInfo GetMethod = typeof(V8Script)
				.GetMethod(nameof(GetDynamicExport), BindingFlags.Instance | BindingFlags.NonPublic);

			private static readonly MethodInfo SetMethod = typeof(V8Script)
				.GetMethod(nameof(SetDynamicExport), BindingFlags.Instance | BindingFlags.NonPublic);

			public ScriptMetaObject(Expression expression, V8Script script)
				: base(expression, BindingRestrictions.Empty, script) { }

			public override DynamicMetaObject BindInvokeMember(InvokeMemberBinder binder, DynamicMetaObject[] args) {
				var parameters = new Expression[args.Length];
				for (var i = 0; i < args.Length; i++)
					parameters[i] = Expression.Convert(args[i].Expression, typeof(object));

				var call = Expression.Call(
					Expression.Convert(Expression, LimitType),
					InvokeMethod,
					Expression.Constant(binder.Name),
					Expression.NewArrayInit(typeof(object), parameters)
				);

				return new DynamicMetaObject(call, BindingRestrictions.GetTypeRestriction(Expression, LimitType));
			}

			public override DynamicMetaObject BindGetMember(GetMemberBinder binder) {
				var call = Expression.Call(
					Expression.Convert(Expression, LimitType),
					GetMethod,
					Expression.Constant(binder.Name)
				);

				return new DynamicMetaObject(call, BindingRestrictions.GetTypeRestriction(Expression, LimitType));
			}

			public override DynamicMetaObject BindSetMember(SetMemberBinder binder, DynamicMetaObject value) {
				var call = Expression.Call(
					Expression.Convert(Expression, LimitType),
					SetMethod,
					Expression.Constant(binder.Name),
					Expression.Convert(value.Expression, typeof(object))
				);

				return new DynamicMetaObject(call, BindingRestrictions.GetTypeRestriction(Expression, LimitType));
			}
		}

		private object InvokeDynamic(string name, object[] args) {
			try {
				if (TryInvokeHost(name, args, out var result))
					return result;

				InvokeFunction(new NameResolver(name).Resolve(NameResolver.camelCaseStyle), args);
			} catch (Exception e) {
				Logger.LogError(new Exception($"Error invoking '{name}': {e.Message}", e), tag: nameof(V8Script), context: this);
			}

			return null;
		}

		private object GetDynamicExport(string name) {
			try {
				if (TryGetHostMember(name, out var result))
					return result;

				var key     = new NameResolver(name).Resolve(NameResolver.camelCaseStyle);
				var exports = GetExports();
				return exports != null && exports.TryGetValue(key, out var value) ? value : null;
			} catch (Exception e) {
				Logger.LogError(new Exception($"Error reading '{name}': {e.Message}", e), tag: nameof(V8Script), context: this);
				return null;
			}
		}

		private object SetDynamicExport(string name, object value) {
			try {
				var type   = GetType();
				var flags  = BindingFlags.Instance | BindingFlags.Public;
				var member = type.GetProperty(name, flags);
				if (member != null && member.CanWrite) {
					member.SetValue(this, value);
					return value;
				}

				var field = type.GetField(name, flags);
				if (field != null) {
					field.SetValue(this, value);
					return value;
				}

				Logger.LogWarning($"'{name}' is not a writable member of {type.Name}.", tag: nameof(V8Script), context: this);
			} catch (Exception e) {
				Logger.LogError(new Exception($"Error writing '{name}': {e.Message}", e), tag: nameof(V8Script), context: this);
			}

			return value;
		}

		private bool TryGetHostMember(string name, out object result) {
			var flags  = BindingFlags.Instance | BindingFlags.Public;
			var type   = GetType();
			var member = (MemberInfo)type.GetProperty(name, flags) ?? type.GetField(name, flags);

			switch (member) {
				case PropertyInfo property:
					result = property.CanRead ? property.GetValue(this) : null;
					return true;
				case FieldInfo field:
					result = field.GetValue(this);
					return true;
				default:
					result = null;
					return false;
			}
		}

		private bool TryInvokeHost(string name, object[] args, out object result) {
			var methods = GetType().GetMember(name, BindingFlags.Instance | BindingFlags.Public);
			for (var i = 0; i < methods.Length; i++) {
				if (methods[i] is not MethodInfo method || method.GetParameters().Length != args.Length)
					continue;

				result = method.Invoke(this, args);
				return true;
			}

			result = null;
			return false;
		}

		private sealed class ScriptDynamic : DynamicObject {
			private readonly V8Script _script;

			public ScriptDynamic(V8Script script)
				=> _script = script;

			public override bool TryInvokeMember(InvokeMemberBinder binder, object[] args, out object result) {
				result = _script.InvokeDynamic(binder.Name, args);
				return true;
			}

			public override bool TryGetMember(GetMemberBinder binder, out object result) {
				result = _script.GetDynamicExport(binder.Name);
				return true;
			}

			public override bool TrySetMember(SetMemberBinder binder, object value) {
				_script.SetDynamicExport(binder.Name, value);
				return true;
			}
		}

		// ReSharper disable Unity.PerformanceAnalysis
		public IV8Backing GetBacking() {
			if (_backing is Object backing && !backing)
				_backing = null;

			return _backing ??= GetComponent<IV8Backing>();
		}

		public void InvokeFunction(string functionName, params object[] args)
			=> GetBacking()?.Invoke(functionName, args);

		public object CallFunction(string functionName, params object[] args)
			=> GetBacking()?.Call(functionName, args);

		public T CallFunction<T>(string functionName, params object[] args)
			=> GetBacking() != null
				? GetBacking().Call<T>(functionName, args)
				: default;

		public void InvokeFunction(string functionName)
			=> InvokeFunction(functionName, Array.Empty<object>());

		public object CallFunction(string functionName)
			=> CallFunction(functionName, Array.Empty<object>());

		public T CallFunction<T>(string functionName)
			=> CallFunction<T>(functionName, Array.Empty<object>());

		public void Awake() => InvokeFunction("onAwake");
		public void Start() => InvokeFunction("onStart");
		public void Update() => InvokeFunction("onUpdate");
		public void FixedUpdate() => InvokeFunction("onFixedUpdate");
		public void LateUpdate() => InvokeFunction("onLateUpdate");
		public void OnDestroy() => InvokeFunction("onDestroy");
		public void OnEnable() => InvokeFunction("onEnable");
		public void OnDisable() => InvokeFunction("onDisable");
		public void OnValidate() => InvokeFunction("onValidate");
		public void Reset() => InvokeFunction("onReset");

		public void OnAnimatorIK(int layerIndex) => InvokeFunction("onAnimatorIK", layerIndex);
		public void OnAnimatorMove() => InvokeFunction("onAnimatorMove");
		public void OnApplicationFocus(bool hasFocus) => InvokeFunction("onApplicationFocus", hasFocus);
		public void OnApplicationPause(bool pauseStatus) => InvokeFunction("onApplicationPause", pauseStatus);
		public void OnApplicationQuit() => InvokeFunction("onApplicationQuit");
		public void OnAudioFilterRead(float[] data, int channels) => InvokeFunction("onAudioFilterRead", data, channels);
		public void OnBecameInvisible() => InvokeFunction("onBecameInvisible");
		public void OnBecameVisible() => InvokeFunction("onBecameVisible");
		public void OnCollisionEnter(Collision collision) => InvokeFunction("onCollisionEnter", collision);
		public void OnCollisionEnter2D(Collision2D collision) => InvokeFunction("onCollisionEnter2D", collision);
		public void OnCollisionExit(Collision collision) => InvokeFunction("onCollisionExit", collision);
		public void OnCollisionExit2D(Collision2D collision) => InvokeFunction("onCollisionExit2D", collision);
		public void OnCollisionStay(Collision collision) => InvokeFunction("onCollisionStay", collision);
		public void OnCollisionStay2D(Collision2D collision) => InvokeFunction("onCollisionStay2D", collision);
		public void OnConnectedToServer() => InvokeFunction("onConnectedToServer");
		public void OnControllerColliderHit(ControllerColliderHit hit) => InvokeFunction("onControllerColliderHit", hit);
		public void OnGUI() => InvokeFunction("onGUI");
		public void OnJointBreak(float breakForce) => InvokeFunction("onJointBreak", breakForce);
		public void OnJointBreak2D(Joint2D brokenJoint) => InvokeFunction("onJointBreak2D", brokenJoint);
		public void OnMouseDown() => InvokeFunction("onMouseDown");
		public void OnMouseDrag() => InvokeFunction("onMouseDrag");
		public void OnMouseEnter() => InvokeFunction("onMouseEnter");
		public void OnMouseExit() => InvokeFunction("onMouseExit");
		public void OnMouseOver() => InvokeFunction("onMouseOver");
		public void OnMouseUp() => InvokeFunction("onMouseUp");
		public void OnMouseUpAsButton() => InvokeFunction("onMouseUpAsButton");
		public void OnParticleCollision(GameObject other) => InvokeFunction("onParticleCollision", other);
		public void OnParticleSystemStopped() => InvokeFunction("onParticleSystemStopped");
		public void OnParticleTrigger() => InvokeFunction("onParticleTrigger");
		public void OnParticleUpdateJobScheduled() => InvokeFunction("onParticleUpdateJobScheduled");
		public void OnRenderObject() => InvokeFunction("onRenderObject");
		public void OnServerInitialized() => InvokeFunction("onServerInitialized");
		public void OnTransformChildrenChanged() => InvokeFunction("onTransformChildrenChanged");
		public void OnTransformParentChanged() => InvokeFunction("onTransformParentChanged");
		public void OnTriggerEnter(Collider other) => InvokeFunction("onTriggerEnter", other);
		public void OnTriggerEnter2D(Collider2D other) => InvokeFunction("onTriggerEnter2D", other);
		public void OnTriggerExit(Collider other) => InvokeFunction("onTriggerExit", other);
		public void OnTriggerExit2D(Collider2D other) => InvokeFunction("onTriggerExit2D", other);
		public void OnTriggerStay(Collider other) => InvokeFunction("onTriggerStay", other);
		public void OnTriggerStay2D(Collider2D other) => InvokeFunction("onTriggerStay2D", other);
		public void OnWillRenderObject() => InvokeFunction("onWillRenderObject");
		public void OnDrawGizmos() => InvokeFunction("onDrawGizmos");
		public void OnDrawGizmosSelected() => InvokeFunction("onDrawGizmosSelected");

		public string GetContent()
			=> asset ? asset.text : string.Empty;

#if UNITY_EDITOR
		public void SyncExportsFromScript() {
			if (!asset) return;

			var declarations = V8ExportParser.Parse(asset.text);
			if (declarations.Count == 0) return;

			var existing = new Dictionary<string, ExportEntry>(StringComparer.Ordinal);
			foreach (var entry in exports)
				if (!string.IsNullOrEmpty(entry.key))
					existing[entry.key] = entry;

			var merged = new List<ExportEntry>();
			foreach (var decl in declarations) {
				if (existing.TryGetValue(decl.Name, out var current)) {
					if (decl.IsEvent && current.GetUnityEvent() == null) {
						var eventType = decl.EventParams != null
							? V8ExportParser.ResolveEventType(decl.EventParams)
							: V8ExportParser.ResolveType(decl.TypeName, decl.DefaultValue);
						current.SetUnityEvent(V8ExportParser.CreateUnityEvent(eventType));
						current.type = eventType?.AssemblyQualifiedName ?? typeof(UnityEngine.Events.UnityEvent).AssemblyQualifiedName;
					}
					merged.Add(current);
					continue;
				}

				if (decl.IsEvent) {
					var eventType = decl.EventParams != null
						? V8ExportParser.ResolveEventType(decl.EventParams)
						: V8ExportParser.ResolveType(decl.TypeName, decl.DefaultValue);
					var entry     = new ExportEntry {
						key  = decl.Name,
						type = eventType?.AssemblyQualifiedName ?? typeof(UnityEngine.Events.UnityEvent).AssemblyQualifiedName,
					};
					entry.SetUnityEvent(V8ExportParser.CreateUnityEvent(eventType));
					merged.Add(entry);
					continue;
				}

				var type  = V8ExportParser.ResolveType(decl.TypeName, decl.DefaultValue);
				var value = V8ExportParser.ParseDefaultValue(decl.DefaultValue, type);
				merged.Add(Serialize(decl.Name, type, value));
			}

			var declared = new HashSet<string>(
				merged.Select(entry => entry.key),
				StringComparer.Ordinal
			);
			foreach (var entry in exports)
				if (!string.IsNullOrEmpty(entry.key) && !declared.Contains(entry.key))
					merged.Add(entry);

			var changed = merged.Count != exports.Length;
			if (!changed) {
				for (var i = 0; i < merged.Count; i++) {
					if (!ReferenceEquals(merged[i], exports[i])) {
						changed = true;
						break;
					}
				}
			}

			exports = merged.ToArray();
			if (changed)
				UnityEditor.EditorUtility.SetDirty(this);
		}
#endif

		public Dictionary<string, object> GetExports() {
			var result = new Dictionary<string, object>();

			foreach (var entry in exports) {
				var (success, value) = TryDeserialize(entry);
				if (success) result[entry.key] = value;
			}

			return result;
		}

#if UNITY_EDITOR
		public void SetExports(Dictionary<string, object> exports) {
			this.exports = exports
				.Select(e => Serialize(e.Key, e.Value?.GetType() ?? typeof(object), e.Value))
				.ToArray();
		}
#endif

		private (bool success, object value) TryDeserialize(ExportEntry entry) {
			try {
				var unityEvent = entry.GetUnityEvent();
				if (unityEvent != null)
					return (true, unityEvent);

				var type = Type.GetType(entry.type ?? string.Empty);
				if (type == null) return (true, null);

				if (type.IsArray) {
					var elementType = type.GetElementType();
					if (elementType == null) return (false, null);

					if (typeof(Object).IsAssignableFrom(elementType)) {
						var refs = entry.references ?? Array.Empty<Object>();
						var arr  = Array.CreateInstance(elementType, refs.Length);
						for (var i = 0; i < refs.Length; i++) arr.SetValue(refs[i], i);
						return (true, arr);
					}

					if (string.IsNullOrEmpty(entry.value))
						return (true, Array.CreateInstance(elementType, 0));

					return (true, JToken.Parse(entry.value).ToObject(type));
				}

				if (typeof(Object).IsAssignableFrom(type))
					return (true, entry.references is { Length: > 0 } ? entry.references[0] : null);

				if (type == typeof(string))
					return (true, entry.value);

				if (!string.IsNullOrEmpty(entry.value))
					return (true, ParseScalar(entry.value, type));

				return (true, type.IsValueType ? Activator.CreateInstance(type) : null);
			}
			catch {
				Logger.LogWarning(
					$"'{entry.value}' (key: {entry.key}) is not convertable to {entry.type}.",
					tag: nameof(V8Script),
					context: this
				);
				return (false, null);
			}
		}

		/// <summary>
		/// Lit une valeur sérialisée. Les assets écrits avant le passage à la culture invariante
		/// peuvent porter un séparateur décimal local (<c>0,25</c>) : on retente alors en culture courante.
		/// </summary>
		private static object ParseScalar(string text, Type type) {
			try {
				return JToken.Parse(text).ToObject(type);
			} catch {
				if (double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var number)
					|| double.TryParse(text, NumberStyles.Float, CultureInfo.CurrentCulture, out number))
					return Convert.ChangeType(number, type, CultureInfo.InvariantCulture);
				throw;
			}
		}

#if UNITY_EDITOR
		public List<(string Key, Type Type, object Value)> GetExportsDetailed() {
			var list = new List<(string, Type, object)>();

			foreach (var entry in exports) {
				var type = Type.GetType(entry.type ?? string.Empty) ?? typeof(string);
				var (_, value) = TryDeserialize(entry);
				list.Add((entry.key, type, value));
			}

			return list;
		}

		public void SetExportsDetailed(IEnumerable<(string Key, Type Type, object Value)> ex) {
			var existing = new Dictionary<string, ExportEntry>(StringComparer.Ordinal);
			foreach (var entry in exports)
				if (!string.IsNullOrEmpty(entry.key))
					existing[entry.key] = entry;

			exports = ex.Select(e => {
				var entry = Serialize(e.Key, e.Type, e.Value);
				if (entry.GetUnityEvent() == null
					&& existing.TryGetValue(e.Key, out var current)
					&& current.GetUnityEvent() is { } currentEvent)
					entry.SetUnityEvent(currentEvent);
				return entry;
			}).ToArray();
		}

		private static ExportEntry Serialize(string key, Type type, object value) {
			var entry = new ExportEntry { key = key, type = type?.AssemblyQualifiedName ?? "null" };
			if (type == null) return entry;

			if (type == typeof(UnityEngine.Events.UnityEvent)
				|| (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(UnityEngine.Events.UnityEvent<>))
				|| (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(UnityEngine.Events.UnityEvent<,>))
				|| (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(UnityEngine.Events.UnityEvent<,,>))
				|| (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(UnityEngine.Events.UnityEvent<,,,>))) {
				entry.SetUnityEvent(value ?? V8ExportParser.CreateUnityEvent(type));
				return entry;
			}

			if (type.IsArray) {
				var elementType = type.GetElementType() ?? typeof(object);
				var array       = value as Array ?? Array.CreateInstance(elementType, 0);

				if (typeof(Object).IsAssignableFrom(elementType))
					entry.references = array.Cast<Object>().ToArray();
				else
					entry.value = JToken.FromObject(array).ToString(Newtonsoft.Json.Formatting.None);

				return entry;
			}

			if (typeof(Object).IsAssignableFrom(type)) {
				entry.references = value is Object obj ? new[] { obj } : Array.Empty<Object>();
				return entry;
			}

			if (type == typeof(string)) {
				entry.value = value as string ?? string.Empty;
				return entry;
			}

			entry.value = JToken.FromObject(value ?? Activator.CreateInstance(type))
				.ToString(Newtonsoft.Json.Formatting.None);
			return entry;
		}
#endif
	}
}
