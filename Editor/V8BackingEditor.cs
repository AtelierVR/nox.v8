#if UNITY_EDITOR
using System.Linq;
using Nox.V8.Runtime;
using UnityEditor;
using UnityEngine;

namespace Nox.V8.Editor {
	[CustomEditor(typeof(V8Backing))]
	public class V8BackingEditor : UnityEditor.Editor {
		public override void OnInspectorGUI() {
			base.OnInspectorGUI();

			EditorGUILayout.Space();

			var backing = (V8Backing)target;
			foreach (var s in backing.GetProperties())
				EditorGUILayout.LabelField(s, backing.GetProperty(s)?.ToString() ?? "null");

			EditorGUILayout.Space();

			if (backing.Isolate != null) {
				var logs = backing.Isolate.Logs.ToArray().Reverse();
				foreach (var log in logs) {
					EditorGUILayout.BeginHorizontal();
					EditorGUILayout.LabelField(log.Time.ToString("HH:mm:ss.fff"), GUILayout.Width(100));
					EditorGUILayout.LabelField(log.Type.ToString(), GUILayout.Width(50));
					EditorGUILayout.LabelField(log.Message);
					EditorGUILayout.EndHorizontal();
				}
			}
		}
	}
}
#endif
