using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Events;

namespace Nox.V8.Runtime {
	public enum V8LogLevel {
		Log   = 0,
		Info  = 1,
		Warn  = 2,
		Error = 3,
		Debug = 4,
	}

	public sealed class V8Log {
		public V8LogLevel Level;
		public LogType    Type;
		public string     Message;
		public DateTime   Time;

		public override string ToString()
			=> $"[{Time:HH:mm:ss.fff}] [{Level}] {Message}";
	}

	/// <summary>
	/// Journal d'un isolate. Alimenté sur le thread principal (par <see cref="V8Isolate.Pump"/>) à partir
	/// de <c>console.*</c> et des erreurs non rattrapées : <see cref="OnLog"/> peut donc toucher l'API Unity.
	/// </summary>
	public sealed class V8Logger {
		private readonly List<V8Log> _logs = new();

		/// <summary>Nombre maximal d'entrées conservées (les plus anciennes sont retirées).</summary>
		public int Capacity = 500;

		/// <summary>Déclenché pour chaque nouvelle entrée (dernier élément de <see cref="Logs"/>).</summary>
		public UnityEvent OnLog = new();

		/// <summary>Variante qui transmet directement l'entrée.</summary>
		public UnityEvent<V8Log> OnLogEntry = new();

		public IReadOnlyList<V8Log> Logs => _logs;

		public V8Log Last => _logs.Count > 0 ? _logs[^1] : null;

		internal void Add(V8LogLevel level, string message, DateTime time) {
			var entry = new V8Log {
				Level   = level,
				Message = message,
				Time    = time,
				Type = level switch {
					V8LogLevel.Warn  => LogType.Warning,
					V8LogLevel.Error => LogType.Error,
					_                => LogType.Log,
				},
			};
			_logs.Add(entry);
			if (Capacity > 0 && _logs.Count > Capacity)
				_logs.RemoveRange(0, _logs.Count - Capacity);

			try { OnLog.Invoke(); } catch (Exception e) { Debug.LogException(e); }
			try { OnLogEntry.Invoke(entry); } catch (Exception e) { Debug.LogException(e); }
		}

		public void Clear() => _logs.Clear();
	}
}
