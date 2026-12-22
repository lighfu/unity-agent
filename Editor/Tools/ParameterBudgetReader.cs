using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using UnityEditor;
using UnityEngine;

using Entry = AjisaiFlow.UnityAgent.Editor.Tools.ParameterBudget.Entry;

namespace AjisaiFlow.UnityAgent.Editor.Tools
{
    /// <summary>
    /// Unity 側の読み取り (#41)。VRChat SDK と NDMF にはコンパイル時の参照を持たず、
    /// SerializedObject とリフレクションだけで読むので、#if は要らない。
    /// </summary>
    internal static class ParameterBudgetReader
    {
        /// <summary>Prefix of the temporary avatar copy that source='baked' bakes; also names NDMF's output folder.</summary>
        internal const string BakeTempPrefix = "__UnityAgentParamBudget_";
        private const string GeneratedAssetsRoot = "Assets/ZZZ_GeneratedAssets";

        private static readonly string[] VrcFuryComponentTypeNames =
        {
            "VF.Component.VRCFuryComponent",
            "VF.Model.VRCFuryComponent",
            "VF.Model.VRCFury",
        };

        // ── One parameter ────────────────────────────────────────────────

        /// <summary>
        /// Raw Bit Width of one VRCExpressionParameters.Parameter (SDK 3.10.6+ field "bitWidth");
        /// null when the installed SDK has no Bit Width.
        /// </summary>
        internal static int? BitWidth(SerializedProperty param)
        {
            var w = param?.FindPropertyRelative("bitWidth");
            return w != null ? w.intValue : (int?)null;
        }

        /// <summary>Bits one parameter costs when synced (the single helper all budget tools use).</summary>
        internal static int BitCost(SerializedProperty param)
        {
            int valueType = param?.FindPropertyRelative("valueType")?.intValue ?? -1;
            return ParameterBudget.BitCost(valueType, BitWidth(param));
        }

        // ── Expression Parameters asset ──────────────────────────────────

        internal static UnityEngine.Object GetExpressionParametersAsset(Component descriptor)
        {
            if (descriptor == null) return null;
            return new SerializedObject(descriptor).FindProperty("expressionParameters")?.objectReferenceValue;
        }

        /// <summary>
        /// Every named parameter of a VRCExpressionParameters asset, synced or not. Returns null when
        /// the "parameters" array cannot be read.
        /// </summary>
        internal static List<Entry> ReadExpressionParameters(UnityEngine.Object exprParams, string origin, out int localCount)
        {
            localCount = 0;
            if (exprParams == null) return null;

            var so = new SerializedObject(exprParams);
            var parameters = so.FindProperty("parameters");
            if (parameters == null || !parameters.isArray) return null;

            var list = new List<Entry>();
            for (int i = 0; i < parameters.arraySize; i++)
            {
                var param = parameters.GetArrayElementAtIndex(i);
                var name = param.FindPropertyRelative("name")?.stringValue;
                if (string.IsNullOrEmpty(name)) continue;

                int valueType = param.FindPropertyRelative("valueType")?.intValue ?? -1;
                var syncedProp = param.FindPropertyRelative("networkSynced");
                var savedProp = param.FindPropertyRelative("saved");
                bool synced = syncedProp != null && syncedProp.boolValue;
                if (!synced) localCount++;

                list.Add(ParameterBudget.Make(name, valueType, BitWidth(param), synced,
                    savedProp != null && savedProp.boolValue, origin));
            }
            return list;
        }

        // ── NDMF ParameterInfo (no bake) ─────────────────────────────────

        /// <summary>
        /// Synced parameters NDMF reports beyond the avatar's own Expression Parameters asset
        /// (Modular Avatar and other NDMF parameter providers). The asset's own entries are skipped:
        /// they are read from the asset itself. Untyped synced parameters (type decided at build)
        /// cannot be counted and go to <paramref name="notCounted"/>.
        /// <paramref name="buildView"/> holds the asset's own entries as NDMF reports them: NDMF merges a
        /// same-name parameter from Modular Avatar etc. into them (WantSynced ORed, type resolved), so
        /// they can differ from the asset. Pass it to ParameterBudget.ApplyBuildView.
        /// </summary>
        internal static bool TryReadNdmfAdditions(GameObject root, out List<Entry> additions, out List<Entry> buildView,
            out List<string> notCounted, out string error)
        {
            additions = new List<Entry>();
            buildView = new List<Entry>();
            notCounted = new List<string>();

            if (!NDMFTools.TryGetProvidedParameters(root, out var provided, out error))
                return false;

            foreach (var p in provided)
            {
                if (p.IsAnimatorOnly || p.Namespace == "PhysBonesPrefix") continue;

                if (p.SourceIsAvatarDescriptor)
                {
                    buildView.Add(BuildViewEntry(p));
                    continue;
                }
                if (!p.WantSynced) continue;

                int valueType = ParameterBudget.ValueTypeFromName(p.TypeName);
                if (valueType < 0)
                {
                    notCounted.Add(p.TypeName == null ? p.Name : $"{p.Name} ({p.TypeName})");
                    continue;
                }

                var e = ParameterBudget.Make(p.Name, valueType, p.NumericBitWidth, true, null, DescribeOrigin(p));
                if (p.BitUsage > 0) e.Bits = p.BitUsage;
                additions.Add(e);
            }
            return true;
        }

