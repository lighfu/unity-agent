using System;
using System.IO;
using System.Linq;
using AjisaiFlow.UnityAgent.Editor.MCP;
using AjisaiFlow.UnityAgent.Editor.Tools;
using NUnit.Framework;
using UnityEditor;
using UnityEditor.Animations;
using UnityEngine;
using static AjisaiFlow.UnityAgent.Editor.Tools.AnimatorGraphTools;

namespace AjisaiFlow.UnityAgent.Editor.Tests
{
    public class AnimatorGraphTests
    {
        string folder, path;
        AnimatorController Controller => AssetDatabase.LoadAssetAtPath<AnimatorController>(path);
        AnimatorState Idle => Controller.layers[0].stateMachine.states.Single(s => s.state.name == "Idle").state;

        static string Json(string text) => text.Replace('\'', '"');
        static JNode Ok(string result)
        {
            var node = JNode.Parse(result);
            Assert.IsNotNull(node.AsObject, result);
            return node;
        }

        string Spec => Json(@"{
            'parameters':[{'name':'Go','type':'Bool','default':true}],
            'layers':[{'name':'Base Layer','states':[{'name':'Idle','motion':'CLIP'}],
              'machines':[{'name':'Walk','states':[{'name':'A B'},{'name':'A_B'}],
              'defaultState':'A_B','transitions':[{'name':'go','from':'A B','to':'A_B',
              'conditions':[{'parameter':'Go','mode':'If'}]}]}]}]}").Replace("CLIP", folder + "/Idle.anim");

        static string Edit => Json(@"{'layers':[{'name':'Base Layer','states':[{'name':'Idle','speed':2}]}]}");

        [SetUp]
        public void Setup()
        {
            folder = "Assets/" + Guid.NewGuid().ToString("N");
            AssetDatabase.CreateFolder("Assets", folder.Substring(7));
            path = folder + "/Example.controller";
            var clip = new AnimationClip();
            clip.SetCurve("", typeof(Transform), "localPosition.x", AnimationCurve.Linear(0, 0, 1, 1));
            AssetDatabase.CreateAsset(clip, folder + "/Idle.anim");
        }

        [TearDown]
        public void Cleanup() => AssetDatabase.DeleteAsset(folder);

        [Test]
        public void CreatePreviewReloadAndRetry()
        {
            var preview = Ok(PreviewAnimatorChanges(path, Spec));
            Assert.IsFalse(File.Exists(path));
            Assert.AreEqual(preview.ToJson(), Ok(CreateAnimatorGraph(path, Spec)).ToJson());
            AssetDatabase.ImportAsset(path, ImportAssetOptions.ForceUpdate);
            var sub = Controller.layers[0].stateMachine.stateMachines.Single().stateMachine;
            Assert.AreEqual("A_B", sub.defaultState.name);
            Assert.AreEqual(2, sub.states.Length);
            Assert.AreEqual(sub.defaultState, sub.states[0].state.transitions.Single().destinationState);
            Assert.AreEqual("Idle", Idle.motion.name);
            var graph = Ok(ReadAnimatorGraph(path));
            Assert.IsTrue(graph["valid"].AsBool, graph.ToJson());
            Assert.AreEqual(2, graph["layers"][0]["machine"]["machines"][0]["machine"]["states"].Count);
            var bytes = File.ReadAllBytes(path);
            Assert.Zero(Ok(CreateAnimatorGraph(path, Spec))["changes"].Count);
            Assert.Zero(Ok(PatchAnimatorGraph(path, Spec))["changes"].Count);
            StringAssert.StartsWith("Error:", CreateAnimatorGraph(path, Edit));
            CollectionAssert.AreEqual(bytes, File.ReadAllBytes(path));
        }

