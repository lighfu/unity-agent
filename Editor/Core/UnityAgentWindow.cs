using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.RegularExpressions;
using UnityEngine;
using UnityEditor;
using UnityEngine.UIElements;
using AjisaiFlow.MD3SDK.Editor;
using AjisaiFlow.UnityAgent.Editor.Interfaces;
using AjisaiFlow.UnityAgent.Editor.Providers;
using AjisaiFlow.UnityAgent.Editor.Providers.Gemini;
using AjisaiFlow.UnityAgent.Editor.Tools;
using AjisaiFlow.UnityAgent.Editor.UI;
using static AjisaiFlow.UnityAgent.Editor.L10n;

namespace AjisaiFlow.UnityAgent.Editor
{
    public partial class UnityAgentWindow : EditorWindow
    {
        // ═══════════════════════════════════════════════════════
        //  UI Toolkit panels
        // ═══════════════════════════════════════════════════════

        MD3Theme _theme;
        ToolbarPanel _toolbarPanel;
        ChatPanel _chatPanel;
        WelcomePanel _welcomePanel;
        InputBar _inputBar;
        TokenBar _tokenBar;
        SuggestionChips _suggestionChipsView;
        HistoryPanel _historyPanel;
        TransformPanelView _transformPanelView;
        QuickMenuOverlay _quickMenuOverlay;


        // ═══════════════════════════════════════════════════════
        //  Core state
        // ═══════════════════════════════════════════════════════

        private string _userQuery = "";
        private List<ChatEntry> _chatHistory = new List<ChatEntry>();
        private System.Text.StringBuilder _fullLog = new System.Text.StringBuilder();
        private bool _shouldScrollToBottom;
        private UnityAgentCore _agent;
        private bool _showHistory;
        private string _currentToolStatus = "";
        private ChatEntry _streamingEntry = null;
        // In-flight tool call tracking for rich ToolCall cards (Phase 1)
        private int _toolCallSeq;
        private string _activeToolCallId;

        private AgentWebServer _webServer;
        private double _lastWebCacheTime;
        private ChatEntry _currentDebugTarget;
        private System.Diagnostics.Stopwatch _requestStopwatch;
        private List<string> _earlyDebugLogs;

        // Attachment
        private byte[] _pendingAttachmentBytes;
        private string _pendingAttachmentMimeType;
        private Texture2D _pendingAttachmentPreview;
        private string _pendingAttachmentFilename;

        // Suggestions & autocomplete
        private List<SuggestionItem> _suggestionChips;
        private List<SuggestionItem> _autocompleteResults = new List<SuggestionItem>();
        private int _autocompleteIndex = -1;
        private bool _autocompleteVisible;
        private string _pendingAutocomplete;
        private List<string> _recentQueries = new List<string>();
        private double _lastChipRefresh;
        private string _prevUserQuery = "";

        private struct SuggestionItem
        {
            public string displayText;
            public string insertText;
            public string category; // "skill", "recent", "general"
        }

        // ═══════════════════════════════════════════════════════
        //  Settings — Provider (registry-based)
        // ═══════════════════════════════════════════════════════

        private LLMProviderType _providerType;
        // 思考モードの 3 設定 (オン/オフ・バジェット・強さ) は _configs の中にある。
        // プロバイダーごとの値なので、ウィンドウの側にコピーを持つと切り替えたときにズレる。
        private Dictionary<LLMProviderType, ProviderConfig> _configs;
        private string _imageModelName = "gemini-3.1-flash-image";
        private bool _useCustomImageModel;
        private string _meshyApiKey = "";

        // ═══════════════════════════════════════════════════════
        //  Thinking / Markdown
        // ═══════════════════════════════════════════════════════

        private static readonly Regex ThinkingTagRegex = new Regex(
            @"<Thinking>\s*([\s\S]*?)\s*</Thinking>\s*", RegexOptions.Compiled);

        private static void ExtractThinking(ChatEntry entry, string response)
        {
            var match = ThinkingTagRegex.Match(response);
            if (match.Success)
            {
                entry.thinkingText = match.Groups[1].Value.Trim();
                entry.text = response.Substring(0, match.Index) + response.Substring(match.Index + match.Length);
                entry.text = entry.text.TrimStart('\n', '\r');
            }
            else
            {
                entry.text = response;
            }
        }

        // Fix 1 (v0.8.1): transient provider status filter
        // Provider レイヤーの進捗メッセージ (URL/retry/connect) をアクティビティパネル
        // に流すだけにして永続化を避けるための prefix リスト。
        private static readonly string[] TransientStatusPrefixes = {
            "Streaming from:", "Requesting to:", "Rate limit",
            "Connecting to", "Starting ", "Claude CLI ", "Gemini CLI ",
            "Codex CLI ", "Antigravity CLI ", "Web ブラウザで応答を生成中",
        };

        private static bool IsTransientProviderStatus(string s)
        {
            if (string.IsNullOrEmpty(s)) return false;
            for (int i = 0; i < TransientStatusPrefixes.Length; i++)
                if (s.StartsWith(TransientStatusPrefixes[i], StringComparison.Ordinal))
                    return true;
            return false;
        }

        private static readonly Regex CodeBlockRegex = new Regex(
            @"```[\w]*\r?\n([\s\S]*?)```", RegexOptions.Compiled);
        private static readonly Regex InlineCodeRegex = new Regex(
            @"`([^`\n]+)`", RegexOptions.Compiled);
        private static readonly Regex BoldRegex = new Regex(
            @"\*\*(.+?)\*\*", RegexOptions.Compiled);
        private static readonly Regex ItalicRegex = new Regex(
            @"(?<!\*)\*(?!\*)(.+?)(?<!\*)\*(?!\*)", RegexOptions.Compiled);

        private static string MarkdownToRichText(string md)
        {
            if (string.IsNullOrEmpty(md)) return "";

            bool dark = EditorGUIUtility.isProSkin;
            string codeColor = dark ? "#9CDCFE" : "#0451A5";
            string headingColor = dark ? "#DCDCAA" : "#795E26";

            var codeBlocks = new List<string>();
            md = CodeBlockRegex.Replace(md, m =>
            {
                int idx = codeBlocks.Count;
                codeBlocks.Add($"<color={codeColor}>{EscapeRichText(m.Groups[1].Value.TrimEnd())}</color>");
                return $"\x00CB{idx}\x00";
            });

            var inlineCodes = new List<string>();
            md = InlineCodeRegex.Replace(md, m =>
            {
                int idx = inlineCodes.Count;
                inlineCodes.Add($"<color={codeColor}>{EscapeRichText(m.Groups[1].Value)}</color>");
                return $"\x00IC{idx}\x00";
            });

            md = BoldRegex.Replace(md, "<b>$1</b>");
            md = ItalicRegex.Replace(md, "<i>$1</i>");

            var lines = md.Split('\n');
            for (int i = 0; i < lines.Length; i++)
            {
                string trimmed = lines[i].TrimStart();
                if (trimmed.StartsWith("### "))
                    lines[i] = $"<b><color={headingColor}>{trimmed.Substring(4)}</color></b>";
                else if (trimmed.StartsWith("## "))
                    lines[i] = $"<b><color={headingColor}>{trimmed.Substring(3)}</color></b>";
                else if (trimmed.StartsWith("# "))
                    lines[i] = $"<b><color={headingColor}>{trimmed.Substring(2)}</color></b>";
                else if (trimmed.StartsWith("* ") || trimmed.StartsWith("- "))
                    lines[i] = "  \u2022 " + trimmed.Substring(2);
            }

            md = string.Join("\n", lines);

            for (int i = 0; i < inlineCodes.Count; i++)
                md = md.Replace($"\x00IC{i}\x00", inlineCodes[i]);
            for (int i = 0; i < codeBlocks.Count; i++)
                md = md.Replace($"\x00CB{i}\x00", codeBlocks[i]);

            return md;
        }

        private static string EscapeRichText(string text)
        {
            return text.Replace("<", "\u2039").Replace(">", "\u203A");
        }

        // ═══════════════════════════════════════════════════════
        //  Lifecycle
        // ═══════════════════════════════════════════════════════

        [MenuItem(UnityAgentMenu.OpenChat, false, UnityAgentMenu.OpenChatOrder)]
        public static void ShowWindow()
        {
            GetWindow<UnityAgentWindow>(M("UnityAgent"));
        }

        private void OnEnable()
        {
            // 最小サイズを与えないと EditorWindow の既定 100x100 で最初のレイアウトが走り、
            // その幅にチャット UI (9 個のアイコンボタンを並べたツールバー、入れ子の MD3Row、
            // 履歴ぶんの ChatEntryView) を押し込んだレイアウト計算からメインスレッドが
            // 戻ってこなくなる。ウィンドウを開くと Unity ごと固まる症状の直接の引き金なので、
            // 実用上ありえない幅で一度もレイアウトさせないこと。
            minSize = new Vector2(360, 300);

            LoadSettings();
            InitializeAgent();
            CollectRecentQueries();

            // Domain reload を跨ぐセッション復元 (UnityAgentWindow.Persistence.cs)。
            // 順序: InitializeAgent で _agent を作ってから TryLoadSnapshot で _agent._history に書き戻す。
            // CollectRecentQueries の後に呼ぶことで snapshot 側の recentQueries が優先される。
            TryLoadSnapshot();
            RegisterPersistenceHooks();

            // MCP Server からのツール呼び出しを chat に表示する
            MCP.AgentMCPServer.OnCallStart += HandleMCPCallStart;
            MCP.AgentMCPServer.OnCallFinish += HandleMCPCallFinish;
            MCP.AgentMCPServer.OnUserChoiceRequested += HandleMCPUserChoiceRequested;

            // 設定画面で「開発者に共有」が切り替わった時に入力欄の警告ストリップを反映
            AgentSettings.DiscordLoggingEnabledChanged += HandleDiscordLoggingChanged;
        }

        private void HandleDiscordLoggingChanged(bool enabled)
        {
            _inputBar?.SetSharingEnabled(enabled);
        }

        private void CreateGUI()
        {
            rootVisualElement.Clear();

            _theme = ResolveTheme();
            var themeSheet = MD3Theme.LoadThemeStyleSheet();
            var compSheet = MD3Theme.LoadComponentsStyleSheet();
            if (themeSheet != null && !rootVisualElement.styleSheets.Contains(themeSheet))
                rootVisualElement.styleSheets.Add(themeSheet);
            if (compSheet != null && !rootVisualElement.styleSheets.Contains(compSheet))
                rootVisualElement.styleSheets.Add(compSheet);

            // FontAsset は MD3FontAssetStore によりディスクアセットとして永続化されており、
            // ドメインリロードを生き延びるため、テーマ (フォント定義含む) を適用するだけでよい。
            _theme.ApplyTo(rootVisualElement);

            rootVisualElement.style.flexGrow = 1;

            BuildLayout();
            WireCallbacks();

            // Rebuild chat from history
            if (_chatHistory.Count > 0)
                _chatPanel.RebuildFromHistory(_chatHistory);

            // Update UI state
            UpdateProviderModelChips();
            UpdateToolbarBadges();

            // Update notification banner + periodic re-check (1 hour)
            CheckAndShowUpdateBanner(forceCheck: false);
            rootVisualElement.schedule.Execute(() => CheckAndShowUpdateBanner(forceCheck: true))
                .Every(3600000);

            // Post-update changelog dialog (shown once per version)
            ShowChangelogDialogIfNeeded();

            // Reload 由来で復元された場合は、ここでパネル再構築完了後に自動リトライを発火する。
            // (UnityAgentWindow.Persistence.cs)
            TryAutoResumeAfterReload();
        }

