using System;
using UnityEditor;
using UnityEngine;
using UnityEditor.SceneManagement;
using UnityEngine.SceneManagement;
using UdonSharp;
using UdonSharpEditor;

public static class AvatarTrackingSetup
{
    const string Root = "Assets/UnityAgentCameraData";

    [MenuItem("Tools/UnityAgent/Add tracking cameras to local test scene")]
    public static void Install()
    {
        if (UnityEngine.Object.FindObjectOfType<AvatarTrackingRig>() != null)
            throw new InvalidOperationException("A tracking rig already exists in this scene.");
        var program = UdonSharpProgramAsset.GetProgramAssetForClass(typeof(AvatarTrackingRig));
        if (!program)
        {
            var script = AssetDatabase.FindAssets("AvatarTrackingRig t:MonoScript", new[] { "Assets" });
            if (script.Length != 1) throw new InvalidOperationException("Expected one AvatarTrackingRig.cs in Assets.");
            var path = AssetDatabase.GUIDToAssetPath(script[0]);
            program = ScriptableObject.CreateInstance<UdonSharpProgramAsset>();
            program.sourceCsScript = AssetDatabase.LoadAssetAtPath<MonoScript>(path);
            program.ScriptVersion = UdonSharpProgramVersion.CurrentVersion;
            AssetDatabase.CreateAsset(program, AssetDatabase.GenerateUniqueAssetPath(System.IO.Path.ChangeExtension(path, ".asset")));
            AssetDatabase.SaveAssets();
        }
        UdonSharp.Compiler.UdonSharpCompilerV1.CompileSync();
        var shader = Shader.Find("UnityAgent/TestAvatarMonitor");
        if (!shader) throw new InvalidOperationException("Missing TestAvatarMonitor shader.");
        if (!AssetDatabase.IsValidFolder(Root)) AssetDatabase.CreateFolder("Assets", "UnityAgentCameraData");
        var parent = new GameObject("Avatar tracking cameras");
        var rig = parent.AddUdonSharpComponent<AvatarTrackingRig>();
        rig.bodyCamera = Lens("Body", parent.transform, new Color(.19f, .24f, .31f));
        rig.faceCamera = Lens("Face", parent.transform, new Color(.12f, .16f, .22f));
        var display = GameObject.CreatePrimitive(PrimitiveType.Quad);
        display.name = "Desktop monitor";
        UnityEngine.Object.DestroyImmediate(display.GetComponent<Collider>());
        display.transform.SetParent(parent.transform, false);
        display.transform.localScale = Vector3.one * 4f;
        var material = new Material(shader);
        material.SetTexture("_Body", rig.bodyCamera.targetTexture);
        material.SetTexture("_Face", rig.faceCamera.targetTexture);
        AssetDatabase.CreateAsset(material, AssetDatabase.GenerateUniqueAssetPath(Root + "/Monitor.mat"));
        var renderer = display.GetComponent<MeshRenderer>();
        renderer.enabled = false;
        renderer.sharedMaterial = material;
        renderer.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
        renderer.receiveShadows = false;
        rig.screen = display.transform;
        UdonSharpEditorUtility.CopyProxyToUdon(rig);
        Undo.RegisterCreatedObjectUndo(parent, "Add avatar tracking cameras");
        EditorSceneManager.MarkSceneDirty(SceneManager.GetActiveScene());
        AssetDatabase.SaveAssets();
    }

    static Camera Lens(string label, Transform parent, Color color)
    {
        var rt = new RenderTexture(640, 800, 24, RenderTextureFormat.ARGB32);
        AssetDatabase.CreateAsset(rt, AssetDatabase.GenerateUniqueAssetPath(Root + "/" + label + ".renderTexture"));
        var lens = new GameObject(label).AddComponent<Camera>();
        lens.transform.SetParent(parent, false);
        lens.orthographic = true;
        lens.nearClipPlane = .005f;
        lens.farClipPlane = 20f;
        lens.targetTexture = rt;
        lens.depth = -10;
        lens.clearFlags = CameraClearFlags.SolidColor;
        lens.backgroundColor = color;
        lens.cullingMask = 1 << 18; // VRChat's third-person local avatar, including the head.
        lens.useOcclusionCulling = false;
        lens.allowHDR = false;
        lens.stereoTargetEye = StereoTargetEyeMask.None;
        return lens;
    }
}
