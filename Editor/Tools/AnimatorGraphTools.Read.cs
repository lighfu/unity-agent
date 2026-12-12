using System;
using System.Collections.Generic;
using System.Linq;
using AjisaiFlow.UnityAgent.Editor.MCP;
using AjisaiFlow.UnityAgent.SDK;
using UnityEditor;
using UnityEditor.Animations;
using UnityEngine;
using static AjisaiFlow.UnityAgent.Editor.MCP.JNode;
using Param = UnityEngine.AnimatorControllerParameterType;
using Object = UnityEngine.Object;

namespace AjisaiFlow.UnityAgent.Editor.Tools
{
    public static partial class AnimatorGraphTools
    {
        [AgentTool("Read a native .controller as JSON including nested machines, states, motions, parameters, transitions and diagnostics. Inspection output is not a patch.", Risk = ToolRisk.Safe)]
        public static string ReadAnimatorGraph(string controllerPath) => Inspect(controllerPath, true);

        [AgentTool("Check a native .controller for invalid references, parameter types, transition conditions and motion issues. Returns valid and issues.", Risk = ToolRisk.Safe)]
        public static string ValidateAnimatorGraph(string controllerPath) => Inspect(controllerPath, false);

        static string Inspect(string path, bool full)
        {
            try
            {
                var controller = AssetDatabase.LoadAssetAtPath<AnimatorController>(path);
                Require(controller, "AnimatorController not found.");
                var reader = new Reader(controller);
                var layers = Arr(controller.layers.Select(reader.Layer).ToArray());
                reader.CheckDestinations();
                var result = Obj(("valid", Bool(reader.Issues.Count == 0)), ("issues", reader.Issues));
                if (full)
                {
                    result.AsObject.Add("parameters", Arr(controller.parameters.Select(Parameter).ToArray()));
                    result.AsObject.Add("layers", layers);
                }
                return result.ToJson();
            }
            catch (Exception ex) { return "Error: " + ex.Message; }
        }

        static JNode Parameter(AnimatorControllerParameter p) =>
            Obj(("name", Str(p.name)), ("type", Str(p.type.ToString())), ("default", p.type switch
            {
                Param.Bool => Bool(p.defaultBool),
                Param.Float => Num(p.defaultFloat),
                Param.Int => Num(p.defaultInt),
                _ => NullNode
            }));

        static JNode Conditions(AnimatorCondition[] conditions) => Arr(conditions.Select(c =>
            Obj(("parameter", Str(c.parameter)), ("mode", Str(c.mode.ToString())),
                ("threshold", Num(c.threshold)))).ToArray());

        static bool Compatible(Param type, AnimatorCondition c)
        {
            var mode = c.mode;
            bool compare = mode == AnimatorConditionMode.Greater || mode == AnimatorConditionMode.Less;
            return float.IsFinite(c.threshold) && type switch
            {
                Param.Trigger => mode == AnimatorConditionMode.If,
                Param.Bool => mode == AnimatorConditionMode.If || mode == AnimatorConditionMode.IfNot,
                Param.Float => compare,
                Param.Int => (compare || mode == AnimatorConditionMode.Equals || mode == AnimatorConditionMode.NotEqual)
                    && Math.Truncate(c.threshold) == c.threshold && (double)c.threshold <= int.MaxValue && c.threshold >= int.MinValue,
                _ => false
            };
        }

        static JNode Reference(Object value)
        {
            if (!value) return NullNode;
            AssetDatabase.TryGetGUIDAndLocalFileIdentifier(value, out string guid, out long id);
            return Obj(("name", Str(value.name)), ("kind", Str(value.GetType().Name)),
                ("path", Str(AssetDatabase.GetAssetPath(value))), ("guid", Str(guid)), ("fileId", Str(id.ToString())));
        }

        sealed class Reader
        {
            internal readonly JNode Issues = Arr();
            readonly Dictionary<string, Param> types = new();
            readonly HashSet<AnimatorStateMachine> visited = new();
            readonly HashSet<Motion> stack = new();
            readonly int layerCount;
            readonly List<(string source, Object destination)> destinations = new();
            readonly HashSet<Object> nodes = new();

