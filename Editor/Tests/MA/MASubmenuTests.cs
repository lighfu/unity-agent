using AjisaiFlow.UnityAgent.Editor.Tools;
using NUnit.Framework;
using System.Linq;

namespace AjisaiFlow.UnityAgent.Editor.Tests
{
    public sealed class MASubmenuTests : MAMenuBakeTests
    {
        [TestCase(false)]
        [TestCase(true)]
        public void SubmenuIncludesChildren(bool nested)
        {
            string parent = root.name + "_Sub";
            StringAssert.StartsWith("Success:", ModularAvatarTools.CreateMAMenu(root.name, parent));
            if (nested)
            {
                StringAssert.StartsWith("Success:", ModularAvatarTools.AddMAMenuItemUnder(parent, parent + "_Inner", "SubMenu"));
                parent += "_Inner";
            }
            StringAssert.StartsWith("Success:", ModularAvatarTools.AddMAMenuItemUnder(parent, "Entry", paramName: "Choice"));
            var sub = Bake();
            if (nested)
            {
                Assert.IsNotNull(sub.subMenu);
                sub = sub.subMenu.controls.Single();
            }
            Assert.IsNotNull(sub.subMenu);
            var entry = sub.subMenu.controls.Single();
            Assert.AreEqual("Entry", entry.name);
            Assert.AreEqual("Choice", entry.parameter.name);
            Assert.IsTrue(descriptor.expressionParameters.parameters.Any(p => p.name == "Choice"));
        }
    }
}