        /// <summary>A descriptor-sourced NDMF parameter as an Entry; Type null when NDMF left the type undecided.</summary>
        private static Entry BuildViewEntry(NDMFTools.NdmfProvidedParameter p)
        {
            int valueType = ParameterBudget.ValueTypeFromName(p.TypeName);
            Entry e = valueType >= 0
                ? ParameterBudget.Make(p.Name, valueType, p.NumericBitWidth, p.WantSynced, null, "NDMF")
                : new Entry { Name = p.Name, Type = null, Width = null, Bits = ParameterBudget.DefaultBitWidth, Synced = p.WantSynced, Origin = "NDMF" };
            if (p.BitUsage > 0) e.Bits = p.BitUsage;
            return e;
        }

        private static string DescribeOrigin(NDMFTools.NdmfProvidedParameter p)
        {
            string origin = p.Source != null ? $"{p.SourceTypeName} on {p.SourcePath}" : "NDMF";
            if (!string.IsNullOrEmpty(p.PluginName)) origin += $", plugin={p.PluginName}";
            return origin;
        }

        // ── NDMF manual bake on a temporary copy ─────────────────────────

        /// <summary>
        /// Bakes a temporary copy of <paramref name="root"/> with NDMF's ManualProcessAvatar, reads
        /// the baked Expression Parameters, then deletes the copies and the assets the bake wrote.
        /// The original avatar is never passed to NDMF. <paramref name="baked"/> holds every named
        /// baked parameter (synced or not), origin "baked".
        /// </summary>
        internal static bool TryBakeAndRead(GameObject root, out List<Entry> baked, out int localCount,
            out List<string> info, out string error)
        {
            baked = null;
            localCount = 0;
            info = new List<string>();
            error = null;

            // In Play Mode, Instantiate runs Awake on the copy and NDMF/MA's apply-on-play hook
            // processes it in place; ManualProcessAvatar would then bake an already-processed copy.
            if (EditorApplication.isPlayingOrWillChangePlaymode)
            {
                error = "Error: source='baked' cannot run in Play Mode. Exit Play Mode or use source='ndmf'.";
                return false;
            }

            var processorType = FindAnyType("nadena.dev.ndmf.AvatarProcessor");
            // Match by name + first-parameter type (never by name alone), as BuildPipelineTools does.
            var manualMethod = processorType?
                .GetMethods(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)
                .FirstOrDefault(m => m.Name == "ManualProcessAvatar"
                    && m.GetParameters().Length >= 1
                    && m.GetParameters()[0].ParameterType == typeof(GameObject));
            if (manualMethod == null)
            {
                error = "Error: source='baked' needs NDMF AvatarProcessor.ManualProcessAvatar (NDMF not installed or API changed). Use source='ndmf'.";
                return false;
            }

            var descriptorType = VRChatTools.FindVrcType(VRChatTools.VrcDescriptorTypeName);
            if (descriptorType == null)
            {
                error = "Error: VRChat SDK not found (VRCAvatarDescriptor type missing).";
                return false;
            }

            bool rootFolderExisted = AssetDatabase.IsValidFolder(GeneratedAssetsRoot);
            var foldersBefore = new HashSet<string>(
                rootFolderExisted ? AssetDatabase.GetSubFolders(GeneratedAssetsRoot) : Array.Empty<string>(),
                StringComparer.Ordinal);

            var scene = root.scene;
            bool sceneWasDirty = scene.IsValid() && scene.isDirty;

            string tempName = BakeTempPrefix + Guid.NewGuid().ToString("N").Substring(0, 8);
            GameObject temp = null;
            GameObject bakedGo = null;
            var sw = Stopwatch.StartNew();
            try
            {
                // A copy with a unique name: NDMF names its output folder after the object it bakes
                // and deletes that folder first, so baking the avatar itself (as "X(Clone)") would
                // wipe the assets of an earlier manual bake of X. Instantiate also drops prefab status.
                temp = UnityEngine.Object.Instantiate(root);
                temp.name = tempName;

                try
                {
                    var pars = manualMethod.GetParameters();
                    var args = new object[pars.Length];
                    args[0] = temp;
                    for (int i = 1; i < pars.Length; i++)
                        args[i] = pars[i].HasDefaultValue ? pars[i].DefaultValue : null;
                    bakedGo = manualMethod.Invoke(null, args) as GameObject;
                }
                catch (TargetInvocationException tie)
                {
                    var inner = tie.InnerException ?? tie;
                    error = $"Error: NDMF bake of the temporary copy failed: {inner.GetType().Name}: {inner.Message}";
                    return false;
                }
                sw.Stop();

                if (bakedGo == null)
                {
                    error = "Error: NDMF ManualProcessAvatar returned no baked object.";
                    return false;
                }

                // Read BEFORE cleanup: the baked asset lives in the folder that cleanup deletes.
                var bakedDescriptor = bakedGo.GetComponent(descriptorType);
                var bakedAsset = bakedDescriptor != null ? GetExpressionParametersAsset(bakedDescriptor) : null;
                if (bakedAsset == null)
                {
                    baked = new List<Entry>();
                    info.Add("  [Note] The baked avatar has no ExpressionParameters asset.");
                }
                else
                {
                    baked = ReadExpressionParameters(bakedAsset, "baked", out localCount);
                    if (baked == null)
                    {
                        error = "Error: Could not read the baked ExpressionParameters parameters array.";
                        return false;
                    }
                }

                info.Add($"  Bake: {sw.ElapsedMilliseconds} ms (NDMF manual bake of a temporary copy; the original avatar was not modified).");
                if (NDMFTools.TryGetErrorReportCounts(
                        avatar => avatar.IndexOf(tempName, StringComparison.Ordinal) >= 0,
                        out var counts, out _))
                {
                    info.Add($"  ndmf: {counts.Format()}");
                    if (counts.UploadBlocking)
                        info.Add("  [Warning] The bake reported errors; baked numbers may be incomplete. See InspectNDMFErrorReport.");
                }
                return true;
            }
            catch (Exception ex)
            {
                error = $"Error: NDMF bake of the temporary copy failed: {ex.GetType().Name}: {ex.Message}";
                return false;
            }
            finally
            {
                Cleanup(temp, bakedGo, rootFolderExisted, foldersBefore, info);
                if (scene.IsValid() && !sceneWasDirty && scene.isDirty)
                    info.Add($"  [Note] Scene '{scene.name}' is marked modified by the temporary copy; nothing in it was changed.");
            }
        }

