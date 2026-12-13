#if VRC_AVATARS_SDK
using System;
using System.Collections;
using AjisaiFlow.UnityAgent.Editor.Tools;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
using UnityEngine.TestTools;

namespace AjisaiFlow.UnityAgent.Editor.Tests
{
    public class PhysBoneGrabToolsTests
    {
        [Test]
        public void SettlingRequiresSustainedReturnAfterLastExcursion()
        {
            var test = new PhysBoneGrabTools.Measurement(Vector3.right, 0.002f);
            test.Sample(0, Vector3.right * 0.04f);
            test.Sample(0.1, Vector3.zero);
            test.Sample(0.2, Vector3.left * 0.01f);
            test.Sample(0.3, Vector3.up * 0.003f);
            test.Sample(0.4, Vector3.zero);
            StringAssert.Contains("not observed", test.Report());
            test.Sample(0.55, Vector3.zero);
            StringAssert.Contains("displacement=0.04000", test.Report());
            StringAssert.Contains("pull)=0.05000", test.Report());
            StringAssert.Contains("settling=0.400 s", test.Report());
        }

        [Test]
        public void StillTipIsNotReportedAsSettled()
        {
            var test = new PhysBoneGrabTools.Measurement(Vector3.right, 0.002f);
            test.Sample(0, Vector3.zero);
            test.Sample(1, Vector3.zero);
            StringAssert.Contains("no measurable response", test.Report());
        }

        [Test]
        public void InvalidRequestsDoNotStartGrabs()
        {
            StringAssert.Contains("Play Mode", PhysBoneGrabTools.GrabVRCPhysBone("Fixture"));
            StringAssert.Contains("Error:", PhysBoneGrabTools.TestVRCPhysBone("Fixture", x: float.NaN));
            StringAssert.Contains("Error:", PhysBoneGrabTools.TestVRCPhysBone("Fixture", holdSeconds: -1));
            StringAssert.Contains("Error:", PhysBoneGrabTools.MoveVRCPhysBoneGrab(0, 0, 0));
            StringAssert.Contains("Error:", PhysBoneGrabTools.ReleaseVRCPhysBone());
        }

        [UnityTest]
        public IEnumerator LiveSdkGrabMoveReleaseAndTest()
        {
            yield return new EnterPlayMode();
            var root = new GameObject("UnityAgent_PhysBoneFixture");
            var tip = new GameObject("Tip").transform;
            tip.SetParent(root.transform, false);
            tip.localPosition = Vector3.up * 0.25f;
            root.AddComponent(Type.GetType("VRC.SDK3.Dynamics.PhysBone.Components.VRCPhysBone, VRC.SDK3.Dynamics.PhysBone", true));
            for (int i = 0; i < 10; i++) yield return null;
            string grab = PhysBoneGrabTools.GrabVRCPhysBone(root.name);
            StringAssert.StartsWith("Grabbed", grab);
            StringAssert.StartsWith("Error:", PhysBoneGrabTools.GrabVRCPhysBone(root.name));
            StringAssert.StartsWith("World target", PhysBoneGrabTools.MoveVRCPhysBoneGrab(0.08f, 0, 0));
            for (int i = 0; i < 20; i++) yield return null;
            Assert.Greater(tip.position.x, 0.001f);
            StringAssert.StartsWith("Released", PhysBoneGrabTools.ReleaseVRCPhysBone());
            StringAssert.StartsWith("Grabbed", PhysBoneGrabTools.TestVRCPhysBone(root.name));
            StringAssert.StartsWith("Cancelled", PhysBoneGrabTools.TestVRCPhysBone(action: "cancel"));
            StringAssert.StartsWith("Grabbed", PhysBoneGrabTools.TestVRCPhysBone(root.name, x: -0.06f));
            double deadline = EditorApplication.timeSinceStartup + 15;
            string status;
            do
            {
                yield return null;
                status = PhysBoneGrabTools.TestVRCPhysBone(action: "status");
            } while ((status.StartsWith("Grabbed") || status.StartsWith("Released")) &&
                     EditorApplication.timeSinceStartup < deadline);
            StringAssert.StartsWith("Complete", status);
            StringAssert.DoesNotContain("no measurable response", status);
            StringAssert.StartsWith("Grabbed", PhysBoneGrabTools.GrabVRCPhysBone(root.name));
            StringAssert.StartsWith("Released", PhysBoneGrabTools.ReleaseVRCPhysBone());
        }

        [UnityTearDown]
        public IEnumerator LeavePlayMode()
        {
            if (EditorApplication.isPlaying) yield return new ExitPlayMode();
        }
    }
}
#endif
