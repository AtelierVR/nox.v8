#if UNITY_EDITOR
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Nox.CCK.Jint;
using Nox.CCK.Utils;
using Nox.CCK.V8;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;
using Object = UnityEngine.Object;

namespace Nox.V8.Editor {
	public static class JintToV8Migrator {
		private sealed class MigrationUndo {
			public readonly List<Object> CreatedObjects = new();
			public readonly List<Object> DestroyedObjects = new();
			public readonly List<(Object obj, string json)> ModifiedObjects = new();
			public readonly List<string> CreatedAssetPaths = new();
		}

		[MenuItem("Nox/Tools/V8/Migrate Jint Scripts in Open Scenes")]
		public static void MigrateOpenScenes() {
			var undo = new MigrationUndo();
			var report = new List<string>();
			var totalScripts = 0;
			var totalAssets = 0;

			for (var i = 0; i < SceneManager.sceneCount; i++) {
				var scene = SceneManager.GetSceneAt(i);
				if (!scene.isLoaded) continue;

				var (scripts, assets) = MigrateScene(scene, undo);
				totalScripts += scripts;
				totalAssets  += assets;
				report.Add($"{scene.name}: {scripts} script(s), {assets} asset(s)");
			}

			AssetDatabase.SaveAssets();
			AssetDatabase.Refresh();

			if (totalScripts > 0 || totalAssets > 0) {
				_lastUndo = undo;
				_migrationUndone = false;
				var group = Undo.GetCurrentGroup();
				Undo.RegisterCompleteObjectUndo(undo.DestroyedObjects.ToArray(), "Migrate Jint to V8");
				Undo.CollapseUndoOperations(group);
			}

			var summary = $"[JintToV8] Migrated {totalScripts} script(s), {totalAssets} asset(s) in open scenes.\n" +
			              string.Join("\n", report);
			Debug.Log(summary);
			EditorUtility.DisplayDialog("Jint to V8 Migration", summary, "OK");
		}

		[MenuItem("Nox/Tools/V8/Migrate Jint Scripts in Open Scenes", true)]
		public static bool MigrateOpenScenesValidate()
			=> SceneManager.sceneCount > 0;

		static JintToV8Migrator() {
			Undo.undoRedoPerformed += OnUndoRedoPerformed;
		}

		private static MigrationUndo _lastUndo;
		private static bool _migrationUndone;

		private static void OnUndoRedoPerformed() {
			if (_lastUndo == null || _lastUndo.CreatedAssetPaths.Count == 0)
				return;

			if (!_migrationUndone) {
				foreach (var path in _lastUndo.CreatedAssetPaths)
					AssetDatabase.DeleteAsset(path);
				_migrationUndone = true;
			} else {
				foreach (var path in _lastUndo.CreatedAssetPaths) {
					if (!File.Exists(path)) {
						var asset = ScriptableObject.CreateInstance<V8File>();
						AssetDatabase.CreateAsset(asset, path);
					}
				}
				_migrationUndone = false;
			}
			AssetDatabase.Refresh();
		}

		private static (int scripts, int assets) MigrateScene(Scene scene, MigrationUndo undo) {
			var jintScripts = Object.FindObjectsByType<JintScript>(FindObjectsInactive.Include);
			var scripts = 0;
			var assets  = 0;
			var assetCache = new Dictionary<string, V8File>();

			foreach (var jintScript in jintScripts) {
				if (jintScript.gameObject.scene != scene) continue;

				var go = jintScript.gameObject;

				V8File v8Asset = null;
				if (jintScript.asset) {
					var assetPath = AssetDatabase.GetAssetPath(jintScript.asset);
					if (!string.IsNullOrEmpty(assetPath)) {
						if (!assetCache.TryGetValue(assetPath, out v8Asset)) {
							v8Asset = ConvertAsset(jintScript.asset, assetPath, undo);
							assetCache[assetPath] = v8Asset;
							if (v8Asset) assets++;
						}
					}
				}

				var existingV8 = go.GetComponent<V8Script>();
				if (!existingV8) {
					Undo.RecordObject(go, "Migrate Jint to V8");
					var v8Script = go.AddComponent<V8Script>();
					undo.CreatedObjects.Add(v8Script);
					v8Script.asset = v8Asset;
					CopyExports(jintScript, v8Script, go);
					EditorUtility.SetDirty(v8Script);
				} else {
					Undo.RecordObject(existingV8, "Migrate Jint to V8");
					existingV8.asset = v8Asset;
					CopyExports(jintScript, existingV8, go);
					EditorUtility.SetDirty(existingV8);
				}

				EditorUtility.SetDirty(go);

				var jintBacking = go.GetComponent("JintBacking") as Component;
				if (jintBacking) {
					undo.DestroyedObjects.Add(jintBacking);
					Undo.DestroyObjectImmediate(jintBacking);
				}

				undo.DestroyedObjects.Add(jintScript);
				Undo.DestroyObjectImmediate(jintScript);
				scripts++;
			}

			if (scripts > 0)
				EditorSceneManager.MarkSceneDirty(scene);

			return (scripts, assets);
		}