        [Test]
        public void PatchPreservesManualEditsReferencesAndRestoresBytes()
        {
            Ok(CreateAnimatorGraph(path, Spec));
            Idle.tag = "hand edited";
            var root = Controller.layers[0].stateMachine;
            var tree = new BlendTree { name = "manual" };
            AssetDatabase.AddObjectToAsset(tree, Controller);
            root.AddState("Manual").motion = tree;
            EditorUtility.SetDirty(Idle);
            EditorUtility.SetDirty(Controller);
            AssetDatabase.SaveAssetIfDirty(Controller);
            var original = File.ReadAllBytes(path);
            var guid = AssetDatabase.AssetPathToGUID(path);
            var motion = Idle.motion;
            Assert.AreEqual(1, Ok(PreviewAnimatorChanges(path, Edit))["changes"].Count);
            CollectionAssert.AreEqual(original, File.ReadAllBytes(path));
            var id = Ok(PatchAnimatorGraph(path, Edit))["snapshotId"].AsString;
            var states = Controller.layers[0].stateMachine.states;
            Assert.AreEqual(tree, states[1].state.motion);
            Assert.AreEqual("hand edited", states[0].state.tag);
            Assert.AreEqual(motion, states[0].state.motion);
            Assert.AreEqual(2, states[0].state.speed);
            Ok(RestoreAnimatorSnapshot(path, id));
            Assert.AreEqual(guid, AssetDatabase.AssetPathToGUID(path));
            CollectionAssert.AreEqual(original, File.ReadAllBytes(path));
            Assert.AreEqual(1, Controller.layers[0].stateMachine.states[0].state.speed);
            StringAssert.StartsWith("Error:", RestoreAnimatorSnapshot(path, id));
        }

        [Test]
        public void FailedStepRollsBackExistingAndNew()
        {
            void Fail() => throw new InvalidOperationException("injected");
            StringAssert.Contains("injected", Execute(path, Spec, Operation.Create, Fail));
            Assert.IsFalse(File.Exists(path));
            Ok(CreateAnimatorGraph(path, Spec));
            var bytes = File.ReadAllBytes(path);
            var edit = Edit.Replace("2}", "2},{\"name\":\"New\"}");
            StringAssert.Contains("injected", Execute(path, edit, Operation.Patch, Fail));
            CollectionAssert.AreEqual(bytes, File.ReadAllBytes(path));
            Assert.AreEqual(1, Idle.speed);
            Assert.AreEqual(1, Controller.layers[0].stateMachine.states.Length);
            Assert.Zero(Ok(PatchAnimatorGraph(path, Spec))["changes"].Count);
        }

        [Test]
        public void FailureAfterReplacementRestoresDiskAndMemory()
        {
            Ok(CreateAnimatorGraph(path, Spec));
            var bytes = File.ReadAllBytes(path);
            var id = AssetDatabase.AssetPathToGUID(path);
            string result = Execute(path, Edit, Operation.Patch, afterReplace: () =>
            {
                Assert.AreEqual(2, Idle.speed);
                throw new InvalidOperationException("after replace");
            });
            StringAssert.Contains("after replace", result);
            Assert.AreEqual(1, Idle.speed);
            Assert.AreEqual(id, AssetDatabase.AssetPathToGUID(path));
            CollectionAssert.AreEqual(bytes, File.ReadAllBytes(path));
        }

        [Test]
        public void PatchAddsAndUpdatesWithoutDuplicating()
        {
            Ok(CreateAnimatorGraph(path, Edit));
            var preview = Ok(PreviewAnimatorChanges(path, Spec));
            var saved = Ok(PatchAnimatorGraph(path, Spec));
            Assert.AreEqual(preview["changes"].ToJson(), saved["changes"].ToJson());
            Assert.AreEqual(2, Idle.speed);
            var update = Spec.Replace("true", "false").Replace("\"If\"", "\"IfNot\"");
            Ok(PatchAnimatorGraph(path, update));
            Assert.Zero(Ok(PatchAnimatorGraph(path, update))["changes"].Count);
            Assert.IsFalse(Controller.parameters.Single().defaultBool);
            var sub = Controller.layers[0].stateMachine.stateMachines.Single().stateMachine;
            Assert.AreEqual(AnimatorConditionMode.IfNot, sub.states[0].state.transitions.Single().conditions.Single().mode);
        }

