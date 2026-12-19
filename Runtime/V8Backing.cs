using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Nox.CCK.Build;
using Nox.CCK.Utils;
using Nox.CCK.V8;
using Nox.V8;
using UnityEngine;
using NoxLogger = Nox.CCK.Utils.Logger;

namespace Nox.V8.Runtime {
	[RequireComponent(typeof(V8Script))]
	public class V8Backing : MonoBehaviour, IV8Backing, ICompilable {
		public V8Isolate Isolate;
		public V8Script  script;

		private readonly Dictionary<string, bool> _methodCache = new(StringComparer.Ordinal);
		private static readonly object[]          NoArgs       = Array.Empty<object>();

		public void Compile()
			=> DestroyImmediate(this);

		public string[] GetProperties()
			=> Isolate != null
				? new[] { "exports" }
				: Array.Empty<string>();

		public object GetProperty(string propertyName) {
			if (Main.CoreAPI.Lifetime.IsCancellationRequested || Isolate == null)
				return null;
			try {
				var task = Isolate.EvalAsync($"JSON.stringify(globalThis.{propertyName} ?? null)");
				if (!Isolate.Wait(task))
					return null;
				var result = task.Result;
				return result.Ok ? ParseResult(result.Value) : null;
			} catch (Exception e) {
				NoxLogger.LogError($"Error getting property {propertyName}: {e.Message}", this);
				return null;
			}
		}

		private void OnValidate() {
			script ??= GetComponent<V8Script>();
			if (Isolate == null)
				Prepare();
		}

		public void Prepare() {
			if (Main.CoreAPI.Lifetime.IsCancellationRequested)
				return;

			script ??= GetComponent<V8Script>();

			NoxLogger.Log("Prepare");
			_methodCache.Clear();
			if (Isolate != null) {
				Isolate.Dispose();
				Isolate = null;
			}

			try {
				Isolate = new V8Isolate(new V8IsolateOptions {
					Name             = $"v8:{GetEntityId()}",
					MaxHeapBytes     = 4L * 1024 * 1024,
					DefaultTimeoutMs = 5000,
				});
				Isolate.OnEvent.AddListener(HandleJsEvent);

				try {
					var exports = script.GetExports();
					foreach (var prop in exports)
						Isolate.SetGlobal(prop.Key, prop.Value);
					Isolate.SetGlobal("exports", exports);
				} catch (Exception e) {
					NoxLogger.LogError($"Error parsing exports: {e.Message}", this);
				}

				var eventNames = InjectTypedExports();

				var source = script.asset
					? script.asset.text
					: string.Empty;

				Isolate.AddModule("__main__", source);

				var evalTask = Isolate.RunModuleAsync("__main__", source);
				if (!Isolate.Wait(evalTask, 5000))
					throw new TimeoutException("the module did not finish in time");

				var evalResult = evalTask.Result;
				if (!evalResult.Ok) {
					NoxLogger.LogError($"Error executing onPrepare function: {evalResult.Error}", this);
					Isolate.Dispose();
					Isolate = null;
					return;
				}

				Invoke("onPrepare");
			} catch (Exception e) {
				NoxLogger.LogError($"Error executing onPrepare function: {e.Message}", this);
				NoxLogger.LogError(e, this);
				Isolate = null;
			}
		}

		private readonly Dictionary<string, object> _eventHandlers = new(StringComparer.Ordinal);
		private readonly Dictionary<string, object> _eventTargets  = new(StringComparer.Ordinal);
		private readonly V8ScriptHandle             _scriptHandle  = new("v8");

		private List<string> InjectTypedExports() {
			var eventNames = new List<string>();
			if (Isolate == null || !script || !script.asset)
				return eventNames;

			try {
				var declarations = V8ExportParser.Parse(script.asset.text);
				var exports      = script.GetExports();
				foreach (var decl in declarations) {
					if (decl.IsEvent) {
						eventNames.Add(decl.Name);
						_scriptHandle.RegisterEvent(decl.Name);
						BindUnityEvent(decl.Name, exports);
						continue;
					}
					if (exports.TryGetValue(decl.Name, out var value)) {
						Isolate.SetGlobal(decl.Name, value);
					} else if (!string.IsNullOrEmpty(decl.DefaultValue)) {
						var type   = V8ExportParser.ResolveType(decl.TypeName, decl.DefaultValue);
						var parsed = V8ExportParser.ParseDefaultValue(decl.DefaultValue, type);
						Isolate.SetGlobal(decl.Name, parsed);
					}
				}
			} catch (Exception e) {
				NoxLogger.LogError($"Error injecting typed exports: {e.Message}", this);
			}
			return eventNames;
		}

