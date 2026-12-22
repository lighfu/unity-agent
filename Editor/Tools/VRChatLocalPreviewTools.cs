using System;
using System.IO;
using System.Linq;
using AjisaiFlow.UnityAgent.SDK;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine.SceneManagement;
using UnityEngine;

namespace AjisaiFlow.UnityAgent.Editor.Tools
{
    public static class VRChatLocalPreviewTools
    {
        [AgentTool(@"Switch the offline Unity preview to a local Windows SDK test avatar and render a PNG.
Pass the .vrca filename from GetVRChatBuildTestResult, without directories. Uses an isolated
preview scene and replaces Library/UnityAgent/TestPlay.png. Does not change the VRChat client
or simulate its animation, expression or physics systems. Only use trusted local builds.",
            Category = "VRChat Publishing", Risk = ToolRisk.Caution, RiskExplicit = true)]
        public static string PreviewVRChatTestAvatar(string fileName)
        {
            if (Application.platform != RuntimePlatform.WindowsEditor || EditorApplication.isPlayingOrWillChangePlaymode)
                return "Error: Use Windows Unity Editor in Edit mode.";
            if (string.IsNullOrWhiteSpace(fileName) || fileName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0
                || !fileName.EndsWith(".vrca", StringComparison.OrdinalIgnoreCase))
                return "Error: Supply a local SDK test .vrca filename without directories.";
            string path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                "AppData", "LocalLow", "VRChat", "VRChat", "Avatars", fileName);
            if (!File.Exists(path)) return "Error: Local test avatar not found.";
            AssetBundle bundle = null;
            Scene preview = default;
            RenderTexture target = null;
            var previous = RenderTexture.active;
            Texture2D image = null;
            try
            {
                bundle = AssetBundle.LoadFromFile(path);
                if (!bundle) return "Error: Cannot load this avatar bundle. It may already be in use.";
                var prefab = bundle.LoadAllAssets<GameObject>().FirstOrDefault(g => g.GetComponent<Animator>());
                if (!prefab) return "Error: No avatar with an Animator in the bundle.";
                preview = EditorSceneManager.NewPreviewScene();
                var root = EditorUtility.CreateGameObjectWithHideFlags("Preview", HideFlags.HideAndDontSave);
                SceneManager.MoveGameObjectToScene(root, preview);
                var model = UnityEngine.Object.Instantiate(prefab, root.transform);
                var meshes = model.GetComponentsInChildren<SkinnedMeshRenderer>().Where(m => m.enabled && m.sharedMesh).ToArray();
                if (meshes.Length == 0) return "Error: No visible skinned meshes in this avatar.";
                var bounds = meshes[0].bounds;
                foreach (var mesh in meshes) bounds.Encapsulate(mesh.bounds);
                var cameraObject = new GameObject("Camera");
                cameraObject.transform.SetParent(root.transform);
                var cam = cameraObject.AddComponent<Camera>();
                cam.scene = preview;
                cam.clearFlags = CameraClearFlags.SolidColor;
                cam.backgroundColor = new Color(.18f, .22f, .26f);
                cam.orthographic = true;
                cam.orthographicSize = Mathf.Max(.1f, bounds.extents.y, bounds.extents.x * 1.25f) * 1.1f;
                cam.transform.position = bounds.center + Vector3.forward * (bounds.extents.z + 3);
                cam.transform.rotation = Quaternion.Euler(0, 180, 0);
                cam.farClipPlane = bounds.size.z + 6;
                var light = cameraObject.AddComponent<Light>();
                light.type = LightType.Directional;

                light.intensity = .85f;
                target = RenderTexture.GetTemporary(640, 800, 24);
                cam.targetTexture = target;
                cam.Render();
                RenderTexture.active = target;
                image = new Texture2D(640, 800, TextureFormat.RGB24, false);
                image.ReadPixels(new Rect(0, 0, 640, 800), 0, 0);
                image.Apply();
                cam.targetTexture = null;
                string output = Path.GetFullPath("Library/UnityAgent/TestPlay.png");
                Directory.CreateDirectory(Path.GetDirectoryName(output));
                File.WriteAllBytes(output, image.EncodeToPNG());
                return $"Unity offline preview: {fileName}, active skinned meshes: {meshes.Length}, image: {output}";
            }
            catch (Exception ex) { return "Error: Preview failed. " + ex.ToString(); }
            finally
            {
                if (image) UnityEngine.Object.DestroyImmediate(image);
                RenderTexture.active = previous;
                if (preview.IsValid()) EditorSceneManager.ClosePreviewScene(preview);
                if (target) RenderTexture.ReleaseTemporary(target);
                if (bundle) bundle.Unload(true);
            }
        }
    }
}
