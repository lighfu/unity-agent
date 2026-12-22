using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using UnityEngine;
using AjisaiFlow.UnityAgent.SDK;

namespace AjisaiFlow.UnityAgent.Editor
{
    public static class ToolRegistry
    {
        /// <summary>
        /// ToolInfo.resolvedRisk がどこから決まったか。リスク上限で拒否するときのエラー文に出す。
        /// </summary>
        public enum ToolRiskOrigin
        {
            /// <summary>名前のプレフィックスにも当たらず、既定の Caution になった。</summary>
            Default = 0,
            /// <summary>内蔵ツールの属性が Safe / Dangerous を指定した、または RiskExplicit で Caution を指定した。</summary>
            Explicit,
            /// <summary>内蔵ツールのメソッド名プレフィックス (ClassifyByMethodName) で決まった。</summary>
            NamePrefix,
            /// <summary>外部アセンブリのツールで、属性の値をそのまま使った。</summary>
            External,
        }

        public struct ToolInfo
        {
            public MethodInfo method;
            public AgentToolAttribute attribute;
            public bool isExternal;
            public string assemblyName;
            public ToolRisk resolvedRisk;
            /// <summary>resolvedRisk の出どころ。</summary>
            public ToolRiskOrigin riskOrigin;
            /// <summary>riskOrigin が NamePrefix のときだけ、当たったプレフィックス (例: "Run")。それ以外は null。</summary>
            public string riskPrefix;
        }

        private static List<ToolInfo> _cache;
        private static readonly string MainAssemblyName = typeof(ToolRegistry).Assembly.GetName().Name;

        public static List<ToolInfo> GetAllTools()
        {
            if (_cache != null) return _cache;

            const string sdkAssemblyName = "AjisaiFlow.UnityAgent.SDK";
            var mainAssembly = typeof(ToolRegistry).Assembly;
            var mainAssemblyName = mainAssembly.GetName().Name;

            var assemblies = AppDomain.CurrentDomain.GetAssemblies()
                .Where(a => a == mainAssembly ||
                            a.GetReferencedAssemblies().Any(r =>
                                r.Name == sdkAssemblyName || r.Name == mainAssemblyName));

            var result = new List<ToolInfo>();

            foreach (var asm in assemblies)
            {
                string asmName = asm.GetName().Name;
                // First-party sub-assemblies (AjisaiFlow.UnityAgent.*) are treated as internal
                // so that optional-package-gated tool modules (e.g. TexTransTool) ship built-in
                // without requiring external-tool opt-in.
                bool isExternal = asm != mainAssembly
                    && !asmName.StartsWith("AjisaiFlow.UnityAgent.", StringComparison.Ordinal);

                Type[] types;
                try
                {
                    types = asm.GetTypes();
                }
                catch (ReflectionTypeLoadException ex)
                {
                    types = ex.Types.Where(t => t != null).ToArray();
                }

                foreach (var type in types)
                {
                    var methods = type.GetMethods(BindingFlags.Public | BindingFlags.Static);
                    foreach (var method in methods)
                    {
                        var attr = GetAgentToolAttribute(method);
                        if (attr == null) continue;

                        var risk = ResolveRisk(attr, method.Name, isExternal, out var riskOrigin, out var riskPrefix);

                        result.Add(new ToolInfo
                        {
                            method = method,
                            attribute = attr,
                            isExternal = isExternal,
                            assemblyName = asmName,
                            resolvedRisk = risk,
                            riskOrigin = riskOrigin,
                            riskPrefix = riskPrefix
                        });
                    }
                }
            }

            // Warn about duplicate tool names
            var duplicates = result
                .GroupBy(t => t.method.Name, StringComparer.OrdinalIgnoreCase)
                .Where(g => g.Count() > 1);
            foreach (var dup in duplicates)
            {
                var locations = string.Join(", ",
                    dup.Select(t => $"{t.method.DeclaringType.Name}({t.assemblyName})"));
                AgentLogger.Warning(LogTag.Tool, $"Duplicate tool name '{dup.Key}' found in: {locations}");
            }

            _cache = result;
            return _cache;
        }

        public static List<MethodInfo> GetAllMethods()
        {
            return GetAllTools().Select(t => t.method).ToList();
        }

        /// <summary>
        /// 有効なツールのメソッド一覧を返す。
        /// システムプロンプトや実行パスで使用。
        /// </summary>
        public static List<MethodInfo> GetEnabledMethods()
        {
            return GetAllTools()
                .Where(t => AgentSettings.IsToolEnabled(t.method.Name, t.isExternal))
                .Select(t => t.method)
                .ToList();
        }

        public static void InvalidateCache()
        {
            _cache = null;
        }

