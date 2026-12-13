#if VRC_AVATARS_SDK
using System;
using System.Linq;
using AjisaiFlow.UnityAgent.SDK;
using UnityEditor;
using UnityEngine;
using VRC.Dynamics;
using VRC.SDK3.Dynamics.PhysBone.Components;

namespace AjisaiFlow.UnityAgent.Editor.Tools
{
    public static class PhysBoneGrabTools
    {
        private sealed class Session
        {
            public PhysBoneManager Manager;
            public VRCPhysBone Component;
            // ReleaseGrab clears Grab.chainId before return motion can be sampled.
            public ChainId ChainId;
            public PhysBoneManager.Grab Grab;
            public Transform Tip;
            public Vector3 LocalTip, Origin;
            public Vector3 Position => Tip.TransformPoint(LocalTip);
            public bool Holding = true;
            public Measurement Test;
            public float Hold, Observe;
            public double Start, Released;
            public int Frame;

            public bool OwnsGrab => Manager && Manager == PhysBoneManager.Inst &&
                Manager.GetGrabs().Contains(Grab);

            public void Release()
            {
                if (Holding && OwnsGrab) Manager.ReleaseGrab(Grab, false, Grab.playerId);
                Holding = false;
            }
        }

        private static Session current;
        private static string result = "No test has run.";

        [AgentTool(@"Grab a live VRCPhysBone in Unity Play Mode using the SDK. goName is the component object's unique name or full hierarchy path. componentIndex is zero-based. boneIndex is the SDK segment index (-1 selects the deepest simulated segment). One grab or test at a time. Finish with ReleaseVRCPhysBone.")]
        public static string GrabVRCPhysBone(string goName, int boneIndex = -1, int componentIndex = 0)
        {
            if (!EditorApplication.isPlaying || EditorApplication.isPaused || Time.timeScale <= 0)
                return "Error: Start Unity Play Mode and resume simulation first.";
            if (current != null) return "Error: Release the existing grab or finish/cancel the active test first.";
            if (string.IsNullOrWhiteSpace(goName) || componentIndex < 0 || boneIndex < -1)
                return "Error: Provide goName, componentIndex >= 0 and boneIndex >= -1.";
            var manager = PhysBoneManager.Inst;
            if (!manager || !manager.isActiveAndEnabled) return "Error: No active SDK PhysBoneManager. Wait for avatar initialization.";
            string name = goName.TrimStart('/');
            var objects = UnityEngine.Object.FindObjectsOfType<VRCPhysBone>()
                .Select(p => p.gameObject).Distinct()
                .Where(o => o.name == name || Path(o.transform) == name).Take(2).ToArray();
            if (objects.Length == 0) return "Error: No active VRCPhysBone object found for " + goName;
            if (objects.Length > 1) return "Error: Ambiguous name. Specify a unique full hierarchy path.";
            var pb = objects[0].GetComponents<VRCPhysBone>().ElementAtOrDefault(componentIndex);
            if (!pb || !pb.isActiveAndEnabled || manager.FindPhysBone(pb.chainId) != pb)
                return "Error: Component missing, disabled or not initialized. Check componentIndex and wait for simulation.";
            if (pb.IsGrabbed || pb.IsPosed || manager.FindPose(pb.chainId) != null)
                return "Error: This chain is already grabbed or posed.";

            var chain = manager.GetChain(manager.FindChainIndex(pb.chainId));
            int selected = -1, depth = -1;
            if (chain.boneCount != pb.bones.Count) return "Error: Chain is rebuilding. Retry next frame.";
            for (int i = 0; i < chain.boneCount; i++)
            {
                if (boneIndex != -1 && boneIndex != i) continue;
                var bone = manager.GetBone(chain.boneOffset + i);
                if (!bone.isSimulated || bone.boneChainIndex <= depth) continue;
                depth = bone.boneChainIndex;
                selected = i;
            }
            if (selected < 0) return $"Error: No simulated segment at boneIndex={boneIndex} (chain size {chain.boneCount}). Check Endpoint Position.";
            // The SDK targets the end of the segment, including virtual endpoints.
            var segment = pb.bones[selected];
            int child = manager.GetBone(chain.boneOffset + selected).childIndex;
            var s = new Session
            {
                Manager = manager, Component = pb, ChainId = pb.chainId,
                Tip = child >= 0 ? pb.bones[child].transform : segment.transform,
                LocalTip = child >= 0 ? Vector3.zero : segment.isEndBone ? pb.endpointPosition : segment.averageChildPos,
                Frame = Time.frameCount
            };
            s.Origin = s.Position;
            if (!Finite(s.Origin)) return "Error: Invalid simulation position.";
            s.Grab = new PhysBoneManager.Grab { chainId = pb.chainId, bone = selected, GlobalPosition = s.Origin };
            if (!manager.AddGrab(pb.GetPlayerId(), s.Grab))
                return "Error: SDK refused the grab. Check Allow Grabbing, interaction filters and other grabs.";
            current = s;
            EditorApplication.update += Tick;
            EditorApplication.playModeStateChanged += OnPlayMode;
            AssemblyReloadEvents.beforeAssemblyReload += Stop;
            return $"Grabbed {Path(segment.transform)} boneIndex={selected} worldTip={s.Origin:F5} m.";
        }

