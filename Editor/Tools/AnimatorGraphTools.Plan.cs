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
        static void Require(bool ok, string error)
        {
            if (!ok) throw new ArgumentException(error);
        }

        static void Fields(JNode obj, params string[] allowed)
        {
            Require(obj.Type == JType.Object, "Expected a JSON object with unique keys.");
            foreach (var key in obj.Keys)
                Require(allowed.Contains(key), "Unsupported field: " + key);
        }

        static string Text(JNode obj, string key)
        {
            string value = obj[key].AsString;
            Require(!string.IsNullOrWhiteSpace(value) && !value.Any(char.IsControl), "Expected non-empty string: " + key);
            return value;
        }

        static IEnumerable<JNode> Items(JNode obj, string key, bool named = true)
        {
            if (!obj.Has(key)) yield break;
            Require(obj[key].Type == JType.Array, "Expected array: " + key);
            var names = new HashSet<string>();
            foreach (var item in obj[key].AsArray)
            {
                if (named) Require(names.Add(Text(item, "name")), "Duplicate name in " + key);
                yield return item;
            }
        }

        static float Number(JNode value)
        {
            Require(value.Type == JType.Number && float.IsFinite((float)value.AsNumber), "Expected finite number.");
            return (float)value.AsNumber;
        }

        static bool Flag(JNode value)
        {
            Require(value.Type == JType.Bool, "Expected boolean.");
            return value.AsBool;
        }

        static T Choice<T>(JNode obj, string key) where T : struct, Enum
        {
            var text = Text(obj, key);
            Require(Enum.GetNames(typeof(T)).Contains(text), "Invalid " + key + ": " + text);
            return (T)Enum.Parse(typeof(T), text);
        }

        // Resolve names and validate the entire request before running any Unity setters.
        // New objects are bound in parent-first order when the plan is executed.
        sealed class Plan
        {
            internal readonly JNode Changes = Arr();
            internal readonly List<Action> Steps = new();
            internal AnimatorController Controller;
            readonly Dictionary<string, AnimatorControllerParameter> parameters;
            readonly string path;

            void Change(string target, JNode before, JNode after, Action apply)
            {
                Changes.AsArray.Add(Obj(("target", Str(target)), ("before", before), ("after", after)));
                Steps.Add(apply);
            }

            internal Plan(string path, AnimatorController controller, JNode spec)
            {
                this.path = path;
                Controller = controller;
                Fields(spec, "parameters", "layers");
                Require(spec.Count > 0, "Specify parameters or layers.");
                parameters = controller ? controller.parameters.ToDictionary(p => p.name) : new();
                if (!controller) Change(path, NullNode, Str("Base Layer"), () =>
                {
                    Controller = AnimatorController.CreateAnimatorControllerAtPath(path);
                    Require(Controller, "Controller creation failed.");
                });
                foreach (var p in Items(spec, "parameters")) ParameterEdit(p);
                var layers = controller ? controller.layers : Array.Empty<AnimatorControllerLayer>();
                foreach (var layer in Items(spec, "layers"))
                {
                    string name = Text(layer, "name");
                    var current = layers.SingleOrDefault(l => l.name == name);
                    Require(current == null || (current.syncedLayerIndex < 0 && current.stateMachine),
                        "Cannot edit synced or missing machine: " + name);
                    AnimatorStateMachine root = current?.stateMachine;
                    if (current == null)
                    {
                        if (!controller && name == "Base Layer")
                            Steps.Add(() => root = Controller.layers[0].stateMachine);
                        else Change("layer/" + name, NullNode, Str(name), () =>
                        {
                            Controller.AddLayer(name);
                            root = Controller.layers.Single(l => l.name == name).stateMachine;
                        });
                    }
                    Machine(layer, name, () => root);
                }
            }

            void ParameterEdit(JNode item)
            {
                Fields(item, "name", "type", "default");
                var name = Text(item, "name");
                var type = Choice<Param>(item, "type");
                parameters.TryGetValue(name, out var old);
                Require(old == null || old.type == type, "Cannot change parameter type: " + name);
                if (old != null && !item.Has("default")) return;
                var p = new AnimatorControllerParameter { name = name, type = type };
                if (item.Has("default"))
                {
                    var value = item["default"];
                    switch (type)
                    {
                        case Param.Bool: p.defaultBool = Flag(value); break;
                        case Param.Int:
                            Require(value.Type == JType.Number && value.AsNumber == value.AsInt, "Expected Int32 default.");
                            p.defaultInt = value.AsInt;
                            break;
                        case Param.Float: p.defaultFloat = Number(value); break;
                        default: throw new ArgumentException("Trigger has no default.");
                    }
                }
                parameters[name] = p;
                if (old != null && Parameter(old).ToJson() == Parameter(p).ToJson()) return;
                Change("parameter/" + name, old == null ? NullNode : Parameter(old), Parameter(p), () =>
                {
                    if (old == null) Controller.AddParameter(p);
                    else Controller.parameters = Controller.parameters.Select(x => x.name == name ? p : x).ToArray();
                });
            }

            void Local(Object obj)
            {
                Require(obj && AssetDatabase.GetAssetPath(obj) == path, "Missing or external controller object.");
            }

            void Machine(JNode item, string key, Func<AnimatorStateMachine> resolve)
            {
                Fields(item, "name", "machines", "states", "defaultState", "transitions");
                var m = resolve();
                if (m) Local(m);
                var states = m ? m.states.ToDictionary(s => s.state.name, s => s.state) : new Dictionary<string, AnimatorState>();
                foreach (var child in Items(item, "machines"))
                {
                    var name = Text(child, "name");
                    var sub = m ? m.stateMachines.SingleOrDefault(x => x.stateMachine.name == name).stateMachine : null;
                    if (!sub)
                        Change(key + "/machine/" + name, NullNode, Str(name), () => sub = resolve().AddStateMachine(name));
                    Machine(child, key + "/" + name, () => sub);
                }
                foreach (var node in Items(item, "states"))
                {
                    Fields(node, "name", "motion", "speed", "writeDefaults");
                    var name = Text(node, "name");
                    var target = key + "/state/" + name;
                    if (!states.TryGetValue(name, out var state))
                    {
                        states.Add(name, null);
                        Change(target, NullNode, Str(name), () => states[name] = resolve().AddState(name));
                    }
                    else Local(state);
                    void Set(string field, JNode before, JNode after, Action<AnimatorState> apply)
                    {
                        Change(target + "/" + field, before, after, () =>
                        {
                            apply(states[name]);
                            EditorUtility.SetDirty(states[name]);
                        });
                    }
                    if (node.Has("speed"))
                    {
                        float speed = Number(node["speed"]);
                        if (!state || state.speed != speed)
                            Set("speed", state ? Num(state.speed) : NullNode, Num(speed), s => s.speed = speed);
                    }
                    if (node.Has("writeDefaults"))
                    {
                        bool flag = Flag(node["writeDefaults"]);
                        if (!state || state.writeDefaultValues != flag)
                            Set("writeDefaults", state ? Bool(state.writeDefaultValues) : NullNode, Bool(flag), s => s.writeDefaultValues = flag);
                    }
                    if (node.Has("motion"))
                    {
                        var asset = Text(node, "motion");
                        var clip = AssetDatabase.LoadAllAssetsAtPath(asset).OfType<AnimationClip>().SingleOrDefault();
                        Require(clip && !clip.legacy && !clip.empty, "Expected one non-empty non-legacy AnimationClip: " + asset);
                        Require(!state || !(state.motion is BlendTree), "Refusing to replace BlendTree: " + target);
                        if (!state || state.motion != clip)
                            Set("motion", state ? Reference(state.motion) : NullNode, Reference(clip), s => s.motion = clip);
                    }
                }
                bool inferDefault = (!m || (m.states.Length == 0 && !m.defaultState)) && states.Count > 0;
                if (item.Has("defaultState") || inferDefault)
                {
                    var name = item.Has("defaultState") ? Text(item, "defaultState") : states.Keys.First();
                    Require(states.ContainsKey(name), "Missing default state: " + name);
                    if (!m || !m.defaultState || m.defaultState != states[name])
                        Change(key + "/defaultState", m ? Reference(m.defaultState) : NullNode, Str(name),
                            () => resolve().defaultState = states[name]);
                }
                foreach (var edge in Items(item, "transitions")) Transition(edge, key, states);
            }

            AnimatorCondition Condition(JNode item)
            {
                Fields(item, "parameter", "mode", "threshold");
                var c = new AnimatorCondition
                {
                    parameter = Text(item, "parameter"),
                    mode = Choice<AnimatorConditionMode>(item, "mode")
                };
                Require(parameters.TryGetValue(c.parameter, out var p), "Unknown parameter: " + c.parameter);
                bool numeric = p.type == Param.Float || p.type == Param.Int;
                Require(item.Has("threshold") == numeric, "Threshold required only for numeric parameters.");
                if (numeric)
                {
                    c.threshold = Number(item["threshold"]);
                    Require(p.type != Param.Int || c.threshold == item["threshold"].AsNumber, "Inexact Int threshold.");
                }
                Require(Compatible(p.type, c), $"Invalid {c.mode} for {p.type} {c.parameter}");
                return c;
            }

            void Transition(JNode item, string key, Dictionary<string, AnimatorState> states)
            {
                Fields(item, "name", "from", "to", "conditions", "duration", "hasExitTime", "exitTime");
                string name = Text(item, "name"), from = Text(item, "from"), to = Text(item, "to");
                Require(states.ContainsKey(from) && states.ContainsKey(to), "Unknown transition endpoint: " + name);
                var t = states[from] ? states[from].transitions.SingleOrDefault(x => x.name == name) : null;
                if (t)
                {
                    Local(t);
                    Require(t.destinationState && t.destinationState == states[to], "Transition destination conflict: " + name);
                }
                var conditions = item.Has("conditions") ? Items(item, "conditions", false).Select(Condition).ToArray()
                    : t ? t.conditions : Array.Empty<AnimatorCondition>();
                float duration = item.Has("duration") ? Number(item["duration"]) : t ? t.duration : 0;
                bool exit = item.Has("hasExitTime") ? Flag(item["hasExitTime"]) : t && t.hasExitTime;
                float time = item.Has("exitTime") ? Number(item["exitTime"]) : t ? t.exitTime : 0.75f;
                Require(duration >= 0 && time >= 0 && (exit || conditions.Length != 0), "Invalid duration, exit time or unconditional transition: " + name);
                JNode Edge(AnimatorCondition[] cs, float d, bool e, float et) =>
                    Obj(("to", Str(to)), ("duration", Num(d)), ("hasExitTime", Bool(e)), ("exitTime", Num(et)), ("conditions", Conditions(cs)));
                var before = t ? Edge(t.conditions, t.duration, t.hasExitTime, t.exitTime) : NullNode;
                var after = Edge(conditions, duration, exit, time);
                if (before.ToJson() == after.ToJson()) return;
                Change(key + "/" + from + "/transition/" + name, before, after, () =>
                {
                    if (!t)
                    {
                        t = states[from].AddTransition(states[to]);
                        t.name = name;
                    }
                    t.duration = duration;
                    t.hasExitTime = exit;
                    t.exitTime = time;
                    if (item.Has("conditions")) t.conditions = conditions;
                    EditorUtility.SetDirty(t);
                });
            }
        }
    }
}