        private static void Cleanup(GameObject temp, GameObject bakedGo, bool rootFolderExisted,
            HashSet<string> foldersBefore, List<string> info)
        {
            try
            {
                if (bakedGo != null && bakedGo != temp) UnityEngine.Object.DestroyImmediate(bakedGo);
                if (temp != null) UnityEngine.Object.DestroyImmediate(temp);
            }
            catch (Exception ex)
            {
                info.Add($"  [Warning] Cleanup could not delete the temporary objects ('{BakeTempPrefix}*'): {ex.Message}");
            }

            try
            {
                if (!AssetDatabase.IsValidFolder(GeneratedAssetsRoot)) return;

                foreach (var folder in AssetDatabase.GetSubFolders(GeneratedAssetsRoot))
                {
                    if (foldersBefore.Contains(folder)) continue;
                    string leaf = folder.Substring(folder.LastIndexOf('/') + 1);
                    if (!leaf.StartsWith(BakeTempPrefix, StringComparison.Ordinal)) continue;
                    if (!AssetDatabase.DeleteAsset(folder))
                        info.Add($"  [Warning] Cleanup could not delete '{folder}'.");
                }

                if (!rootFolderExisted
                    && AssetDatabase.GetSubFolders(GeneratedAssetsRoot).Length == 0
                    && AssetDatabase.FindAssets("", new[] { GeneratedAssetsRoot }).Length == 0)
                {
                    AssetDatabase.DeleteAsset(GeneratedAssetsRoot);
                }
            }
            catch (Exception ex)
            {
                info.Add($"  [Warning] Cleanup of '{GeneratedAssetsRoot}/{BakeTempPrefix}*' failed: {ex.Message}");
            }
        }

        // ── Misc ─────────────────────────────────────────────────────────

        /// <summary>True when the avatar carries VRCFury components (they add parameters outside NDMF).</summary>
        internal static bool HasVrcFuryComponents(GameObject root)
        {
            if (root == null) return false;
            foreach (var typeName in VrcFuryComponentTypeNames)
            {
                var t = FindAnyType(typeName);
                if (t == null || !typeof(Component).IsAssignableFrom(t)) continue;
                if (root.GetComponentsInChildren(t, true).Length > 0) return true;
            }
            return false;
        }

        private static Type FindAnyType(string fullName)
        {
            foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
            {
                Type t;
                try { t = asm.GetType(fullName); } catch { continue; }
                if (t != null) return t;
            }
            return null;
        }
    }
}
