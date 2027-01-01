using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;

namespace AjisaiFlow.UnityAgent.Editor
{
    /// <summary>
    /// 対象を指す引数名の揺れ (goName / gameObjectName / name、avatarRootName / avatarName、
    /// titleContains / windowTitleContains …) を、ツールのシグネチャを変えずに呼び出し側で吸収する (#36)。
    ///
    /// 渡されたキーが未知で、かつそのツールに同じ族の「対象の引数」がちょうど 1 つあり、
    /// その族のキーが他に来ていないときだけ、そこへ束ねる。束ねたら必ず
    /// "Info: 'goName' was read as 'gameObjectName'." を結果の先頭に付け、黙って読み替えない。
    /// 束ねられなかったキーは未知のまま残り、各経路の未知引数チェック (#35) で拒否される。
    ///
    /// MCP の Invoker、リスナースレッドの AnswerModalDialog、チャットの XML &lt;arg&gt; の
    /// 3 経路が同じ表を使う。Unity API には触れない (リスナースレッドと回帰ハーネスから使うため)。
    /// </summary>
    internal static class TargetArgumentAliases
    {
        /// <summary>
        /// 同じ「対象」を指す引数名の族。並びは DescribeUnityTool の "(also accepted: ...)" の並び。
        /// </summary>
        static readonly string[][] Families =
        {
            new[] { "gameObjectName", "goName", "name", "gameObject", "objectName" },
            new[] { "avatarRootName", "avatarName", "avatarGoName" },
            new[] { "titleContains", "windowTitleContains", "windowTitle" },
        };

        /// <summary>
        /// 引数 <c>name</c> が「既存の GameObject を選ぶ」ツールの一覧 (宣言クラス名, メソッド名)。
        /// <c>name</c> は多くのツールで「新しく作るものの名前」なので、名前だけでは対象とみなさない。
        /// Create* / Add* など、name が新しいオブジェクトやパラメータの名前になるツールは絶対に足さないこと
        /// (例: SceneTools.CreateGameObject, AssetTools.CreatePrimitive, MaterialTools.CreateMaterial,
        /// AnimatorTools.AddAnimatorParameter, TttAuthoringTools.TttAdd*)。そこへ gameObjectName を
        /// 束ねると、まったく別の動作になる。
        ///
        /// GetHierarchyTree は name と gameObjectName の 2 つを対象として持つので、ここに載せることで
        /// 「同じ族の対象が 2 つ」になり、束ねの対象から外れる (#36 の注意どおり)。
        /// </summary>
        static readonly HashSet<(string type, string method)> NameIsTarget = new HashSet<(string, string)>
        {
            ("HierarchyTools", "ListChildren"),
            ("HierarchyTools", "GetTransformPath"),
            ("HierarchyTools", "SelectGameObject"),
            ("HierarchyTools", "GetHierarchyTree"),
            ("SceneTools", "DeleteGameObject"),
            ("SceneTools", "FindGameObject"),
            ("SceneTools", "SetTransform"),
            ("SceneTools", "SetTransformWorld"),
            ("SceneTools", "DuplicateGameObject"),
            ("SceneTools", "GetTransform"),
            ("SceneTools", "SetSiblingIndex"),
            ("SceneTools", "MoveUp"),
            ("SceneTools", "MoveDown"),
        };

        /// <summary>
        /// 族の名前そのものだが、シーン上の対象を指していない引数。
        /// CheckMochiFitterSupport の avatarName はカタログのあいまい検索語で、シーンのアバターではない。
        /// </summary>
        static readonly HashSet<(string type, string method, string parameter)> NotTarget = new HashSet<(string, string, string)>
        {
            ("MochiFitterCatalogTools", "CheckMochiFitterSupport", "avatarName"),
        };

        /// <summary>The family index of <paramref name="key"/> (case-insensitive), or -1.</summary>
        internal static int FamilyOf(string key)
        {
            if (string.IsNullOrEmpty(key)) return -1;
            for (int f = 0; f < Families.Length; f++)
                foreach (string member in Families[f])
                    if (string.Equals(member, key, StringComparison.OrdinalIgnoreCase)) return f;
            return -1;
        }

