#if UNITY_EDITOR
using System;
using System.Collections.Generic;
using System.Linq;
using Nox.CCK.Utils;
using Nox.CCK.V8;
using UnityEditor;
using UnityEditor.IMGUI.Controls;
using UnityEditor.UIElements;
using UnityEngine;
using UnityEngine.UIElements;
using Object = UnityEngine.Object;

namespace Nox.V8.Editor {
	public class V8ExportEntry {
		public string Key;
		public string DisplayName;
		public string Description;
		public bool   IsEvent;
		public string Header;
		public string Foldout;
		public object Value;
		public Type   Type;
	}

	[CustomEditor(typeof(V8Script))]
	public class V8ScriptEditor : UnityEditor.Editor {
		public V8Script Module
			=> (V8Script)target;

		private VisualElement       _root;
		private List<V8ExportEntry> _entries = new();

		public override VisualElement CreateInspectorGUI() {
			_root = new VisualElement();

			var banner = new VisualElement {
				style = {
					height           = 50,
					backgroundColor  = new Color(1f, 0.843f, 0f),
					marginBottom     = 8
				}
			};
			var bannerLabel = new Label("JS") {
				style = {
					flexGrow         = 1,
					flexShrink       = 1,
					unityTextAlign   = TextAnchor.LowerRight,
					color            = Color.black,
					unityFontStyleAndWeight = FontStyle.Bold,
					fontSize         = 24,
					paddingTop       = 0,
					paddingRight     = 4,
					paddingBottom    = 0,
					paddingLeft      = 0
				}
			};
			banner.Add(bannerLabel);
			_root.Add(banner);

			var scriptField = new ObjectField("Script") {
				objectType = typeof(V8File),
				value      = Module.asset
			};
			scriptField.RegisterValueChangedCallback(
				evt => {
					if (evt.newValue is not V8File newScript) return;
					Module.asset = newScript;
					Module.SyncExportsFromScript();
					EditorUtility.SetDirty(Module);
					RefreshExportsList();
					Repaint();
				}
			);
			_root.Add(scriptField);

			var gap = new VisualElement {
				style = { height = 12 }
			};
			_root.Add(gap);

			RefreshExportsList();

			return _root;
		}

		private void RefreshExportsList() {
			Module.SyncExportsFromScript();
			_entries.Clear();

			var declarations = Module.asset
				? V8ExportParser.Parse(Module.asset.text)
				: new List<V8ExportDeclaration>();
			var displayNames = new Dictionary<string, string>(StringComparer.Ordinal);
			var descriptions = new Dictionary<string, string>(StringComparer.Ordinal);
			var eventNames   = new HashSet<string>(StringComparer.Ordinal);
			var headers      = new Dictionary<string, string>(StringComparer.Ordinal);
			var foldouts     = new Dictionary<string, string>(StringComparer.Ordinal);
			foreach (var decl in declarations) {
				if (!string.IsNullOrEmpty(decl.DisplayName))
					displayNames[decl.Name] = decl.DisplayName;
				if (!string.IsNullOrEmpty(decl.Description))
					descriptions[decl.Name] = decl.Description;
				if (decl.IsEvent)
					eventNames.Add(decl.Name);
				if (!string.IsNullOrEmpty(decl.Header))
					headers[decl.Name] = decl.Header;
				if (!string.IsNullOrEmpty(decl.Foldout))
					foldouts[decl.Name] = decl.Foldout;
			}

			foreach (var (key, type, value) in Module.GetExportsDetailed()) {
				_entries.Add(new V8ExportEntry {
					Key         = key,
					DisplayName = displayNames.TryGetValue(key, out var dn) ? dn : key,
					Description = descriptions.TryGetValue(key, out var desc) ? desc : null,
					IsEvent     = eventNames.Contains(key),
					Header      = headers.TryGetValue(key, out var hd) ? hd : null,
					Foldout     = foldouts.TryGetValue(key, out var fo) ? fo : null,
					Type        = type,
					Value       = value
				});
			}

			RebuildExportsUI();
		}

		private void RebuildExportsUI() {
			if (_root == null)
				return;

			for (var i = _root.childCount - 1; i >= 2; i--)
				_root.RemoveAt(i);

			// "Group" or "Group/Sub" -> nested foldouts, created once and reused by the fields that follow.
			var foldouts = new Dictionary<string, Foldout>(StringComparer.Ordinal);

			for (var i = 0; i < _entries.Count; i++) {
				var index  = i;
				var entry  = _entries[index];
				var parent = GetFoldout(foldouts, entry.Foldout) ?? _root;

				if (!string.IsNullOrEmpty(entry.Header))
					parent.Add(CreateHeader(entry.Header));

				parent.Add(CreateExportField(entry, index));
			}
		}

