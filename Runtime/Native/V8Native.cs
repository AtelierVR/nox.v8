using System;
using System.Runtime.InteropServices;
using Nox.CCK.Mods.Libs;

namespace Nox.V8.Runtime
{
	/// <summary>
	/// Liaison vers la bibliothèque Rust (<c>Native~/</c>) sans <c>DllImport</c> :
	/// les exports sont résolus par <see cref="ILibAPI.GetDelegate{T}"/> après <see cref="ILibAPI.Load"/>.
	/// Aucune de ces fonctions ne bloque sur du JS : les commandes renvoient un ticket,
	/// les résultats se relèvent avec <c>v8_isolate_poll</c>.
	/// </summary>
	public static class V8Native
	{
		private const string LIB_NAME = "v8";

		private static bool _bound;

		/// <summary>Vrai quand TOUS les exports natifs ont été résolus (aucun delegate nul).</summary>
		public static bool IsBound => _bound;

		// ---- signatures natives (#[no_mangle] extern "C") -----------------------------------------
		[UnmanagedFunctionPointer(CallingConvention.Cdecl)]
		public delegate int InitFn(uint flags);

		[UnmanagedFunctionPointer(CallingConvention.Cdecl)]
		public delegate int VersionFn(byte[] buf, uint cap);

		[UnmanagedFunctionPointer(CallingConvention.Cdecl)]
		public delegate ulong IsolateCreateFn(ulong maxHeapBytes, uint defaultTimeoutMs, uint flags, byte[] name, uint nameLen);

		[UnmanagedFunctionPointer(CallingConvention.Cdecl)]
		public delegate int IsolateDisposeFn(ulong id, uint waitMs);

		[UnmanagedFunctionPointer(CallingConvention.Cdecl)]
		public delegate int IsolateReleaseFn(ulong id);

		[UnmanagedFunctionPointer(CallingConvention.Cdecl)]
		public delegate int IsolateStateFn(ulong id);

		[UnmanagedFunctionPointer(CallingConvention.Cdecl)]
		public delegate int IsolatePauseFn(ulong id);

		[UnmanagedFunctionPointer(CallingConvention.Cdecl)]
		public delegate int IsolateResumeFn(ulong id);

		[UnmanagedFunctionPointer(CallingConvention.Cdecl)]
		public delegate int IsolateTerminateFn(ulong id);

		[UnmanagedFunctionPointer(CallingConvention.Cdecl)]
		public delegate ulong IsolateEvalFn(
			ulong id,
			byte[] src,
			uint srcLen,
			byte[] origin,
			uint originLen,
			uint kind,
			int timeoutMs
		);

		[UnmanagedFunctionPointer(CallingConvention.Cdecl)]
		public delegate ulong IsolateCallFn(ulong id, byte[] target, uint targetLen, byte[] args, uint argsLen, int timeoutMs);

		[UnmanagedFunctionPointer(CallingConvention.Cdecl)]
		public delegate int IsolateAddModuleFn(ulong id, byte[] name, uint nameLen, byte[] src, uint srcLen);

		[UnmanagedFunctionPointer(CallingConvention.Cdecl)]
		public delegate int IsolateSetPropertyFn(ulong id, ulong handle, byte[] name, uint nameLen, byte[] value, uint valueLen);

		[UnmanagedFunctionPointer(CallingConvention.Cdecl)]
		public delegate ulong IsolateGetPropertyFn(ulong id, ulong handle, byte[] name, uint nameLen, int timeoutMs);

		[UnmanagedFunctionPointer(CallingConvention.Cdecl)]
		public delegate int IsolateResolveFn(ulong id, ulong promiseId, uint ok, byte[] value, uint valueLen);

		[UnmanagedFunctionPointer(CallingConvention.Cdecl)]
		public delegate int IsolateAddClassFn(ulong id, byte[] name, uint nameLen, ulong ctorId, byte[] statics, uint staticsLen);

		[UnmanagedFunctionPointer(CallingConvention.Cdecl)]
		public delegate int IsolateRemoveClassFn(ulong id, byte[] name, uint nameLen);

		[UnmanagedFunctionPointer(CallingConvention.Cdecl)]
		public delegate int IsolateDefineModuleFn(ulong id, byte[] name, uint nameLen, byte[] names, uint namesLen);

		[UnmanagedFunctionPointer(CallingConvention.Cdecl)]
		public delegate int IsolateSetExportFn(ulong id, byte[] module, uint moduleLen, byte[] name, uint nameLen, byte[] value, uint valueLen);

		[UnmanagedFunctionPointer(CallingConvention.Cdecl)]
		public delegate ulong IsolateGetExportFn(ulong id, byte[] module, uint moduleLen, byte[] name, uint nameLen, int timeoutMs);

