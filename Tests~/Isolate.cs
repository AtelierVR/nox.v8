using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text;
using Nox.V8.Runtime;

namespace Nox.V8.Tests {
	/// <summary>Isolate natif piloté directement, sans Unity : eval + service des appels hôtes.</summary>
	internal sealed class Isolate : IDisposable {
		private const int BufferSize = 64 * 1024;

		private readonly byte[] _buffer = new byte[BufferSize];
		private readonly ulong  _handle;

		internal Isolate() {
			Native.v8_init(0);
			var name = Native.Utf8("tests");
			_handle  = Native.v8_isolate_create(16 * 1024 * 1024, 5000, 0, name, (uint)name.Length);
			if (_handle == 0)
				throw new InvalidOperationException("v8_isolate_create failed");
		}

		/// <summary>Ids des handlers hôtes effectivement appelés par le script, dans l'ordre.</summary>
		internal List<ulong> Served { get; } = new();

		internal void DefineModule(string module, params string[] names) {
			var moduleBytes = Native.Utf8(module);
			var namesBytes  = V8Codec.Encode(V8Value.ArrayValue(Array.ConvertAll(names, V8Value.StringValue)));
			var result      = Native.v8_isolate_define_module(_handle, moduleBytes, (uint)moduleBytes.Length, namesBytes, (uint)namesBytes.Length);
			if (result != 1)
				throw new InvalidOperationException($"define_module({module}) -> {result}");
		}

		internal void SetExport(string module, string name, V8Value value) {
			var moduleBytes = Native.Utf8(module);
			var nameBytes   = Native.Utf8(name);
			var valueBytes  = V8Codec.Encode(value);
			var result      = Native.v8_isolate_set_export(
				_handle,
				moduleBytes, (uint)moduleBytes.Length,
				nameBytes, (uint)nameBytes.Length,
				valueBytes, (uint)valueBytes.Length
			);
			if (result != 1)
				throw new InvalidOperationException($"set_export({module}.{name}) -> {result}");
		}

		internal void Resolve(ulong promiseId, V8Value value) {
			var bytes  = V8Codec.Encode(value);
			var result = Native.v8_isolate_resolve(_handle, promiseId, 1, bytes, (uint)bytes.Length);
			if (result != 1)
				throw new InvalidOperationException($"resolve({promiseId}) -> {result}");
		}

		internal (bool Ok, string Payload) Eval(string source, IDictionary<ulong, Func<V8Value[], V8Value>> responders = null) {
			var src    = Native.Utf8(source);
			var ticket = Native.v8_isolate_eval(_handle, src, (uint)src.Length, null, 0, 1, -1);
			if (ticket == 0)
				throw new InvalidOperationException("eval rejected");

			var deadline = Stopwatch.StartNew();
			while (deadline.Elapsed < TimeSpan.FromSeconds(20)) {
				if (Native.v8_isolate_poll_host(_handle, out var callId, _buffer, BufferSize, out var length) == 1) {
					Served.Add(callId);

					var answer = V8Value.Undefined;
					if (responders != null && responders.TryGetValue(callId, out var responder))
						answer = responder(Arguments(length));

					var encoded = V8Codec.Encode(answer);
					Native.v8_isolate_host_respond(_handle, callId, encoded, (uint)encoded.Length);
					continue;
				}

				var polled = Native.v8_isolate_poll(_handle, out var header, _buffer, BufferSize);
				if (polled == -2)
					throw new InvalidOperationException("poll buffer too small");
				if (polled == 1 && header.Kind == Native.EvResult && header.Ticket == ticket)
					return (header.Ok == 1, Encoding.UTF8.GetString(_buffer, 0, (int)header.Len));

				System.Threading.Thread.Sleep(1);
			}

			throw new TimeoutException("timeout waiting for result");
		}

			/// <summary>Arguments d'un appel hôte : le natif envoie toujours un tableau, vide pour une méthode.</summary>
		private V8Value[] Arguments(uint length) {
			if (length == 0)
				return Array.Empty<V8Value>();

			var payload = new byte[length];
			Buffer.BlockCopy(_buffer, 0, payload, 0, (int)length);

			return V8Codec.Decode(payload) is { Kind: V8ValueKind.Array } array
				? array.Items.ToArray()
				: Array.Empty<V8Value>();
		}

		public void Dispose() => Native.v8_isolate_dispose(_handle, 5000);
	}
}