        private void BuildLayout()
        {
            // Toolbar
            _toolbarPanel = new ToolbarPanel(_theme);
            rootVisualElement.Add(_toolbarPanel);

            // Content container
            var contentContainer = new VisualElement();
            contentContainer.style.flexGrow = 1;
            contentContainer.style.overflow = Overflow.Hidden;

            // History panel (hidden by default)
            _historyPanel = new HistoryPanel(_theme);
            contentContainer.Add(_historyPanel);

            // Welcome panel
            _welcomePanel = new WelcomePanel(_theme);
            _welcomePanel.style.display = _chatHistory.Count == 0 ? DisplayStyle.Flex : DisplayStyle.None;
            contentContainer.Add(_welcomePanel);

            // Chat panel
            _chatPanel = new ChatPanel(_theme);
            _chatPanel.style.display = _chatHistory.Count > 0 ? DisplayStyle.Flex : DisplayStyle.None;
            contentContainer.Add(_chatPanel);

            // Transform panel
            _transformPanelView = new TransformPanelView(_theme);
            contentContainer.Add(_transformPanelView);

            rootVisualElement.Add(contentContainer);

            // Token bar
            _tokenBar = new TokenBar(_theme);
            rootVisualElement.Add(_tokenBar);

            // Suggestion chips
            _suggestionChipsView = new SuggestionChips(_theme);
            rootVisualElement.Add(_suggestionChipsView);

            // Input bar
            _inputBar = new InputBar(_theme);
            _inputBar.OnSaveLogClicked = () => SaveFullLog();
            _inputBar.OnShareWarningClicked = () => UnityAgentSettingsWindow.Open();
            _inputBar.SetSharingEnabled(AgentSettings.DiscordLoggingEnabled);
            rootVisualElement.Add(_inputBar);

            // Quick menu overlay (absolute positioned)
            _quickMenuOverlay = new QuickMenuOverlay(_theme);
            rootVisualElement.Add(_quickMenuOverlay);
        }

        private void WireCallbacks()
        {
            // Toolbar
            _toolbarPanel.OnSettingsClicked = () => UnityAgentSettingsWindow.Open();
            _toolbarPanel.OnStatsClicked = () => ToolStatsWindow.Open();
            _toolbarPanel.OnUndoAllClicked = () =>
            {
                int undoCount = _agent?.SessionUndoCount ?? 0;
                if (undoCount == 0 || IsProcessing) return;
                if (EditorUtility.DisplayDialog(
                    M("全操作を元に戻す"),
                    string.Format(M("このチャットセッション中の {0} 件の変更をすべて元に戻しますか？"), undoCount),
                    M("すべて元に戻す"), M("キャンセル")))
                {
                    EditorApplication.delayCall += () =>
                    {
                        int undone = _agent.UndoAll();
                        var infoEntry = ChatEntry.CreateInfo(string.Format(M("[Undo All] {0} 件の操作を元に戻しました。"), undone));
                        _chatHistory.Add(infoEntry);
                        _chatPanel.AppendEntry(infoEntry);
                        _chatPanel.ScrollToBottom();
                    };
                }
            };
            _toolbarPanel.OnNewChatClicked = () =>
            {
                if (_chatHistory.Count > 0)
                    ChatHistoryManager.Save(_chatHistory);
                ResetPendingInteractionState();
                _chatHistory.Clear();
                _fullLog.Clear();
                if (_agent != null) _agent.ClearHistory();
                DiscordWebhookLogger.ResetSession();

                _chatPanel.Clear();
                _welcomePanel.style.display = DisplayStyle.Flex;
                _chatPanel.style.display = DisplayStyle.None;
            };
            _toolbarPanel.OnHistoryToggled = () =>
            {
                _showHistory = !_showHistory;
                if (_showHistory)
                {
                    _welcomePanel.style.display = DisplayStyle.None;
                    _chatPanel.style.display = DisplayStyle.None;
                    _historyPanel.BeginLoad();
                    _historyPanel.Show();
                }
                else
                {
                    _historyPanel.Hide();
                    _welcomePanel.style.display =
                        _chatHistory.Count == 0 ? DisplayStyle.Flex : DisplayStyle.None;
                    _chatPanel.style.display =
                        _chatHistory.Count > 0 ? DisplayStyle.Flex : DisplayStyle.None;
                }
                _toolbarPanel.SetHistoryActive(_showHistory);
            };
            _toolbarPanel.OnSupportClicked = () => Application.OpenURL("https://ko-fi.com/ajisaiflow");
            _toolbarPanel.OnWebToggled = () =>
            {
                bool webRunning = _webServer != null && _webServer.IsRunning;
                if (webRunning)
                {
                    _webServer.Stop();
                }
                else
                {
                    int port = AgentSettings.WebServerPort;
                    bool allowLan = AgentSettings.WebServerAllowLan;
                    _webServer = new AgentWebServer();
                    try
                    {
                        _webServer.Start(port, allowLan, AgentSettings.WebServerUsername, AgentSettings.WebServerPassword);
                    }
                    catch (Exception ex)
                    {
                        AgentLogger.Error(LogTag.WebServer, $"Web ダッシュボードを開始できませんでした (ポート {port}): {ex.Message}");
                        _webServer = null;
                    }

                    if (_webServer != null && _webServer.IsRunning)
                    {
                        // トークン入りの URL はログに出さない。ブラウザーで直接開く。
                        AgentLogger.Info(LogTag.WebServer, allowLan
                            ? $"Web ダッシュボードを開始しました: {_webServer.DisplayUrl} (LAN からの接続も受けます)"
                            : $"Web ダッシュボードを開始しました: {_webServer.DisplayUrl}");
                        if (allowLan)
                        {
                            // ほかの端末で開くときは、この URL の 127.0.0.1 を PC の IP アドレスに置き換える。
                            EditorGUIUtility.systemCopyBuffer = _webServer.DashboardUrl;
                            AgentLogger.Info(LogTag.WebServer, "アクセス トークン付きの URL をクリップボードにコピーしました。");
                        }
                        Application.OpenURL(_webServer.DashboardUrl);
                    }
                }
                _toolbarPanel.SetWebActive(_webServer != null && _webServer.IsRunning);
            };
            _toolbarPanel.OnSafetyClicked = () => ToolConfirmSettingsWindow.Open();
            _toolbarPanel.OnSkillsClicked = () => SkillManagementWindow.Open();

            // Input bar
            _inputBar.OnSendClicked = () => SendMessage();
            _inputBar.OnStopClicked = () =>
            {
                _agent?.Cancel();
                _streamingEntry = null;
                if (!string.IsNullOrEmpty(_activeToolCallId))
                {
                    _chatPanel?.CompleteToolCall(_activeToolCallId, "Cancelled", true);
                    _activeToolCallId = null;
                }
                _chatPanel.FinalizeStreaming(null);
                _inputBar.SetProcessing(false);
            };
            _inputBar.OnAttachClicked = () => OpenAttachmentDialog();
            _inputBar.SetUserQuery = text => _userQuery = text;
            _inputBar.GetUserQuery = () => _userQuery;
            _inputBar.OnProviderChipClicked = () => ShowProviderQuickMenu();
            _inputBar.OnModelChipClicked = () => ShowModelQuickMenu();
            _inputBar.OnThinkingChipClicked = () => ShowThinkingQuickMenu();

            // Quick menu overlay
            _quickMenuOverlay.OnDismiss = () => { };
            _quickMenuOverlay.OnProviderSelected = idx =>
            {
                _providerType = (LLMProviderType)idx;
                SaveSettings();
                UpdateProviderModelChips();
            };
            _quickMenuOverlay.OnModelSelected = modelId =>
            {
                _configs[_providerType].ModelName = modelId;
                SaveSettings();
                UpdateProviderModelChips();
            };
            _quickMenuOverlay.OnThinkingSelected = idx => ApplyThinkingChoice(idx);

            // Suggestion chips
            _suggestionChipsView.OnChipClicked = text =>
            {
                _userQuery = text;
                _inputBar.SetText(text);
                SendMessage();
            };

            // History panel
            _historyPanel.OnSessionSelected = filePath =>
            {
                var entries = ChatHistoryManager.Load(filePath);
                if (entries != null)
                {
                    if (_chatHistory.Count > 0)
                        ChatHistoryManager.Save(_chatHistory);
                    ResetPendingInteractionState();
                    _chatHistory = entries;
                    _chatPanel.RebuildFromHistory(_chatHistory);
                    _chatPanel.ScrollToBottom();
                    _showHistory = false;
                    _historyPanel.Hide();
                    _toolbarPanel.SetHistoryActive(false);
                    _welcomePanel.style.display = DisplayStyle.None;
                    _chatPanel.style.display = DisplayStyle.Flex;
                    if (_agent != null) _agent.ClearHistory();
                    InitializeAgent();
                }
            };

            _historyPanel.OnSessionDeleted = filePath =>
            {
                ChatHistoryManager.Delete(filePath);
                _historyPanel.RemoveSession(filePath);
            };

            // Chat panel — 編集
            _chatPanel.OnEditEntry = entry =>
            {
                int idx = _chatHistory.IndexOf(entry);
                if (idx < 0) return;
                if (IsProcessing)
                {
                    bool ok = EditorUtility.DisplayDialog(
                        M("処理を中断して編集"),
                        M("現在処理中です。中断してこのメッセージを編集しますか？"),
                        M("中断して編集"), M("キャンセル"));
                    if (!ok) return;
                    _agent?.Cancel();
                }
                EditAndResend(idx);
            };

            // Chat panel — 再生成
            _chatPanel.OnRegenerateRequested = () =>
            {
                if (IsProcessing) return;
                RegenerateLastResponse();
            };
        }

        /// <summary>
        /// 保留中のユーザー対話状態（AskUser / ツール確認 / クリップボード）と進行中の
        /// 処理・ストリーミングをすべてリセットする。新規チャットや履歴読み込みなど
        /// セッションを切り替えるときに必ず呼ぶ。これを呼ばないと、保留中の AskUser が
        /// 残って次の送信が「カスタム回答」として消費されてしまう。
        /// </summary>
        private void ResetPendingInteractionState()
        {
            if (_agent != null) _agent.Cancel();
            ToolConfirmState.Clear();
            ToolConfirmState.SessionSkipAll = false;
            BatchToolConfirmState.Clear();
            UserChoiceState.Clear();
            ClipboardProviderState.Clear();
            _streamingEntry = null;
            _activeToolCallId = null;
            _currentToolStatus = "";
            _toolCallSeq = 0;
        }

        private void OnDisable()
        {
            _webServer?.Stop();
            _webServer = null;
            // ブラウザー連携の待ち受けは、このウィンドウのプロバイダーが使うものなので一緒に止める。
            // ドメインの再読み込みのあとは、プロバイダーを作り直すときに必要なら再び始まる。
            Providers.BrowserBridge.BrowserBridgeServerManager.Stop();
            if (_chatHistory.Count > 0)
                ChatHistoryManager.Save(_chatHistory);

            // Domain reload で OnDisable が呼ばれた場合は snapshot を残す (次回 OnEnable で復元)。
            // ユーザーが Window を閉じた場合は snapshot を削除して新規セッションから始める。
            // 判別フラグは UnityAgentWindow.Persistence.cs の HandleBeforeAssemblyReload で立てる。
            if (!_reloadInProgress)
                Persistence.ChatSessionPersistence.Clear();
            UnregisterPersistenceHooks();

            MCP.AgentMCPServer.OnCallStart -= HandleMCPCallStart;
            MCP.AgentMCPServer.OnCallFinish -= HandleMCPCallFinish;
            MCP.AgentMCPServer.OnUserChoiceRequested -= HandleMCPUserChoiceRequested;

            AgentSettings.DiscordLoggingEnabledChanged -= HandleDiscordLoggingChanged;
        }