		private static VisualElement CreateHeader(string text)
			=> new Label(text) {
				style = {
					unityFontStyleAndWeight = FontStyle.Bold,
					marginTop               = 6,
					marginBottom            = 2,
				}
			};

		private VisualElement GetFoldout(Dictionary<string, Foldout> cache, string path) {
			if (string.IsNullOrWhiteSpace(path))
				return null;

			VisualElement parent = _root;
			var           current = string.Empty;
			foreach (var part in path.Split('/', StringSplitOptions.RemoveEmptyEntries)) {
				current = current.Length == 0 ? part.Trim() : $"{current}/{part.Trim()}";
				if (!cache.TryGetValue(current, out var foldout)) {
					var key = $"{target.GetId()}:{current}";
					foldout = new Foldout {
						text  = part.Trim(),
						value = SessionState.GetBool(key, true),
					};
					foldout.RegisterValueChangedCallback(evt => {
						if (evt.target == foldout)
							SessionState.SetBool(key, evt.newValue);
					});
					parent.Add(foldout);
					cache[current] = foldout;
				}
				parent = foldout;
			}
			return parent;
		}

		private VisualElement CreateExportField(V8ExportEntry entry, int index) {
			var label   = entry.DisplayName ?? entry.Key;
			var tooltip = !string.IsNullOrEmpty(entry.Description)
				? $"{entry.Description}\n{entry.Key} ({FormatTypeName(entry.Type)})"
				: $"{entry.Key} ({FormatTypeName(entry.Type)})";

			if (entry.IsEvent) {
				var                serialized  = new SerializedObject(Module);
				var                exportsProp = serialized.FindProperty("exports");
				SerializedProperty eventProp   = null;
				for (var i = 0; i < exportsProp.arraySize; i++) {
					var item = exportsProp.GetArrayElementAtIndex(i);
					if (item.FindPropertyRelative("key").stringValue == entry.Key) {
						var eventsProp = item.FindPropertyRelative("events");
						if (eventsProp != null && eventsProp.arraySize == 0)
							eventsProp.arraySize = 1;
						if (eventsProp != null && eventsProp.arraySize > 0)
							eventProp = eventsProp.GetArrayElementAtIndex(0);
						break;
					}
				}
				if (eventProp != null) {
					var header        = FormatEventHeader(entry);
					var propertyField = new PropertyField(eventProp, label);
					propertyField.Bind(serialized);
					propertyField.tooltip = tooltip;
					propertyField.RegisterCallback<AttachToPanelEvent>(_ => RewriteEventHeader(propertyField, label, header));
					propertyField.RegisterCallback<GeometryChangedEvent>(_ => RewriteEventHeader(propertyField, label, header));
					return propertyField;
				}
			}

			VisualElement field;
			if (entry.Type != null && entry.Type.IsArray) {
				field = CreateArrayField(entry.Value as Array, entry.Type.GetElementType() ?? typeof(object), label, index);
			} else {
				field = CreateScalarField(entry.Value, entry.Type, label, newValue => OnValueChanged(index, newValue));
			}

			field.tooltip = tooltip;
			field.RegisterCallback<ClickEvent>(evt => {
				if (evt.target is Label lbl && lbl.text == label)
					OpenTypeSearchWindow(lbl, index);
			});

			return field;
		}

		private static string FormatEventHeader(V8ExportEntry entry) {
			var name = entry.DisplayName ?? entry.Key;
			var args = FormatEventArguments(entry.Type);
			return args.Length > 0
				? $"{name} ({args})"
				: name;
		}

		private static string FormatEventArguments(Type type) {
			if (type == null || !type.IsGenericType)
				return string.Empty;

			var args  = type.GetGenericArguments();
			var names = new string[args.Length];
			for (var i = 0; i < args.Length; i++)
				names[i] = FriendlyTypeName(args[i]);
			return string.Join(", ", names);
		}

		private static string FriendlyTypeName(Type type) {
			if (type == typeof(float)) return "float";
			if (type == typeof(int)) return "int";
			if (type == typeof(bool)) return "bool";
			if (type == typeof(string)) return "string";
			if (type == typeof(double)) return "double";
			if (type == typeof(long)) return "long";
			return type.Name;
		}

		private static void RewriteEventHeader(VisualElement field, string label, string header) {
			var labels = field.Query<Label>().ToList();
			for (var i = 0; i < labels.Count; i++) {
				var text = labels[i].text;
				if (string.IsNullOrEmpty(text))
					continue;
				if (text == label || text.StartsWith(label + " (", StringComparison.Ordinal)) {
					labels[i].text = header;
					return;
				}
			}
			if (labels.Count > 0)
				labels[0].text = header;
		}

