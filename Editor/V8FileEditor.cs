#if UNITY_EDITOR
using Nox.CCK.V8;
using UnityEditor;
using UnityEngine;

namespace Nox.V8.Editor {
	[CustomEditor(typeof(V8File))]
	public class V8FileEditor : UnityEditor.Editor {
		public override void OnInspectorGUI() {
			var icon = Resources.Load<Texture2D>("v8-icon");
			if (icon) EditorGUIUtility.SetIconForObject(target, icon);
			var file = (V8File)target;
			EditorGUILayout.TextArea(file.text, GUILayout.MinHeight(200));
		}
	}
}
#endif