            internal void CheckDestinations()
            {
                foreach (var edge in destinations)
                    if (!nodes.Contains(edge.destination)) Issue(edge.source + ": destination outside controller hierarchy");
            }

            void Issue(string message) => Issues.AsArray.Add(Str(message));

            internal Reader(AnimatorController controller)
            {
                layerCount = controller.layers.Length;
                foreach (var p in controller.parameters)
                    if (string.IsNullOrWhiteSpace(p.name) || !types.TryAdd(p.name, p.type) ||
                        !Enum.IsDefined(typeof(Param), p.type) || (p.type == Param.Float && !float.IsFinite(p.defaultFloat)))
                        Issue("Invalid or duplicate parameter: " + p.name);
                foreach (var group in controller.layers.GroupBy(l => l.name))
                    if (group.Count() > 1) Issue("Duplicate layer: " + group.Key);
            }

            void Check(string name, Param expected, string path)
            {
                if (!types.TryGetValue(name ?? "", out var type) || type != expected)
                    Issue($"{path}: expected {expected} parameter '{name}'");
            }

            internal JNode Layer(AnimatorControllerLayer layer, int index)
            {
                if (layer.syncedLayerIndex < -1 || layer.syncedLayerIndex >= layerCount || layer.syncedLayerIndex == index)
                    Issue(layer.name + ": invalid synced layer");
                return Obj(("name", Str(layer.name)), ("weight", Num(layer.defaultWeight)),
                    ("mask", Reference(layer.avatarMask)), ("syncedLayerIndex", Num(layer.syncedLayerIndex)),
                    ("blending", Str(layer.blendingMode.ToString())),
                    ("machine", layer.syncedLayerIndex >= 0 && !layer.stateMachine ? NullNode : Machine(layer.stateMachine, layer.name)));
            }

            JNode Machine(AnimatorStateMachine m, string path, int depth = 0)
            {
                if (!m || !visited.Add(m) || depth >= 64)
                {
                    Issue(path + ": missing, shared or cyclic machine");
                    return Reference(m);
                }
                nodes.Add(m);
                foreach (var group in m.stateMachines.Where(s => s.stateMachine).GroupBy(s => s.stateMachine.name))
                    if (group.Count() > 1) Issue(path + ": duplicate machine " + group.Key);
                if (m.states.Length != 0 && (!m.defaultState || !m.states.Any(s => s.state == m.defaultState)))
                    Issue(path + ": invalid default state");
                foreach (var group in m.states.Where(s => s.state).GroupBy(s => s.state.name))
                    if (group.Count() > 1) Issue(path + ": duplicate state " + group.Key);
                var children = Arr();
                foreach (var child in m.stateMachines)
                {
                    var sub = child.stateMachine;
                    var key = path + "/" + (sub ? sub.name : "?");
                    children.AsArray.Add(Obj(("machine", Machine(sub, key, depth + 1)),
                        ("transitions", sub ? Edges(m.GetStateMachineTransitions(sub), key) : Arr())));
                }
                return Obj(("ref", Reference(m)), ("defaultState", Reference(m.defaultState)),
                    ("behaviours", Arr(m.behaviours.Select(Reference).ToArray())),
                    ("states", Arr(m.states.Select(s => State(s.state, path)).ToArray())),
                    ("machines", children), ("anyState", Edges(m.anyStateTransitions, path + "/Any")),
                    ("entry", Edges(m.entryTransitions, path + "/Entry")));
            }