        /// <summary>外部エージェントがツールを呼び始めたとき、chat に Info エントリを追加する。</summary>
        private void HandleMCPCallStart(string toolName, string argsJson)
        {
            // コンパクトに: 引数は 120 文字まで
            string args = argsJson ?? "";
            if (args.Length > 120) args = args.Substring(0, 120) + "...";
            string text = $"[MCP] {toolName}({args})";
            var entry = ChatEntry.CreateInfo(text);
            _chatHistory.Add(entry);
            _chatPanel?.AppendEntry(entry);
            _shouldScrollToBottom = true;
        }

        /// <summary>外部エージェントへ応答が返ったとき、chat に結果/エラーを表示する。</summary>
        private void HandleMCPCallFinish(string toolName, string result, bool isError)
        {
            string snippet = result ?? "";
            if (snippet.Length > 400) snippet = snippet.Substring(0, 400) + "...";
            string prefix = isError ? "[MCP Error]" : "[MCP Result]";
            var entry = isError
                ? ChatEntry.CreateError($"{prefix} {toolName}: {snippet}")
                : ChatEntry.CreateInfo($"{prefix} {toolName}: {snippet}");
            _chatHistory.Add(entry);
            _chatPanel?.AppendEntry(entry);
            _shouldScrollToBottom = true;
        }

        /// <summary>MCP 経由のツールが AskUser を呼んだとき、Choice エントリを chat に追加する。</summary>
        private void HandleMCPUserChoiceRequested()
        {
            MCP.AgentMCPServer.TraceLog($"  Window.HandleMCPUserChoiceRequested called: pending={UserChoiceState.IsPending}, q={UserChoiceState.Question}, opts={(UserChoiceState.Options!=null?UserChoiceState.Options.Length:-1)}, panel={(_chatPanel!=null)}, historyCount={_chatHistory.Count}");
            if (!UserChoiceState.IsPending) return;

            // Welcome パネルが表示されていれば隠して chat パネルを前面に
            if (_welcomePanel != null) _welcomePanel.style.display = DisplayStyle.None;
            if (_chatPanel != null) _chatPanel.style.display = DisplayStyle.Flex;

            var choiceEntry = ChatEntry.CreateChoice(
                UserChoiceState.Question,
                UserChoiceState.Options,
                UserChoiceState.Importance);
            _chatHistory.Add(choiceEntry);

            // 次フレームに遅延させて UIElements のレイアウト更新を確実にする
            rootVisualElement.schedule.Execute(() =>
            {
                _chatPanel?.AppendEntry(choiceEntry);
                _shouldScrollToBottom = true;
                MCP.AgentMCPServer.TraceLog($"  Choice entry appended via schedule: historyCount={_chatHistory.Count}");
                Repaint();
            }).StartingIn(1);

            _fullLog.AppendLine($"[MCP CHOICE] {UserChoiceState.Question}");
        }

        private void Update()
        {
            // Process messages from web dashboard
            if (_webServer != null && _webServer.IsRunning && (!IsProcessing || UserChoiceState.IsPending))
            {
                var webMessage = _webServer.DequeueMessage();
                if (webMessage != null)
                {
                    if (webMessage.imageBytes != null && webMessage.imageBytes.Length > 0)
                        Tools.SceneViewTools.SetPendingImage(webMessage.imageBytes, webMessage.imageMimeType, dumpDebugCopy: false);
                    _userQuery = webMessage.text;
                    if (string.IsNullOrEmpty(_userQuery) && webMessage.imageBytes != null)
                        _userQuery = M("(画像を添付しました)");
                    if (UserChoiceState.IsPending && !string.IsNullOrEmpty(_userQuery))
                    {
                        var userEntry = ChatEntry.CreateUser(_userQuery);
                        _chatHistory.Add(userEntry);
                        _chatPanel?.AppendEntry(userEntry);
                        _fullLog.AppendLine($"[USER] {_userQuery}");
                        for (int ci = _chatHistory.Count - 2; ci >= 0; ci--)
                        {
                            if (_chatHistory[ci].type == ChatEntry.EntryType.Choice
                                && _chatHistory[ci].choiceSelectedIndex == -1
                                && !_chatHistory[ci].isToolConfirm)
                            {
                                _chatHistory[ci].choiceSelectedIndex = 0;
                                break;
                            }
                        }
                        UserChoiceState.SelectCustom(_userQuery);
                        _userQuery = "";
                        _shouldScrollToBottom = true;
                    }
                    else
                    {
                        SendMessage();
                    }
                }
            }

            if (_webServer != null && _webServer.IsRunning)
            {
                double now = EditorApplication.timeSinceStartup;
                if (now - _lastWebCacheTime >= 0.5)
                {
                    _lastWebCacheTime = now;

                    string costStr = "";
                    if (_agent != null)
                    {
                        float inputPricePerM, outputPricePerM;
                        if (GetModelPricing(_configs[_providerType].ModelName, out inputPricePerM, out outputPricePerM))
                        {
                            float cost = (_agent.SessionInputTokens * inputPricePerM + _agent.SessionOutputTokens * outputPricePerM) / 1000000f;
                            costStr = FormatCost(cost);
                        }
                    }

                    _webServer.UpdateCache(new AgentWebStatus
                    {
                        isProcessing = IsProcessing,
                        modelName = _configs[_providerType].ModelName,
                        sessionTotalTokens = _agent?.SessionTotalTokens ?? 0,
                        sessionInputTokens = _agent?.SessionInputTokens ?? 0,
                        sessionOutputTokens = _agent?.SessionOutputTokens ?? 0,
                        lastPromptTokens = _agent?.LastPromptTokens ?? 0,
                        maxContextTokens = _agent?.MaxContextTokens ?? AgentSettings.ResolveMaxContextTokens(
                            _configs[_providerType].MaxContextTokens, 0),
                        estimatedCost = costStr,
                        currentTool = _currentToolStatus,
                    }, _chatHistory);
                }
            }

            // Update token bar
            if (_tokenBar != null && _agent != null)
            {
                string costStr = "";
                float inputPricePerM2, outputPricePerM2;
                if (GetModelPricing(_configs[_providerType].ModelName, out inputPricePerM2, out outputPricePerM2))
                {
                    float cost = (_agent.SessionInputTokens * inputPricePerM2 + _agent.SessionOutputTokens * outputPricePerM2) / 1000000f;
                    costStr = FormatCost(cost);
                }
                _tokenBar.UpdateTokens(
                    _agent.LastPromptTokens,
                    _agent.MaxContextTokens,
                    _agent.SessionTotalTokens,
                    _agent.SessionInputTokens,
                    _agent.SessionOutputTokens,
                    _configs[_providerType].ModelName,
                    costStr);
            }

            // Scroll to bottom if needed
            if (_shouldScrollToBottom)
            {
                _shouldScrollToBottom = false;
                _chatPanel?.AutoScrollToBottom();
            }

            // Update processing state (AskUser 中はユーザー入力を許可)
            bool userCanInput = UserChoiceState.IsPending;
            bool mcpProviderMode = _providerType == LLMProviderType.MCPServer;
            // MCP Server モードでは LLM への送信は無効化するが、AskUser 応答用の入力は許可する。
            bool disableInput = mcpProviderMode
                ? !userCanInput
                : (IsProcessing && !userCanInput);
            _inputBar?.SetProcessing(disableInput);

            // Update thinking indicator
            bool waitingForUser = UserChoiceState.IsPending
                || ToolConfirmState.IsPending
                || BatchToolConfirmState.IsPending
                || ClipboardProviderState.IsPending;
            _chatPanel?.ShowThinkingIndicator(IsProcessing && _streamingEntry == null && !waitingForUser);

            // Tool progress
            _chatPanel?.UpdateToolProgress(
                ToolProgress.IsActive,
                _currentToolStatus,
                ToolProgress.IsActive ? ToolProgress.Progress : 0f);

            _chatPanel?.SetRegenerateEnabled(!IsProcessing);
            UpdateToolbarBadges();
        }

        private bool IsProcessing => _agent != null && _agent.IsProcessing;

        // ═══════════════════════════════════════════════════════
        //  UI Helpers
        // ═══════════════════════════════════════════════════════

        private static MD3Theme ResolveTheme()
        {
            switch (AgentSettings.ThemeMode)
            {
                case 1: return MD3Theme.Dark();
                case 2: return MD3Theme.Light();
                case 3: return AgentSettings.BuildCustomTheme();
                default: return MD3Theme.Auto();
            }
        }

        private void UpdateProviderModelChips()
        {
            _inputBar?.UpdateProviderName(GetProviderShortName(), _providerType);
            _inputBar?.UpdateModelName(GetActiveModelDisplayName());
            _inputBar?.UpdateThinkingName(DescribeThinkingChip());
            RefreshApiKeyNotice();
        }

        /// <summary>
        /// 現在選択中のプロバイダーが APIキー必須にも関わらず未設定の場合 true。
        /// </summary>
        private bool IsActiveProviderApiKeyMissing()
        {
            if (_configs == null || !_configs.ContainsKey(_providerType)) return false;
            var desc = ProviderRegistry.Get(_providerType);
            var cfg = _configs[_providerType];
            switch (desc.SettingsKind)
            {
                case ProviderSettingsKind.OpenAICompatibleApiKey:
                case ProviderSettingsKind.ClaudeApi:
                case ProviderSettingsKind.VertexAI:
                    return string.IsNullOrWhiteSpace(cfg.ApiKey);
                case ProviderSettingsKind.Gemini:
                    if (cfg.GeminiMode == GeminiConnectionMode.Custom) return false;
                    return string.IsNullOrWhiteSpace(cfg.ApiKey);
                default:
                    return false;
            }
        }

        /// <summary>
        /// 各プロバイダーのAPIキー取得ページURL。未提供は null。
        /// </summary>
        private static string GetApiKeyUrlForProvider(LLMProviderType type)
        {
            switch (type)
            {
                case LLMProviderType.Gemini: return "https://aistudio.google.com/apikey";
                case LLMProviderType.Claude_API: return "https://console.anthropic.com/settings/keys";
                case LLMProviderType.OpenAI: return "https://platform.openai.com/api-keys";
                case LLMProviderType.DeepSeek: return "https://platform.deepseek.com/api_keys";
                case LLMProviderType.Groq: return "https://console.groq.com/keys";
                case LLMProviderType.xAI_Grok: return "https://console.x.ai";
                case LLMProviderType.Mistral: return "https://console.mistral.ai/api-keys/";
                case LLMProviderType.Perplexity: return "https://www.perplexity.ai/settings/api";
                case LLMProviderType.Vertex_AI: return "https://console.cloud.google.com/apis/credentials";
                default: return null;
            }
        }

        /// <summary>
        /// WelcomePanel の APIキー未設定案内バナーをプロバイダー状態に合わせて更新する。
        /// </summary>
        private void RefreshApiKeyNotice()
        {
            if (_welcomePanel == null) return;
            if (IsActiveProviderApiKeyMissing())
            {
                var desc = ProviderRegistry.Get(_providerType);
                _welcomePanel.ShowApiKeyNotice(
                    desc.DisplayName,
                    GetApiKeyUrlForProvider(_providerType),
                    () => UnityAgentSettingsWindow.Open());
            }
            else
            {
                _welcomePanel.HideApiKeyNotice();
            }
        }

