using AjisaiFlow.UnityAgent.SDK;

namespace AjisaiFlow.UnityAgent.Editor.MCP
{
    /// <summary>
    /// MCP のリスク上限 (MCPServerExposeRisk) でツールを拒否するときのエラー文を作る。
    /// DescribeUnityTool、ExecuteUnityTool、リスナースレッドで答えるツールの 3 経路が同じ文を返すよう、
    /// 文言はここだけで組み立てる。
    ///
    /// AgentSettings にも Unity API にも触れない。リスナースレッドや回帰ハーネスからも呼べる。
    /// </summary>
    internal static class MCPRiskLimit
    {
        // 以下の 4 つは AgentSettings.MCPServerExposeRisk のプロパティ名とキー、
        // UnityAgentSettingsWindow.BuildMCPServerSection のドロップダウンの見出しと一致させること。
        // どちらかを変えたらここも直す。
        internal const string SettingName = "MCPServerExposeRisk";
        internal const string SettingKey = "UnityAgent_MCPServerExposeRisk";
        internal const string SettingsItemJa = "公開するツールのリスク上限";
        internal const string SettingsItemEn = "Max risk of exposed tools";

        /// <summary>ツールの Risk がどこから決まったかを短い英語で返す。</summary>
        internal static string Reason(ToolRegistry.ToolInfo info)
        {
            switch (info.riskOrigin)
            {
                case ToolRegistry.ToolRiskOrigin.NamePrefix:
                    return $"name prefix '{info.riskPrefix}'";
                case ToolRegistry.ToolRiskOrigin.Explicit:
                    return "explicit";
                case ToolRegistry.ToolRiskOrigin.External:
                    return "external tool attribute";
                default:
                    return "default";
            }
        }

        /// <summary>
        /// リスク上限で拒否したときのエラー文 (3 行)。
        /// PendingCall.SetError は 1 行目だけを ErrorReason に残すので、1 行目だけでも意味が通るようにしてある。
        /// </summary>
        internal static string Rejection(string toolName, ToolRegistry.ToolInfo info, ToolRisk exposeRisk)
        {
            return
                $"Tool '{toolName}' has risk level {info.resolvedRisk} ({Reason(info)}), which exceeds the MCP expose limit ({exposeRisk}).\n" +
                HowToRaise(info.resolvedRisk);
        }

        /// <summary>
        /// 上限を上げる方法と「利用者が決めること」の 2 行。ツールの一部のモードだけを上限で止めるとき
        /// (CheckParameterBudget の source='baked' など) も同じ文言を使う。
        /// </summary>
        internal static string HowToRaise(ToolRisk neededRisk)
        {
            return
                $"To allow it, a user can raise '{SettingName}' (settings key {SettingKey} in UserSettings/UnityAgentSettings.json) " +
                $"to {neededRisk} in the UnityAgent settings window (menu UnityAgent > MCP Settings, MCP tab, " +
                $"item \"{SettingsItemJa}\" / \"{SettingsItemEn}\").\n" +
                "This is the user's decision; do not change it without asking.";
        }
    }
}
