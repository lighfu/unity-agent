using System.Linq;
using nadena.dev.ndmf;
using nadena.dev.ndmf.platform;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
using VRC.SDK3.Avatars.Components;
using VRC.SDK3.Avatars.ScriptableObjects;

namespace AjisaiFlow.UnityAgent.Editor.Tests
{
    public abstract class MAMenuBakeTests
    {
        protected GameObject root;
        protected VRCAvatarDescriptor descriptor;
        private VRCExpressionsMenu menu;
        private VRCExpressionParameters parameters;

        [SetUp]
        public void SetUp()
        {
            const string robot = "Packages/com.vrchat.avatars/Samples/Dynamics/Robot Avatar/Tutorial_Robot_Avatar_Dynamics_Demo_v1.fbx";
            var prefab = AssetDatabase.LoadAssetAtPath<GameObject>(robot);
            if (!prefab) Assert.Ignore("Requires the VRChat SDK sample humanoid.");
            root = Object.Instantiate(prefab);
            root.name = "MenuTest_" + System.Guid.NewGuid().ToString("N");
            descriptor = root.AddComponent<VRCAvatarDescriptor>();
            descriptor.customExpressions = true;
            descriptor.expressionsMenu = menu = ScriptableObject.CreateInstance<VRCExpressionsMenu>();
            descriptor.expressionParameters = parameters = ScriptableObject.CreateInstance<VRCExpressionParameters>();
            parameters.parameters = System.Array.Empty<VRCExpressionParameters.Parameter>();
        }

        [TearDown]
        public void TearDown()
        {
            Object.DestroyImmediate(root);
            Object.DestroyImmediate(menu);
            Object.DestroyImmediate(parameters);
        }

        protected VRCExpressionsMenu.Control Bake()
        {
            using var scope = new OverrideTemporaryDirectoryScope(null);
            var context = AvatarProcessor.ProcessAvatar(root, PlatformRegistry.GetPrimaryPlatformForAvatar(root));
            Assert.IsTrue(context.Successful);
            Assert.AreEqual(1, descriptor.expressionsMenu.controls.Count, "Expected one root menu item");
            return descriptor.expressionsMenu.controls.Single();
        }
    }
}