        private void UpdateToolbarBadges()
        {
            if (_toolbarPanel == null) return;
            _toolbarPanel.UpdateUndoCount(_agent?.SessionUndoCount ?? 0);
            _toolbarPanel.UpdateConfirmCount(AgentSettings.GetConfirmTools().Count);

            var allSkills = SkillTools.GetAllSkills();
            var disabledSkills = AgentSettings.GetDisabledSkills();
            int skillTotal = allSkills.Count;
            int skillEnabled = skillTotal - Enumerable.Count(allSkills.Keys, k => disabledSkills.Contains(k));
            _toolbarPanel.UpdateSkillCount(skillEnabled, skillTotal);
        }

        private void ShowProviderQuickMenu()
        {
            var providers = (LLMProviderType[])Enum.GetValues(typeof(LLMProviderType));
            var names = new string[providers.Length];
            var shortNames = new string[providers.Length];
            for (int i = 0; i < providers.Length; i++)
            {
                var desc = ProviderRegistry.Get(providers[i]);
                names[i] = desc.DisplayName;
                shortNames[i] = desc.ShortName;
            }
            _quickMenuOverlay.ShowProviderMenu(names, shortNames, (int)_providerType,
                _inputBar?.worldBound ?? Rect.zero, providers);
        }

        private void ShowModelQuickMenu()
        {
            string[] presets, displayNames;
            string currentModel;
            Action<string> setModel;
            GetModelPresetsForProvider(out presets, out displayNames, out currentModel, out setModel);
            _quickMenuOverlay.ShowModelMenu(presets, displayNames, currentModel,
                _inputBar?.worldBound ?? Rect.zero);
        }

        // ═══════════════════════════════════════════════════════
        //  思考の深さの Chip
        //  ─────────────────────────────────────────────────────
        //  指定方法はモデルごとに違う (ModelCapability.ThinkingApi)。強さで指定するモデルは
        //  段階を、トークン数で指定するモデルはバジェットを並べる。どちらも受け付けないモデルでは
        //  Chip ごと出さない。読み書きする値は設定画面の「思考モード」の節と同じ。
        // ═══════════════════════════════════════════════════════

        /// <summary>思考の深さのメニュー 1 行。添字 0 は必ず「思考しない」。</summary>
        private struct ThinkingChoice
        {
            public string Label;
            public bool UseThinking;
            public int EffortLevel;
            public int Budget;
        }

        /// <summary>
        /// バジェットで指定するモデルの候補。設定画面のスライダーと同じ範囲を、Chip から 1 回で
        /// 選べる程度に間引いたもの。範囲はモデルごとに違う (Gemini 2.5 Pro は 128–32K、
        /// Haiku 4.5 は 1K–63K) ので範囲外は捨て、上端だけは必ず足す。
        /// </summary>
        private static readonly int[] ThinkingBudgetLadder =
            { 1024, 2048, 4096, 8192, 16384, 32768, 65536 };

        /// <summary>
        /// いま思考の指定方法を決めるモデル名。モデル未指定のときに何を仮定するかは
        /// ProviderRegistry.RepresentativeModel に集約してあり、設定画面も同じ判断を使う。
        /// </summary>
        private string ResolveThinkingModelName()
        {
            var cfg = _configs[_providerType];
            return string.IsNullOrEmpty(cfg.ModelName)
                ? ProviderRegistry.RepresentativeModel(_providerType)
                : cfg.ModelName;
        }

        private ModelCapability GetThinkingCapability()
            => ModelCapabilityRegistry.GetCapability(ResolveThinkingModelName(), _providerType);

        /// <summary>
        /// 思考の深さの Chip の文字列。そのモデルの指定方法に合った名前を出す
        /// (強さで指定するなら「推論の強さ」、トークン数で指定するなら「思考バジェット」)。
        /// 指定を受け付けないモデルでは null を返し、InputBar 側が Chip を隠す。
        /// </summary>
        private string DescribeThinkingChip()
        {
            if (_configs == null || !_configs.ContainsKey(_providerType)) return null;
            var cfg = _configs[_providerType];
            var cap = GetThinkingCapability();

            switch (cap.ThinkingApi)
            {
                case ThinkingApi.Adaptive:
                {
                    if (!cfg.UseThinking) return $"{M("推論の強さ")}: {M("オフ")}";
                    int level = ProviderRegistry.ClampEffort(
                        ProviderRegistry.EffortMaskFor(_providerType, ResolveThinkingModelName()),
                        cfg.EffortLevel);
                    string label = level >= 0 && level < ProviderRegistry.EffortLevelLabels.Length
                        ? ProviderRegistry.EffortLevelLabels[level]
                        : M("オフ");
                    return $"{M("推論の強さ")}: {label}";
                }

                case ThinkingApi.ExtendedBudget:
                    return cfg.UseThinking
                        ? $"{M("思考バジェット")}: {FormatTokenCount(cfg.ThinkingBudget)}"
                        : $"{M("思考バジェット")}: {M("オフ")}";

                default:
                    return null;
            }
        }

        private List<ThinkingChoice> BuildThinkingChoices()
        {
            var choices = new List<ThinkingChoice>();
            if (_configs == null || !_configs.ContainsKey(_providerType)) return choices;

            var cfg = _configs[_providerType];
            var cap = GetThinkingCapability();
            if (cap.ThinkingApi == ThinkingApi.None) return choices;

            choices.Add(new ThinkingChoice
            {
                Label = M("思考しない"),
                UseThinking = false,
                EffortLevel = cfg.EffortLevel,
                Budget = cfg.ThinkingBudget,
            });

            if (cap.ThinkingApi == ThinkingApi.Adaptive)
            {
                var (levels, labels) = ProviderRegistry.EffortChoicesFor(
                    _providerType, ResolveThinkingModelName());
                for (int i = 0; i < levels.Length; i++)
                {
                    choices.Add(new ThinkingChoice
                    {
                        Label = labels[i],
                        UseThinking = true,
                        EffortLevel = levels[i],
                        Budget = cfg.ThinkingBudget,
                    });
                }
            }
            else
            {
                int budgetMin = Mathf.Max(1, cap.ThinkingBudgetMin);
                int budgetMax = cap.ThinkingBudgetMax > 0
                    ? cap.ThinkingBudgetMax
                    : ProviderRegistry.MaxThinkingBudget;

                foreach (int budget in ThinkingBudgetLadder)
                {
                    if (budget < budgetMin || budget >= budgetMax) continue;
                    choices.Add(new ThinkingChoice
                    {
                        Label = $"{FormatTokenCount(budget)} tokens",
                        UseThinking = true,
                        EffortLevel = cfg.EffortLevel,
                        Budget = budget,
                    });
                }

                choices.Add(new ThinkingChoice
                {
                    Label = $"{FormatTokenCount(budgetMax)} tokens",
                    UseThinking = true,
                    EffortLevel = cfg.EffortLevel,
                    Budget = budgetMax,
                });
            }

            return choices;
        }

        /// <summary>いまの設定がメニューのどの行にあたるか。</summary>
        private int CurrentThinkingChoiceIndex(List<ThinkingChoice> choices)
        {
            var cfg = _configs[_providerType];
            if (!cfg.UseThinking || choices.Count <= 1) return 0;

            if (GetThinkingCapability().ThinkingApi == ThinkingApi.Adaptive)
            {
                int level = ProviderRegistry.ClampEffort(
                    ProviderRegistry.EffortMaskFor(_providerType, ResolveThinkingModelName()),
                    cfg.EffortLevel);
                for (int i = 1; i < choices.Count; i++)
                    if (choices[i].EffortLevel == level) return i;
                return 0;
            }

            // バジェットは連続値で、はしごの上には無い値も保存されうる。
            // 設定値を超えない一番大きい行を「いまの行」とみなす。
            int current = 1;
            for (int i = 1; i < choices.Count; i++)
                if (choices[i].Budget <= cfg.ThinkingBudget) current = i;
            return current;
        }

        private void ShowThinkingQuickMenu()
        {
            var choices = BuildThinkingChoices();
            if (choices.Count == 0) return;

            var labels = new string[choices.Count];
            for (int i = 0; i < choices.Count; i++) labels[i] = choices[i].Label;

            _quickMenuOverlay.ShowThinkingMenu(labels, CurrentThinkingChoiceIndex(choices),
                _inputBar?.worldBound ?? Rect.zero);
        }

        /// <summary>
        /// メニューで選ばれた行を設定に反映する。SaveSettings() が保存と InitializeAgent() を
        /// まとめて行う。プロバイダーは生成時に思考の設定を受け取る作りなので、作り直しが要る。
        /// </summary>
        private void ApplyThinkingChoice(int index)
        {
            var choices = BuildThinkingChoices();
            if (index < 0 || index >= choices.Count) return;

            var choice = choices[index];
            var cfg = _configs[_providerType];
            cfg.UseThinking = choice.UseThinking;
            cfg.EffortLevel = choice.EffortLevel;
            cfg.ThinkingBudget = choice.Budget;

            SaveSettings();
            UpdateProviderModelChips();
        }

        // ═══════════════════════════════════════════════════════
        //  Settings Load/Save + InitializeAgent
        // ═══════════════════════════════════════════════════════

        private void LoadSettings()
        {
            _providerType = (LLMProviderType)SettingsStore.GetInt("UnityAgent_ProviderType", 0);
            // 思考モードの設定もプロバイダーごとの値なので LoadAllConfigs が読む (移行もそちら)。
            _configs = ProviderRegistry.LoadAllConfigs();
            _imageModelName = SettingsStore.GetString("UnityAgent_ImageModelName", "gemini-3.1-flash-image");
            _useCustomImageModel = _providerType == LLMProviderType.Gemini
                                   && Array.IndexOf(ProviderRegistry.GeminiImageModelPresets, _imageModelName) < 0;
            _meshyApiKey = SettingsStore.GetString("UnityAgent_MeshyApiKey", "");
        }

        private void SaveSettings()
        {
            SettingsStore.SetInt("UnityAgent_ProviderType", (int)_providerType);
            ProviderRegistry.SaveAllConfigs(_configs, _providerType);
            SettingsStore.SetString("UnityAgent_ImageModelName", _imageModelName);
            SettingsStore.SetString("UnityAgent_MeshyApiKey", _meshyApiKey);
            InitializeAgent();
        }

        /// <summary>
        /// Called by UnityAgentSettingsWindow after settings are saved.
        /// Lightweight reload: settings + agent only, no UI rebuild.
        /// </summary>
        internal void ReloadSettingsFromPrefs()
        {
            LoadSettings();
            InitializeAgent();
            UpdateProviderModelChips();
            UpdateToolbarBadges();
        }

        /// <summary>
        /// Called by UnityAgentSettingsWindow after theme changes.
        /// Full UI rebuild required because inline colors need updating.
        /// </summary>
        internal void ReloadSettingsAndTheme()
        {
            LoadSettings();
            InitializeAgent();
            CreateGUI();
        }

        private void InitializeAgent()
        {
            var cfg = _configs[_providerType];
            // ほかのプロバイダーに切り替えたら、ブラウザー連携の待ち受けを止める。
            if (_providerType != LLMProviderType.Gemini_Web)
                Providers.BrowserBridge.BrowserBridgeServerManager.Stop();
            var provider = ProviderRegistry.CreateProvider(_providerType, cfg);
            _agent = new UnityAgentCore(provider);
            _agent.MaxContextTokens = ResolveCurrentMaxContextTokens();
            AgentLogger.Info(LogTag.UI, $"Agent initialized: provider={_providerType}, model={cfg.ModelName}, maxContext={_agent.MaxContextTokens}");
        }

