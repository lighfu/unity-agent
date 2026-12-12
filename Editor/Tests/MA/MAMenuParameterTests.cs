using AjisaiFlow.UnityAgent.Editor.Tools;
using NUnit.Framework;
using System.Linq;
using UnityEngine;
using nadena.dev.modular_avatar.core;

namespace AjisaiFlow.UnityAgent.Editor.Tests
{
    public sealed class MAMenuParameterTests : MAMenuBakeTests
    {
        [TestCase("")]
        [TestCase("Choice")]
        public void MenuParameterMatchesResponse(string paramName)
        {
            var item = new GameObject(root.name + "_Cap");
            item.transform.SetParent(root.transform, false);
            item.AddComponent<ModularAvatarMenuInstaller>();
            string expected = paramName == "" ? item.name : paramName;
            StringAssert.Contains($"param='{expected}'", ModularAvatarTools.AddMenuItem(item.name, paramName: paramName));
            Assert.AreEqual(expected, item.GetComponent<ModularAvatarMenuItem>().PortableControl.Parameter);
            Assert.AreEqual(expected, Bake().parameter.name);
            Assert.IsTrue(descriptor.expressionParameters.parameters.Any(p => p.name == expected));
        }
    }
}
