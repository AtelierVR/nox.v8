using System;
using System.Collections.Generic;
using Nox.Scripting;

namespace Nox.CCK.V8 {
	public sealed class V8ScriptEvent : IScriptEvent {
		private readonly List<(Action<object[]> Handler, bool Once)> _handlers = new();
		private readonly Action<object[]> _unityInvoke;

		public string Name { get; }

		public V8ScriptEvent(string name, Action<object[]> unityInvoke = null) {
			Name         = name;
			_unityInvoke = unityInvoke;
		}

		public void On(Action<object[]> handler) {
			if (handler != null)
				_handlers.Add((handler, false));
		}

		public void Once(Action<object[]> handler) {
			if (handler != null)
				_handlers.Add((handler, true));
		}

		public void Off(Action<object[]> handler = null) {
			for (var i = _handlers.Count - 1; i >= 0; i--)
				if (handler == null || _handlers[i].Handler == handler)
					_handlers.RemoveAt(i);
		}

		public void Emit(params object[] args) {
			args ??= Array.Empty<object>();

			for (var i = _handlers.Count - 1; i >= 0; i--) {
				var entry = _handlers[i];
				if (entry.Once)
					_handlers.RemoveAt(i);
				try {
					entry.Handler(args);
				} catch (Exception e) {
					UnityEngine.Debug.LogException(e);
				}
			}

			_unityInvoke?.Invoke(args);
		}
	}

	public sealed class V8ScriptHandle : IScript {
		private readonly Dictionary<string, V8ScriptEvent> _events = new(StringComparer.Ordinal);

		public string Name { get; }

		public IReadOnlyList<string> EventNames
			=> new List<string>(_events.Keys);

		public V8ScriptHandle(string name) {
			Name = name;
		}

		public V8ScriptEvent RegisterEvent(string name, Action<object[]> unityInvoke = null) {
			if (!_events.TryGetValue(name, out var evt)) {
				evt           = new V8ScriptEvent(name, unityInvoke);
				_events[name] = evt;
			}
			return evt;
		}

		public bool HasEvent(string name)
			=> name != null && _events.ContainsKey(name);

		public IScriptEvent GetEvent(string name)
			=> name != null && _events.TryGetValue(name, out var evt) ? evt : null;

		public IScriptEvent this[string name]
			=> GetEvent(name);
	}
}