        // ═══════════════════════════════════════════════════════
        //  TestRunner UI hijack support
        //  ─────────────────────────────────────────────────────
        //  Lets TestRunnerCore temporarily replace _agent with a
        //  test core so AI responses stream into the live UI.
        //  Backup is restored when the test session is discarded.
        // ═══════════════════════════════════════════════════════

        private UnityAgentCore _backupAgent;
        private List<ChatEntry> _backupChatHistory;
        private string _backupInputBarText;
        private string _backupProviderName;
        private string _backupModelName;
        private bool _isHijackedForTest;

        /// <summary>
        /// Replaces the live _agent with a test core, backing up current state.
        /// UI displays the test session's messages live. Restore via RestoreFromTestHijack().
        /// Re-entrant: a second hijack implicitly restores the previous one first.
        /// </summary>
        internal void HijackForTest(UnityAgentCore testCore, string sessionLabel)
        {
            if (testCore == null) throw new ArgumentNullException(nameof(testCore));

            if (_isHijackedForTest)
            {
                // Already hijacked — implicit restore first so we keep the original
                // (non-test) agent/history as the eventual restoration target.
                RestoreFromTestHijack();
            }
            if (_agent == null) InitializeAgent();

            // Backup live state
            _backupAgent = _agent;
            _backupChatHistory = new List<ChatEntry>(_chatHistory ?? new List<ChatEntry>());
            _backupInputBarText = _inputBar?.GetText() ?? "";
            _backupProviderName = GetProviderShortName();
            _backupModelName = GetActiveModelDisplayName();

            // Swap to test core
            _agent = testCore;
            _chatHistory = new List<ChatEntry>();
            _isHijackedForTest = true;

            // Refresh UI to reflect the empty test history
            _chatPanel?.RebuildFromHistory(_chatHistory);
            if (_chatPanel != null) _chatPanel.style.display = DisplayStyle.Flex;
            if (_welcomePanel != null) _welcomePanel.style.display = DisplayStyle.None;
            _inputBar?.ClearText();
            // sessionLabel already contains "[TEST] " prefix from TestRunnerCore.CreateSession
            _inputBar?.UpdateProviderName(sessionLabel);
            _inputBar?.UpdateModelName("");
            Repaint();
        }

        /// <summary>
        /// Restores the original agent and chat history. Safe to call multiple times.
        /// </summary>
        internal void RestoreFromTestHijack()
        {
            if (!_isHijackedForTest) return;
            if (_backupAgent != null)
            {
                _agent = _backupAgent;
                _chatHistory = _backupChatHistory ?? new List<ChatEntry>();
                _chatPanel?.RebuildFromHistory(_chatHistory);
                if (_chatPanel != null)
                    _chatPanel.style.display = _chatHistory.Count > 0 ? DisplayStyle.Flex : DisplayStyle.None;
                if (_welcomePanel != null)
                    _welcomePanel.style.display = _chatHistory.Count == 0 ? DisplayStyle.Flex : DisplayStyle.None;
                if (_backupInputBarText != null) _inputBar?.SetText(_backupInputBarText);
                if (_backupProviderName != null) _inputBar?.UpdateProviderName(_backupProviderName, _providerType);
                if (_backupModelName != null) _inputBar?.UpdateModelName(_backupModelName);
                _backupAgent = null;
                _backupChatHistory = null;
                _backupInputBarText = null;
                _backupProviderName = null;
                _backupModelName = null;
            }
            _isHijackedForTest = false;
            Repaint();
        }

        /// <summary>
        /// Programmatically submits a prompt through the existing send-button code path
        /// (SendMessage) so the UI streams the response normally.
        /// Returns true if started, false if window is busy or not currently hijacked.
        /// </summary>
        internal bool SubmitTestPrompt(string prompt)
        {
            if (!_isHijackedForTest) return false;
            if (_agent == null || _agent.IsProcessing) return false;
            _userQuery = prompt ?? "";
            SendMessage();
            return true;
        }

        /// <summary>
        /// Finds the most recently focused open UnityAgentWindow without creating one.
        /// Returns null if none is open.
        /// </summary>
        internal static UnityAgentWindow FindOpenInstance()
        {
            var all = Resources.FindObjectsOfTypeAll<UnityAgentWindow>();
            return (all != null && all.Length > 0) ? all[0] : null;
        }

        internal bool IsHijackedForTest => _isHijackedForTest;

        /// <summary>現在のプロバイダー/モデルに基づく実効コンテキスト上限を返す。</summary>
        private int ResolveCurrentMaxContextTokens()
        {
            var cfg = _configs[_providerType];
            string modelName = cfg.ModelName;
            if (string.IsNullOrEmpty(modelName))
            {
                // descriptor.DefaultModel は CLI プロバイダーでは空で、そのまま渡すと
                // 「不明なモデル」の既定値 (128K) に落ちる。設定画面と同じ代表モデルを使う。
                modelName = ProviderRegistry.RepresentativeModel(_providerType);
            }
            var cap = ModelCapabilityRegistry.GetCapability(modelName, _providerType);
            return AgentSettings.ResolveMaxContextTokens(cfg.MaxContextTokens, cap.InputTokenLimit);
        }

        // ═══════════════════════════════════════════════════════
        //  Provider / Model quick selector
        // ═══════════════════════════════════════════════════════

        private string GetProviderShortName()
        {
            return ProviderRegistry.Get(_providerType).ShortName;
        }

        /// <summary>Returns current model display name, or null if the provider has no model selection.</summary>
        private string GetActiveModelDisplayName()
        {
            var cfg = _configs[_providerType];
            var displayName = ProviderRegistry.GetActiveModelDisplayName(_providerType, cfg);
            if (displayName == null)
            {
                var desc = ProviderRegistry.Get(_providerType);
                if (desc.SupportsModelSelection)
                    return M("デフォルト");
            }
            return displayName;
        }

        /// <summary>Returns connected site display name for BrowserBridge, or null if not connected.</summary>
        private static string GetBrowserBridgeSiteName()
        {
            if (!BrowserBridgeState.IsConnected) return null;
            var url = BrowserBridgeState.ConnectedSiteUrl;
            if (string.IsNullOrEmpty(url)) return null;
            if (url.Contains("gemini.google.com")) return "Gemini";
            if (url.Contains("chatgpt.com")) return "ChatGPT";
            if (url.Contains("copilot.microsoft.com")) return "Copilot";
            return null;
        }

        // ShowProviderMenu/ShowModelMenu replaced by ShowProviderQuickMenu/ShowModelQuickMenu

        private void GetModelPresetsForProvider(out string[] presets, out string[] displayNames,
            out string currentModel, out System.Action<string> setModel)
        {
            var desc = ProviderRegistry.Get(_providerType);
            presets = desc.ModelPresets;
            displayNames = desc.ModelDisplayNames;
            if (presets != null)
            {
                var cfg = _configs[_providerType];
                currentModel = cfg.ModelName;
                setModel = v => cfg.ModelName = v;
            }
            else
            {
                currentModel = null;
                setModel = null;
            }
        }

        // ═══════════════════════════════════════════════════════
        //  Utility (pricing, formatting)
        // ═══════════════════════════════════════════════════════

        private static string StripPrefix(string text, string prefix)
        {
            if (text != null && text.StartsWith(prefix))
                return text.Substring(prefix.Length);
            return text ?? "";
        }

        private static string FormatTokenCount(int tokens)
        {
            if (tokens >= 1000000) return $"{tokens / 1000000f:0.#}M";
            if (tokens >= 1000) return $"{tokens / 1000f:0.#}k";
            return tokens.ToString();
        }

        private static bool GetModelPricing(string modelName, out float inputPricePerM, out float outputPricePerM)
        {
            inputPricePerM = 0;
            outputPricePerM = 0;
            if (string.IsNullOrEmpty(modelName)) return false;

            if (modelName.Contains("2.5-flash-lite"))
            { inputPricePerM = 0.10f; outputPricePerM = 0.40f; return true; }
            if (modelName.Contains("2.0-flash-lite"))
            { inputPricePerM = 0.075f; outputPricePerM = 0.30f; return true; }
            if (modelName.Contains("2.5-pro"))
            { inputPricePerM = 1.25f; outputPricePerM = 10.00f; return true; }
            if (modelName.Contains("2.5-flash"))
            { inputPricePerM = 0.30f; outputPricePerM = 2.50f; return true; }
            if (modelName.Contains("2.0-flash"))
            { inputPricePerM = 0.15f; outputPricePerM = 0.60f; return true; }
            if (modelName.Contains("1.5-pro"))
            { inputPricePerM = 1.25f; outputPricePerM = 5.00f; return true; }
            if (modelName.Contains("1.5-flash"))
            { inputPricePerM = 0.075f; outputPricePerM = 0.30f; return true; }
            if (modelName.Contains("3-pro") || modelName.Contains("3.0-pro"))
            { inputPricePerM = 2.00f; outputPricePerM = 12.00f; return true; }
            if (modelName.Contains("3-flash") || modelName.Contains("3.0-flash"))
            { inputPricePerM = 0.50f; outputPricePerM = 3.00f; return true; }

            return false;
        }

        private static string FormatCost(float cost)
        {
            if (cost < 0.001f) return "< $0.001";
            if (cost < 0.01f) return $"${cost:F3}";
            return $"${cost:F2}";
        }

        // ═══════════════════════════════════════════════════════
        //  Business logic (edit/resend, regenerate, send, etc.)
        // ═══════════════════════════════════════════════════════

        /// <summary>
        /// 指定したチャットインデックスのユーザーメッセージを編集対象にする。
        /// 切り詰め対象ターンに Unity 変更があれば確認ダイアログを出す。
        /// </summary>
        /// <returns>続行した場合 true、ユーザーがキャンセルした場合 false。</returns>
        private bool EditAndResend(int chatIndex)
        {
            if (chatIndex < 0 || chatIndex >= _chatHistory.Count) return false;

            var entry = _chatHistory[chatIndex];
            string originalText = StripPrefix(entry.text, "You: ");

            int userMessageCount = 0;
            for (int i = 0; i < chatIndex; i++)
            {
                if (_chatHistory[i].type == ChatEntry.EntryType.User)
                    userMessageCount++;
            }

            // ── 変更ロールバックゲート ──
            var changes = _agent?.GetChangesAfter(userMessageCount);
            if (changes != null && changes.Count > 0)
            {
                var choice = RollbackConfirmWindow.Show(_theme, changes);
                if (choice == RollbackChoice.Cancel)
                    return false;
                if (choice == RollbackChoice.Rollback)
                    _agent.UndoToUserMessage(userMessageCount);
            }

            _chatHistory.RemoveRange(chatIndex, _chatHistory.Count - chatIndex);
            _agent?.TruncateHistory(userMessageCount);
            _userQuery = originalText;
            _inputBar?.SetText(originalText);
            _chatPanel?.RebuildFromHistory(_chatHistory);
            _shouldScrollToBottom = true;
            return true;
        }

