using System;
using System.Dynamic;
using System.Threading.Tasks;

namespace Nox.V8.Runtime {
	/// <summary>
	/// Objet JavaScript manipulable depuis C#. <see cref="V8Isolate.Global"/> en expose un pour
	/// <c>globalThis</c>. Lecture/écriture : <c>obj.Get("x")</c>, <c>obj.Set("x", v)</c>,
	/// <c>await obj["x"]</c>, ou en <c>dynamic</c> : <c>await obj.x</c> / <c>obj.x = v</c>.
	/// </summary>
	public sealed class V8Object : DynamicObject {
		private readonly V8Isolate _isolate;
		private readonly ulong _handle;

		internal V8Object(V8Isolate isolate, ulong handle) {
			_isolate = isolate;
			_handle  = handle;
		}

		/// <summary>Handle natif de l'objet (<c>0</c> = <c>globalThis</c>).</summary>
		public ulong Handle
			=> _handle;

		public V8Isolate Isolate
			=> _isolate;

		/// <summary><c>obj[name] = value</c>.</summary>
		public void Set(string name, object value)
			=> _isolate.SetProperty(_handle, name, value);

		/// <summary>Expose une classe JS sur <c>globalThis</c> (constructeur + statiques).</summary>
		public void AddClass(
			string name,
			Func<object[], object> ctor,
			params (string Name, Func<object[], object> Handler)[] statics
		) => _isolate.AddClass(name, ctor, statics);

		/// <summary>Retire une classe JS de <c>globalThis</c>.</summary>
		public void RemoveClass(string name)
			=> _isolate.RemoveClass(name);

		/// <summary>Lit <c>obj[name]</c> (résultat encodé comme une évaluation).</summary>
		public Task<V8Result> Get(string name)
			=> _isolate.GetProperty(_handle, name);

		/// <summary>Lecture indexée : <c>await obj["name"]</c>.</summary>
		public Task<V8Result> this[string name]
			=> Get(name);

		public override bool TryGetMember(GetMemberBinder binder, out object result) {
			result = Get(binder.Name);
			return true;
		}

		public override bool TrySetMember(SetMemberBinder binder, object value) {
			Set(binder.Name, value);
			return true;
		}

		public override bool TryGetIndex(GetIndexBinder binder, object[] indexes, out object result) {
			if (indexes.Length == 1 && indexes[0] is string name) {
				result = Get(name);
				return true;
			}
			result = null;
			return false;
		}

		public override bool TrySetIndex(SetIndexBinder binder, object[] indexes, object value) {
			if (indexes.Length == 1 && indexes[0] is string name) {
				Set(name, value);
				return true;
			}
			return false;
		}
	}
}