		[UnmanagedFunctionPointer(CallingConvention.Cdecl)]
		public delegate ulong IsolateCallHandleFn(ulong id, ulong handle, byte[] args, uint argsLen, int timeoutMs);

		[UnmanagedFunctionPointer(CallingConvention.Cdecl)]
		public delegate int IsolatePollHostFn(ulong id, out ulong callId, byte[] buf, uint cap, out uint len);

		[UnmanagedFunctionPointer(CallingConvention.Cdecl)]
		public delegate int IsolateHostRespondFn(ulong id, ulong callId, byte[] result, uint resultLen);

		[UnmanagedFunctionPointer(CallingConvention.Cdecl)]
		public delegate ulong HostCallIdFn();

		[UnmanagedFunctionPointer(CallingConvention.Cdecl)]
		public delegate int IsolatePollFn(ulong id, out EventHeader header, byte[] buf, uint cap);

		[UnmanagedFunctionPointer(CallingConvention.Cdecl)]
		public delegate int IsolateProfileFn(ulong id, out NativeProfile profile);

		[UnmanagedFunctionPointer(CallingConvention.Cdecl)]
		public delegate int IsolateSampleFn(ulong id);

		// ---- delegates conservés en champs statiques pour éviter la collecte GC -----------------
		private static InitFn _init;
		private static VersionFn _version;
		private static IsolateCreateFn _isolateCreate;
		private static IsolateDisposeFn _isolateDispose;
		private static IsolateReleaseFn _isolateRelease;
		private static IsolateStateFn _isolateState;
		private static IsolatePauseFn _isolatePause;
		private static IsolateResumeFn _isolateResume;
		private static IsolateTerminateFn _isolateTerminate;
		private static IsolateEvalFn _isolateEval;
		private static IsolateCallFn _isolateCall;
		private static IsolateAddModuleFn _isolateAddModule;
		private static IsolateSetPropertyFn _isolateSetProperty;
		private static IsolateGetPropertyFn _isolateGetProperty;
		private static IsolateResolveFn _isolateResolve;
		private static IsolateAddClassFn    _isolateAddClass;
		private static IsolateRemoveClassFn _isolateRemoveClass;
		private static IsolateDefineModuleFn _isolateDefineModule;
		private static IsolateSetExportFn    _isolateSetExport;
		private static IsolateGetExportFn    _isolateGetExport;
		private static IsolateCallHandleFn _isolateCallHandle;
		private static IsolatePollHostFn _isolatePollHost;
		private static IsolateHostRespondFn _isolateHostRespond;
		private static HostCallIdFn _hostCallId;
		private static IsolatePollFn _isolatePoll;
		private static IsolateProfileFn _isolateProfile;
		private static IsolateSampleFn _isolateSample;

