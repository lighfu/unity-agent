using System;
using AjisaiFlow.UnityAgent.Editor.MCP;
using AjisaiFlow.UnityAgent.Editor.Tools;
using NUnit.Framework;
using UnityEditor;
using UnityEditor.Animations;
using UnityEngine;

namespace AjisaiFlow.UnityAgent.Editor.Tests
{
    public class ToolInputTests
    {
        private string path;
        private GameObject avatar;
        private ScriptableObject parameters, menu;

        [TearDown]
        public void Cleanup()
        {
            UnityEngine.Object.DestroyImmediate(avatar);
            UnityEngine.Object.DestroyImmediate(parameters);
            UnityEngine.Object.DestroyImmediate(menu);
            if (path != null) AssetDatabase.DeleteAsset(path);
            path = null;
        }

        [Test]
        public void AnimatorEditsValidateBeforeWriting()
        {
            path = AssetDatabase.GenerateUniqueAssetPath("Assets/ToolInput.controller");
            var controller = AnimatorController.CreateAnimatorControllerAtPath(path);
            foreach (var (type, value) in new[] { ("Bool", "maybe"), ("Int", "1.5"), ("Float", "0.3f"), ("Float", "NaN") })
                StringAssert.StartsWith("Error:", AnimatorTools.AddAnimatorParameter(path, "Speed", type, value));
            Assert.IsEmpty(controller.parameters);
            AnimatorTools.AddAnimatorParameter(path, "Speed", "Float", "0.35");
            AnimatorTools.AddAnimatorParameter(path, "Go", "Trigger");
            Assert.AreEqual(0.35f, controller.parameters[0].defaultFloat);

            var machine = controller.layers[0].stateMachine;
            var a = machine.AddState("A");
            machine.AddState("B");
            foreach (var from in new[] { "A", "Entry", "Any" })
                StringAssert.Contains("Speed>oops", AnimatorTools.AddAnimatorTransition(path, from, "B", "Go;Speed>oops"));
            Assert.IsEmpty(machine.anyStateTransitions);
            Assert.IsEmpty(machine.entryTransitions);
            Assert.IsEmpty(a.transitions);
            AnimatorTools.AddAnimatorTransition(path, "A", "B");
            Assert.IsTrue(a.transitions[0].hasExitTime);
            Assert.AreEqual(0.75f, a.transitions[0].exitTime);
            AnimatorTools.AddAnimatorTransition(path, "A", "B", "Go;Speed>0.5");
            var t = a.transitions[1];
            Assert.IsFalse(t.hasExitTime);
            Assert.AreEqual("Go", t.conditions[0].parameter);
            Assert.AreEqual(0.5f, t.conditions[1].threshold);
        }

        [TestCase(typeof(AnimationClipTools), "SetAnimationCurve", "bonePath")]
        [TestCase(typeof(AnimationClipTools), "RemoveAnimationCurve", "bonePath")]
        [TestCase(typeof(PhysBoneTools), "SetVRCPhysBoneExclusions", "exclusionNames")]
        public void RequiredEmptyStrings(Type type, string tool, string key)
        {
            var method = type.GetMethod(tool);
            var args = JNode.Obj();
            foreach (var p in method.GetParameters())
                if (p.Name != key) args.AsObject[p.Name] = JNode.Str("x");
            string Bind() => Invoker.BindArguments(method, args, out _, out _);
            StringAssert.Contains(key, Bind());
            args.AsObject[key] = JNode.Str(" ");
            StringAssert.Contains(key, Bind());
            args.AsObject[key] = JNode.Str("");
            Assert.IsNull(Bind());
            args.AsObject[method.GetParameters()[0].Name] = JNode.Str("");
            StringAssert.Contains("cannot be empty", Bind());
        }

        [Test]
        public void StaticExpressionParameters()
        {
            var type = VRChatTools.FindVrcType(VRChatTools.VrcDescriptorTypeName);
            if (type == null) Assert.Ignore("Requires VRChat SDK");
            avatar = new GameObject(Guid.NewGuid().ToString());
            var descriptor = new SerializedObject(avatar.AddComponent(type));
            parameters = ScriptableObject.CreateInstance(VRChatTools.FindVrcType(VRChatTools.VrcExpressionParametersTypeName));
            menu = ScriptableObject.CreateInstance(VRChatTools.FindVrcType(VRChatTools.VrcExpressionsMenuTypeName));
            descriptor.FindProperty("expressionParameters").objectReferenceValue = parameters;
            descriptor.FindProperty("expressionsMenu").objectReferenceValue = menu;
            descriptor.ApplyModifiedProperties();
            var so = new SerializedObject(parameters);
            var items = so.FindProperty("parameters");
            items.ClearArray();
            so.ApplyModifiedProperties();
            string Add(string kind) => VRChatTools.AddVRCExpressionParameter(avatar.name, kind, kind);
            void CheckCost(int bits)
            {
                Assert.AreEqual(bits, parameters.GetType().GetMethod("CalcTotalCost", Type.EmptyTypes).Invoke(parameters, null));
                StringAssert.Contains($"Static Synced Cost: {bits}/256", VRChatTools.ListVRCExpressionParameters(avatar.name));
            }
            StringAssert.Contains("cost=8bit", Add("Int"));
            so.Update();
            var width = items.GetArrayElementAtIndex(0).FindPropertyRelative("bitWidth");
            if (width != null)
            {
                Assert.AreEqual(8, width.intValue);
                width.intValue = 5;
                so.ApplyModifiedProperties();
            }
            StringAssert.Contains("cost=8bit", Add("Float"));
            StringAssert.Contains("cost=1bit", Add("Bool"));
            if (width != null)
            {
                CheckCost(14);
                so.Update();
                SerializedProperty Field(int index, string field) => items.GetArrayElementAtIndex(index).FindPropertyRelative(field);
                Assert.AreEqual(8, Field(1, "bitWidth").intValue);
                Field(0, "bitWidth").intValue = 8;
                so.ApplyModifiedProperties();
                CheckCost(17);
                Field(0, "bitWidth").intValue = Field(1, "bitWidth").intValue = 0;
                so.ApplyModifiedProperties();
                CheckCost(5);
                Field(1, "networkSynced").boolValue = false;
                so.ApplyModifiedProperties();
                CheckCost(3);
            }
            else CheckCost(17);
            StringAssert.Contains("cost=0bit", VRChatTools.AddVRCExpressionParameter(avatar.name, "Local", "Int", synced: false));
            string Toggle(string name) => VRChatTools.AddVRCExpressionsMenuToggle(avatar.name, name, name);
            StringAssert.DoesNotContain("Warning", Toggle("Bool"));
            var added = Toggle("Missing");
            StringAssert.StartsWith("Success:", added);
            StringAssert.Contains("Warning: Parameter 'Missing'", added);
            Assert.AreEqual(2, new SerializedObject(menu).FindProperty("controls").arraySize);
        }
    }
}