		private static void CopyExports(JintScript jintScript, V8Script v8Script, GameObject go) {
			try {
				var detailed = jintScript.GetExportsDetailed()
					.Where(e => e.Key != "exports")
					.ToList();
				v8Script.SetExportsDetailed(detailed);
				v8Script.SyncExportsFromScript();
			} catch (Exception e) {
				Debug.LogWarning($"[JintToV8] Failed to copy exports for {go.name}: {e.Message}");
			}
		}

		private static V8File ConvertAsset(JintFile jintAsset, string assetPath, MigrationUndo undo = null) {
			var dir     = Path.GetDirectoryName(assetPath);
			var fileName = Path.GetFileNameWithoutExtension(assetPath);
			var v8Path  = Path.Combine(dir, fileName + ".v8.asset").Replace('\\', '/');

			if (File.Exists(v8Path)) {
				var existing = AssetDatabase.LoadAssetAtPath<V8File>(v8Path);
				if (existing) return existing;
			}

			var converted = V8ExportParser.ConvertExportsObject(jintAsset.text, out var convertedNames);
			if (convertedNames.Count > 0)
				Debug.Log($"[JintToV8] Converted exports object to typed exports in {assetPath}: {string.Join(", ", convertedNames)}");

			var v8Asset = ScriptableObject.CreateInstance<V8File>();
			v8Asset.text = converted;
			AssetDatabase.CreateAsset(v8Asset, v8Path);
			undo?.CreatedAssetPaths.Add(v8Path);
			return v8Asset;
		}

		private static V8File ConvertJsFile(string jsPath, MigrationUndo undo = null) {
			if (!File.Exists(jsPath))
				return null;

			var dir      = Path.GetDirectoryName(jsPath);
			var fileName = Path.GetFileNameWithoutExtension(jsPath);
			var v8Path   = Path.Combine(dir, fileName + ".v8.asset").Replace('\\', '/');

			if (File.Exists(v8Path)) {
				var existing = AssetDatabase.LoadAssetAtPath<V8File>(v8Path);
				if (existing) return existing;
			}

			var source = File.ReadAllText(jsPath);
			var converted = V8ExportParser.ConvertExportsObject(source, out var convertedNames);
			if (convertedNames.Count > 0)
				Debug.Log($"[JintToV8] Converted exports object to typed exports in {jsPath}: {string.Join(", ", convertedNames)}");

			var v8Asset = ScriptableObject.CreateInstance<V8File>();
			v8Asset.text = converted;
			AssetDatabase.CreateAsset(v8Asset, v8Path);
			undo?.CreatedAssetPaths.Add(v8Path);
			return v8Asset;
		}

		[MenuItem("Nox/Tools/V8/Convert Selected JintFile to V8File")]
		public static void ConvertSelected() {
			var selected = Selection.activeObject;
			if (selected is not JintFile jintAsset) {
				EditorUtility.DisplayDialog("Jint to V8", "Select a JintFile asset first.", "OK");
				return;
			}

			var assetPath = AssetDatabase.GetAssetPath(jintAsset);
			var v8Asset   = ConvertAsset(jintAsset, assetPath);
			AssetDatabase.SaveAssets();
			AssetDatabase.Refresh();
			Selection.activeObject = v8Asset;
			Debug.Log($"[JintToV8] Converted {assetPath} -> {AssetDatabase.GetAssetPath(v8Asset)}");
		}

		[MenuItem("Nox/Tools/V8/Convert Selected JintFile to V8File", true)]
		public static bool ConvertSelectedValidate()
			=> Selection.activeObject is JintFile;

		[MenuItem("Nox/Tools/V8/Convert Selected .js to V8File")]
		public static void ConvertSelectedJs() {
			var selected = Selection.activeObject;
			string jsPath = null;

			if (selected is JintFile jintAsset)
				jsPath = AssetDatabase.GetAssetPath(jintAsset);
			else if (selected is V8File v8Asset)
				jsPath = AssetDatabase.GetAssetPath(v8Asset);
			else if (selected != null)
				jsPath = AssetDatabase.GetAssetPath(selected);

			if (string.IsNullOrEmpty(jsPath) || !jsPath.EndsWith(".js")) {
				EditorUtility.DisplayDialog("Jint to V8", "Select a .js file (or its imported asset) first.", "OK");
				return;
			}

			var undo = new MigrationUndo();
			var v8File = ConvertJsFile(jsPath, undo);
			AssetDatabase.SaveAssets();
			AssetDatabase.Refresh();
			if (v8File) {
				_lastUndo = undo;
				_migrationUndone = false;
				Selection.activeObject = v8File;
				Debug.Log($"[JintToV8] Converted {jsPath} -> {AssetDatabase.GetAssetPath(v8File)}");
			}
		}

		[MenuItem("Nox/Tools/V8/Convert Selected .js to V8File", true)]
		public static bool ConvertSelectedJsValidate() {
			var selected = Selection.activeObject;
			if (selected == null) return false;
			var path = AssetDatabase.GetAssetPath(selected);
			return !string.IsNullOrEmpty(path) && path.EndsWith(".js");
		}
	}
}
#endif
