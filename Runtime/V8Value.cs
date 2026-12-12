using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Numerics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using Cysharp.Threading.Tasks;
using Newtonsoft.Json.Linq;

namespace Nox.V8.Runtime {
	public enum V8ValueKind {
		Undefined,
		Null,
		Boolean,
		Number,
		String,
		BigInt,
		Symbol,
		Array,
		Object,
		Function,
	}

	/// <summary>
	/// Encodeur d'une valeur asynchrone C# (Task/UniTask) en Promise JS. Fourni par l'hôte
	/// (l'isolate) car la conversion dépend du cycle de vie de l'isolate.
	/// </summary>
	public interface IV8Promise {
		/// <summary>Si <paramref name="value"/> est une Task/UniTask, lui associe un id de Promise. Sinon <c>false</c>.</summary>
		bool TryBind(object value, out ulong promiseId);
	}

	/// <summary>
	/// Convertit une fonction JS retenue par un handle en délégué .NET appelable. Fourni par l'hôte
	/// (l'isolate), car l'appel dépend de l'isolate qui possède la fonction.
	/// </summary>
	public interface IV8FunctionBinder {
		/// <summary>Délégué qui rappelle la fonction JS <paramref name="handle"/>.</summary>
		Func<object[], object> BindFunction(ulong handle);
	}

	/// <summary>
	/// Représentation C# d'une valeur JavaScript, miroir de <c>V8Value</c> côté Rust (`codec.rs`).
	/// <see cref="From"/> convertit n'importe quel type .NET en primitives / tableaux / objets ;
	/// <see cref="V8Codec"/> sérialise ensuite cet arbre. Date, Error, Promise et les classes .NET
	/// sont portés par <see cref="ClassName"/> sur un objet, sans tag dédié.
	/// </summary>
	public sealed class V8Value {
		public const string DateClassName    = "Date";
		public const string ErrorClassName   = "Error";
		public const string PromiseClassName = "Promise";
		public const string CallbackClassName = "Callback";
		public const string HostClassName    = "Host";
		public const string MethodClassName  = "Method";
		public const string PropertyClassName = "Property";

		private const int MaxDepth = 24;
		private const int MaxItems = 100_000;

		public V8ValueKind Kind { get; }

		public bool   Boolean      { get; private set; }
		public double Number       { get; private set; }
		public string Text         { get; private set; }
		public List<V8Value> Items { get; private set; }
		public string ClassName    { get; private set; }
		public List<KeyValuePair<string, V8Value>> Entries { get; private set; }
		public ulong  Handle       { get; private set; }

		private V8Value(V8ValueKind kind) => Kind = kind;

		public static readonly V8Value Undefined = new(V8ValueKind.Undefined);
		public static readonly V8Value Null      = new(V8ValueKind.Null);

		public static V8Value BooleanValue(bool value)
			=> new(V8ValueKind.Boolean) { Boolean = value };

		public static V8Value NumberValue(double value)
			=> new(V8ValueKind.Number) { Number = value };

		public static V8Value StringValue(string value)
			=> new(V8ValueKind.String) { Text = value ?? string.Empty };

		public static V8Value BigIntValue(string decimalText)
			=> new(V8ValueKind.BigInt) { Text = decimalText ?? "0" };

		public static V8Value SymbolValue(string description)
			=> new(V8ValueKind.Symbol) { Text = description ?? string.Empty };

		public static V8Value FunctionValue(ulong handle)
			=> new(V8ValueKind.Function) { Handle = handle };

		public static V8Value ArrayValue(IEnumerable<V8Value> items)
			=> new(V8ValueKind.Array) { Items = items is List<V8Value> list ? list : new List<V8Value>(items) };

		public static V8Value ObjectValue(IEnumerable<KeyValuePair<string, V8Value>> entries)
			=> ClassObject(string.Empty, entries);

		public static V8Value ClassObject(string className, IEnumerable<KeyValuePair<string, V8Value>> entries)
			=> new(V8ValueKind.Object) {
				ClassName = className ?? string.Empty,
				Entries   = entries is List<KeyValuePair<string, V8Value>> list
					? list
					: new List<KeyValuePair<string, V8Value>>(entries),
			};

		public static V8Value DateValue(long epochMillis)
			=> ClassObject(DateClassName, new[] {
				new KeyValuePair<string, V8Value>("time", NumberValue(epochMillis)),
			});

