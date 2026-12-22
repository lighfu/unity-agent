using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using UnityEditor;
using UnityEngine;
using AjisaiFlow.UnityAgent.Editor.MCP;

namespace AjisaiFlow.UnityAgent.Editor.Tools
{
    // Run only on the SDK build-start thread. The listener receives the frozen string.
    internal static class VRChatTestParameterAudit
    {
        internal static string Capture(GameObject avatar)
        {
            try
            {
                var descriptor = avatar.GetComponents<Component>().FirstOrDefault(c =>
                    c && c.GetType().Name == "VRCAvatarDescriptor");
                if (!descriptor) return null;
                using var source = new SerializedObject(descriptor);
                var asset = source.FindProperty("expressionParameters")?.objectReferenceValue;
                return asset ? Describe(asset) : null;
            }
            catch (Exception ex)
            {
                // Diagnostics must never abort a build if an SDK field changes.
                return "unavailable (" + ex.GetType().Name + ")";
            }
        }

        internal static string Describe(UnityEngine.Object asset)
        {
            using var data = new SerializedObject(asset);
            var entries = data.FindProperty("parameters");
            if (entries == null || !entries.isArray) return "unavailable";
            var seen = new Dictionary<string, int>(StringComparer.Ordinal);
            var duplicates = new List<JNode>();
            int count = 0;
            for (int index = 0; index < entries.arraySize; index++)
            {
                var name = entries.GetArrayElementAtIndex(index).FindPropertyRelative("name")?.stringValue;
                if (string.IsNullOrEmpty(name)) continue;
                if (!seen.TryGetValue(name, out int first))
                {
                    seen.Add(name, index);
                    continue;
                }
                count++;
                if (duplicates.Count < 32)
                    duplicates.Add(JNode.Obj(("name", JNode.Str(name)), ("first", Entry(entries, first)),
                        ("duplicate", Entry(entries, index))));
            }
            return JNode.Obj(("asset", JNode.Str(AssetDatabase.GetAssetPath(asset))),
                ("uniqueNames", JNode.Num(seen.Count)), ("duplicateCount", JNode.Num(count)),
                ("duplicates", JNode.Arr(duplicates.ToArray()))).ToJson();
        }

        static JNode Entry(SerializedProperty entries, int index)
        {
            var entry = entries.GetArrayElementAtIndex(index);
            var type = entry.FindPropertyRelative("valueType");
            var typeName = type.enumValueIndex >= 0 && type.enumValueIndex < type.enumNames.Length
                ? type.enumNames[type.enumValueIndex] : type.intValue.ToString(CultureInfo.InvariantCulture);
            return JNode.Obj(("index", JNode.Num(index)), ("type", JNode.Str(typeName)),
                ("saved", JNode.Bool(entry.FindPropertyRelative("saved").boolValue)),
                ("default", JNode.Num(entry.FindPropertyRelative("defaultValue").floatValue)));
        }
    }
}
