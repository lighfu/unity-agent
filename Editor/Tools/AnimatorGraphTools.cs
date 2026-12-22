using System.IO;
using System.Security.Cryptography;
using System;
using System.Collections.Generic;
using System.Linq;
using AjisaiFlow.UnityAgent.Editor.MCP;
using AjisaiFlow.UnityAgent.SDK;
using UnityEditor;
using UnityEditor.Animations;
using UnityEngine;
using static AjisaiFlow.UnityAgent.Editor.MCP.JNode;

namespace AjisaiFlow.UnityAgent.Editor.Tools
{
    public static partial class AnimatorGraphTools
    {
        const string Schema = " graphJson is a JSON string: {parameters:[{name,type,default?}],layers:[{name,machines?:[...],states:[{name,motion?:clipPath,speed?,writeDefaults?}],defaultState?,transitions:[{name,from,to,conditions:[{parameter,mode,threshold?}],duration?,hasExitTime?,exitTime?}]}]}. Omitted fields preserved. See docs/animator-graph.md.";

        [AgentTool("Preview native Animator changes without writing, including new Assets/*.controller files." + Schema, Risk = ToolRisk.Safe)]
        public static string PreviewAnimatorChanges(string controllerPath, string graphJson) =>
            Execute(controllerPath, graphJson, Operation.Preview);

        [AgentTool("Create a native AnimatorController at a free Assets/*.controller path. Existing assets only permit a no-op." + Schema, Risk = ToolRisk.Caution)]
        public static string CreateAnimatorGraph(string controllerPath, string graphJson) =>
            Execute(controllerPath, graphJson, Operation.Create);

        [AgentTool("Merge named elements into a saved Assets/*.controller. Returns changes and a session snapshotId for edits." + Schema, Risk = ToolRisk.Caution)]
        public static string PatchAnimatorGraph(string controllerPath, string graphJson) =>
            Execute(controllerPath, graphJson, Operation.Patch);

        [AgentTool("Restore a patch snapshot by snapshotId while the saved controller still matches the patch result. Replaces controller contents.", Risk = ToolRisk.Dangerous)]
        public static string RestoreAnimatorSnapshot(string controllerPath, string snapshotId)
        {
            try
            {
                var controller = Load(controllerPath);
                Require(controller && snapshots.ContainsKey(snapshotId), "Unknown snapshot or missing controller.");
                var snapshot = snapshots[snapshotId];
                Require(snapshot.Guid == AssetDatabase.AssetPathToGUID(controllerPath), "Wrong controller.");
                var current = File.ReadAllBytes(controllerPath);
                Require(Hash(current) == snapshot.After, "Controller changed since patch.");
                try { Replace(controllerPath, snapshot.Before); }
                catch (Exception ex)
                {
                    try { Replace(controllerPath, current); }
                    catch (Exception rollback) { return $"Error: Restore failed: {ex.Message}. Rollback failed: {rollback.Message}"; }
                    throw;
                }
                snapshots.Remove(snapshotId);
                return Obj(("restored", Bool(true))).ToJson();
            }
            catch (Exception ex) { return "Error: " + ex.Message; }
        }

        internal enum Operation { Preview, Create, Patch }
        sealed class Snapshot
        {
            internal string Guid, After;
            internal byte[] Before;
        }
        static readonly Dictionary<string, Snapshot> snapshots = new();

        static string Hash(byte[] bytes)
        {
            using var sha = SHA256.Create();
            return Convert.ToBase64String(sha.ComputeHash(bytes));
        }

        static AnimatorController Load(string path)
        {
            Require(!EditorApplication.isPlayingOrWillChangePlaymode, "Requires Edit mode.");
            Require(path != null && path.StartsWith("Assets/", StringComparison.Ordinal) &&
                path.EndsWith(".controller", StringComparison.Ordinal) && !path.Contains('\\') &&
                path.Split('/').All(s => s.Length > 0 && s == s.Trim() && !s.EndsWith(".") &&
                    s.IndexOfAny(Path.GetInvalidFileNameChars()) == -1), "Expected canonical Assets/*.controller path.");
            Require(AssetDatabase.IsValidFolder(path.Substring(0, path.LastIndexOf('/'))), "Parent folder must exist.");
            var controller = AssetDatabase.LoadAssetAtPath<AnimatorController>(path);
            if (controller)
            {
                Require(AssetDatabase.GetAssetPath(controller) == path && AssetDatabase.IsMainAsset(controller),
                    "Use the exact main controller path.");
                Require(!AssetDatabase.LoadAllAssetsAtPath(path).Any(o => o && EditorUtility.IsDirty(o)),
                    "Save or discard pending controller edits first.");
                Require(AssetDatabase.IsOpenForEdit(path) && !new FileInfo(path).IsReadOnly, "Controller is read-only.");
            }
            else Require(!File.Exists(path) && !Directory.Exists(path) && !File.Exists(path + ".meta") &&
                string.IsNullOrEmpty(AssetDatabase.AssetPathToGUID(path, AssetPathToGUIDOptions.OnlyExistingAssets)), "Path occupied.");
            return controller;
        }