        private static string Path(Transform t) => t.parent ? Path(t.parent) + "/" + t.name : t.name;
        private static bool Finite(Vector3 v) => !float.IsNaN(v.sqrMagnitude) && !float.IsInfinity(v.sqrMagnitude);

        [AgentTool("Move the active manual PhysBone grab. x,y,z are world-axis offsets in meters from the initial tip (not cumulative), or absolute world coordinates if absolute=true. The SDK applies the target on subsequent frames.")]
        public static string MoveVRCPhysBoneGrab(float x, float y, float z, bool absolute = false)
        {
            var s = current;
            if (s == null || s.Test != null) return "Error: Start a manual GrabVRCPhysBone first.";
            if (!s.OwnsGrab || !s.Tip || !s.Component || s.Component.grab != s.Grab)
            {
                Stop();
                return "Error: Grab lost.";
            }
            var target = new Vector3(x, y, z) + (absolute ? Vector3.zero : s.Origin);
            if (!Finite(target)) return "Error: Invalid target.";
            s.Grab.GlobalPosition = target;
            return $"World target={target:F5} m, current tip={s.Position:F5} m.";
        }

        [AgentTool("Release the current manual SDK PhysBone grab without posing. For automatic tests use TestVRCPhysBone(action=cancel).")]
        public static string ReleaseVRCPhysBone()
        {
            var s = current;
            if (s == null || s.Test != null) return "Error: No manual PhysBone grab.";
            string message = s.OwnsGrab && s.Tip
                ? FormattableString.Invariant($"Released. Displacement={Vector3.Distance(s.Position, s.Origin):F5} m.")
                : "Error: Grab lost.";
            Stop();
            return message;
        }

        [AgentTool(@"Run a nonblocking SDK PhysBone test in Play Mode. action=start requires goName (see GrabVRCPhysBone). Pull by world offset x/y/z in meters, hold then release. Keep avatar still. Call again with action=status for displacement, peak-to-peak swing along pull and settling time, or action=cancel. Times are simulation seconds.")]
        public static string TestVRCPhysBone(string goName = "", string action = "start", int boneIndex = -1,
            int componentIndex = 0, float x = 0.05f, float y = 0, float z = 0, float holdSeconds = 0.5f,
            float observeSeconds = 2, float tolerance = 0.002f)
        {
            if (action == "status") return result;
            if (action == "cancel")
            {
                if (current?.Test == null) return "Error: No active test.";
                Stop();
                return result = "Cancelled.";
            }
            if (action != "start") return "Error: Use start, status or cancel.";
            var offset = new Vector3(x, y, z);
            if (!Finite(offset) || !(offset.magnitude > 0.00001f && tolerance > 0 && tolerance < offset.magnitude &&
                holdSeconds > 0 && holdSeconds <= 30 && observeSeconds >= 0.2f && observeSeconds <= 60))
                return "Error: Require nonzero offset, 0 < tolerance < offset length, holdSeconds in (0,30], observeSeconds in [0.2,60].";
            string message = GrabVRCPhysBone(goName, boneIndex, componentIndex);
            if (message.StartsWith("Error:", StringComparison.Ordinal)) return message;
            var s = current;
            s.Test = new Measurement(offset.normalized, tolerance);
            s.Hold = holdSeconds;
            s.Observe = observeSeconds;
            s.Start = Time.timeAsDouble;
            s.Grab.GlobalPosition = s.Origin + offset;
            return result = message + " Testing. Poll TestVRCPhysBone(action=status).";
        }