        /// <summary>
        /// リスク解決: 内蔵ツールはメソッド名プレフィックスで判定、外部ツールは属性値をそのまま使用。
        /// origin には決め手になったもの、prefix には名前で決めたときのプレフィックスを返す。
        /// </summary>
        internal static ToolRisk ResolveRisk(AgentToolAttribute attr, string methodName, bool isExternal,
            out ToolRiskOrigin origin, out string prefix)
        {
            prefix = null;

            // 外部ツール → 属性の値をそのまま使用
            if (isExternal)
            {
                origin = ToolRiskOrigin.External;
                return attr.Risk;
            }

            // 内蔵ツール → 属性が明示的に Safe/Dangerous を指定していれば尊重、
            //   そうでない (default=Caution) 場合のみメソッド名プレフィックスで判定
            if (attr.Risk == ToolRisk.Safe || attr.Risk == ToolRisk.Dangerous)
            {
                origin = ToolRiskOrigin.Explicit;
                return attr.Risk;
            }

            // Caution は属性の既定値でもあるため「Caution を指定した」と「未指定」を値だけでは
            // 区別できない。RiskExplicit を立てたときだけ指定として扱い、名前による分類を飛ばす。
            // 既定値を変えて区別する手もあるが、Risk = ToolRisk.Caution と書きつつ実際は名前判定に
            // 頼っている既存ツールが 20 件以上あり、そちらのリスクが黙って下がってしまう。
            if (attr.RiskExplicit)
            {
                origin = ToolRiskOrigin.Explicit;
                return attr.Risk;
            }

            var risk = ClassifyByMethodName(methodName, out prefix);
            origin = prefix != null ? ToolRiskOrigin.NamePrefix : ToolRiskOrigin.Default;
            return risk;
        }

        /// <summary>
        /// AgentToolAttribute を取得する。同一アセンブリの型が一致しない場合は
        /// 文字列ベースで検索し、プロパティをリフレクションで読み取る。
        /// これにより、SDK を Editor DLL に内蔵しても外部ツールの属性を認識できる。
        /// </summary>
        internal static AgentToolAttribute GetAgentToolAttribute(MethodInfo method)
        {
            // Direct type match (same assembly or type-forwarded)
            var attr = method.GetCustomAttribute<AgentToolAttribute>();
            if (attr != null) return attr;

            // Fallback: string-based match for cross-assembly compatibility
            var rawAttr = method.GetCustomAttributes(false)
                .FirstOrDefault(a => a.GetType().FullName == "AjisaiFlow.UnityAgent.SDK.AgentToolAttribute");
            if (rawAttr == null) return null;

            var attrType = rawAttr.GetType();
            var desc = attrType.GetProperty("Description")?.GetValue(rawAttr) as string ?? "";
            var result = new AgentToolAttribute(desc);
            result.Author = attrType.GetProperty("Author")?.GetValue(rawAttr) as string;
            result.Version = attrType.GetProperty("Version")?.GetValue(rawAttr) as string;
            result.Category = attrType.GetProperty("Category")?.GetValue(rawAttr) as string;
            result.Url = attrType.GetProperty("Url")?.GetValue(rawAttr) as string;
            var riskVal = attrType.GetProperty("Risk")?.GetValue(rawAttr);
            if (riskVal != null) result.Risk = (ToolRisk)(int)riskVal;
            // 古い SDK でビルドされた外部ツールには RiskExplicit が無い。無ければ false のまま。
            var riskExplicitVal = attrType.GetProperty("RiskExplicit")?.GetValue(rawAttr);
            if (riskExplicitVal is bool riskExplicit) result.RiskExplicit = riskExplicit;
            return result;
        }

        // Dangerous を先に調べる。"BatchDelete" は "Delete" で始まらないので、"Delete" に隠れることはない。
        private static readonly string[] DangerousPrefixes =
        {
            "Delete", "Remove", "Flatten", "Reset", "Clean", "Run", "Trigger", "BatchDelete",
        };

        private static readonly string[] SafePrefixes =
        {
            "List", "Get", "Inspect", "Search", "Find", "Show", "Validate", "Check", "Read",
            "Preview", "Focus", "Select", "Capture", "Launch", "Open", "Ask",
        };

        /// <summary>
        /// メソッド名プレフィックスからリスクレベルを判定する。
        /// 内蔵ツールのフォールバック判定として利用。
        /// </summary>
        internal static ToolRisk ClassifyByMethodName(string methodName)
        {
            return ClassifyByMethodName(methodName, out _);
        }

        /// <summary>
        /// ClassifyByMethodName と同じ判定をし、当たったプレフィックスを返す。どれにも当たらなければ null で Caution。
        /// </summary>
        internal static ToolRisk ClassifyByMethodName(string methodName, out string matchedPrefix)
        {
            foreach (var p in DangerousPrefixes)
            {
                if (methodName.StartsWith(p, StringComparison.Ordinal))
                {
                    matchedPrefix = p;
                    return ToolRisk.Dangerous;
                }
            }

            foreach (var p in SafePrefixes)
            {
                if (methodName.StartsWith(p, StringComparison.Ordinal))
                {
                    matchedPrefix = p;
                    return ToolRisk.Safe;
                }
            }

            matchedPrefix = null;
            return ToolRisk.Caution;
        }
    }
}