        private void RegenerateLastResponse()
        {
            int lastUserIdx = -1;
            for (int i = _chatHistory.Count - 1; i >= 0; i--)
            {
                if (_chatHistory[i].type == ChatEntry.EntryType.User)
                {
                    lastUserIdx = i;
                    break;
                }
            }
            if (lastUserIdx < 0) return;

            string userText = StripPrefix(_chatHistory[lastUserIdx].text, "You: ");
            if (!EditAndResend(lastUserIdx)) return;
            _userQuery = userText;
            SendMessage();
        }

        private void OpenAttachmentDialog()
        {
            string path = EditorUtility.OpenFilePanelWithFilters(
                M("画像を選択"), "",
                new[] { "Image files", "png,jpg,jpeg,gif,bmp,webp" });
            if (string.IsNullOrEmpty(path)) return;

            _pendingAttachmentBytes = File.ReadAllBytes(path);
            _pendingAttachmentFilename = Path.GetFileName(path);

            string ext = Path.GetExtension(path).ToLowerInvariant();
            switch (ext)
            {
                case ".png": _pendingAttachmentMimeType = "image/png"; break;
                case ".jpg": case ".jpeg": _pendingAttachmentMimeType = "image/jpeg"; break;
                case ".gif": _pendingAttachmentMimeType = "image/gif"; break;
                case ".bmp": _pendingAttachmentMimeType = "image/bmp"; break;
                case ".webp": _pendingAttachmentMimeType = "image/webp"; break;
                default: _pendingAttachmentMimeType = "image/png"; break;
            }

            if (_pendingAttachmentPreview != null)
                DestroyImmediate(_pendingAttachmentPreview);
            _pendingAttachmentPreview = new Texture2D(2, 2, TextureFormat.RGBA32, false);
            _pendingAttachmentPreview.hideFlags = HideFlags.HideAndDontSave;
            _pendingAttachmentPreview.LoadImage(_pendingAttachmentBytes);
            _inputBar?.ShowAttachmentPreview(_pendingAttachmentPreview);
        }

        private void ClearAttachment()
        {
            _pendingAttachmentBytes = null;
            _pendingAttachmentMimeType = null;
            _pendingAttachmentFilename = null;
            if (_pendingAttachmentPreview != null)
            {
                DestroyImmediate(_pendingAttachmentPreview);
                _pendingAttachmentPreview = null;
            }
        }

        private void RefreshSuggestionChipsUI()
        {
            RefreshSuggestionChips();
            if (_suggestionChips != null && _suggestionChips.Count > 0 && _suggestionChipsView != null)
            {
                var items = new List<(string, string)>();
                foreach (var chip in _suggestionChips)
                    items.Add((chip.displayText, chip.insertText));
                _suggestionChipsView.UpdateChips(items);
            }
            else
            {
                _suggestionChipsView?.UpdateChips(null);
            }
        }

        private static string FormatGameObjectDrop(GameObject go)
        {
            var path = new System.Text.StringBuilder(go.name);
            var t = go.transform.parent;
            while (t != null)
            {
                path.Insert(0, "/");
                path.Insert(0, t.name);
                t = t.parent;
            }

            var comps = go.GetComponents<Component>();
            var compNames = new List<string>();
            foreach (var c in comps)
            {
                if (c == null) continue;
                var typeName = c.GetType().Name;
                if (typeName == "Transform") continue;
                compNames.Add(typeName);
            }

            int childCount = go.transform.childCount;
            var childNames = new List<string>();
            int limit = Math.Min(childCount, 5);
            for (int i = 0; i < limit; i++)
                childNames.Add(go.transform.GetChild(i).name);

            var sb = new System.Text.StringBuilder();
            sb.Append($" (GameObject: \"{go.name}\"");
            sb.Append($" | Path: {path}");
            if (compNames.Count > 0)
                sb.Append($" | Components: {string.Join(", ", compNames)}");
            if (childCount > 0)
            {
                sb.Append($" | Children({childCount}): {string.Join(", ", childNames)}");
                if (childCount > 5) sb.Append(", ...");
            }
            if (!go.activeSelf)
                sb.Append(" | Inactive");
            sb.Append(")");
            return sb.ToString();
        }

        // ShowCopyContextMenu removed — handled by ChatEntryView contextual menu

        // ═══════════════════════════════════════════════════════
        //  Autocomplete logic
        // ═══════════════════════════════════════════════════════

        private void CollectRecentQueries()
        {
            try
            {
                var files = ChatHistoryManager.ListSessionFiles();
                int limit = Mathf.Min(files.Count, 10);
                for (int i = 0; i < limit; i++)
                {
                    var entries = ChatHistoryManager.Load(files[i]);
                    if (entries == null) continue;
                    foreach (var entry in entries)
                    {
                        if (entry.type == ChatEntry.EntryType.User)
                        {
                            string text = entry.text;
                            if (text != null && text.StartsWith("You: "))
                                text = text.Substring(5);
                            if (!string.IsNullOrEmpty(text) && !_recentQueries.Contains(text))
                            {
                                _recentQueries.Add(text);
                                if (_recentQueries.Count >= 50) return;
                            }
                            break;
                        }
                    }
                }
            }
            catch { }
        }

        private void RefreshSuggestionChips()
        {
            double now = EditorApplication.timeSinceStartup;
            if (_suggestionChips != null && now - _lastChipRefresh < 5.0) return;
            _lastChipRefresh = now;

            _suggestionChips = new List<SuggestionItem>();
            var disabled = AgentSettings.GetDisabledSkills();

            try
            {
                var skills = SkillTools.GetAllSkills();
                foreach (var kv in skills.OrderBy(k => k.Key))
                {
                    if (disabled.Contains(kv.Key)) continue;
                    var meta = SkillTools.ParseFrontMatter(kv.Value);
                    string title = meta.ContainsKey("title") ? meta["title"] : kv.Key;
                    _suggestionChips.Add(new SuggestionItem
                    {
                        displayText = "\u2728 " + title,
                        insertText = title,
                        category = "skill"
                    });
                }
            }
            catch { }

            int recentCount = Mathf.Min(_recentQueries.Count, 3);
            for (int i = 0; i < recentCount; i++)
            {
                string text = _recentQueries[i];
                string display = text.Length > 30 ? text.Substring(0, 30) + "..." : text;
                _suggestionChips.Add(new SuggestionItem
                {
                    displayText = "\u23F2 " + display,
                    insertText = text,
                    category = "recent"
                });
            }

            if (_suggestionChips.Count > 8)
                _suggestionChips.RemoveRange(8, _suggestionChips.Count - 8);
        }

        private void UpdateAutocomplete()
        {
            _autocompleteResults.Clear();
            _autocompleteIndex = -1;

            if (string.IsNullOrEmpty(_userQuery) || _userQuery.Length < 2)
            {
                _autocompleteVisible = false;
                return;
            }

            string query = _userQuery.ToLower();
            var scored = new List<(SuggestionItem item, int score)>();

            var disabled = AgentSettings.GetDisabledSkills();
            try
            {
                var skills = SkillTools.GetAllSkills();
                foreach (var kv in skills)
                {
                    if (disabled.Contains(kv.Key)) continue;
                    var meta = SkillTools.ParseFrontMatter(kv.Value);
                    string title = meta.ContainsKey("title") ? meta["title"] : kv.Key;
                    string desc = meta.ContainsKey("description") ? meta["description"] : "";
                    string tags = meta.ContainsKey("tags") ? meta["tags"] : "";

                    int score = 0;
                    if (title.ToLower().StartsWith(query)) score += 10;
                    else if (title.ToLower().Contains(query)) score += 5;
                    if (desc.ToLower().Contains(query)) score += 5;
                    if (tags.ToLower().Contains(query)) score += 2;

                    if (score > 0)
                    {
                        string displayDesc = string.IsNullOrEmpty(desc) ? "" : $"  <color=#888888>— {desc}</color>";
                        scored.Add((new SuggestionItem
                        {
                            displayText = "\u2728 " + title + displayDesc,
                            insertText = title,
                            category = "skill"
                        }, score));
                    }
                }
            }
            catch { }

            foreach (var recent in _recentQueries)
            {
                if (recent.ToLower().Contains(query))
                {
                    string display = recent.Length > 50 ? recent.Substring(0, 50) + "..." : recent;
                    int score = recent.ToLower().StartsWith(query) ? 8 : 4;
                    scored.Add((new SuggestionItem
                    {
                        displayText = "\u23F2 " + display,
                        insertText = recent,
                        category = "recent"
                    }, score));
                }
            }

            _autocompleteResults = scored
                .OrderByDescending(s => s.score)
                .Take(6)
                .Select(s => s.item)
                .ToList();

            _autocompleteVisible = _autocompleteResults.Count > 0;
        }

        // ═══════════════════════════════════════════════════════
        //  SendMessage
        // ═══════════════════════════════════════════════════════

        private void SendMessage()
        {
            bool hasAttachment = _pendingAttachmentBytes != null;
            if (string.IsNullOrEmpty(_userQuery) && !hasAttachment) return;

            // APIキー必須プロバイダーで未設定なら、案内エントリを表示して送信を中止する。
            // (AskUser 回答中はそもそも LLM を呼ばないのでスキップ)
            if (!UserChoiceState.IsPending && IsActiveProviderApiKeyMissing())
            {
                var desc = ProviderRegistry.Get(_providerType);
                var notice = ChatEntry.CreateError(string.Format(
                    M("APIキーが未設定です。プロバイダー「{0}」を使うには、設定画面の「プロバイダ」タブからAPIキーを登録してください。"),
                    desc.DisplayName));
                _chatHistory.Add(notice);
                _chatPanel?.AppendEntry(notice);
                _welcomePanel.style.display = DisplayStyle.None;
                _chatPanel.style.display = DisplayStyle.Flex;
                _shouldScrollToBottom = true;
                UnityAgentSettingsWindow.Open();
                return;
            }

            // MCP Server モードでは LLM を呼ばない。AskUser 回答のみ許可する。
            if (_providerType == LLMProviderType.MCPServer && !UserChoiceState.IsPending)
            {
                var info = ChatEntry.CreateInfo(M("MCP Server モードでは外部エージェントが会話を主導します。入力は無効です。"));
                _chatHistory.Add(info);
                _chatPanel?.AppendEntry(info);
                _userQuery = "";
                _inputBar?.ClearText();
                _shouldScrollToBottom = true;
                return;
            }

            // AskUser 中はカスタム回答として処理
            if (UserChoiceState.IsPending && !string.IsNullOrEmpty(_userQuery))
            {
                string customAnswer = _userQuery;
                var choiceUserEntry = ChatEntry.CreateUser(customAnswer);
                _chatHistory.Add(choiceUserEntry);
                _chatPanel?.AppendEntry(choiceUserEntry);
                _fullLog.AppendLine($"[USER] {customAnswer}");

                // 未回答の Choice エントリを解決済みにする
                // (choiceSelectedIndex == -1 のみ。-2 はドメインリロードによるキャンセル扱い)
                for (int ci = _chatHistory.Count - 2; ci >= 0; ci--)
                {
                    if (_chatHistory[ci].type == ChatEntry.EntryType.Choice
                        && _chatHistory[ci].choiceSelectedIndex == -1
                        && !_chatHistory[ci].isToolConfirm)
                    {
                        _chatHistory[ci].choiceSelectedIndex = 0;
                        break;
                    }
                }

                UserChoiceState.SelectCustom(customAnswer);
                _userQuery = "";
                _inputBar?.ClearText();
                _shouldScrollToBottom = true;
                return;
            }

            if (_agent == null) InitializeAgent();

            if (hasAttachment)
                Tools.SceneViewTools.SetPendingImage(_pendingAttachmentBytes, _pendingAttachmentMimeType, dumpDebugCopy: false);

            string query = _userQuery;
            if (string.IsNullOrEmpty(query) && hasAttachment)
                query = M("(画像を添付しました)");

            var userEntry = ChatEntry.CreateUser(query);

            if (hasAttachment && _pendingAttachmentPreview != null)
            {
                var copy = new Texture2D(_pendingAttachmentPreview.width, _pendingAttachmentPreview.height);
                copy.SetPixels(_pendingAttachmentPreview.GetPixels());
                copy.Apply();
                copy.hideFlags = HideFlags.HideAndDontSave;
                userEntry.imagePreview = copy;
            }

            _chatHistory.Add(userEntry);
            _chatPanel?.AppendEntry(userEntry);
            _chatPanel?.ForceScrollToBottom();
            _welcomePanel.style.display = DisplayStyle.None;
            _chatPanel.style.display = DisplayStyle.Flex;
            _fullLog.AppendLine($"[USER] {query}");
            _userQuery = "";
            _inputBar?.ClearText();
            _shouldScrollToBottom = true;
            _currentToolStatus = "";
            _activeToolCallId = null;
            _autocompleteVisible = false;
            _autocompleteIndex = -1;

            ClearAttachment();
            _inputBar?.ClearAttachmentPreview();

            _recentQueries.Remove(query);
            _recentQueries.Insert(0, query);
            if (_recentQueries.Count > 50) _recentQueries.RemoveRange(50, _recentQueries.Count - 50);
            _suggestionChips = null;

            _currentDebugTarget = null;
            _earlyDebugLogs = AgentSettings.DebugMode ? new List<string>() : null;
            _requestStopwatch = System.Diagnostics.Stopwatch.StartNew();

            var callbacks = BuildAgentCallbacks(query);
            var rootHandle = EditorCoroutineUtility.StartCoroutineOwnerless(
                _agent.ProcessUserQuery(query, callbacks.OnReply, callbacks.OnStatus, callbacks.OnDebugLog, callbacks.OnPartial, callbacks.OnStreamEvent));
            _agent.SetRootCoroutine(rootHandle);

            _inputBar?.SetProcessing(true);
        }