            JNode State(AnimatorState s, string path)
            {
                if (!s) { Issue(path + ": missing state"); return NullNode; }
                nodes.Add(s);
                path += "/" + s.name;
                if (!float.IsFinite(s.speed)) Issue(path + ": invalid state speed");
                if (s.speedParameterActive) Check(s.speedParameter, Param.Float, path);
                if (s.timeParameterActive) Check(s.timeParameter, Param.Float, path);
                if (s.cycleOffsetParameterActive) Check(s.cycleOffsetParameter, Param.Float, path);
                if (s.mirrorParameterActive) Check(s.mirrorParameter, Param.Bool, path);
                if (!s.motion && new SerializedObject(s).FindProperty("m_Motion")?.objectReferenceInstanceIDValue is int id && id != 0)
                    Issue(path + ": missing motion reference");
                return Obj(("ref", Reference(s)), ("name", Str(s.name)), ("speed", Num(s.speed)),
                    ("writeDefaults", Bool(s.writeDefaultValues)), ("tag", Str(s.tag)),
                    ("behaviours", Arr(s.behaviours.Select(Reference).ToArray())),
                    ("motion", MotionInfo(s.motion, path)), ("transitions", Edges(s.transitions, path)));
            }

            JNode MotionInfo(Motion motion, string path)
            {
                var result = Reference(motion);
                if (motion is AnimationClip clip)
                {
                    result.AsObject.Add("length", Num(clip.length));
                    if (clip.legacy || clip.empty) Issue(path + ": legacy or empty clip " + clip.name);
                }
                if (!(motion is BlendTree tree)) return result;
                if (stack.Count >= 64 || !stack.Add(tree)) { Issue(path + ": cyclic or deep blend tree"); return result; }
                var children = Arr();
                if (tree.blendType != BlendTreeType.Direct)
                {
                    Check(tree.blendParameter, Param.Float, path);
                    if (tree.blendType != BlendTreeType.Simple1D) Check(tree.blendParameterY, Param.Float, path);
                }
                foreach (var child in tree.children)
                {
                    if (!child.motion) Issue(path + ": empty blend child");
                    if (tree.blendType == BlendTreeType.Direct) Check(child.directBlendParameter, Param.Float, path);
                    children.AsArray.Add(Obj(("threshold", Num(child.threshold)), ("directParameter", Str(child.directBlendParameter)),
                        ("motion", MotionInfo(child.motion, path))));
                }
                stack.Remove(tree);
                result.AsObject.Add("blendType", Str(tree.blendType.ToString()));
                result.AsObject.Add("parameter", Str(tree.blendParameter));
                result.AsObject.Add("parameterY", Str(tree.blendParameterY));
                result.AsObject.Add("children", children);
                return result;
            }

            JNode Edges(IEnumerable<AnimatorTransitionBase> edges, string path)
            {
                var result = Arr();
                foreach (var t in edges)
                {
                    if (!t) { Issue(path + ": missing transition"); continue; }
                    if (!t.isExit && !t.destinationState && !t.destinationStateMachine)
                        Issue(path + ": missing transition destination");
                    if (t.destinationState) destinations.Add((path, t.destinationState));
                    if (t.destinationStateMachine) destinations.Add((path, t.destinationStateMachine));
                    foreach (var c in t.conditions)
                        if (!types.TryGetValue(c.parameter, out var type) || !Compatible(type, c))
                            Issue($"{path}: invalid {c.mode} condition on '{c.parameter}'");
                    var edge = Obj(("ref", Reference(t)), ("exit", Bool(t.isExit)),
                        ("destination", Reference(t.destinationState ? (Object)t.destinationState : t.destinationStateMachine)),
                        ("conditions", Conditions(t.conditions)));
                    if (t is AnimatorStateTransition st)
                    {
                        if (!float.IsFinite(st.duration) || st.duration < 0 || !float.IsFinite(st.exitTime))
                            Issue(path + ": invalid transition timing");
                        if (!st.hasExitTime && st.conditions.Length == 0) Issue(path + ": no exit time or condition");
                        edge.AsObject.Add("hasExitTime", Bool(st.hasExitTime));
                        edge.AsObject.Add("exitTime", Num(st.exitTime));
                        edge.AsObject.Add("duration", Num(st.duration));
                    }
                    result.AsArray.Add(edge);
                }
                return result;
            }
        }
    }
}