		public static V8Value ErrorValue(string name, string message, string stack)
			=> ClassObject(ErrorClassName, new[] {
				new KeyValuePair<string, V8Value>("name", StringValue(name)),
				new KeyValuePair<string, V8Value>("message", StringValue(message)),
				new KeyValuePair<string, V8Value>("stack", StringValue(stack ?? string.Empty)),
			});

		public static V8Value PromiseValue(ulong promiseId)
			=> ClassObject(PromiseClassName, new[] {
				new KeyValuePair<string, V8Value>("id", NumberValue(promiseId)),
			});

		/// <summary>
		/// Fonction JS qui rappelle l'hôte (<paramref name="hostId"/> = handler enregistré via
		/// <see cref="V8Runtime.RegisterHost"/>), sans passer par du code JS généré.
		/// </summary>
		public static V8Value HostFunction(ulong hostId)
			=> ClassObject(CallbackClassName, new[] {
				new KeyValuePair<string, V8Value>("id", NumberValue(hostId)),
			});

		/// <summary>
		/// Méthode exposée sur un objet hôte : posée en fonction JS qui rappelle
		/// <paramref name="hostId"/> avec les arguments de l'appel. Posée sur une entrée d'objet
		/// (<c>{ "fetch": Method(id) }</c>), elle devient une fonction réelle, pas une valeur calculée.
		/// </summary>
		public static V8Value Method(ulong hostId)
			=> ClassObject(MethodClassName, new[] {
				new KeyValuePair<string, V8Value>("id", NumberValue(hostId)),
			});

		/// <summary>
		/// Propriété exposée sur un objet hôte : posée en accesseur JS (<c>get</c> / <c>set</c>),
		/// chacun rappelant son handler avec <c>[clé]</c> (lecture) ou <c>[clé, valeur]</c> (écriture).
		/// <paramref name="setter"/> à <c>0</c> = lecture seule.
		/// </summary>
		public static V8Value Property(ulong getter, ulong setter = 0)
			=> ClassObject(PropertyClassName, new[] {
				new KeyValuePair<string, V8Value>("get", NumberValue(getter)),
				new KeyValuePair<string, V8Value>("set", NumberValue(setter)),
			});

		/// <summary>
		/// Convertit une valeur reçue par un handler d'appel hôte (<c>Func&lt;object[], object&gt;</c>) en
		/// objet .NET. Les arguments transmis par le natif sont des <see cref="V8Value"/>, jamais des
		/// primitives CLR. Une fonction devient un délégué qui rappelle l'isolate quand un
		/// <paramref name="functions"/> est fourni.
		/// </summary>
		public static object ToManaged(object value, IV8FunctionBinder functions = null) {
			if (value is not V8Value v)
				return value;

			switch (v.Kind) {
				case V8ValueKind.Undefined:
				case V8ValueKind.Null:
					return null;
				case V8ValueKind.Boolean:
					return v.Boolean;
				case V8ValueKind.Number:
					return v.Number;
				case V8ValueKind.String:
					return v.Text;
				case V8ValueKind.Function:
					return functions?.BindFunction(v.Handle);
				case V8ValueKind.Array: {
					var items = v.Items;
					if (items == null || items.Count == 0)
						return Array.Empty<object>();

					var array = new object[items.Count];
					for (var i = 0; i < array.Length; i++)
						array[i] = ToManaged(items[i], functions);
					return array;
				}
				case V8ValueKind.Object: {
					var entries = v.Entries;
					if (entries == null || entries.Count == 0)
						return new Dictionary<string, object>();

					var dictionary = new Dictionary<string, object>(entries.Count, StringComparer.Ordinal);
					for (var i = 0; i < entries.Count; i++)
						dictionary[entries[i].Key] = ToManaged(entries[i].Value, functions);
					return dictionary;
				}
				default:
					return null;
			}
		}

		/// <summary>
		/// Objet hôte : une entrée par membre. Une valeur simple est un membre de données,
		/// <see cref="Property"/> un accesseur (get / set), <see cref="Method"/> une fonction.
		/// </summary>
		public static V8Value HostObject(IEnumerable<KeyValuePair<string, V8Value>> entries)
			=> ClassObject(HostClassName, entries);