		private void BindUnityEvent(string name, Dictionary<string, object> exports) {
			if (!exports.TryGetValue(name, out var value) || value == null)
				return;

			var eventType = value.GetType();
			if (!typeof(UnityEngine.Events.UnityEventBase).IsAssignableFrom(eventType))
				return;

			if (_eventHandlers.TryGetValue(name, out var previous) && _eventTargets.TryGetValue(name, out var previousTarget))
				RemoveUnityListener(previousTarget, previous);

			var    handlerName = name;
			object handler;
			if (eventType == typeof(UnityEngine.Events.UnityEvent)) {
				handler = (UnityEngine.Events.UnityAction)(() => Invoke(handlerName));
			} else if (eventType.IsGenericType && eventType.GetGenericTypeDefinition() == typeof(UnityEngine.Events.UnityEvent<>)) {
				var argType = eventType.GetGenericArguments()[0];
				var method  = typeof(V8Backing).GetMethod(
					nameof(CreateEventHandler1),
					BindingFlags.NonPublic | BindingFlags.Instance
				).MakeGenericMethod(argType);
				handler = method.Invoke(this, new object[] { handlerName });
			} else if (eventType.IsGenericType && eventType.GetGenericTypeDefinition() == typeof(UnityEngine.Events.UnityEvent<,>)) {
				var args   = eventType.GetGenericArguments();
				var method = typeof(V8Backing).GetMethod(
					nameof(CreateEventHandler2),
					BindingFlags.NonPublic | BindingFlags.Instance
				).MakeGenericMethod(args);
				handler = method.Invoke(this, new object[] { handlerName });
			} else {
				return;
			}

			_eventHandlers[name] = handler;
			_eventTargets[name]  = value;
			AddUnityListener(value, handler);
		}

		private UnityEngine.Events.UnityAction<T> CreateEventHandler1<T>(string handlerName)
			=> arg => {
				Invoke(handlerName, arg);
			};

		private UnityEngine.Events.UnityAction<T1, T2> CreateEventHandler2<T1, T2>(string handlerName)
			=> (arg1, arg2) => {
				Invoke(handlerName, arg1, arg2);
			};

		private static void AddUnityListener(object target, object handler) {
			var method = target.GetType().GetMethod("AddListener");
			method?.Invoke(target, new[] { handler });
		}

		private static void RemoveUnityListener(object target, object handler) {
			var method = target.GetType().GetMethod("RemoveListener");
			method?.Invoke(target, new[] { handler });
		}

		private void UnbindUnityEvents() {
			if (!script)
				return;

			foreach (var pair in _eventHandlers) {
				if (_eventTargets.TryGetValue(pair.Key, out var target))
					RemoveUnityListener(target, pair.Value);
			}
			_eventHandlers.Clear();
			_eventTargets.Clear();
		}

		private void HandleJsEvent(string name, string argsJson) {
			if (!script)
				return;

			var exports = script.GetExports();
			if (!exports.TryGetValue(name, out var value) || value == null)
				return;

			try {
				var args = JArray.Parse(argsJson);
				_scriptHandle.GetEvent(name)?.Emit(args.ToObject<object[]>());
				var eventType = value.GetType();
				if (eventType == typeof(UnityEngine.Events.UnityEvent)) {
					((UnityEngine.Events.UnityEvent)value).Invoke();
				} else if (eventType.IsGenericType && eventType.GetGenericTypeDefinition() == typeof(UnityEngine.Events.UnityEvent<>)) {
					var argType = eventType.GetGenericArguments()[0];
					var method  = typeof(V8Backing).GetMethod(
						nameof(InvokeEvent1),
						BindingFlags.NonPublic | BindingFlags.Static
					).MakeGenericMethod(argType);
					method.Invoke(null, new object[] { value, args.Count > 0 ? args[0].ToObject(argType) : default });
				} else if (eventType.IsGenericType && eventType.GetGenericTypeDefinition() == typeof(UnityEngine.Events.UnityEvent<,>)) {
					var argTypes = eventType.GetGenericArguments();
					var method   = typeof(V8Backing).GetMethod(
						nameof(InvokeEvent2),
						BindingFlags.NonPublic | BindingFlags.Static
					).MakeGenericMethod(argTypes);
					method.Invoke(null, new object[] { value, args.Count > 0 ? args[0].ToObject(argTypes[0]) : default, args.Count > 1 ? args[1].ToObject(argTypes[1]) : default });
				}
			} catch (Exception e) {
				NoxLogger.LogError($"Error invoking event '{name}': {e.Message}", this);
			}
		}

