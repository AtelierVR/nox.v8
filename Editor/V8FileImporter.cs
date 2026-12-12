#if UNITY_EDITOR
using Nox.CCK.V8;
using UnityEditor;
using UnityEditor.AssetImporters;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace Nox.V8.Editor {
	[ScriptedImporter(0, "js")]
	public class V8FileImporter : ScriptedImporter {
		public override void OnImportAsset(AssetImportContext ctx) {
			Nox.CCK.Utils.Logger.LogDebug($"Importing V8 file: {ctx.assetPath}");
			var asset = ScriptableObject.CreateInstance<V8File>();
			asset.text = System.IO.File.ReadAllText(ctx.assetPath);
			ctx.AddObjectToAsset("main", asset);
			ctx.SetMainObject(asset);
			ctx.DependsOnSourceAsset(ctx.assetPath);

			for (var i = 0; i < SceneManager.sceneCount; i++) {
				var scene = SceneManager.GetSceneAt(i);
				if (!scene.isLoaded) continue;
				var objs = FindObjectsByType<V8Script>();
				foreach (var obj in objs) {
					Nox.CCK.Utils.Logger.LogDebug($"Checking V8Script {obj.name} in scene {scene.name}");
					if (!obj.asset || AssetDatabase.GetAssetPath(obj.asset) != ctx.assetPath) continue;
					EditorUtility.SetDirty(obj);
					obj.OnValidate();
				}
			}
		}
	}
}
#endif