		/// <summary>
		/// Charge la bibliothèque via le <c>LibAPI</c> du mod, résout les exports natifs,
		/// puis initialise V8 (une seule fois par processus).
		/// </summary>
		public static bool Bind(ILibAPI lib) {
			if (lib == null)
				throw new ArgumentNullException(nameof(lib));
			if (_bound)
				throw new InvalidOperationException("V8Native is already bound");

			lib.Load(LIB_NAME);

			var init = Resolve<InitFn>(lib, nameof(v8_init));
			var version = Resolve<VersionFn>(lib, nameof(v8_version));
			var isolateCreate = Resolve<IsolateCreateFn>(lib, nameof(v8_isolate_create));
			var isolateDispose = Resolve<IsolateDisposeFn>(lib, nameof(v8_isolate_dispose));
			var isolateRelease = Resolve<IsolateReleaseFn>(lib, nameof(v8_isolate_release));
			var isolateState = Resolve<IsolateStateFn>(lib, nameof(v8_isolate_state));
			var isolatePause = Resolve<IsolatePauseFn>(lib, nameof(v8_isolate_pause));
			var isolateResume = Resolve<IsolateResumeFn>(lib, nameof(v8_isolate_resume));
			var isolateTerminate = Resolve<IsolateTerminateFn>(lib, nameof(v8_isolate_terminate));
			var isolateEval = Resolve<IsolateEvalFn>(lib, nameof(v8_isolate_eval));
			var isolateCall = Resolve<IsolateCallFn>(lib, nameof(v8_isolate_call));
			var isolateAddModule = Resolve<IsolateAddModuleFn>(lib, nameof(v8_isolate_add_module));
			var isolateSetProperty = Resolve<IsolateSetPropertyFn>(lib, nameof(v8_isolate_set_property));
			var isolateGetProperty = Resolve<IsolateGetPropertyFn>(lib, nameof(v8_isolate_get_property));
			var isolateResolve = Resolve<IsolateResolveFn>(lib, nameof(v8_isolate_resolve));
			var isolateAddClass = Resolve<IsolateAddClassFn>(lib, nameof(v8_isolate_add_class));
			var isolateRemoveClass = Resolve<IsolateRemoveClassFn>(lib, nameof(v8_isolate_remove_class));
			var isolateDefineModule = Resolve<IsolateDefineModuleFn>(lib, nameof(v8_isolate_define_module));
			var isolateSetExport = Resolve<IsolateSetExportFn>(lib, nameof(v8_isolate_set_export));
			var isolateGetExport = Resolve<IsolateGetExportFn>(lib, nameof(v8_isolate_get_export));
			var isolateCallHandle = Resolve<IsolateCallHandleFn>(lib, nameof(v8_isolate_call_handle));
			var isolatePollHost = Resolve<IsolatePollHostFn>(lib, nameof(v8_isolate_poll_host));
			var isolateHostRespond = Resolve<IsolateHostRespondFn>(lib, nameof(v8_isolate_host_respond));
			var hostCallId = Resolve<HostCallIdFn>(lib, nameof(v8_isolate_host_call_id));
			var isolatePoll = Resolve<IsolatePollFn>(lib, nameof(v8_isolate_poll));
			var isolateProfile = Resolve<IsolateProfileFn>(lib, nameof(v8_isolate_profile));
			var isolateSample = Resolve<IsolateSampleFn>(lib, nameof(v8_isolate_sample));

			_init = init;
			_version = version;
			_isolateCreate = isolateCreate;
			_isolateDispose = isolateDispose;
			_isolateRelease = isolateRelease;
			_isolateState = isolateState;
			_isolatePause = isolatePause;
			_isolateResume = isolateResume;
			_isolateTerminate = isolateTerminate;
			_isolateEval = isolateEval;
			_isolateCall = isolateCall;
			_isolateAddModule = isolateAddModule;
			_isolateSetProperty = isolateSetProperty;
			_isolateGetProperty = isolateGetProperty;
			_isolateResolve = isolateResolve;
			_isolateAddClass = isolateAddClass;
			_isolateRemoveClass = isolateRemoveClass;
			_isolateDefineModule = isolateDefineModule;
			_isolateSetExport = isolateSetExport;
			_isolateGetExport = isolateGetExport;
			_isolateCallHandle = isolateCallHandle;
			_isolatePollHost = isolatePollHost;
			_isolateHostRespond = isolateHostRespond;
			_hostCallId = hostCallId;
			_isolatePoll = isolatePoll;
			_isolateProfile = isolateProfile;
			_isolateSample = isolateSample;
			_bound = true;

			V8Runtime.EnsureInitialized();
			return true;
		}

		private static T Resolve<T>(ILibAPI lib, string symbol) where T : Delegate {
			var fn = lib.GetDelegate<T>(LIB_NAME, symbol);
			if (fn == null)
				throw new InvalidOperationException($"V8 native export '{symbol}' is missing from '{LIB_NAME}' (rebuild the native library).");
			return fn;
		}

		/// <summary>
		/// Détruit les isolates mais NE décharge PAS la bibliothèque : V8 garde des threads de plateforme
		/// et un état global qui ne survivent pas à un <c>FreeLibrary</c>/<c>dlclose</c> (crash garanti).
		/// </summary>
		public static void UnBind(ILibAPI lib) {
			if (!_bound)
				return;
			V8Runtime.DisposeAll(2000);
			lib.Unload(LIB_NAME);
			_init = null;
			_version = null;
			_isolateCreate = null;
			_isolateDispose = null;
			_isolateRelease = null;
			_isolateState = null;
			_isolatePause = null;
			_isolateResume = null;
			_isolateTerminate = null;
			_isolateEval = null;
			_isolateCall = null;
			_isolateAddModule = null;
			_isolateSetProperty = null;
			_isolateGetProperty = null;
			_isolateResolve = null;
			_isolateAddClass = null;
			_isolateRemoveClass = null;
			_isolateCallHandle = null;
			_isolatePollHost = null;
			_isolateHostRespond = null;
			_hostCallId = null;
			_isolatePoll = null;
			_isolateProfile = null;
			_isolateSample = null;
			_bound = false;
		}

		// ---- structures partagées avec Rust (#[repr(C)]) --------------------------------------------
		[StructLayout(LayoutKind.Sequential)]
		public struct EventHeader {
			public uint kind;
			public uint level;
			public ulong ticket;
			public ulong timeMs;
			public int ok;
			public uint len;
			public uint err;
			public long code;
		}

		[StructLayout(LayoutKind.Sequential)]
		public struct NativeProfile {
			public uint state;
			public uint jitless;
			public ulong uptimeMs;
			public ulong cpuTimeNs;
			public double cpuUsage;
			public ulong heapUsed;
			public ulong heapTotal;
			public ulong heapLimit;
			public ulong heapPhysical;
			public ulong externalMemory;
			public ulong malloced;
			public ulong peakMalloced;
			public ulong nativeContexts;
			public ulong evalsTotal;
			public ulong evalsFailed;
			public ulong timeouts;
			public ulong lastEvalNs;
			public ulong lastEvalCpuNs;
			public ulong pendingCommands;
		}