		private static string FormatTypeName(Type type) {
			if (type == null) return "<null>";
			if (type.IsArray) return $"{FormatTypeName(type.GetElementType())}[]";
			return type.Name;
		}

		private void OpenTypeSearchWindow(VisualElement anchor, int index) {
			var window = new V8TypeSearchWindow(
				new AdvancedDropdownState(),
				selectedType => SetEntryElementType(index, selectedType)
			);
			window.Show(anchor.worldBound);
		}

		private void SetEntryElementType(int index, Type newElementType) {
			if (_entries == null || index < 0 || index >= _entries.Count) return;

			var wasArray = _entries[index].Type is { IsArray: true };
			var newType  = wasArray ? newElementType.MakeArrayType() : newElementType;

			_entries[index].Type  = newType;
			_entries[index].Value = CreateDefaultValue(newType);

			PersistEntries();
			RebuildExportsUI();
		}

		private void OnValueChanged(int index, object newValue) {
			if (_entries == null || index < 0 || index >= _entries.Count) return;

			_entries[index].Value = newValue;
			PersistEntries();
		}

		private VisualElement CreateScalarField(object value, Type type, string label, Action<object> onChanged) {
			if (type == typeof(string)) {
				var field = new TextField(label) {
					value     = value as string ?? string.Empty,
					multiline = true
				};
				field.RegisterValueChangedCallback(evt => onChanged(evt.newValue));
				return field;
			}

			if (type == typeof(int)) {
				var field = new IntegerField(label) { value = value is int intValue ? intValue : 0 };
				field.RegisterValueChangedCallback(evt => onChanged(evt.newValue));
				return field;
			}

			if (type == typeof(float)) {
				var field = new FloatField(label) { value = value is float floatValue ? floatValue : 0f };
				field.RegisterValueChangedCallback(evt => onChanged(evt.newValue));
				return field;
			}

			if (type == typeof(bool)) {
				var field = new Toggle(label) { value = value is true };
				field.RegisterValueChangedCallback(evt => onChanged(evt.newValue));
				return field;
			}

			if (type != null && typeof(Object).IsAssignableFrom(type)) {
				var field = new ObjectField(label) { objectType = type, value = value as Object };
				field.RegisterValueChangedCallback(evt => onChanged(evt.newValue));
				return field;
			}

			return new Label(type == null ? "-" : $"Type non supporté : {type.Name}");
		}

		private VisualElement CreateArrayField(Array currentArray, Type elementType, string label, int index) {
			var list = currentArray != null ? currentArray.Cast<object>().ToList() : new List<object>();

			var foldout = new Foldout {
				text  = label,
				value = true
			};

			var sizeField = new IntegerField("Size") { value = list.Count };
			foldout.Add(sizeField);

			var elementsContainer = new VisualElement();
			foldout.Add(elementsContainer);

			void Commit() {
				var array = Array.CreateInstance(elementType, list.Count);
				for (var i = 0; i < list.Count; i++) array.SetValue(list[i], i);
				sizeField.SetValueWithoutNotify(list.Count);
				OnValueChanged(index, array);
				RebuildElements();
			}

			void RebuildElements() {
				elementsContainer.Clear();
				for (var i = 0; i < list.Count; i++) {
					var elementIndex = i;
					var elementField = CreateScalarField(
						list[elementIndex],
						elementType,
						$"Element {elementIndex}",
						newVal => {
							list[elementIndex] = newVal;
							var array = Array.CreateInstance(elementType, list.Count);
							for (var j = 0; j < list.Count; j++) array.SetValue(list[j], j);
							OnValueChanged(index, array);
						}
					);
					elementsContainer.Add(elementField);
				}
			}

			sizeField.RegisterValueChangedCallback(evt => {
				var newSize = Math.Max(0, evt.newValue);
				while (list.Count < newSize)
					list.Add(CreateDefaultScalarValue(elementType));
				while (list.Count > newSize)
					list.RemoveAt(list.Count - 1);
				Commit();
			});

			RebuildElements();
			return foldout;
		}

		private static object CreateDefaultScalarValue(Type type) {
			if (type == typeof(string)) return string.Empty;
			if (typeof(Object).IsAssignableFrom(type)) return null;
			if (type.IsValueType) return Activator.CreateInstance(type);
			return null;
		}

		private static object CreateDefaultValue(Type type) {
			if (type == null) return null;
			if (type.IsArray) return Array.CreateInstance(type.GetElementType() ?? typeof(object), 0);
			return CreateDefaultScalarValue(type);
		}

		private void PersistEntries() {
			Undo.RecordObject(Module, "Edit V8 exports");
			Module.SetExportsDetailed(_entries.Select(e => (e.Key, e.Type, e.Value)));
			EditorUtility.SetDirty(Module);
		}
	}
}
#endif
