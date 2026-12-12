#if UNITY_EDITOR
using System;
using UnityEditor;
using UnityEditor.UIElements;
using UnityEngine;
using UnityEngine.UIElements;

namespace Nox.V8.Editor {
	[CustomPropertyDrawer(typeof(UnityEngine.Events.UnityEventBase), true)]
	public class V8UnityEventDrawer : PropertyDrawer {
		private static PropertyDrawer _nativeDrawer;

		private static PropertyDrawer NativeDrawer {
			get {
				if (_nativeDrawer == null) {
					var drawerType = typeof(UnityEditor.Editor).Assembly.GetType("UnityEditorInternal.UnityEventDrawer");
					if (drawerType != null)
						_nativeDrawer = Activator.CreateInstance(drawerType) as PropertyDrawer;
				}
				return _nativeDrawer;
			}
		}

		public override VisualElement CreatePropertyGUI(SerializedProperty property) {
			var native = NativeDrawer;
			if (native != null) {
				try {
					var gui = native.CreatePropertyGUI(property);
					if (gui != null) {
						var header = BuildHeader(property);
						gui.RegisterCallback<AttachToPanelEvent>(_ => ApplyHeader(gui, header));
						ApplyHeader(gui, header);
						return gui;
					}
				} catch (Exception e) {
					Debug.LogException(e);
				}
			}
			return new PropertyField(property);
		}

		private static string BuildHeader(SerializedProperty property) {
			var name = ResolveEventName(property) ?? "Event";
			var args = ResolveArguments(property);
			return args.Length > 0
				? $"{name} ({args})"
				: name;
		}

		private static void ApplyHeader(VisualElement gui, string header) {
			var label = gui.Q<Label>();
			if (label != null && label.text != header)
				label.text = header;
		}

		private static string ResolveEventName(SerializedProperty property) {
			var path = property.propertyPath;
			var idx  = path.LastIndexOf(".events", StringComparison.Ordinal);
			if (idx < 0)
				return null;

			var parent = property.serializedObject.FindProperty(path.Substring(0, idx));
			var key    = parent?.FindPropertyRelative("key");
			if (string.IsNullOrEmpty(key?.stringValue))
				return null;

			var script = property.serializedObject.targetObject as Nox.CCK.V8.V8Script;
			if (script != null && script.asset != null)
				foreach (var decl in Nox.CCK.V8.V8ExportParser.Parse(script.asset.text))
					if (decl.Name == key.stringValue && !string.IsNullOrEmpty(decl.DisplayName))
						return decl.DisplayName;

			return key.stringValue;
		}

		private static string ResolveArguments(SerializedProperty property) {
			var type = property.managedReferenceValue?.GetType();
			if (type == null || !type.IsGenericType)
				return string.Empty;

			var args  = type.GetGenericArguments();
			var names = new string[args.Length];
			for (var i = 0; i < args.Length; i++)
				names[i] = FriendlyName(args[i]);
			return string.Join(", ", names);
		}

		private static string FriendlyName(Type type) {
			if (type == typeof(float)) return "float";
			if (type == typeof(int)) return "int";
			if (type == typeof(bool)) return "bool";
			if (type == typeof(string)) return "string";
			if (type == typeof(double)) return "double";
			if (type == typeof(long)) return "long";
			return type.Name;
		}
	}
}
#endif


