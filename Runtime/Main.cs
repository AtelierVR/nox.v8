using Nox.CCK.Language;
using Nox.CCK.Mods.Cores;
using Nox.CCK.Mods.Initializers;
using Nox.CCK.Utils;
using Nox.V8;
using System;
using System.IO;

namespace Nox.V8.Runtime {
	public class Main : IMainModInitializer, IV8API {
		private IModCoreAPI _coreAPI;

		public string GetModulesPath() {
			var folder = Path.Combine(Constants.ConfigPath, "v8_modules");
			if (!Directory.Exists(folder))
				Directory.CreateDirectory(folder);
			return folder;
		}

		public void OnInitialize(IModCoreAPI api) {
			_coreAPI = api;

			try {
				V8Native.Bind(api.LibAPI);
			} catch (Exception e) {
				api.LoggerAPI.LogError($"Error while initializing v8 library: {e.Message}");
				Cleanup();
			}
		}

		public void OnDispose() {
			Cleanup();
			_coreAPI = null;
		}

		private void Cleanup() {
			try {
				V8Runtime.DisposeAll(2000);
				V8Native.UnBind(_coreAPI.LibAPI);
			} catch {
				_coreAPI?.LoggerAPI.LogError($"Error while unloading v8 library");
			}
		}

	}
}