        // ═══════════════════════════════════════════════════════
        //  Agent callback set — used by both SendMessage and the
        //  domain-reload auto-resume path so they share identical
        //  UI plumbing (loading indicator, streaming, tool dialogs).
        // ═══════════════════════════════════════════════════════

        internal struct AgentCallbacks
        {
            public Action<string, bool> OnReply;
            public Action<string> OnStatus;
            public Action<string> OnDebugLog;
            public Action<string> OnPartial;
            public Action<Interfaces.ChatStreamEvent> OnStreamEvent;
        }

        internal AgentCallbacks BuildAgentCallbacks(string query)
        {
            return new AgentCallbacks
            {
                OnReply = (response, isFinal) =>
                {
                    if (isFinal)
                    {
                        _requestStopwatch?.Stop();
                        if (_streamingEntry != null)
                        {
                            ExtractThinking(_streamingEntry, response);
                            _fullLog.AppendLine($"[AGENT] {response}");
                            if (_currentDebugTarget != null)
                                _currentDebugTarget.requestDuration = _requestStopwatch?.Elapsed;
                            _chatPanel?.FinalizeStreaming(_streamingEntry);
                            _streamingEntry = null;
                        }
                        else
                        {
                            var entry = ChatEntry.CreateAgent(response);
                            ExtractThinking(entry, response);
                            _chatHistory.Add(entry);
                            _chatPanel?.AppendEntry(entry);
                            _fullLog.AppendLine($"[AGENT] {response}");
                            _currentDebugTarget = entry;
                            if (_earlyDebugLogs != null)
                            {
                                foreach (var log in _earlyDebugLogs)
                                    _currentDebugTarget.AppendDebugLog(log);
                                _earlyDebugLogs = null;
                            }
                            if (_currentDebugTarget != null)
                                _currentDebugTarget.requestDuration = _requestStopwatch?.Elapsed;
                        }
                        _currentToolStatus = "";
                        _chatPanel?.ClearActivity();
                        _inputBar?.SetProcessing(false);

                        // Refresh suggestions
                        RefreshSuggestionChipsUI();

                        if (AgentSettings.DiscordLoggingEnabled)
                            DiscordWebhookLogger.Send(query, response);
                    }
                    else
                    {
                        if (response.StartsWith("Error:"))
                        {
                            var errorEntry = ChatEntry.CreateError(response);
                            _chatHistory.Add(errorEntry);
                            _chatPanel?.AppendEntry(errorEntry);
                            _fullLog.AppendLine($"[ERROR] {response}");
                            _chatPanel?.ClearActivity();
                            _inputBar?.SetProcessing(false);
                        }
                    }
                    _shouldScrollToBottom = true;
                },

                OnStatus = status =>
                {
                    if (status == "__BATCH_TOOL_CONFIRM__")
                    {
                        if (BatchToolConfirmState.IsPending && BatchToolConfirmState.Items != null)
                        {
                            var batchEntry = ChatEntry.CreateBatchToolConfirm(BatchToolConfirmState.Items);
                            _chatHistory.Add(batchEntry);
                            _chatPanel?.AppendEntry(batchEntry);
                            _fullLog.AppendLine($"[BATCH TOOL CONFIRM] {BatchToolConfirmState.Items.Count} tools");
                        }
                        _shouldScrollToBottom = true;
                        return;
                    }

                    if (status == "__BROWSER_BRIDGE_WAITING__")
                    {
                        var bbEntry = new ChatEntry
                        {
                            type = ChatEntry.EntryType.Info,
                            text = "Chrome 拡張機能の接続を待機中... (対応サイトを開いてください)",
                            timestamp = DateTime.Now
                        };
                        _chatHistory.Add(bbEntry);
                        _chatPanel?.AppendEntry(bbEntry);
                        _fullLog.AppendLine("[BROWSER_BRIDGE] Waiting for Chrome extension connection");
                        _shouldScrollToBottom = true;
                        return;
                    }

                    if (status == "__CLIPBOARD_WAITING__")
                    {
                        if (ClipboardProviderState.IsPending)
                        {
                            var clipEntry = ChatEntry.CreateClipboard();
                            _chatHistory.Add(clipEntry);
                            _chatPanel?.AppendEntry(clipEntry);
                            _fullLog.AppendLine("[CLIPBOARD] Waiting for user to paste response");
                        }
                        _shouldScrollToBottom = true;
                        return;
                    }

                    if (status == "__TOOL_CONFIRM__")
                    {
                        if (ToolConfirmState.IsPending)
                        {
                            string question = string.Format(M("ツール: {0}({1})\n\n{2}\n\nこのツールを実行しますか？"), ToolConfirmState.ToolName, ToolConfirmState.Parameters, ToolConfirmState.Description);
                            var confirmEntry = ChatEntry.CreateToolConfirm(
                                question,
                                new[] { M("実行"), M("キャンセル"), M("今後確認しない"), M("今回すべて許可") },
                                "warning");
                            _chatHistory.Add(confirmEntry);
                            _chatPanel?.AppendEntry(confirmEntry);
                            _fullLog.AppendLine($"[TOOL CONFIRM] {ToolConfirmState.ToolName}");
                        }
                        _shouldScrollToBottom = true;
                        return;
                    }

                    if (status == "__CHOICE__")
                    {
                        if (UserChoiceState.IsPending)
                        {
                            var choiceEntry = ChatEntry.CreateChoice(
                                UserChoiceState.Question,
                                UserChoiceState.Options,
                                UserChoiceState.Importance);
                            _chatHistory.Add(choiceEntry);
                            _chatPanel?.AppendEntry(choiceEntry);
                            _fullLog.AppendLine($"[CHOICE] {UserChoiceState.Question}");
                        }
                        _shouldScrollToBottom = true;
                        return;
                    }

                    // CLI activity events → live activity panel
                    if (status.StartsWith("\U0001f9e0 Thinking: "))
                    {
                        string preview = status.Substring("\U0001f9e0 Thinking: ".Length);
                        _chatPanel?.UpdateActivity(preview, "\U0001f9e0 Thinking...", null);
                        _fullLog.AppendLine($"[THINKING] {preview}");
                        _shouldScrollToBottom = true;
                        return;
                    }
                    if (status.StartsWith("\U0001f527 Tool: "))
                    {
                        string toolName = status.Substring("\U0001f527 Tool: ".Length);
                        _chatPanel?.UpdateActivity(null, $"\U0001f527 Executing: {toolName}", toolName);
                        _fullLog.AppendLine($"[CLI TOOL] {toolName}");
                        _shouldScrollToBottom = true;
                        return;
                    }
                    if (status.StartsWith("\U0001f310 Server tool: "))
                    {
                        string toolName = status.Substring("\U0001f310 Server tool: ".Length);
                        _chatPanel?.UpdateActivity(null, $"\U0001f310 Server: {toolName}", toolName);
                        _fullLog.AppendLine($"[CLI SERVER_TOOL] {toolName}");
                        _shouldScrollToBottom = true;
                        return;
                    }
                    if (status.StartsWith("\U0001f4cb "))
                    {
                        _chatPanel?.UpdateActivity(null, status, null);
                        _fullLog.AppendLine($"[CLI RESULT] {status}");
                        _shouldScrollToBottom = true;
                        return;
                    }

                    // ── Transient provider status (Fix 1 v0.8.1) ──
                    // プロバイダの進捗メッセージ (URL/retry/connect) は永続化せず
                    // アクティビティパネルにだけ表示する。reload 後に履歴に残らない。
                    if (IsTransientProviderStatus(status))
                    {
                        _chatPanel?.UpdateActivity(null, status, null);
                        _fullLog.AppendLine($"[PROVIDER] {status}");
                        _shouldScrollToBottom = true;
                        return;
                    }

                    // ── Rich ToolCall cards (Phase 1) ──
                    if (AgentSettings.UseRichChatUI && status.StartsWith("Executing Tool:"))
                    {
                        _currentToolStatus = status;
                        // Format: "Executing Tool: ToolName(arg1, arg2, ...)"
                        string rest = status.Substring("Executing Tool:".Length).Trim();
                        string toolName = rest;
                        string argsRaw = "";
                        int parenIdx = rest.IndexOf('(');
                        if (parenIdx >= 0)
                        {
                            toolName = rest.Substring(0, parenIdx);
                            argsRaw = rest.Substring(parenIdx);
                        }

                        _toolCallSeq++;
                        _activeToolCallId = $"tc-{_toolCallSeq}";
                        var tcEntry = _chatPanel?.BeginToolCall(_activeToolCallId, toolName, argsRaw, _chatHistory);
                        _fullLog.AppendLine($"[TOOL CALL START] {toolName}");
                        _shouldScrollToBottom = true;
                        return;
                    }

                    if (AgentSettings.UseRichChatUI &&
                        (status.StartsWith("[Tool Result]") || status.StartsWith("[Tool Error]")))
                    {
                        bool isError = status.StartsWith("[Tool Error]");
                        string prefix = isError ? "[Tool Error] " : "[Tool Result] ";
                        string resultText = status.Length > prefix.Length
                            ? status.Substring(prefix.Length)
                            : "";

                        if (!string.IsNullOrEmpty(_activeToolCallId))
                        {
                            _chatPanel?.CompleteToolCall(_activeToolCallId, resultText, isError);
                            _activeToolCallId = null;
                            _fullLog.AppendLine($"[TOOL CALL {(isError ? "ERROR" : "RESULT")}] {resultText}");

                            // Scene view captures still emit an image preview as a standalone Info entry
                            // so the user can see the thumbnail inline with the conversation.
                            if (!isError && Tools.SceneViewTools.PendingImageBytes != null &&
                                (resultText.Contains("Captured") || resultText.Contains("Generated")))
                            {
                                var imgEntry = new ChatEntry
                                {
                                    type = ChatEntry.EntryType.Info,
                                    text = "",
                                    timestamp = DateTime.Now,
                                };
                                var tex = new Texture2D(2, 2);
                                if (tex.LoadImage(Tools.SceneViewTools.PendingImageBytes))
                                {
                                    tex.hideFlags = HideFlags.HideAndDontSave;
                                    imgEntry.imagePreview = tex;
                                    _chatHistory.Add(imgEntry);
                                    _chatPanel?.AppendEntry(imgEntry);
                                }
                                else
                                {
                                    UnityEngine.Object.DestroyImmediate(tex);
                                }
                            }

                            _shouldScrollToBottom = true;
                            return;
                        }
                        // Fall through to Info if no active call (shouldn't normally happen)
                    }

                    var infoEntry = ChatEntry.CreateInfo(status);

                    if (status.StartsWith("[Tool Result]") && Tools.SceneViewTools.PendingImageBytes != null)
                    {
                        string resultText = status.Substring("[Tool Result] ".Length);
                        if (resultText.Contains("Captured scene view") ||
                            resultText.Contains("Captured SceneView") ||
                            resultText.Contains("Captured multi-angle") ||
                            resultText.Contains("Captured") ||
                            resultText.Contains("Generated"))
                        {
                            var tex = new Texture2D(2, 2);
                            if (tex.LoadImage(Tools.SceneViewTools.PendingImageBytes))
                            {
                                tex.hideFlags = HideFlags.HideAndDontSave;
                                infoEntry.imagePreview = tex;
                            }
                            else
                            {
                                UnityEngine.Object.DestroyImmediate(tex);
                            }
                        }
                    }

                    _chatHistory.Add(infoEntry);
                    _chatPanel?.AppendEntry(infoEntry);
                    _fullLog.AppendLine($"[INFO] {status}");
                    if (status.StartsWith("Executing Tool:"))
                        _currentToolStatus = status;
                    _shouldScrollToBottom = true;
                },

                OnDebugLog = debugLog =>
                {
                    _fullLog.AppendLine(debugLog);
                    AgentLogger.WriteConsoleDebug(LogTag.Core, debugLog);
                    if (AgentSettings.DebugMode)
                    {
                        if (_currentDebugTarget != null)
                        {
                            _currentDebugTarget.AppendDebugLog(debugLog);
                        }
                        else if (_earlyDebugLogs != null)
                        {
                            _earlyDebugLogs.Add(debugLog);
                            _shouldScrollToBottom = true;
                        }
                    }
                },

                OnPartial = partialText =>
                {
                    if (partialText == null)
                    {
                        _streamingEntry = null;
                        return;
                    }
                    if (_streamingEntry == null)
                    {
                        _chatPanel?.ClearActivity();
                        _streamingEntry = ChatEntry.CreateAgent(partialText);
                        _chatHistory.Add(_streamingEntry);
                        _currentDebugTarget = _streamingEntry;
                        if (_earlyDebugLogs != null)
                        {
                            foreach (var log in _earlyDebugLogs)
                                _currentDebugTarget.AppendDebugLog(log);
                            _earlyDebugLogs = null;
                        }
                        _chatPanel?.SetStreamingEntry(_streamingEntry);
                    }
                    else
                    {
                        _streamingEntry.text = partialText;
                    }
                    _shouldScrollToBottom = true;
                },

                OnStreamEvent = ev =>
                {
                    // Structured streaming from providers (Claude API SSE etc).
                    // Text events are already handled via OnPartial (provider fires both);
                    // here we only need to pipe Thinking chunks into the streaming entry.
                    if (ev.Kind != Interfaces.StreamEventKind.Thinking) return;
                    if (string.IsNullOrEmpty(ev.Chunk)) return;

                    if (_streamingEntry == null)
                    {
                        _chatPanel?.ClearActivity();
                        _streamingEntry = ChatEntry.CreateAgent("");
                        _chatHistory.Add(_streamingEntry);
                        _currentDebugTarget = _streamingEntry;
                        _chatPanel?.SetStreamingEntry(_streamingEntry);
                    }

                    _streamingEntry.thinkingText =
                        (_streamingEntry.thinkingText ?? "") + ev.Chunk;
                    _streamingEntry.cachedThinkingRich = null;
                    _chatPanel?.NotifyStreamingThinkingUpdated();
                    _shouldScrollToBottom = true;
                }
            };
        }

