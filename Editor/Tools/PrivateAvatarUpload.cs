namespace AjisaiFlow.UnityAgent.Editor.Tools
{
    internal static class PrivateAvatarUpload
    {
        internal const string Disabled = "Private avatar uploads are disabled. Only the user may enable " +
            "'Allow private VRChat avatar uploads' in UnityAgent > MCP Settings.";

        internal static bool MatchesConsent(string approvedUser, string currentUser, string approvedText,
            string sdkText, string displayedText)
            => !string.IsNullOrEmpty(approvedUser) && approvedUser == currentUser &&
               !string.IsNullOrEmpty(approvedText) && approvedText == sdkText && approvedText == displayedText;

        // An omitted ID means create only. Never detach or silently replace a linked avatar.
        internal static string CheckTarget(bool enabled, string expectedId, string blueprintId)
        {
            if (!enabled) return Disabled;
            if (string.IsNullOrWhiteSpace(blueprintId))
                return string.IsNullOrEmpty(expectedId) ? null : "Expected an existing avatar but the root has no blueprint ID.";
            if (blueprintId != expectedId || !blueprintId.StartsWith("avtr_", System.StringComparison.Ordinal))
                return "For an update, expectedAvatarId must match the test avatar's blueprint ID. Use an unlinked test copy for a new upload.";
            return null;
        }

        internal static string CheckRemote(string expectedId, string remoteId, string status, string author, string user)
        {
            if (status != "private" || remoteId != expectedId || string.IsNullOrEmpty(user) || author != user)
                return "Only the signed-in user's matching, already private avatar can be updated.";
            return null;
        }
    }
}
