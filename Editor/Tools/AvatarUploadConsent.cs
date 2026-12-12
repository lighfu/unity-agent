using UnityEditor;
using UnityEngine;
using UnityEngine.UIElements;
using static AjisaiFlow.UnityAgent.Editor.L10n;

namespace AjisaiFlow.UnityAgent.Editor.Tools
{
    // Project-local UserSettings. A session-only approval never becomes a persistent grant.
    internal static class AvatarUploadConsent
    {
        private const string AccountKey = "UnityAgent_PrivateAvatarConsentAccount";
        private const string AgreementKey = "UnityAgent_PrivateAvatarConsentText";
        private const string ModalType = "VRC.SDKBase.Editor.Elements.Modal";

        private static string Agreement => VRChatTools.FindVrcType("VRC.SDKBase.VRCCopyrightAgreement")
            ?.GetProperty("AgreementText")?.GetValue(null) as string;

        internal static bool Enabled
        {
            get
            {
                if (!AgentSettings.MCPAllowPrivateAvatarUpload || !SettingsStore.HasKey(AccountKey)) return false;
                var text = Agreement;
                return MatchesApproval(text, text);
            }
        }

        private static bool MatchesApproval(string sdkText, string displayedText)
            => PrivateAvatarUpload.MatchesConsent(SettingsStore.GetString(AccountKey),
                VRChatUploadTools.CurrentAccountId(), SettingsStore.GetString(AgreementKey), sdkText, displayedText);

        internal static bool SetEnabled(bool enabled)
        {
            if (!enabled)
            {
                SettingsStore.DeleteKey(AccountKey);
                SettingsStore.DeleteKey(AgreementKey);
                return false;
            }
            if (!AgentSettings.MCPAllowPrivateAvatarUpload || Application.isBatchMode) return false;
            var user = VRChatUploadTools.CurrentAccountId();
            var text = Agreement;
            if (string.IsNullOrEmpty(user) || string.IsNullOrEmpty(text))
            {
                EditorUtility.DisplayDialog("UnityAgent", M("VRChat SDKにログインし、著作権の同意文を取得できる状態で再試行してください。"), "OK");
                return false;
            }
            if (!Confirm(user, text) || user != VRChatUploadTools.CurrentAccountId() ||
                text != Agreement || !AgentSettings.MCPAllowPrivateAvatarUpload) return false;
            SettingsStore.SetString(AgreementKey, text);
            SettingsStore.SetString(AccountKey, user);
            return true;
        }

        private static bool Confirm(string user, string text)
            => EditorUtility.DisplayDialog(M("著作権の確認を自動化しますか？"),
                M("同意画面のバイパスは自己責任です。アカウント凍結のリスクがあります。この設定はUnityの再起動後も、オフにするまでこのプロジェクトに保存されます。下記アカウントで UploadPrivateVRChatAvatar を実行すると、毎回の確認なしに著作権への同意をVRChatに送信し、アップロードします。対象すべてのアップロード権限を持ち、第三者の権利を侵害しない場合のみ有効にしてください。") +
                "\n\n" + user + "\n\n" + text, M("同意して有効化"), M("キャンセル"));

        // Only monitor the builder section present at job start. Never act on a pre-existing
        // dialog, a native window, another SDK question, or a changed agreement.
        internal static VisualElement CaptureBuilder()
        {
            if (!Enabled) return null;
            var panel = VRChatTools.FindVrcType("VRCSdkControlPanel")?.GetField("window")?.GetValue(null) as EditorWindow;
            var section = panel == null ? null : panel.rootVisualElement.Q("builder-panel")?.Q("section-3");
            return section != null && OpenModal(section) == null ? section : null;
        }

        // SDK 3.10 also keeps a hidden review-notes modal under this section.
        private static VisualElement OpenModal(VisualElement section)
        {
            for (int i = 0; i < section.childCount; i++)
            {
                var child = section[i];
                if (child.GetType().FullName == ModalType && !child.ClassListContains("d-none")) return child;
            }
            return null;
        }

        internal static bool TrySubmit(VisualElement section)
        {
            if (section.panel == null || !SettingsStore.HasKey(AccountKey) || !AgentSettings.MCPAllowPrivateAvatarUpload) return true;
            var modal = OpenModal(section);
            if (modal == null) return false;
            var button = modal.Q<Button>("modal-action-button");
            if (button == null || !button.enabledInHierarchy || button.text != "OK" ||
                modal.Q<Label>("modal-title")?.text != "Copyright ownership agreement") return true;
            var content = modal.Q("modal-content");
            if (content == null || content.childCount != 1 || !(content[0] is Label label)) return true;
            if (!MatchesApproval(Agreement, label.text))
                return true;

            // Use the SDK's own OK handler so it sends and verifies real consent for the reserved ID.
            using (var submit = NavigationSubmitEvent.GetPooled())
            {
                submit.target = button;
                button.SendEvent(submit);
            }
            Debug.Log("[UnityAgent] Submitted the authorized private avatar copyright agreement via the SDK.");
            return true;
        }
    }
}