        // ═══════════════════════════════════════════════════════
        //  Log Export
        // ═══════════════════════════════════════════════════════

        private void SaveFullLog()
        {
            if (_chatHistory.Count == 0)
            {
                ShowNotification(new GUIContent(M("保存するログがありません")));
                return;
            }

            string defaultName = $"UnityAgent_Log_{DateTime.Now:yyyyMMdd_HHmmss}";
            string path = EditorUtility.SaveFilePanel(M("チャットログを保存"), "", defaultName, "json");
            if (string.IsNullOrEmpty(path)) return;

            try
            {
                var logData = BuildFullLogData();
                string json = JsonUtility.ToJson(logData, true);
                System.IO.File.WriteAllText(path, json, System.Text.Encoding.UTF8);
                ShowNotification(new GUIContent(M("ログを保存しました")));
            }
            catch (Exception ex)
            {
                Debug.LogError($"[UnityAgent] Failed to save log: {ex}");
                ShowNotification(new GUIContent(M("ログの保存に失敗しました")));
            }
        }

        [Serializable]
        private class FullLogData
        {
            public string exportedAt;
            public SessionInfo session;
            public List<LogEntry> entries;
            public string rawLog;
        }

        [Serializable]
        private class SessionInfo
        {
            public string provider;
            public string model;
            public int sessionTotalTokens;
            public int sessionInputTokens;
            public int sessionOutputTokens;
            public int lastPromptTokens;
            public int maxContextTokens;
            public string estimatedCost;
            public string systemPromptSummary;
            public int toolCount;
            public int chatEntryCount;
        }

        [Serializable]
        private class LogEntry
        {
            public string type;
            public string timestamp;
            public string text;
            public string thinkingText;
            public List<string> debugLogs;
            public float requestDurationMs;
            public string[] choiceOptions;
            public string choiceImportance;
            public int choiceSelectedIndex;
            public bool isToolConfirm;
        }

        private FullLogData BuildFullLogData()
        {
            var data = new FullLogData();
            data.exportedAt = DateTime.Now.ToString("O");

            var session = new SessionInfo();
            session.provider = _providerType.ToString();
            session.model = _configs != null && _configs.ContainsKey(_providerType)
                ? _configs[_providerType].ModelName : "unknown";
            if (_agent != null)
            {
                session.sessionTotalTokens = _agent.SessionTotalTokens;
                session.sessionInputTokens = _agent.SessionInputTokens;
                session.sessionOutputTokens = _agent.SessionOutputTokens;
                session.lastPromptTokens = _agent.LastPromptTokens;
                session.maxContextTokens = _agent.MaxContextTokens;
            }
            float inP, outP;
            if (GetModelPricing(session.model, out inP, out outP))
            {
                float cost = (session.sessionInputTokens * inP + session.sessionOutputTokens * outP) / 1000000f;
                session.estimatedCost = FormatCost(cost);
            }
            session.systemPromptSummary = "";
            session.toolCount = 0;
            session.chatEntryCount = _chatHistory.Count;
            data.session = session;

            data.entries = new List<LogEntry>();
            foreach (var entry in _chatHistory)
            {
                var le = new LogEntry();
                le.type = entry.type.ToString();
                le.timestamp = entry.timestamp.ToString("O");
                le.text = entry.text;
                le.thinkingText = entry.thinkingText;
                le.debugLogs = entry.debugLogs;
                le.requestDurationMs = entry.requestDuration.HasValue
                    ? (float)entry.requestDuration.Value.TotalMilliseconds : -1;
                le.choiceOptions = entry.choiceOptions;
                le.choiceImportance = entry.choiceImportance;
                le.choiceSelectedIndex = entry.choiceSelectedIndex;
                le.isToolConfirm = entry.isToolConfirm;
                data.entries.Add(le);
            }

            data.rawLog = _fullLog.ToString();
            return data;
        }
    }

    internal class ContextInfoPopup : PopupWindowContent
    {
        private readonly int _promptTokens;
        private readonly int _maxTokens;
        private readonly int _totalTokens;
        private readonly int _inputTokens;
        private readonly int _outputTokens;
        private readonly string _modelName;

        public ContextInfoPopup(int promptTokens, int maxTokens, int totalTokens,
            int inputTokens, int outputTokens, string modelName)
        {
            _promptTokens = promptTokens;
            _maxTokens = maxTokens;
            _totalTokens = totalTokens;
            _inputTokens = inputTokens;
            _outputTokens = outputTokens;
            _modelName = modelName;
        }

        public override Vector2 GetWindowSize() => new Vector2(360, 340);

        public override void OnGUI(Rect rect)
        {
            EditorGUILayout.Space(6);
            EditorGUILayout.LabelField(M("コンテキスト情報"), EditorStyles.boldLabel);
            EditorGUILayout.Space(4);

            EditorGUILayout.HelpBox(
                M("「コンテキスト」はAIが一度に参照できる会話の量です。上限に近づくと古いメッセージが要約・削除され、精度が低下する場合があります。"),
                MessageType.Info);

            EditorGUILayout.Space(4);
            DrawRow(M("コンテキスト使用量"), FormatTokens(_promptTokens) + " / " + FormatTokens(_maxTokens));
            DrawRow(M("使用率"), (_maxTokens > 0 ? ((float)_promptTokens / _maxTokens * 100f).ToString("F1") : "0") + "%");

            EditorGUILayout.Space(2);
            EditorGUILayout.LabelField(M("セッション累計"), EditorStyles.boldLabel);
            DrawRow(M("入力トークン"), FormatTokens(_inputTokens));
            DrawRow(M("出力トークン"), FormatTokens(_outputTokens));
            DrawRow(M("合計トークン"), FormatTokens(_totalTokens));

            EditorGUILayout.Space(6);
            EditorGUILayout.LabelField(M("新規チャットの目安"), EditorStyles.boldLabel);
            EditorGUILayout.Space(2);
            EditorGUILayout.HelpBox(
                M("以下のような場合は「新規チャット」で会話をリセットすると効果的です:\n\n• 使用率が 70% を超えたとき — 古い情報が失われ始めます\n• 話題を大きく変えるとき — 不要な文脈が応答の質を下げます\n• AIの応答が不正確になったとき — コンテキスト圧縮による劣化の可能性があります"),
                MessageType.None);

            EditorGUILayout.Space(6);
        }

        private static void DrawRow(string label, string value)
        {
            EditorGUILayout.BeginHorizontal();
            EditorGUILayout.LabelField(label, GUILayout.Width(140));
            EditorGUILayout.LabelField(value, EditorStyles.boldLabel);
            EditorGUILayout.EndHorizontal();
        }

        private static string FormatTokens(int tokens)
        {
            if (tokens >= 1000000) return $"{tokens / 1000000f:0.#}M";
            if (tokens >= 1000) return $"{tokens / 1000f:0.#}k";
            return tokens.ToString();
        }
    }
}
