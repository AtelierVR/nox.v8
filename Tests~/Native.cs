using System;
using System.Runtime.InteropServices;

namespace Nox.V8.Tests {
	internal static class Native {
		private const string Lib = "v8";

		[StructLayout(LayoutKind.Sequential)]
		internal struct EventHeader {
			public uint Kind;
			public uint Level;
			public ulong Ticket;
			public ulong TimeMs;
			public int Ok;
			public uint Len;
			public uint Err;
			public long Code;
		}

		internal const uint EvLog    = 1;
		internal const uint EvResult = 2;

		[DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
		internal static extern int v8_init(uint flags);

		[DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
		internal static extern ulong v8_isolate_create(ulong maxHeapBytes, uint defaultTimeoutMs, uint flags, byte[] name, uint nameLen);

		[DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
		internal static extern int v8_isolate_dispose(ulong id, uint waitMs);

		[DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
		internal static extern int v8_isolate_define_module(ulong id, byte[] module, uint moduleLen, byte[] names, uint namesLen);

		[DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
		internal static extern int v8_isolate_set_export(ulong id, byte[] module, uint moduleLen, byte[] name, uint nameLen, byte[] value, uint valueLen);

		[DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
		internal static extern ulong v8_isolate_eval(ulong id, byte[] src, uint srcLen, byte[] origin, uint originLen, uint kind, int timeoutMs);

		[DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
		internal static extern int v8_isolate_resolve(ulong id, ulong promiseId, uint ok, byte[] value, uint valueLen);

		[DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
		internal static extern int v8_isolate_poll(ulong id, out EventHeader header, byte[] buf, uint cap);

		[DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
		internal static extern int v8_isolate_poll_host(ulong id, out ulong callId, byte[] buf, uint cap, out uint len);

		[DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
		internal static extern int v8_isolate_host_respond(ulong id, ulong callId, byte[] result, uint resultLen);

		internal static byte[] Utf8(string text) => System.Text.Encoding.UTF8.GetBytes(text ?? string.Empty);
	}
}