        [Test]
        public void RejectInvalidEditsBeforeMutation()
        {
            Ok(CreateAnimatorGraph(path, Spec));
            var bytes = File.ReadAllBytes(path);
            foreach (var spec in new[] { Spec.Replace("If", "Greater"), Spec.Replace("Bool", "Float"),
                Spec.Replace("Idle.anim", "Missing.anim"), Spec.Replace("A_B", "A B"),
                Edit.Replace("speed", "typo"), Edit.Replace("2}", "2,\"speed\":1}"),
                Edit.Replace("2}", "1e100}"), Spec.Replace("\"to\":\"A_B\"", "\"to\":\"Missing\"") })
            {
                StringAssert.StartsWith("Error:", PatchAnimatorGraph(path, spec), spec);
                CollectionAssert.AreEqual(bytes, File.ReadAllBytes(path));
            }
            Assert.AreEqual(1, Idle.speed);
        }

        [Test]
        public void RefusesDirtyAndStaleRestore()
        {
            Ok(CreateAnimatorGraph(path, Spec));
            string id = Ok(PatchAnimatorGraph(path, Edit))["snapshotId"].AsString;
            Idle.tag = "new";
            EditorUtility.SetDirty(Idle);
            StringAssert.StartsWith("Error:", PatchAnimatorGraph(path, Spec));
            StringAssert.StartsWith("Error:", RestoreAnimatorSnapshot(path, id));
            AssetDatabase.SaveAssetIfDirty(Idle);
            StringAssert.StartsWith("Error:", RestoreAnimatorSnapshot(path, id));
            Assert.AreEqual("new", Idle.tag);
        }

        [Test]
        public void ReportsBadReferences()
        {
            Ok(CreateAnimatorGraph(path, Spec));
            Idle.speedParameter = "Go";
            Idle.speedParameterActive = true;
            Controller.layers[0].stateMachine.AddAnyStateTransition(Idle).AddCondition(AnimatorConditionMode.If, 0, "Missing");
            var result = Ok(ValidateAnimatorGraph(path));
            Assert.IsFalse(result["valid"].AsBool);
            StringAssert.Contains("Missing", result.ToJson());
            StringAssert.Contains("Go", result.ToJson());
        }

        [Test]
        public void ToolRiskAndOptionalSession()
        {
            var tools = ToolRegistry.GetAllTools().Where(t => t.method.DeclaringType == typeof(AnimatorGraphTools)).ToArray();
            Assert.AreEqual(6, tools.Length);
            foreach (var tool in tools)
            {
                string name = tool.method.Name;
                string expected = name.StartsWith("Restore") ? "Dangerous" :
                    name.StartsWith("Patch") || name.StartsWith("Create") ? "Caution" : "Safe";
                Assert.AreEqual(expected, typeof(ToolRegistry.ToolInfo).GetField("resolvedRisk").GetValue(tool).ToString());
            }
            var aac = typeof(AnimatorAsCodeTools);
            var begin = aac.GetMethod("AacBeginSystem");
            var installed = UnityEditor.PackageManager.PackageInfo.FindForAssetPath("Packages/dev.hai-vr.animator-as-code.v1/package.json");
            Assert.AreEqual(installed != null, begin != null);
            if (begin == null) return;
            var go = new GameObject(Guid.NewGuid().ToString("N"));
            try
            {
                StringAssert.StartsWith("Success:", (string)begin.Invoke(null, new object[] { go.name, go.name, folder }));
                Ok(CreateAnimatorGraph(path, Spec));
                StringAssert.Contains(go.name, (string)aac.GetMethod("AacListSessions").Invoke(null, null));
                StringAssert.StartsWith("Success:", (string)aac.GetMethod("AacCommitSystem").Invoke(null, new object[] { go.name }));
            }
            finally { UnityEngine.Object.DestroyImmediate(go); }
        }
    }
}