		/// <summary>Ensemble de détection de cycles réutilisé : un par thread, vidé à chaque conversion racine.</summary>
		[ThreadStatic] private static HashSet<object> s_seen;

		/// <summary>Profondeur d'imbrication de <see cref="From"/> sur ce thread (seul le niveau 0 vide l'ensemble).</summary>
		[ThreadStatic] private static int s_nesting;

		/// <summary>Convertit une valeur .NET en <see cref="V8Value"/> (primitives, collections, réflexion).</summary>
		public static V8Value From(object value, IV8Promise binder = null) {
			var seen = s_seen ??= new HashSet<object>(ReferenceComparer.Instance);
			if (s_nesting++ == 0)
				seen.Clear();

			try {
				return ToV8(value, 0, seen, binder);
			} finally {
				if (--s_nesting == 0)
					seen.Clear();
			}
		}

		// ---- UniTask <-> Task ----------------------------------------------------------------

		/// <summary>UniTask → Task.</summary>
		public static Task ToTask(UniTask task) => task.AsTask();

		/// <summary>UniTask&lt;T&gt; → Task&lt;T&gt;.</summary>
		public static Task<T> ToTask<T>(UniTask<T> task) => task.AsTask();

		/// <summary>Task → UniTask.</summary>
		public static UniTask ToUniTask(Task task) => task.AsUniTask();

		/// <summary>Task&lt;T&gt; → UniTask&lt;T&gt;.</summary>
		public static UniTask<T> ToUniTask<T>(Task<T> task) => task.AsUniTask();

		/// <summary>Convertit un objet Task/UniTask (n'importe quel T) en <see cref="Task"/>, sinon <c>null</c>.</summary>
		public static Task ToTask(object value) {
			switch (value) {
				case null:
					return null;
				case Task task:
					return task;
				case UniTask uniTask:
					return uniTask.AsTask();
				case UniTask<object> objects:
					return objects.AsTask();
			}

			var type = value.GetType();
			if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(UniTask<>))
				return InvokeAsTask(type, value);
			return null;
		}

		private static readonly Dictionary<Type, MethodInfo> s_asTask = new();

		private static Task InvokeAsTask(Type uniTaskType, object value) {
			MethodInfo method;
			lock (s_asTask) {
				if (!s_asTask.TryGetValue(uniTaskType, out method)) {
					method = FindAsTask(uniTaskType);
					s_asTask[uniTaskType] = method;
				}
			}

			return method?.Invoke(null, new[] { value }) as Task;
		}

		private static MethodInfo FindAsTask(Type uniTaskType) {
			var element = uniTaskType.GetGenericArguments()[0];
			foreach (var method in typeof(UniTaskExtensions).GetMethods(BindingFlags.Public | BindingFlags.Static)) {
				if (method.Name != "AsTask")
					continue;
				var parameters = method.GetParameters();
				if (parameters.Length != 1)
					continue;
				var parameterType = parameters[0].ParameterType;
				if (!parameterType.IsGenericType || parameterType.GetGenericTypeDefinition() != typeof(UniTask<>))
					continue;
				return method.MakeGenericMethod(element);
			}

			return null;
		}

