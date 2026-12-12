using UnityEngine;

namespace Nox.CCK.V8 {
	[CreateAssetMenu(fileName = "V8File", menuName = "Nox/V8 File", order = 1)]
	public class V8File : ScriptableObject {
		[SerializeField]
		public string text;

		public string GetText()
			=> text;

		public override string ToString()
			=> $"{GetType().Name}[]";
	}
}