		private static void InvokeEvent1<T>(object target, T arg)
			=> ((UnityEngine.Events.UnityEvent<T>)target).Invoke(arg);

		private static void InvokeEvent2<T1, T2>(object target, T1 arg1, T2 arg2)
			=> ((UnityEngine.Events.UnityEvent<T1, T2>)target).Invoke(arg1, arg2);

		private void OnDestroy() {
			UnbindUnityEvents();

			if (Isolate != null)
				Isolate.OnEvent.RemoveListener(HandleJsEvent);

			if (Isolate != null && !Main.CoreAPI.Lifetime.IsCancellationRequested) {
				try {
					Invoke("onDestroy");
				} catch (Exception e) {
					NoxLogger.LogError($"Error executing onDestroy function: {e.Message}", this);
				}
			}

			if (Isolate != null)
				Isolate.Dispose();
			Isolate = null;
		}

		private bool HasMethod(string method) {
			if (_methodCache.TryGetValue(method, out var cached))
				return cached;

			var exists = false;
			try {
				var task = Isolate.EvalAsync($"typeof globalThis.__v8probe_{method} === 'function'");
				if (!Isolate.Wait(task))
					return false;
				var probe = task.Result;
				exists = probe.Ok && probe.Value == "true";
			} catch {
				exists = false;
			}
			_methodCache[method] = exists;
			return exists;
		}

		private object[] ToArgs(object[] args) {
			if (args == null || args.Length == 0)
				return NoArgs;
			return args;
		}

		public void Invoke(string methodName, params object[] args) {
			var token = Main.CoreAPI.Lifetime;
			if (token.IsCancellationRequested)
				return;

			if (Isolate == null)
				Prepare();
			if (token.IsCancellationRequested || Isolate == null)
				return;

			try {
				if (!HasMethod(methodName))
					return;
				var task = Isolate.CallAsync($"__main__::{methodName}", ToArgs(args ?? NoArgs));
				_ = task.ContinueWith(t => {
					if (token.IsCancellationRequested)
						return;

					if (t.IsCompletedSuccessfully && !t.Result.Ok)
						NoxLogger.LogError($"Error executing {methodName} function: {t.Result.Error}", this);
				}, TaskScheduler.FromCurrentSynchronizationContext());
			} catch (Exception e) {
				if (token.IsCancellationRequested)
					return;

				NoxLogger.LogError($"Error executing {methodName} function: {e.Message}", this);
			}
		}

		public object Call(string functionName, object[] args) {
			if (Isolate == null)
				Prepare();
			if (Isolate == null)
				return null;
			try {
				if (!HasMethod(functionName))
					return null;
				var task = Isolate.CallAsync($"__main__::{functionName}", ToArgs(args ?? NoArgs));
				if (!Isolate.Wait(task))
					return null;
				var result = task.Result;
				if (!result.Ok) {
					NoxLogger.LogError($"Error executing {functionName} function: {result.Error}", this);
					return null;
				}
				return ParseResult(result.Value);
			} catch (Exception e) {
				NoxLogger.LogError($"Error executing {functionName} function: {e.Message}", this);
				return null;
			}
		}

		public T Call<T>(string functionName, object[] args) {
			if (Isolate == null)
				Prepare();
			if (Isolate == null)
				return default;
			try {
				if (!HasMethod(functionName))
					return default;
				var task = Isolate.CallAsync($"__main__::{functionName}", ToArgs(args ?? NoArgs));
				if (!Isolate.Wait(task))
					return default;
				var result = task.Result;
				if (!result.Ok) {
					NoxLogger.LogError($"Error executing {functionName} function: {result.Error}", this);
					return default;
				}
				return ConvertResult<T>(result.Value);
			} catch (Exception e) {
				NoxLogger.LogError($"Error executing {functionName} function: {e.Message}", this);
				return default;
			}
		}

		private static object ParseResult(string value) {
			if (string.IsNullOrEmpty(value))
				return null;
			try {
				var token = JToken.Parse(value);
				return token.ToObject<object>();
			} catch {
				return value;
			}
		}

		private static T ConvertResult<T>(string value) {
			if (string.IsNullOrEmpty(value))
				return default;
			try {
				var token = JToken.Parse(value);
				return token.ToObject<T>();
			} catch {
				return default;
			}
		}
	}
}