		private static V8Value ToV8(object value, int depth, HashSet<object> seen, IV8Promise binder) {
			if (depth > MaxDepth)
				return Null;

			if (value is V8Value encoded)
				return encoded;

			switch (value) {
				case null:
					return Null;
				case bool b:
					return BooleanValue(b);
				case string s:
					return StringValue(s);
				case char c:
					return StringValue(c.ToString());
				case sbyte sb:
					return NumberValue(sb);
				case byte by:
					return NumberValue(by);
				case short sh:
					return NumberValue(sh);
				case ushort us:
					return NumberValue(us);
				case int i:
					return NumberValue(i);
				case uint ui:
					return NumberValue(ui);
				case long l:
					return NumberValue(l);
				case ulong ul:
					return NumberValue(ul);
				case float f:
					return NumberValue(f);
				case double d:
					return NumberValue(d);
				case decimal m:
					return NumberValue((double)m);
			}

			var type = value.GetType();

			if (type.IsEnum)
				return NumberValue(Convert.ToDouble(Convert.ToInt64(value)));
			if (value is DateTime dateTime)
				return DateValue(new DateTimeOffset(dateTime.ToUniversalTime()).ToUnixTimeMilliseconds());
			if (value is DateTimeOffset dateTimeOffset)
				return DateValue(dateTimeOffset.ToUnixTimeMilliseconds());
			if (value is BigInteger bigInteger)
				return BigIntValue(bigInteger.ToString(CultureInfo.InvariantCulture));
			if (value is Guid || value is TimeSpan)
				return StringValue(value.ToString());
			if (value is Exception exception)
				return ErrorValue(exception.GetType().Name, exception.Message ?? string.Empty, exception.StackTrace);
			if (value is JToken token)
				return FromToken(token, depth, seen, binder);

			if (binder != null && binder.TryBind(value, out var promiseId))
				return PromiseValue(promiseId);

			var isReference = !type.IsValueType;
			if (isReference && !seen.Add(value))
				return Null;
			try {
				if (value is IDictionary<string, object> stringDict) {
					var entries = new List<KeyValuePair<string, V8Value>>(stringDict.Count);
					foreach (var pair in stringDict) {
						if (entries.Count >= MaxItems)
							break;
						entries.Add(new KeyValuePair<string, V8Value>(pair.Key, ToV8(pair.Value, depth + 1, seen, binder)));
					}
					return ObjectValue(entries);
				}
				if (value is IDictionary dictionary) {
					var entries = new List<KeyValuePair<string, V8Value>>(dictionary.Count);
					foreach (DictionaryEntry entry in dictionary) {
						if (entries.Count >= MaxItems)
							break;
						entries.Add(new KeyValuePair<string, V8Value>(
							entry.Key?.ToString() ?? string.Empty,
							ToV8(entry.Value, depth + 1, seen, binder)));
					}
					return ObjectValue(entries);
				}
				if (value is IEnumerable enumerable) {
					var items = new List<V8Value>();
					foreach (var item in enumerable) {
						if (items.Count >= MaxItems)
							break;
						items.Add(ToV8(item, depth + 1, seen, binder));
					}
					return ArrayValue(items);
				}
				return FromReflective(value, type, depth, seen, binder);
			} finally {
				if (isReference)
					seen.Remove(value);
			}
		}

		private static V8Value FromToken(JToken token, int depth, HashSet<object> seen, IV8Promise binder) {
			switch (token) {
				case JObject obj: {
					var entries = new List<KeyValuePair<string, V8Value>>(obj.Count);
					foreach (var prop in obj.Properties()) {
						if (entries.Count >= MaxItems)
							break;
						entries.Add(new KeyValuePair<string, V8Value>(prop.Name, ToV8(prop.Value, depth + 1, seen, binder)));
					}
					return ObjectValue(entries);
				}
				case JArray arr: {
					var items = new List<V8Value>(arr.Count);
					foreach (var item in arr) {
						if (items.Count >= MaxItems)
							break;
						items.Add(ToV8(item, depth + 1, seen, binder));
					}
					return ArrayValue(items);
				}
				case JValue jv:
					return ToV8(jv.Value, depth, seen, binder);
				default:
					return Null;
			}
		}

		private static V8Value FromReflective(object instance, Type type, int depth, HashSet<object> seen, IV8Promise binder) {
			const BindingFlags flags = BindingFlags.Public | BindingFlags.Instance;

			var entries = new List<KeyValuePair<string, V8Value>>();
			foreach (var field in type.GetFields(flags)) {
				if (entries.Count >= MaxItems)
					break;
				try {
					entries.Add(new KeyValuePair<string, V8Value>(field.Name, ToV8(field.GetValue(instance), depth + 1, seen, binder)));
				} catch {
				}
			}

			if (!type.IsValueType) {
				foreach (var prop in type.GetProperties(flags)) {
					if (entries.Count >= MaxItems)
						break;
					if (!prop.CanRead || prop.GetIndexParameters().Length > 0)
						continue;
					try {
						entries.Add(new KeyValuePair<string, V8Value>(prop.Name, ToV8(prop.GetValue(instance), depth + 1, seen, binder)));
					} catch {
					}
				}
			}

			return ClassObject(type.Name, entries);
		}

		internal sealed class ReferenceComparer : IEqualityComparer<object> {
			public static readonly ReferenceComparer Instance = new();
			public new bool Equals(object x, object y)
				=> ReferenceEquals(x, y);
			public int GetHashCode(object obj)
				=> RuntimeHelpers.GetHashCode(obj);
		}
	}
}
