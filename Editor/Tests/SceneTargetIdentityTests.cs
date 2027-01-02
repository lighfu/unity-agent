using System;
using AjisaiFlow.UnityAgent.Editor.Tools;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
using Object = UnityEngine.Object;

namespace AjisaiFlow.UnityAgent.Editor.Tests
{
    public sealed class SceneTargetIdentityTests
    {
        GameObject root, first, second;
        BoxCollider other, a, b;
        const string Property = "m_IsTrigger";
        const string TypeName = nameof(BoxCollider);

        static string Id(Object target) => $"instanceId:{target.GetInstanceID()}";

        [SetUp]
        public void CreateDuplicates()
        {
            root = new GameObject("Identity-" + Guid.NewGuid().ToString("N"));
            first = new GameObject(root.name + "-child");
            second = new GameObject(first.name);
            first.transform.SetParent(root.transform);
            second.transform.SetParent(root.transform);
            second.SetActive(false);
            other = first.AddComponent<BoxCollider>();
            a = second.AddComponent<BoxCollider>();
            b = second.AddComponent<BoxCollider>();
        }

        [TearDown]
        public void Cleanup() => Object.DestroyImmediate(root);

        [Test]
        public void SearchAndInspectorReturnReusableIdsForInactiveDuplicates()
        {
            var found = HierarchyTools.FindObjectsByName(first.name);
            StringAssert.Contains(Id(first), found);
            StringAssert.Contains(Id(second), found);
            StringAssert.Contains(Id(second), HierarchyTools.ListChildren(Id(root)));
            StringAssert.Contains(Id(second), HierarchyTools.GetHierarchyTree(gameObjectName: Id(root)));
            var components = HierarchyTools.FindObjectsByComponent(TypeName);
            StringAssert.Contains($"{Id(second)} | componentType: {Id(b)}", components);

            var inspector = InspectorTools.InspectGameObject(Id(second));
            StringAssert.Contains(Id(second), inspector);
            StringAssert.Contains(Id(a), inspector);
            StringAssert.Contains(Id(b), inspector);
            StringAssert.DoesNotContain(Id(other) + "\n", inspector);
            StringAssert.Contains(Id(b), InspectorTools.DeepInspectComponent(Id(second), Id(b)));
            StringAssert.Contains(Id(b), PropertyTools.GetComponentProperties(Id(second), Id(b)));
        }

        [Test]
        public void AmbiguityReturnsCandidatesWithoutReadingOrEditingTheFirstMatch()
        {
            string path = "/" + root.name + "/" + first.name;
            StringAssert.Contains("ambiguous", InspectorTools.InspectGameObject(first.name));
            StringAssert.Contains("ambiguous", PropertyTools.GetProperty(path, TypeName, Property));
            var objects = PropertyTools.SetProperty(path, TypeName, Property, "true");
            StringAssert.StartsWith("Error:", objects);
            StringAssert.Contains(Id(first), objects);
            StringAssert.Contains(Id(second), objects);
            StringAssert.Contains("ambiguous", PropertyTools.GetComponentProperties(Id(second), TypeName));
            StringAssert.Contains("ambiguous", InspectorTools.DeepInspectComponent(Id(second), TypeName));
            var components = PropertyTools.SetProperty(Id(second), TypeName, Property, "true");
            StringAssert.StartsWith("Error:", components);
            StringAssert.Contains(Id(a), components);
            StringAssert.Contains(Id(b), components);
            Assert.IsFalse(other.isTrigger || a.isTrigger || b.isTrigger);
        }

        [Test]
        public void ExplicitIdsEditOnlyOneComponentAndSupportUndo()
        {
            Undo.IncrementCurrentGroup();
            int group = Undo.GetCurrentGroup();
            try
            {
                StringAssert.StartsWith("Success:", PropertyTools.SetProperty(Id(second), Id(b), Property, "true"));
                Assert.IsTrue(b.isTrigger);
                Assert.IsFalse(other.isTrigger || a.isTrigger);
                StringAssert.Contains("True", PropertyTools.GetProperty(Id(second), Id(b), Property));
                StringAssert.Contains("False", PropertyTools.GetProperty(Id(second), Id(a), Property));
                Undo.FlushUndoRecordObjects();
            }
            finally
            {
                Undo.RevertAllDownToGroup(group);
            }
            Assert.IsFalse(b.isTrigger);
        }

        [Test]
        public void WrongOwnerWrongKindAndStaleIdsCannotRetarget()
        {
            string go = Id(second);
            StringAssert.StartsWith("Error:", PropertyTools.SetProperty(go, Id(other), Property, "true"));
            StringAssert.StartsWith("Error:", PropertyTools.GetProperty(go, Id(first), Property));
            StringAssert.StartsWith("Error:", PropertyTools.SetProperty(Id(other), TypeName, Property, "true"));
            StringAssert.StartsWith("Error:", PropertyTools.SetProperty(go, "instanceId:invalid", Property, "true"));
            string stale = Id(b);
            Object.DestroyImmediate(b);
            StringAssert.StartsWith("Error:", PropertyTools.SetProperty(go, stale, Property, "true"));
            first.name = "instanceId:invalid";
            StringAssert.StartsWith("Error:", PropertyTools.SetProperty(first.name, TypeName, Property, "true"));
            Assert.IsFalse(other.isTrigger || a.isTrigger);
        }

        [Test]
        public void UniqueNamesAndPathsStillWork()
        {
            second.name += "-unique";
            string path = "/" + root.name + "/" + first.name;
            StringAssert.Contains("False", PropertyTools.GetProperty(first.name, TypeName, Property));
            StringAssert.Contains("False", PropertyTools.GetProperty(path, typeof(BoxCollider).FullName, Property));
            StringAssert.Contains(Id(other), InspectorTools.InspectGameObject(path));
        }
    }
}