        static HashSet<(long, Type)> Identities(string path)
        {
            var ids = new HashSet<(long, Type)>();
            foreach (var asset in AssetDatabase.LoadAllAssetsAtPath(path))
            {
                Require(asset, "Missing controller sub-asset or script.");
                Require(AssetDatabase.TryGetGUIDAndLocalFileIdentifier(asset, out string _, out long id),
                    "Cannot verify file ID: " + asset.name);
                ids.Add((id, asset.GetType()));
            }
            return ids;
        }

        static AnimatorController Reload(string path)
        {
            AssetDatabase.ImportAsset(path, ImportAssetOptions.ForceUpdate | ImportAssetOptions.ForceSynchronousImport);
            var controller = AssetDatabase.LoadAssetAtPath<AnimatorController>(path);
            Require(controller, "Failed to reload controller.");
            return controller;
        }

        static void Replace(string path, byte[] bytes)
        {
            // Keep .meta and local file identifiers. Never save unrelated assets or scenes.
            var temp = "Library/" + Guid.NewGuid().ToString("N") + ".controller";
            try
            {
                File.WriteAllBytes(temp, bytes);
                File.Replace(temp, path, null);
                Reload(path);
                Require(File.ReadAllBytes(path).SequenceEqual(bytes), "Controller changed during reimport.");
            }
            finally { if (File.Exists(temp)) File.Delete(temp); }
        }

        static void Apply(string path, Plan plan, JNode spec, Action beforeSave)
        {
            foreach (var step in plan.Steps) step();
            beforeSave?.Invoke();
            EditorUtility.SetDirty(plan.Controller);
            AssetDatabase.SaveAssetIfDirty(plan.Controller);
            Reload(path);
            Verify(path, spec);
        }

        static void Verify(string path, JNode spec)
        {
            var saved = AssetDatabase.LoadAssetAtPath<AnimatorController>(path);
            Require(saved && new Plan(path, saved, spec).Changes.Count == 0, "Saved graph differs from request.");
        }

        internal static string Execute(string path, string json, Operation operation, Action beforeSave = null, Action afterReplace = null)
        {
            try
            {
                var controller = Load(path);
                Require(controller || operation != Operation.Patch, "Controller not found.");
                var spec = Parse(json, rejectDuplicateKeys: true);
                var plan = new Plan(path, controller, spec);
                var result = Obj(("changes", plan.Changes));
                if (operation == Operation.Preview || plan.Changes.Count == 0) return result.ToJson();
                Require(!controller || operation != Operation.Create, "Controller exists. Preview and use PatchAnimatorGraph.");
                if (!controller)
                {
                    try { Apply(path, plan, spec, beforeSave); }
                    catch
                    {
                        if (plan.Controller) Require(AssetDatabase.DeleteAsset(path), "Cannot remove incomplete controller.");
                        throw;
                    }
                    return result.ToJson();
                }

                // Unity can keep dirty objects alive across a byte-identical reimport.
                // Never mutate the original in memory, even during a failed batch.
                var originalIds = Identities(path);
                var before = File.ReadAllBytes(path);
                var guid = AssetDatabase.AssetPathToGUID(path);
                string folder = AssetDatabase.GUIDToAssetPath(AssetDatabase.CreateFolder("Assets", "AnimatorStage_" + Guid.NewGuid().ToString("N")));
                Require(!string.IsNullOrEmpty(folder), "Cannot create staging folder.");
                byte[] bytes;
                try
                {
                    var copy = folder + "/" + Path.GetFileName(path);
                    File.WriteAllBytes(copy, before);
                    var staged = new Plan(copy, Reload(copy), spec);
                    Apply(copy, staged, spec, beforeSave);
                    Require(originalIds.IsSubsetOf(Identities(copy)), "Staging would lose existing controller objects.");
                    bytes = File.ReadAllBytes(copy);
                    Require(!bytes.SequenceEqual(before), "No changes persisted.");
                }
                finally { Require(AssetDatabase.DeleteAsset(folder), "Cannot remove staging folder: " + folder); }

                Require(Load(path) && AssetDatabase.AssetPathToGUID(path) == guid && File.ReadAllBytes(path).SequenceEqual(before),
                    "Controller changed during patch.");
                try
                {
                    Replace(path, bytes);
                    afterReplace?.Invoke();
                    Require(originalIds.IsSubsetOf(Identities(path)), "Controller object identities changed.");
                    Verify(path, spec);
                }
                catch (Exception ex)
                {
                    try { Replace(path, before); }
                    catch (Exception rollback) { return $"Error: {ex.Message}. Rollback failed: {rollback.Message}"; }
                    throw;
                }
                var id = Guid.NewGuid().ToString("N");
                snapshots[id] = new Snapshot { Guid = guid, Before = before, After = Hash(bytes) };
                result.AsObject.Add("snapshotId", Str(id));
                return result.ToJson();
            }
            catch (Exception ex) { return "Error: " + ex.Message; }
        }
    }
}