        private static void OnPlayMode(PlayModeStateChange state)
        {
            if (state == PlayModeStateChange.ExitingPlayMode) Stop();
        }

        private static void Stop()
        {
            EditorApplication.update -= Tick;
            EditorApplication.playModeStateChanged -= OnPlayMode;
            AssemblyReloadEvents.beforeAssemblyReload -= Stop;
            var s = current;
            current = null;
            if (s?.Test != null) result = "Interrupted.";
            s?.Release();
        }

        private static void Tick()
        {
            try
            {
                var s = current;
                if (s == null) return;
                if (!EditorApplication.isPlaying || !s.Tip || !s.Component || !s.Component.isActiveAndEnabled ||
                    !s.Manager || s.Manager != PhysBoneManager.Inst || s.Manager.FindPhysBone(s.ChainId) != s.Component ||
                    (s.Holding ? s.Component.grab != s.Grab : s.Component.IsGrabbed || s.Component.IsPosed))
                {
                    Stop();
                    return;
                }
                if (s.Test == null || s.Frame == Time.frameCount || EditorApplication.isPaused) return;
                s.Frame = Time.frameCount;
                double now = Time.timeAsDouble;
                Vector3 delta = s.Position - s.Origin;
                if (!Finite(delta)) throw new InvalidOperationException("Invalid simulation position.");
                if (s.Holding)
                {
                    if (now - s.Start < s.Hold) return;
                    s.Release();
                    s.Released = now;
                    result = "Released. Measuring return. Poll TestVRCPhysBone(action=status).";
                }
                s.Test.Sample(now - s.Released, delta);
                if (now - s.Released < s.Observe) return;
                Stop();
                result = s.Test.Report();
            }
            catch (Exception ex)
            {
                Stop();
                result = "Error: " + ex.Message;
                Debug.LogException(ex);
            }
        }

        internal sealed class Measurement
        {
            private readonly Vector3 axis;
            private readonly float tolerance;
            private float displacement, peak, min, max;
            private double insideSince = -1, elapsed;
            private int samples;

            internal Measurement(Vector3 axis, float tolerance)
            {
                this.axis = axis;
                this.tolerance = tolerance;
            }

            internal void Sample(double seconds, Vector3 delta)
            {
                elapsed = seconds;
                float distance = delta.magnitude;
                float projected = Vector3.Dot(delta, axis);
                if (samples++ == 0)
                {
                    displacement = distance;
                    min = max = projected;
                }
                peak = Mathf.Max(peak, distance);
                min = Mathf.Min(min, projected);
                max = Mathf.Max(max, projected);
                if (distance > tolerance) insideSince = -1;
                else if (insideSince < 0) insideSince = seconds;
            }

            internal string Report()
            {
                string settled = peak <= tolerance ? "no measurable response" :
                    insideSince >= 0 && elapsed - insideSince >= 0.1
                    ? FormattableString.Invariant($"{insideSince:F3} s") : "not observed";
                return FormattableString.Invariant($"Complete. Release displacement={displacement:F5} m, peak distance={peak:F5} m, swing (peak-to-peak along pull)={max-min:F5} m, settling={settled} (within {tolerance:F5} m through end for >=0.1 s), observed={elapsed:F3} s, samples={samples}.");
            }
        }
    }
}
#endif