        /// <summary>
        /// Whether <paramref name="parameter"/> of the tool selects an existing target. Every literal
        /// family name is a target except <c>name</c>, which is one only for the tools in
        /// <see cref="NameIsTarget"/>.
        /// </summary>
        internal static bool IsTarget(string typeName, string methodName, string parameter)
        {
            if (string.IsNullOrEmpty(parameter)) return false;
            if (NotTarget.Contains((typeName, methodName, parameter))) return false;
            if (string.Equals(parameter, "name", StringComparison.OrdinalIgnoreCase))
                return NameIsTarget.Contains((typeName, methodName));
            return FamilyOf(parameter) >= 0;
        }

        /// <summary>
        /// Older per-tool spellings that bind silently (they predate #36 and stay accepted without an
        /// Info line). Matched case-insensitively, like the parameter names themselves.
        /// </summary>
        internal static string LegacyAlias(string typeName, string methodName, string parameter) => (typeName, methodName, parameter) switch
        {
            ("SceneTools", "SetTransform" or "SetTransformWorld" or "GetTransform" or "DeleteGameObject" or "DuplicateGameObject" or "SetSiblingIndex" or "MoveUp" or "MoveDown", "name") => "gameObjectName",
            ("SceneTools", "SetParent", "childName") => "gameObjectName",
            ("SceneTools", "RenameGameObject", "currentName") => "gameObjectName",
            ("InspectorTools" or "ComponentTools" or "PrefabTools", _, "gameObjectName") => "name",
            ("InspectorTools", "SetActive", "active") => "isActive",
            ("ConsoleTools", "GetConsoleLogs", "severity") => "logType",
            _ => null,
        };

        internal static string LegacyAlias(MethodInfo method, string parameter)
            => method == null ? null : LegacyAlias(method.DeclaringType?.Name, method.Name, parameter);

