using System.Collections.Generic;

namespace Nox.V8 {
	public interface IV8Script {
		public string GetContent();

		public Dictionary<string, object> GetExports();

		#if UNITY_EDITOR
		public void SetExports(Dictionary<string, object> exports);
		#endif
	}
}
