using System;
using AjisaiFlow.UnityAgent.Editor.Tools;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;

namespace AjisaiFlow.UnityAgent.Editor.Tests
{
    public class ToolInputTests
    {
        private GameObject avatar;
        private ScriptableObject parameters;

        [TearDown]
        public void Cleanup()
        {
            UnityEngine.Object.DestroyImmediate(avatar);
            UnityEngine.Object.DestroyImmediate(parameters);
        }

        [Test]
        public void StaticExpressionParameters()
        {
            var type = VRChatTools.FindVrcType(VRChatTools.VrcDescriptorTypeName);
            if (type == null) Assert.Ignore("Requires VRChat SDK");
            avatar = new GameObject(Guid.NewGuid().ToString());
            var descriptor = new SerializedObject(avatar.AddComponent(type));
            parameters = ScriptableObject.CreateInstance(VRChatTools.FindVrcType(VRChatTools.VrcExpressionParametersTypeName));
            descriptor.FindProperty("expressionParameters").objectReferenceValue = parameters;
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
        }
    }
}