		public const uint EV_LOG = 1;
		public const uint EV_RESULT = 2;
		public const uint EV_STATE = 3;
		public const uint EV_EVENT = 4;

		// ---- fonctions -------------------------------------------------------------------------------
		public static int v8_init(uint flags)
			=> _init(flags);

		public static int v8_version(byte[] buf, uint cap)
			=> _version(buf, cap);

		public static ulong v8_isolate_create(ulong maxHeapBytes, uint defaultTimeoutMs, uint flags, byte[] name, uint nameLen)
			=> _isolateCreate(maxHeapBytes, defaultTimeoutMs, flags, name, nameLen);

		public static int v8_isolate_dispose(ulong id, uint waitMs)
			=> _isolateDispose(id, waitMs);

		public static int v8_isolate_release(ulong id)
			=> _isolateRelease(id);

		public static int v8_isolate_state(ulong id)
			=> _isolateState(id);

		public static int v8_isolate_pause(ulong id)
			=> _isolatePause(id);

		public static int v8_isolate_resume(ulong id)
			=> _isolateResume(id);

		public static int v8_isolate_terminate(ulong id)
			=> _isolateTerminate(id);

		public static ulong v8_isolate_eval(ulong id, byte[] src, uint srcLen, byte[] origin, uint originLen, uint kind, int timeoutMs)
			=> _isolateEval(id, src, srcLen, origin, originLen, kind, timeoutMs);

			public static int v8_isolate_define_module(ulong id, byte[] name, uint nameLen, byte[] names, uint namesLen)
				=> _isolateDefineModule(id, name, nameLen, names, namesLen);

			public static int v8_isolate_set_export(ulong id, byte[] module, uint moduleLen, byte[] name, uint nameLen, byte[] value, uint valueLen)
				=> _isolateSetExport(id, module, moduleLen, name, nameLen, value, valueLen);

			public static ulong v8_isolate_get_export(ulong id, byte[] module, uint moduleLen, byte[] name, uint nameLen, int timeoutMs)
				=> _isolateGetExport(id, module, moduleLen, name, nameLen, timeoutMs);

		public static ulong v8_isolate_call(ulong id, byte[] target, uint targetLen, byte[] args, uint argsLen, int timeoutMs)
			=> _isolateCall(id, target, targetLen, args, argsLen, timeoutMs);

		public static int v8_isolate_add_module(ulong id, byte[] name, uint nameLen, byte[] src, uint srcLen)
			=> _isolateAddModule(id, name, nameLen, src, srcLen);

		public static int v8_isolate_set_property(ulong id, ulong handle, byte[] name, uint nameLen, byte[] value, uint valueLen)
			=> _isolateSetProperty(id, handle, name, nameLen, value, valueLen);

		public static ulong v8_isolate_get_property(ulong id, ulong handle, byte[] name, uint nameLen, int timeoutMs)
			=> _isolateGetProperty(id, handle, name, nameLen, timeoutMs);

		public static int v8_isolate_resolve(ulong id, ulong promiseId, uint ok, byte[] value, uint valueLen)
			=> _isolateResolve(id, promiseId, ok, value, valueLen);

		public static int v8_isolate_add_class(ulong id, byte[] name, uint nameLen, ulong ctorId, byte[] statics, uint staticsLen)
			=> _isolateAddClass(id, name, nameLen, ctorId, statics, staticsLen);

		public static int v8_isolate_remove_class(ulong id, byte[] name, uint nameLen)
			=> _isolateRemoveClass(id, name, nameLen);

		public static ulong v8_isolate_call_handle(ulong id, ulong handle, byte[] args, uint argsLen, int timeoutMs)
			=> _isolateCallHandle(id, handle, args, argsLen, timeoutMs);

		public static int v8_isolate_poll_host(ulong id, out ulong callId, byte[] buf, uint cap, out uint len)
			=> _isolatePollHost(id, out callId, buf, cap, out len);

		public static int v8_isolate_host_respond(ulong id, ulong callId, byte[] result, uint resultLen)
			=> _isolateHostRespond(id, callId, result, resultLen);

		public static ulong v8_isolate_host_call_id()
			=> _hostCallId();

		public static int v8_isolate_poll(ulong id, out EventHeader header, byte[] buf, uint cap)
			=> _isolatePoll(id, out header, buf, cap);

		public static int v8_isolate_profile(ulong id, out NativeProfile profile)
			=> _isolateProfile(id, out profile);

		public static int v8_isolate_sample(ulong id)
			=> _isolateSample(id);
	}
}