        /// <summary>Whether a supplied key binds to <paramref name="parameter"/> by name or legacy alias.</summary>
        static bool Matches(string key, string typeName, string methodName, string parameter) =>
            string.Equals(key, parameter, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(key, LegacyAlias(typeName, methodName, parameter), StringComparison.OrdinalIgnoreCase);

        /// <summary>
        /// Decides which unknown keys are read as which target parameter.
        /// Returns parameter name → supplied key (empty when nothing is rebound). A key is rebound only
        /// when it matches no parameter, the tool has exactly one target parameter of the key's family,
        /// that target was not supplied under its own name (or legacy alias), and no other unknown key
        /// of the same family was supplied. <paramref name="info"/> holds one
        /// "Info: 'k' was read as 'p'." line per rebind, or null.
        /// </summary>
        internal static Dictionary<string, string> Rebind(string typeName, string methodName,
            IReadOnlyList<string> parameterNames, IEnumerable<string> suppliedKeys, out string info)
        {
            info = null;
            var result = new Dictionary<string, string>(StringComparer.Ordinal);
            if (parameterNames == null || parameterNames.Count == 0 || suppliedKeys == null) return result;

            var keys = suppliedKeys.Where(k => k != null).ToList();
            if (keys.Count == 0) return result;
            var unknown = keys.Where(k => !parameterNames.Any(p => Matches(k, typeName, methodName, p))).ToList();
            if (unknown.Count == 0) return result;

            List<string> lines = null;
            for (int f = 0; f < Families.Length; f++)
            {
                string target = SoleTarget(typeName, methodName, parameterNames, f);
                if (target == null) continue;
                if (keys.Any(k => Matches(k, typeName, methodName, target))) continue;
                var familyKeys = unknown.Where(k => FamilyOf(k) == f).ToList();
                // Two aliases at once (goName and objectName): the caller cannot see which one would win.
                if (familyKeys.Count != 1) continue;
                result[target] = familyKeys[0];
                (lines ??= new List<string>()).Add($"Info: '{familyKeys[0]}' was read as '{target}'.");
            }
            if (lines != null) info = string.Join("\n", lines);
            return result;
        }

        internal static Dictionary<string, string> Rebind(MethodInfo method, ParameterInfo[] parameters,
            IEnumerable<string> suppliedKeys, out string info)
        {
            if (method == null || parameters == null)
            {
                info = null;
                return new Dictionary<string, string>(StringComparer.Ordinal);
            }
            return Rebind(method.DeclaringType?.Name, method.Name, parameters.Select(p => p.Name).ToArray(), suppliedKeys, out info);
        }

        /// <summary>The only target parameter of family <paramref name="family"/>, or null (none, or 2 or more).</summary>
        static string SoleTarget(string typeName, string methodName, IReadOnlyList<string> parameterNames, int family)
        {
            if (family < 0 || parameterNames == null) return null;
            string found = null;
            foreach (string p in parameterNames)
            {
                if (FamilyOf(p) != family || !IsTarget(typeName, methodName, p)) continue;
                if (found != null) return null;
                found = p;
            }
            return found;
        }

        /// <summary>
        /// The single target parameter of <paramref name="key"/>'s family, or null. Used for the
        /// did-you-mean hint when a family key could not be rebound (e.g. goName and gameObjectName
        /// both sent to SelectGameObject → "did you mean 'name'?").
        /// </summary>
        internal static string SoleTarget(MethodInfo method, ParameterInfo[] parameters, string key)
        {
            if (method == null || parameters == null) return null;
            return SoleTarget(method.DeclaringType?.Name, method.Name, parameters.Select(p => p.Name).ToArray(), FamilyOf(key));
        }

        /// <summary>
        /// Other names accepted for <paramref name="parameter"/>: its legacy alias, and — when it is the
        /// tool's only target of its family — the family's other members that are not themselves
        /// another parameter of this tool. Family members come first, in family order.
        /// </summary>
        internal static List<string> AcceptedAliases(MethodInfo method, ParameterInfo[] parameters, string parameter)
        {
            var aliases = new List<string>();
            if (method == null || parameters == null || string.IsNullOrEmpty(parameter)) return aliases;
            string typeName = method.DeclaringType?.Name;
            var names = parameters.Select(p => p.Name).ToArray();

            var candidates = new List<string>();
            int family = FamilyOf(parameter);
            if (family >= 0 && IsTarget(typeName, method.Name, parameter)
                && string.Equals(SoleTarget(typeName, method.Name, names, family), parameter, StringComparison.Ordinal))
            {
                foreach (string member in Families[family])
                {
                    if (string.Equals(member, parameter, StringComparison.OrdinalIgnoreCase)) continue;
                    if (names.Any(n => string.Equals(n, member, StringComparison.OrdinalIgnoreCase))) continue;
                    candidates.Add(member);
                }
            }

            string legacy = LegacyAlias(typeName, method.Name, parameter);
            if (legacy != null && !names.Any(n => string.Equals(n, legacy, StringComparison.OrdinalIgnoreCase)))
            {
                // A legacy alias in the family keeps its family position; any other goes last.
                if (!candidates.Any(c => string.Equals(c, legacy, StringComparison.OrdinalIgnoreCase)))
                {
                    int legacyFamily = FamilyOf(legacy);
                    if (legacyFamily >= 0 && legacyFamily == family)
                    {
                        candidates.Add(legacy);
                        var order = Families[family];
                        candidates = candidates.OrderBy(c => Array.FindIndex(order, m => string.Equals(m, c, StringComparison.OrdinalIgnoreCase))).ToList();
                    }
                    else candidates.Add(legacy);
                }
            }

            foreach (string c in candidates)
                if (!aliases.Any(a => string.Equals(a, c, StringComparison.OrdinalIgnoreCase))) aliases.Add(c);
            return aliases;
        }
    }
}
