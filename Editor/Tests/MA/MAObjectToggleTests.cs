using AjisaiFlow.UnityAgent.Editor.Tools;
using NUnit.Framework;
using System.Linq;
using UnityEngine;
using VRC.SDK3.Avatars.ScriptableObjects;

namespace AjisaiFlow.UnityAgent.Editor.Tests
{
    public sealed class MAObjectToggleTests : MAMenuBakeTests
    {
        [TestCase(false)]
        [TestCase(true)]
        public void ObjectToggleInstallsRootControl(bool defaultOn)
        {
            new GameObject("Cap").transform.SetParent(root.transform, false);
            StringAssert.Contains("Done!", ModularAvatarTools.SetupObjectToggleMA(root.name, "Cap", defaultOn: defaultOn));
            var toggle = Bake();
            Assert.AreEqual(VRCExpressionsMenu.Control.ControlType.Toggle, toggle.type);
            Assert.IsNotEmpty(toggle.parameter.name);
            Assert.AreEqual(1f, toggle.value);
            var parameter = descriptor.expressionParameters.parameters.Single(p => p.name == toggle.parameter.name);
            Assert.AreEqual(VRCExpressionParameters.ValueType.Bool, parameter.valueType);
            Assert.AreEqual(defaultOn ? 1f : 0f, parameter.defaultValue);
        }
    }
}
