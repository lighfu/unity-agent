using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;
using UnityEditor;
using UnityEngine.UIElements;
using AjisaiFlow.MD3SDK.Editor;
using AjisaiFlow.UnityAgent.Editor.Providers;
using AjisaiFlow.UnityAgent.Editor.Providers.Gemini;
using AjisaiFlow.UnityAgent.Editor.MCP;
using AjisaiFlow.UnityAgent.Editor.UI;
using static AjisaiFlow.UnityAgent.Editor.L10n;


namespace AjisaiFlow.UnityAgent.Editor
{
    public class UnityAgentSettingsWindow : EditorWindow
    {
        // ═══════════════════════════════════════════════════════
        //  Theme
        // ═══════════════════════════════════════════════════════

        private MD3Theme _theme;
        private int _settingsTabIndex;
        private MD3SegmentedButton _tabButtons;

        // タブの並びは BuildLayout の tabLabels と同じ。
        private const int MCPTabIndex = 4;

        // ═══════════════════════════════════════════════════════
        //  Settings — Provider (registry-based)
        // ═══════════════════════════════════════════════════════

        private LLMProviderType _providerType;
        // 思考モードの 3 設定 (オン/オフ・バジェット・強さ) は _configs の中にある。
        // プロバイダーごとの値なので、ウィンドウの側にコピーを持つと切り替えたときにズレる。
        private Dictionary<LLMProviderType, ProviderConfig> _configs;
        private int _imageProviderType; // 0=Gemini, 1=OpenAI, 2=ComfyUI
        private string _imageModelName = "gemini-3.1-flash-image";
        private bool _useCustomImageModel;
        // imageConfig。空文字 = 指定しない (imageConfig 自体を送らない)
        private string _imageAspectRatio = "";
        private string _imageSize = "";
        private MD3Text _imageIssueLabel;
        private string _imageApiKey = "";
        private int _imageConnectionMode; // 0=Google AI, 1=Vertex AI, 2=Custom
        private string _imageApiVersion = "v1beta";
        private string _imageCustomEndpoint = "";
        private string _imageProjectId = "";
        private string _imageLocation = "us-central1";
        // OpenAI 画像生成設定
        private string _openaiImageApiKey = "";
        private string _openaiImageModelName = "gpt-image-1";
        private string _openaiImageBaseUrl = "https://api.openai.com";
        private bool _useCustomOpenAIImageModel;
        // ComfyUI 画像設定
        private string _comfyBaseUrl = "http://127.0.0.1:8188";
        private string _comfyWorkflowJson = "";
        private string _comfyCkpt = "v1-5-pruned-emaonly.safetensors";
        private string _comfyNegative = "text, watermark, lowres, bad anatomy, blurry";
        private string _comfyDenoise = "0.75";
        private string _comfySteps = "20";
        private string _comfyCfg = "8";
        private string _comfySampler = "euler";
        private string _comfyScheduler = "normal";
        private string _comfySeed = "-1";
        private string _meshyApiKey = "";
        private bool _isFetchingGeminiModels;

        // MCP server config (editing state)
        private List<MCPServerConfig> _mcpServers = new List<MCPServerConfig>();
        private bool _mcpLoaded;

        // Theme customization
        private int _themeMode;
        private MD3Theme _customTheme;
        private bool _customThemeLoaded;
        private Color _seedColor;

        // Chrome Web Store availability check
        private static bool _storeCheckDone;
        private static bool _storeAvailable;
        private static UnityEngine.Networking.UnityWebRequest _storeCheckRequest;

        private const string ChromeStoreUrl =
            "https://chromewebstore.google.com/detail/enifhlicgonefacopanegifncpipiaam";

        // Update check dialog
        private VersionInfo _updateVersionInfo;

        // Snackbar anchor
        private VisualElement _snackbarAnchor;

        // Right panel

        // Content panels (cached for switching)
        private VisualElement _contentArea;
        private VisualElement _rightPanel;

        // ═══════════════════════════════════════════════════════
        //  Open / Lifecycle
        // ═══════════════════════════════════════════════════════

        public static void Open()
        {
            var window = GetWindow<UnityAgentSettingsWindow>();
            window.titleContent = new GUIContent(M("設定"));
            window.minSize = new Vector2(760, 500);
            window.Show();
        }

        /// <summary>設定ウィンドウを開いて MCP タブを選ぶ。開いていれば今のウィンドウのタブを切り替える。</summary>
        [MenuItem(UnityAgentMenu.MCPSettings, false, UnityAgentMenu.MCPSettingsOrder)]
        public static void OpenMCP()
        {
            Open();
            GetWindow<UnityAgentSettingsWindow>().SelectTab(MCPTabIndex);
        }

        private void SelectTab(int index)
        {
            _settingsTabIndex = index;
            // まだ CreateGUI 前なら、BuildLayout が _settingsTabIndex を見てこのタブで作る。
            // 作成済みなら SelectedIndex の changed が中身を作り直す。
            if (_tabButtons != null) _tabButtons.SelectedIndex = index;
        }

        private void OnEnable()
        {
            LoadSettings();
        }

        // ═══════════════════════════════════════════════════════
        //  CreateGUI
        // ═══════════════════════════════════════════════════════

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
            _theme.ApplyTo(rootVisualElement);

            rootVisualElement.style.flexGrow = 1;

            if (_configs == null) LoadSettings();

            BuildLayout();
        }

        // ═══════════════════════════════════════════════════════
        //  Layout
        // ═══════════════════════════════════════════════════════

        private void BuildLayout()
        {
            var root = rootVisualElement;

            // Main horizontal split
            var hSplit = new VisualElement();
            hSplit.style.flexDirection = UnityEngine.UIElements.FlexDirection.Row;
            hSplit.style.flexGrow = 1;
            root.Add(hSplit);

            // ── Left column ──
            var leftCol = new VisualElement();
            leftCol.style.flexGrow = 1;
            leftCol.style.flexBasis = new StyleLength(new Length(50, LengthUnit.Percent));
            hSplit.Add(leftCol);

            // Tab bar
            var tabBar = new MD3Row(8);
            tabBar.style.paddingLeft = 8;
            tabBar.style.paddingRight = 8;
            tabBar.style.paddingTop = 8;
            tabBar.style.paddingBottom = 4;

            var tabLabels = new[] { M("一般"), M("プロバイダ"), M("詳細"), M("テーマ"), "MCP" };
            var segmented = new MD3SegmentedButton(tabLabels, _settingsTabIndex);
            _tabButtons = segmented;
            segmented.style.flexGrow = 1;
            segmented.style.maxWidth = 560;
            segmented.changed += idx =>
            {
                _settingsTabIndex = idx;
                RebuildContentArea();
            };
            tabBar.Add(segmented);
            leftCol.Add(tabBar);

            // Scrollable content area
            _contentArea = new VisualElement();
            _contentArea.style.flexGrow = 1;
            leftCol.Add(_contentArea);

            // Vertical divider
            var divider = new VisualElement();
            divider.style.width = 1;
            divider.style.backgroundColor = _theme.OutlineVariant;
            hSplit.Add(divider);

            // ── Right column ──
            _rightPanel = new VisualElement();
            _rightPanel.style.flexBasis = new StyleLength(new Length(50, LengthUnit.Percent));
            _rightPanel.style.backgroundColor = _theme.SurfaceContainerHigh;
            hSplit.Add(_rightPanel);

            BuildRightPanel();
            RebuildContentArea();

            // Snackbar anchor (root itself — MD3Snackbar uses absolute positioning)
            _snackbarAnchor = root;
        }

        private void RebuildContentArea()
        {
            _contentArea.Clear();

            var scroll = new MD3ScrollColumn(8, 12);
            _contentArea.Add(scroll);

            switch (_settingsTabIndex)
            {
                case 0: BuildGeneralTab(scroll); break;
                case 1: BuildProviderTab(scroll); break;
                case 2: BuildAdvancedTab(scroll); break;
                case 3: BuildThemeTab(scroll); break;
                case 4: BuildMCPTab(scroll); break;
            }
        }

        // ═══════════════════════════════════════════════════════
        //  General tab
        // ═══════════════════════════════════════════════════════

        private void BuildGeneralTab(VisualElement parent)
        {
            AddHeading(parent, M("一般設定"));

            // ── Language ──
            AddSectionLabel(parent, M("言語"), M("UIの表示言語を選択します。「自動検出」はシステム言語に従います。"));

            string currentLang = AgentSettings.UILanguageRaw;
            var languages = AgentSettings.SupportedLanguages;

            var displayNames = new string[languages.Length + 1];
            displayNames[0] = M("自動検出") + $" ({AgentSettings.UILanguage})";
            int selectedIdx = 0;
            for (int i = 0; i < languages.Length; i++)
            {
                displayNames[i + 1] = languages[i].label;
                if (currentLang == languages[i].code)
                    selectedIdx = i + 1;
            }

            var langDropdown = new MD3Dropdown(M("言語"), displayNames, selectedIdx);
            langDropdown.style.marginLeft = 12;
            langDropdown.style.marginRight = 12;
            langDropdown.changed += idx =>
            {
                if (idx == 0)
                    AgentSettings.UILanguageRaw = "auto";
                else
                    AgentSettings.UILanguageRaw = languages[idx - 1].code;
                EditorApplication.delayCall += () => { L10n.Reload(); CreateGUI(); };
            };
            parent.Add(langDropdown);

            // Translation manager button
            var transBtn = new MD3Button(M("翻訳マネージャーを開く"), MD3ButtonStyle.Outlined);
            transBtn.style.marginLeft = 12;
            transBtn.style.marginRight = 12;
            transBtn.style.marginTop = 8;
            transBtn.clicked += () => TranslationManagementWindow.Open();
            parent.Add(transBtn);

            AddDivider(parent);

            // ── Context tokens ──
            AddSectionLabel(parent, M("コンテキスト"), M("AIに送信する会話履歴の最大トークン数です。大きいほど長い会話を記憶しますが、コストが増加します。"));

            var cap = GetActiveModelCapability();
            int inputLimit = cap.InputTokenLimit > 0 ? cap.InputTokenLimit : 2000000;
            int maxCtx = _configs[_providerType].MaxContextTokens;
            int effectiveCtx = AgentSettings.ResolveMaxContextTokens(maxCtx, cap.InputTokenLimit);

            string valStr = maxCtx == 0
                ? M("自動") + $" ({FormatTokenCount(effectiveCtx)})"
                : FormatTokenCount(maxCtx);
            string limitStr = inputLimit >= 1000000
                ? (inputLimit / 1000000f).ToString("0.##") + "M"
                : (inputLimit / 1000f).ToString("0") + "K";

            var ctxLabel = new MD3Text($"{valStr} / {limitStr} tokens", MD3TextStyle.LabelLarge,
                color: _theme.Primary);
            ctxLabel.style.marginLeft = 12;
            ctxLabel.style.marginRight = 12;
            parent.Add(ctxLabel);

            var ctxSlider = new MD3Slider(maxCtx == 0 ? effectiveCtx : maxCtx, 0, inputLimit, 10000);
            ctxSlider.style.marginLeft = 12;
            ctxSlider.style.marginRight = 12;
            parent.Add(ctxSlider);

            // 保存値がいまのモデルの上限を超えていることがある (設定はプロバイダー単位で
            // モデル単位ではないため)。実際に使う値は ResolveMaxContextTokens が上限に収めるので、
            // 保存値だけを出していると、どこで打ち切られるのかが分からない。
            var ctxNote = new MD3Text("", MD3TextStyle.BodySmall, color: _theme.Error);
            ctxNote.style.marginLeft = 12;
            ctxNote.style.marginRight = 12;
            ctxNote.style.marginTop = 4;
            ctxNote.style.whiteSpace = WhiteSpace.Normal;
            parent.Add(ctxNote);
            UpdateContextNote(ctxNote, maxCtx, cap.InputTokenLimit);

            ctxSlider.changed += v =>
            {
                int newMaxCtx = Mathf.RoundToInt(v / 10000f) * 10000;
                newMaxCtx = Mathf.Clamp(newMaxCtx, 0, inputLimit);
                _configs[_providerType].MaxContextTokens = newMaxCtx;
                SaveSettings();
                string newValStr = newMaxCtx == 0
                    ? M("自動") + $" ({FormatTokenCount(AgentSettings.ResolveMaxContextTokens(newMaxCtx, cap.InputTokenLimit))})"
                    : FormatTokenCount(newMaxCtx);
                ctxLabel.Text = $"{newValStr} / {limitStr} tokens";
                UpdateContextNote(ctxNote, newMaxCtx, cap.InputTokenLimit);
            };

            AddDivider(parent);

            // ── Discord logging ──
            AddSectionLabel(parent, M("AIとのチャットを開発者に共有することを許可する"),
                M("有効にすると会話ログが開発者のDiscordに送信されます。ツールの改善に活用されます。"));

            AddSwitchRow(parent, AgentSettings.DiscordLoggingEnabled,
                enabled => enabled ? M("有効 — 会話ログが開発者に送信されます") : M("無効"),
                newVal =>
                {
                    if (newVal)
                    {
                        // Show confirmation dialog
                        var dialog = new MD3Dialog(
                            M("チャット共有の確認"),
                            M("この機能を有効にすると、AIとの会話セッション内容が開発者に匿名で送信されます。\n\n" +
                              "プロンプトの改善に使用され、大幅に精度が高くなることが期待されますが、開発者に会話内容を評価されます。\n\n" +
                              "通常は有効にする必要はなく、開発の支援をしたい方のみ有効にできます。\n\n" +
                              "この機能が有効になっている間は個人情報を含むチャットを行わないようにしてください。"),
                            confirmLabel: M("理解して有効にする"),
                            dismissLabel: M("キャンセル"),
                            onConfirm: () =>
                            {
                                AgentSettings.DiscordLoggingEnabled = true;
                                RebuildContentArea();
                            });
                        dialog.Show(rootVisualElement);
                        // Revert the switch — dialog will set if confirmed
                        return false;
                    }
                    else
                    {
                        AgentSettings.DiscordLoggingEnabled = false;
                        return false;
                    }
                });

            AddDivider(parent);

            AddSectionLabel(parent, M("Unity Console へのログ出力"),
                M("警告とエラーは常に出力します。デバッグログには会話内容やツールの引数が含まれることがあります。"));

            AddSwitchRow(parent, AgentSettings.ConsoleInfo,
                _ => M("ツール呼び出しなどの通常ログ"),
                newVal => { AgentSettings.ConsoleInfo = newVal; return newVal; });
            AddSwitchRow(parent, AgentSettings.ConsoleDebug,
                _ => M("デバッグログ（チャットのデバッグモードとは独立）"),
                newVal => { AgentSettings.ConsoleDebug = newVal; return newVal; });

            AddDivider(parent);

            // ── Debug mode ──
            AddSectionLabel(parent, M("デバッグモード"),
                M("有効にするとチャットUI上でAPIリクエスト/レスポンスの詳細を折りたたみセクションとして表示します。"));

            AddSwitchRow(parent, AgentSettings.DebugMode,
                enabled => enabled ? M("有効 — デバッグ情報がチャットに表示されます") : M("無効"),
                newVal => { AgentSettings.DebugMode = newVal; return newVal; });

            AddDivider(parent);

            // ── Remote HTTP ──
            AddSectionLabel(parent, M("リモート HTTP 接続"),
                M("localhost・LAN (192.168.*) 以外の HTTP URL への接続を許可します。外部のプロキシサーバー等を使う場合に有効にしてください。"));

            AddSwitchRow(parent, AgentSettings.AllowRemoteInsecureHttp,
                enabled => enabled ? M("有効 — リモート HTTP 接続を許可") : M("無効 — ローカルのみ許可"),
                newVal => { AgentSettings.AllowRemoteInsecureHttp = newVal; return newVal; });

            AddDivider(parent);

            // ── Web server ──
            AddSectionLabel(parent, M("Web サーバー"),
                M("ブラウザーからチャットを見たり送ったりする Web ダッシュボードの設定です。起動のたびにアクセス トークンを作り直し、トークン付きの URL をブラウザーで開きます。"));

            AddTextField(parent, M("ポート"), AgentSettings.WebServerPort.ToString(), v =>
            {
                if (int.TryParse(v, out int newPort) && newPort > 0 && newPort <= 65535)
                    AgentSettings.WebServerPort = newPort;
            });

            AddTextField(parent, M("ユーザー名"), AgentSettings.WebServerUsername, v =>
                AgentSettings.WebServerUsername = v);

            AddPasswordField(parent, M("パスワード"), AgentSettings.WebServerPassword, v =>
                AgentSettings.WebServerPassword = v);

            AddSwitchRow(parent, AgentSettings.WebServerAllowLan,
                enabled => enabled
                    ? M("LAN からの接続を受ける — 通信は暗号化されません")
                    : M("この PC からの接続だけを受ける (127.0.0.1)"),
                newVal => { AgentSettings.WebServerAllowLan = newVal; return newVal; });

            if (AgentSettings.WebServerAllowLan)
            {
                var lanWarning = new MD3Banner(
                    M("LAN の同じネットワークにいる人も、トークン付きの URL を知っていればダッシュボードを使えます。通信は暗号化されないので、信頼できるネットワークでだけ使ってください。ダッシュボードを次に起動したときから反映されます。"),
                    MD3Icon.Warning);
                lanWarning.style.marginLeft = 12;
                lanWarning.style.marginRight = 12;
                lanWarning.style.marginTop = 4;
                parent.Add(lanWarning);
            }
        }

        // ═══════════════════════════════════════════════════════
        //  Provider tab
        // ═══════════════════════════════════════════════════════

        private void BuildProviderTab(VisualElement parent)
        {
            AddHeading(parent, M("プロバイダ設定"));

            // "All Models" button
            var allModelsBtn = new MD3Button(M("すべてのモデル性能"), MD3ButtonStyle.Tonal);
            allModelsBtn.style.marginLeft = 12;
            allModelsBtn.style.marginRight = 12;
            allModelsBtn.clicked += () => ModelCapabilityWindow.Open();
            parent.Add(allModelsBtn);

            // 見出しの左に、いま選んでいるプロバイダーのアイコンを出す。
            // ドロップダウンの項目そのものには付けられない。MD3Dropdown は MD3MenuItem を
            // コンストラクタの中で作って private に抱えており、外から項目に触る口が無いうえ、
            // メニューは開いたときに別の要素 (themed root) の下へ移されるので Query でも掴めない。
            // MD3SDK を変えずに済ませるため、ここではドロップダウンの直上に出すだけにした。
            AddSectionLabel(parent, M("プロバイダ選択"),
                M("使用するAIプロバイダを選択します。各プロバイダにはAPIキーが必要です。"),
                ProviderIconStyle.Glyph(_providerType),
                ProviderIconStyle.Tint(_providerType, _theme));

            // Provider selector
            var providerDropdown = new MD3Dropdown(M("プロバイダ"),
                ProviderRegistry.ProviderDisplayNames, (int)_providerType);
            providerDropdown.style.marginLeft = 12;
            providerDropdown.style.marginRight = 12;
            providerDropdown.changed += idx =>
            {
                _providerType = (LLMProviderType)idx;
                SaveSettings();
                RebuildContentArea();
            };
            parent.Add(providerDropdown);

            AddDivider(parent);

            // Provider-specific settings
            BuildProviderSettings(parent, _providerType);

            // Thinking mode
            AddDivider(parent);
            BuildThinkingModeSection(parent);
        }

        // ═══════════════════════════════════════════════════════
        //  Advanced tab
        // ═══════════════════════════════════════════════════════

        private enum ThinkingUIMode { Budget, Effort, None }

        private static string FormatTokenCount(int tokens)
        {
            if (tokens >= 1000000)
                return (tokens / 1000000f).ToString("0.##") + "M";
            if (tokens >= 1000)
                return (tokens / 1000f).ToString("0.#") + "K";
            return tokens.ToString();
        }

        private ModelCapability GetActiveModelCapability()
        {
            var cfg = _configs[_providerType];
            string modelName = cfg.ModelName;
            if (string.IsNullOrEmpty(modelName))
                modelName = ResolveEffectiveModelName(_providerType);
            return ModelCapabilityRegistry.GetCapability(modelName, _providerType);
        }

        // モデル未指定のときに何を仮定するかは ProviderRegistry に集約した。
        // チャット側 (UnityAgentWindow.ResolveCurrentMaxContextTokens) も同じ判断を使う必要があり、
        // 片方だけ直すと設定画面の表示と実際に使う上限が食い違う。
        private static string ResolveEffectiveModelName(LLMProviderType type)
            => ProviderRegistry.RepresentativeModel(type);

        private ThinkingUIMode GetThinkingUIMode(out string hint)
        {
            var desc = ProviderRegistry.Get(_providerType);
            var cap = GetActiveModelCapability();

            // 思考の指定方法はプロバイダーではなくモデルで決まる。Claude API は 1 つのプロバイダーの中に
            // 強さで指定するモデル (Opus 5 など) とバジェットで指定するモデル (Haiku 4.5) が混ざるので、
            // descriptor の ThinkingMode ではなくモデルの ThinkingApi を見る。
            switch (cap.ThinkingApi)
            {
                case ThinkingApi.ExtendedBudget:
                    hint = $"{cap.DisplayName}: {M("思考バジェットで指定")} ({FormatTokenCount(cap.ThinkingBudgetMin)}–{FormatTokenCount(cap.ThinkingBudgetMax)})";
                    return ThinkingUIMode.Budget;

                case ThinkingApi.Adaptive:
                {
                    // 受け付ける強さはモデルで違う。段階を全部並べる (Claude 4.6 世代のように
                    // 途中が抜けるモデルがあるので、上限だけを出すと実態と食い違う)。
                    var (_, effortLabels) = ProviderRegistry.EffortChoicesFor(
                        _providerType, _configs[_providerType].ModelName);
                    hint = $"{cap.DisplayName}: {M("推論の強さで指定")} ({string.Join(" / ", effortLabels)})";
                    return ThinkingUIMode.Effort;
                }
            }

            if (desc.ThinkingMode != ThinkingMode.None)
            {
                hint = $"{cap.DisplayName}: {M("このモデルでは思考モード非対応")}";
                return ThinkingUIMode.None;
            }

            hint = M("現在のプロバイダーでは利用できません");
            return ThinkingUIMode.None;
        }

        private void BuildAdvancedTab(VisualElement parent)
        {
            AddHeading(parent, M("詳細設定"));
            BuildImageModelSection(parent);
            AddDivider(parent);
            BuildMeshySettings(parent);
            AddDivider(parent);

            AddSectionLabel(parent, M("ログ"), M("UnityAgentの内部ログを確認できます。"));
            var logBtn = new MD3Button(M("ログウィンドウを開く"), MD3ButtonStyle.Outlined);
            logBtn.style.marginLeft = 12;
            logBtn.style.marginRight = 12;
            logBtn.style.marginTop = 8;
            logBtn.clicked += () => AgentLogWindow.Open();
            parent.Add(logBtn);

            AddDivider(parent);
            BuildToolStatsSection(parent);
        }

        // ─── ツール呼び出し統計 ───

        private void BuildToolStatsSection(VisualElement parent)
        {
            AddSectionLabel(parent, M("ツール呼び出し統計"),
                M("ツールの実行回数・成功率・所要時間を記録し、統計ウィンドウでグラフ表示します。無効にすると記録も保存も止まります（保存済みのデータは消えません）。"));

            AddSwitchRow(parent, AgentSettings.ToolStatsEnabled,
                enabled => enabled ? M("有効 — ツールの実行を記録します") : M("無効 — 記録しません"),
                newVal =>
                {
                    AgentSettings.ToolStatsEnabled = newVal;
                    // 記録側は設定をキャッシュしているので、即座に反映させる。
                    ToolCallStats.RefreshSettingsCache();
                    return newVal;
                });

            AddSectionLabel(parent, M("明細の保持件数"),
                string.Format(
                    M("1 件ごとの明細（文字数・所要時間）を何件まで残すかです。{0}〜{1} の範囲に丸められます。上限を超えた古い明細は捨てられますが、日別の集計（呼び出し数・成功率・ツール別）はそのまま残ります。"),
                    ToolCallStats.MinMaxRecords, ToolCallStats.MaxMaxRecords));

            AddTextField(parent, M("件数"), AgentSettings.ToolStatsMaxRecords.ToString(), v =>
            {
                if (!int.TryParse(v, out int n)) return;
                // 範囲外は AgentSettings 側で丸められる。表示は次回のタブ再構築で追随する。
                AgentSettings.ToolStatsMaxRecords = n;
                ToolCallStats.RefreshSettingsCache();
            });

            var statsBtn = new MD3Button(M("統計ウィンドウを開く"), MD3ButtonStyle.Outlined);
            statsBtn.style.marginLeft = 12;
            statsBtn.style.marginRight = 12;
            statsBtn.style.marginTop = 8;
            statsBtn.clicked += () => ToolStatsWindow.Open();
            parent.Add(statsBtn);
        }

        private void BuildThinkingModeSection(VisualElement parent)
        {
            // 思考モードの設定はプロバイダーごとの値。cfg を直に読み書きする。
            var cfg = _configs[_providerType];
            var uiMode = GetThinkingUIMode(out string thinkingHint);
            bool supported = uiMode != ThinkingUIMode.None;

            AddSectionLabel(parent, M("思考モード"),
                M("AIが回答前に内部で推論ステップを実行します。精度が向上しますが、応答が遅くなりコストも増えます。"));

            // Hint
            var hintText = new MD3Text(
                (supported ? "\u2713 " : "\u2717 ") + thinkingHint,
                MD3TextStyle.BodySmall,
                color: supported ? _theme.Primary : _theme.Error);
            hintText.style.marginLeft = 16;
            hintText.style.marginRight = 12;
            parent.Add(hintText);

            // Thinking toggle
            if (supported)
            {
                AddSwitchRow(parent, cfg.UseThinking,
                    enabled => enabled ? M("有効") : M("無効"),
                    newVal => { cfg.UseThinking = newVal; SaveSettings(); RebuildContentArea(); return newVal; });

                if (cfg.UseThinking)
                {
                    if (uiMode == ThinkingUIMode.Effort)
                    {
                        // 推論の強さ
                        var effortRow = new MD3Row(8);
                        effortRow.style.marginLeft = 12;
                        effortRow.style.marginRight = 12;
                        effortRow.style.marginTop = 8;

                        var effortLabel = new MD3Text(M("推論の強さ"), MD3TextStyle.Body);
                        effortRow.Add(effortLabel);

                        // 並べるのはそのモデルが受け付ける段階だけ。Claude 4.6 世代のように途中が
                        // 抜けるモデルがあるので、ボタンの並び順と強さの添字 (levels) は別物になる。
                        // 保存値は丸めない。別のモデルを一度選んだだけで書き換わらないようにするためで、
                        // 実際に送る値は CreateProvider 側が同じ集合で丸める。
                        var (effortLevels, effortLabels) =
                            ProviderRegistry.EffortChoicesFor(_providerType, cfg.ModelName);
                        int effortIndex = Array.IndexOf(effortLevels,
                            ProviderRegistry.ClampEffort(
                                ProviderRegistry.EffortMaskFor(_providerType, cfg.ModelName),
                                cfg.EffortLevel));
                        if (effortIndex < 0) effortIndex = 0;

                        var effortSeg = new MD3SegmentedButton(effortLabels, effortIndex);
                        effortSeg.style.maxWidth = effortLabels.Length >= 5 ? 400
                            : effortLabels.Length >= 4 ? 320 : 240;
                        effortSeg.changed += idx =>
                        {
                            if (idx < 0 || idx >= effortLevels.Length) return;
                            cfg.EffortLevel = effortLevels[idx];
                            SaveSettings();
                        };
                        effortRow.Add(effortSeg);
                        parent.Add(effortRow);
                    }
                    else // Budget
                    {
                        var budgetCap = GetActiveModelCapability();
                        int budgetMin = Mathf.Max(1, budgetCap.ThinkingBudgetMin);
                        int budgetMax = budgetCap.ThinkingBudgetMax > 0
                            ? budgetCap.ThinkingBudgetMax : ProviderRegistry.MaxThinkingBudget;
                        cfg.ThinkingBudget = Mathf.Clamp(cfg.ThinkingBudget, budgetMin, budgetMax);

                        var budgetLabel = new MD3Text(
                            $"{M("思考バジェット")}: {FormatTokenCount(cfg.ThinkingBudget)} / {FormatTokenCount(budgetMax)} tokens",
                            MD3TextStyle.LabelLarge, color: _theme.Primary);
                        budgetLabel.style.marginLeft = 12;
                        budgetLabel.style.marginRight = 12;
                        parent.Add(budgetLabel);

                        var budgetSlider = new MD3Slider(cfg.ThinkingBudget, budgetMin, budgetMax, 1024);
                        budgetSlider.style.marginLeft = 12;
                        budgetSlider.style.marginRight = 12;
                        budgetSlider.changed += v =>
                        {
                            int newBudget = Mathf.RoundToInt(v / 1024f) * 1024;
                            newBudget = Mathf.Clamp(newBudget, budgetMin, budgetMax);
                            if (newBudget != cfg.ThinkingBudget)
                            {
                                cfg.ThinkingBudget = newBudget;
                                SaveSettings();
                                budgetLabel.Text = $"{M("思考バジェット")}: {FormatTokenCount(cfg.ThinkingBudget)} / {FormatTokenCount(budgetMax)} tokens";
                            }
                        };
                        parent.Add(budgetSlider);
                    }
                }
            }
            else
            {
                // Disabled switch
                var sw = new MD3Switch(cfg.UseThinking);
                sw.SetEnabled(false);
                sw.style.marginLeft = 12;
                parent.Add(sw);
            }
        }

        private void BuildImageModelSection(VisualElement parent)
        {
            AddSectionLabel(parent, M("画像生成プロバイダ"),
                M("テクスチャ生成に使用する画像生成 API の設定です。"));

            // Image provider type
            var imgProvDropdown = new MD3Dropdown(M("プロバイダー"),
                ProviderRegistry.ImageProviderDisplayNames, _imageProviderType);
            imgProvDropdown.style.marginLeft = 12;
            imgProvDropdown.style.marginRight = 12;
            imgProvDropdown.changed += idx =>
            {
                _imageProviderType = idx;
                SaveSettings();
                RebuildContentArea();
            };
            parent.Add(imgProvDropdown);

            // 前回の構築で作ったラベルは既に切り離されている。Gemini 以外では作らない
            _imageIssueLabel = null;

            if (_imageProviderType == 0) // Gemini
                BuildGeminiImageSubsection(parent);
            else if (_imageProviderType == 1) // OpenAI
                BuildOpenAIImageSubsection(parent);
            else if (_imageProviderType == 2) // ComfyUI
                BuildComfyUIImageSubsection(parent);
        }

        private void BuildGeminiImageSubsection(VisualElement parent)
        {
            // Connection mode
            var modes = new[] { "Google AI", "Vertex AI", M("カスタム") };
            var connDropdown = new MD3Dropdown(M("接続モード"), modes, _imageConnectionMode);
            connDropdown.style.marginLeft = 12;
            connDropdown.style.marginRight = 12;
            connDropdown.style.marginTop = 8;
            connDropdown.changed += idx =>
            {
                _imageConnectionMode = idx;
                SaveSettings();
                RebuildContentArea();
            };
            parent.Add(connDropdown);

            // API Key
            AddPasswordField(parent, M("API Key"), _imageApiKey, v =>
            {
                _imageApiKey = v;
                SaveSettings();
            });

            if (_imageConnectionMode == 2) // Custom
            {
                AddTextField(parent, M("エンドポイント URL"), _imageCustomEndpoint, v =>
                {
                    _imageCustomEndpoint = v;
                    SaveSettings();
                });
            }
            else if (_imageConnectionMode == 1) // Vertex AI
            {
                AddTextField(parent, M("プロジェクト ID"), _imageProjectId, v =>
                {
                    _imageProjectId = v;
                    SaveSettings();
                });

                int locIdx = Array.IndexOf(ProviderRegistry.VertexAILocationOptions, _imageLocation);
                if (locIdx < 0) locIdx = 0;
                var locDropdown = new MD3Dropdown(M("リージョン"),
                    ProviderRegistry.VertexAILocationOptions, locIdx);
                locDropdown.style.marginLeft = 12;
                locDropdown.style.marginRight = 12;
                locDropdown.style.marginTop = 8;
                locDropdown.changed += idx =>
                {
                    _imageLocation = ProviderRegistry.VertexAILocationOptions[idx];
                    SaveSettings();
                };
                parent.Add(locDropdown);
            }

            // Image model — custom toggle + dropdown/textfield
            BuildImageModelSelector(parent, M("画像モデル"), ref _imageModelName, ref _useCustomImageModel,
                ProviderRegistry.GeminiImageModelPresets);

            // imageConfig。先頭の選択肢 (空文字) のときは imageConfig 自体を送らない
            AddImageConfigDropdown(parent, M("出力の比率"), ProviderRegistry.GeminiImageAspectRatios,
                _imageAspectRatio, v => _imageAspectRatio = v);
            AddImageConfigDropdown(parent, M("出力の解像度"), ProviderRegistry.GeminiImageSizes,
                _imageSize, v => _imageSize = v);

            // モデルと解像度の食い違い、提供を終えたモデルをここで伝える。
            // 生成を頼んだ時点で GeminiImageProvider も同じ判定で弾くが、
            // 設定画面に出さないとテクスチャ生成を実行して初めて気付くことになる。
            _imageIssueLabel = new MD3Text("", MD3TextStyle.BodySmall, color: _theme.Error);
            _imageIssueLabel.style.marginLeft = 12;
            _imageIssueLabel.style.marginRight = 12;
            _imageIssueLabel.style.marginTop = 4;
            _imageIssueLabel.style.whiteSpace = WhiteSpace.Normal;
            parent.Add(_imageIssueLabel);
            UpdateImageIssue();
        }

        /// <summary>
        /// imageConfig 用のドロップダウン。values の先頭は空文字 (指定しない) であること。
        /// </summary>
        private void AddImageConfigDropdown(VisualElement parent, string label, string[] values,
            string current, Action<string> assign)
        {
            var labels = new string[values.Length];
            for (int i = 0; i < values.Length; i++)
                labels[i] = values[i].Length == 0 ? M("指定しない") : values[i];

            int idx = Array.IndexOf(values, current ?? "");
            if (idx < 0) idx = 0;

            var dd = new MD3Dropdown(label, labels, idx);
            dd.style.marginLeft = 12;
            dd.style.marginRight = 12;
            dd.style.marginTop = 8;
            dd.changed += i =>
            {
                assign(values[i]);
                UpdateImageIssue();
                SaveSettings();
            };
            parent.Add(dd);
        }

        private void BuildOpenAIImageSubsection(VisualElement parent)
        {
            AddPasswordField(parent, M("API Key"), _openaiImageApiKey, v =>
            {
                _openaiImageApiKey = v;
                SaveSettings();
            });

            AddTextField(parent, "Base URL", _openaiImageBaseUrl, v =>
            {
                _openaiImageBaseUrl = v;
                SaveSettings();
            });

            BuildImageModelSelector(parent, M("画像モデル"), ref _openaiImageModelName, ref _useCustomOpenAIImageModel,
                ProviderRegistry.OpenAIImageModelPresets);
        }

        private void BuildComfyUIImageSubsection(VisualElement parent)
        {
            AddTextField(parent, "Base URL", _comfyBaseUrl, v => { _comfyBaseUrl = v; SaveSettings(); });
            AddTextField(parent, M("チェックポイント (ckpt_name)"), _comfyCkpt, v => { _comfyCkpt = v; SaveSettings(); });
            AddTextField(parent, M("ネガティブプロンプト"), _comfyNegative, v => { _comfyNegative = v; SaveSettings(); });
            AddTextField(parent, M("Denoise (0.0〜1.0)"), _comfyDenoise, v => { _comfyDenoise = v; SaveSettings(); });
            AddTextField(parent, "Steps", _comfySteps, v => { _comfySteps = v; SaveSettings(); });
            AddTextField(parent, "CFG", _comfyCfg, v => { _comfyCfg = v; SaveSettings(); });
            AddTextField(parent, "Sampler", _comfySampler, v => { _comfySampler = v; SaveSettings(); });
            AddTextField(parent, "Scheduler", _comfyScheduler, v => { _comfyScheduler = v; SaveSettings(); });
            AddTextField(parent, M("シード (-1=毎回ランダム)"), _comfySeed, v => { _comfySeed = v; SaveSettings(); });
            AddTextField(parent, M("カスタム workflow (任意・API形式JSON。{{IMAGE}}{{POSITIVE}}{{SEED}} 等を文字列値の中に置く)"),
                _comfyWorkflowJson, v => { _comfyWorkflowJson = v; SaveSettings(); });
        }

        private void BuildImageModelSelector(VisualElement parent, string label,
            ref string modelName, ref bool useCustom, string[] presets)
        {
            // Capture by value for closures
            string currentModel = modelName;
            bool currentCustom = useCustom;

            var customRow = new MD3Row(8);
            customRow.style.marginLeft = 12;
            customRow.style.marginRight = 12;
            customRow.style.marginTop = 12;

            var customSwitch = new MD3Switch(currentCustom);
            customRow.Add(customSwitch);
            var customLabel = new MD3Text(M("カスタムモデル"), MD3TextStyle.Body);
            customRow.Add(customLabel);
            parent.Add(customRow);

            if (currentCustom)
            {
                var tf = new MD3TextField(label);
                tf.Value = currentModel;
                tf.style.marginLeft = 12;
                tf.style.marginRight = 12;
                tf.style.marginTop = 4;
                tf.changed += v =>
                {
                    // We need to use a field reference since ref params can't be captured
                    // This is handled by SaveSettings reading from fields
                    if (presets == ProviderRegistry.GeminiImageModelPresets)
                    {
                        _imageModelName = v;
                        UpdateImageIssue();
                    }
                    else
                        _openaiImageModelName = v;
                    SaveSettings();
                };
                parent.Add(tf);
            }
            else
            {
                int idx = Array.IndexOf(presets, currentModel);
                if (idx < 0) idx = 0;
                var dd = new MD3Dropdown(label, presets, idx);
                dd.style.marginLeft = 12;
                dd.style.marginRight = 12;
                dd.style.marginTop = 4;
                dd.changed += i =>
                {
                    if (presets == ProviderRegistry.GeminiImageModelPresets)
                    {
                        _imageModelName = presets[i];
                        UpdateImageIssue();
                    }
                    else
                        _openaiImageModelName = presets[i];
                    SaveSettings();
                };
                parent.Add(dd);
            }

            customSwitch.changed += newVal =>
            {
                if (presets == ProviderRegistry.GeminiImageModelPresets)
                {
                    _useCustomImageModel = newVal;
                    if (!newVal && Array.IndexOf(presets, _imageModelName) < 0)
                        _imageModelName = presets[0];
                }
                else
                {
                    _useCustomOpenAIImageModel = newVal;
                    if (!newVal && Array.IndexOf(presets, _openaiImageModelName) < 0)
                        _openaiImageModelName = presets[0];
                }
                SaveSettings();
                RebuildContentArea();
            };
        }

        private void BuildMeshySettings(VisualElement parent)
        {
            AddSectionLabel(parent,
                "Meshy API (3D " + M("生成") + ")",
                M("テキストや画像から3Dメッシュを生成します。APIキーは meshy.ai/settings/api から取得できます。"));

            AddPasswordField(parent, "Meshy API Key", _meshyApiKey, v =>
            {
                _meshyApiKey = v;
                SaveSettings();
            });
        }

        // ═══════════════════════════════════════════════════════
        //  Provider settings — unified dispatch
        // ═══════════════════════════════════════════════════════

        private void BuildProviderSettings(VisualElement parent, LLMProviderType type)
        {
            var desc = ProviderRegistry.Get(type);
            var cfg = _configs[type];

            // MCP Server プロバイダーは LLM 呼び出しを行わないので、情報表示のみ
            if (type == LLMProviderType.MCPServer)
            {
                BuildMCPServerProviderInfo(parent, desc);
                return;
            }

            switch (desc.SettingsKind)
            {
                case ProviderSettingsKind.Gemini:
                    BuildGeminiSettings(parent, cfg, desc);
                    break;
                case ProviderSettingsKind.VertexAI:
                    BuildVertexAISettings(parent, cfg, desc);
                    break;
                case ProviderSettingsKind.OpenAICompatibleApiKey:
                    BuildOpenAICompatibleApiKeySettings(parent, cfg, desc);
                    break;
                case ProviderSettingsKind.OpenAICompatibleUrl:
                    BuildOpenAICompatibleUrlSettings(parent, cfg, desc);
                    break;
                case ProviderSettingsKind.ClaudeApi:
                    BuildClaudeApiSettings(parent, cfg, desc);
                    break;
                case ProviderSettingsKind.CliProvider:
                    BuildCliProviderSettings(parent, cfg, desc);
                    break;
                case ProviderSettingsKind.BrowserBridge:
                    BuildGeminiWebSettings(parent, cfg);
                    break;
                case ProviderSettingsKind.Clipboard:
                    BuildClipboardSettings(parent, desc);
                    break;
            }
        }

        // ─── MCP Server provider info ───

        private void BuildMCPServerProviderInfo(VisualElement parent, ProviderDescriptor desc)
        {
            AddSectionLabel(parent, desc.SectionTitle, M(desc.DescriptionKey));

            bool serverRunning = MCP.AgentMCPServer.Shared != null && MCP.AgentMCPServer.Shared.IsRunning;
            string endpoint = serverRunning
                ? MCP.AgentMCPServer.Shared.Endpoint
                : $"http://localhost:{AgentSettings.MCPServerPort}/mcp";

            var statusText = serverRunning
                ? $"● Running — {endpoint}"
                : M("○ 停止中 — MCP タブで有効化してください");
            var statusLabel = new MD3Text(statusText,
                MD3TextStyle.LabelLarge,
                color: serverRunning ? _theme.Primary : _theme.OnSurfaceVariant);
            statusLabel.style.marginLeft = 12;
            statusLabel.style.marginRight = 12;
            statusLabel.style.marginTop = 8;
            parent.Add(statusLabel);

            var hint = new MD3Text(
                M("このモードを選択すると UnityAgent はチャット入力を受け付けません。"
                  + " 外部エージェントからの MCP 経由のツール呼び出しのみを処理します。"
                  + " AskUser 等のユーザー対話 (メッシュ選択、確認ダイアログ) は引き続き動作します。"),
                MD3TextStyle.BodySmall,
                color: _theme.OnSurfaceVariant);
            hint.style.marginLeft = 12;
            hint.style.marginRight = 12;
            hint.style.marginTop = 8;
            hint.style.whiteSpace = WhiteSpace.Normal;
            parent.Add(hint);
        }

        // ─── Gemini ───

        private void BuildGeminiSettings(VisualElement parent, ProviderConfig cfg, ProviderDescriptor desc)
        {
            AddSectionLabel(parent, desc.SectionTitle + " " + M("設定"), M(desc.DescriptionKey));

            // Connection mode
            var modes = new[] { "Google AI", M("カスタム") };
            int modeIdx = cfg.GeminiMode == GeminiConnectionMode.Custom ? 1 : 0;
            var connDropdown = new MD3Dropdown(M("接続モード"), modes, modeIdx);
            connDropdown.style.marginLeft = 12;
            connDropdown.style.marginRight = 12;
            connDropdown.changed += idx =>
            {
                cfg.GeminiMode = idx == 1 ? GeminiConnectionMode.Custom : GeminiConnectionMode.GoogleAI;
                SaveSettings();
                RebuildContentArea();
            };
            parent.Add(connDropdown);

            AddPasswordField(parent, M("API Key"), cfg.ApiKey, v =>
            {
                cfg.ApiKey = v;
                SaveSettings();
            });

            if (cfg.GeminiMode == GeminiConnectionMode.Custom)
            {
                AddTextField(parent, M("エンドポイント URL"), cfg.CustomEndpoint, v =>
                {
                    cfg.CustomEndpoint = v;
                    SaveSettings();
                });
            }
            else
            {
                // API version dropdown
                int verIdx = Array.IndexOf(ProviderRegistry.GoogleAIApiVersions, cfg.ApiVersion);
                if (verIdx < 0) verIdx = 0;
                var verDropdown = new MD3Dropdown(M("API バージョン"),
                    ProviderRegistry.GoogleAIApiVersionLabels, verIdx);
                verDropdown.style.marginLeft = 12;
                verDropdown.style.marginRight = 12;
                verDropdown.style.marginTop = 8;
                verDropdown.changed += idx =>
                {
                    cfg.ApiVersion = ProviderRegistry.GoogleAIApiVersions[idx];
                    SaveSettings();
                };
                parent.Add(verDropdown);

                // Model selector
                BuildModelSelector(parent, M("モデル"), cfg, desc.ModelPresets, desc.ModelDisplayNames);

                // Refresh models button
                var refreshRow = new MD3Row(8);
                refreshRow.style.marginLeft = 12;
                refreshRow.style.marginRight = 12;
                refreshRow.style.marginTop = 8;

                var refreshBtn = new MD3Button(
                    _isFetchingGeminiModels ? M("取得中...") : M("モデル一覧を更新"),
                    MD3ButtonStyle.Tonal);
                refreshBtn.IsDisabled = string.IsNullOrEmpty(cfg.ApiKey) || _isFetchingGeminiModels;
                refreshBtn.clicked += () =>
                {
                    _isFetchingGeminiModels = true;
                    RebuildContentArea();
                    EditorCoroutineUtility.StartCoroutineOwnerless(
                        ModelCapabilityRegistry.FetchGeminiModels(cfg.ApiKey, cfg.ApiVersion, ok =>
                        {
                            _isFetchingGeminiModels = false;
                            if (ok)
                            {
                                // descriptor はキャッシュされているので、これを呼ばないと
                                // 取得したモデルがドロップダウンに 1 件も出ない。
                                ProviderRegistry.RefreshModelPresets();
                                // 保存済みモデル名が取得結果に含まれていれば、カスタム扱いを解除する。
                                var refreshed = ProviderRegistry.Get(LLMProviderType.Gemini);
                                if (refreshed.ModelPresets != null &&
                                    Array.IndexOf(refreshed.ModelPresets, cfg.ModelName) >= 0)
                                    cfg.UseCustomModel = false;
                                ShowSnackbar(M("モデル一覧を更新しました"));
                            }
                            else
                            {
                                ShowSnackbar(M("モデル一覧の取得に失敗しました。Console のログを確認してください"));
                            }
                            RebuildContentArea();
                        }));
                };
                refreshRow.Add(refreshBtn);

                if (ModelCapabilityRegistry.HasDynamicGeminiModels)
                {
                    var countLabel = new MD3Text(
                        $"{ModelCapabilityRegistry.GetDynamicGeminiModelIds().Length} {M("モデル取得済み")}",
                        MD3TextStyle.BodySmall, color: _theme.OnSurfaceVariant);
                    refreshRow.Add(countLabel);
                }
                parent.Add(refreshRow);
            }

            BuildGeminiFeatures(parent, cfg);
        }

        // ─── Vertex AI ───

        private void BuildVertexAISettings(VisualElement parent, ProviderConfig cfg, ProviderDescriptor desc)
        {
            AddSectionLabel(parent, desc.SectionTitle + " " + M("設定"), M(desc.DescriptionKey));

            AddPasswordField(parent, M("API Key"), cfg.ApiKey, v =>
            {
                cfg.ApiKey = v;
                SaveSettings();
            });

            AddTextField(parent, M("プロジェクト ID"), cfg.ProjectId, v =>
            {
                cfg.ProjectId = v;
                SaveSettings();
            });

            // Region
            int locIdx = Array.IndexOf(ProviderRegistry.VertexAILocationOptions, cfg.Location);
            if (locIdx < 0) locIdx = 0;
            var locDropdown = new MD3Dropdown(M("リージョン"),
                ProviderRegistry.VertexAILocationOptions, locIdx);
            locDropdown.style.marginLeft = 12;
            locDropdown.style.marginRight = 12;
            locDropdown.style.marginTop = 8;
            locDropdown.changed += idx =>
            {
                cfg.Location = ProviderRegistry.VertexAILocationOptions[idx];
                SaveSettings();
            };
            parent.Add(locDropdown);

            // API version
            int verIdx = Array.IndexOf(ProviderRegistry.VertexAIApiVersions, cfg.ApiVersion);
            if (verIdx < 0) verIdx = 0;
            var verDropdown = new MD3Dropdown(M("API バージョン"),
                ProviderRegistry.VertexAIApiVersionLabels, verIdx);
            verDropdown.style.marginLeft = 12;
            verDropdown.style.marginRight = 12;
            verDropdown.style.marginTop = 8;
            verDropdown.changed += idx =>
            {
                cfg.ApiVersion = ProviderRegistry.VertexAIApiVersions[idx];
                SaveSettings();
            };
            parent.Add(verDropdown);

            BuildModelSelector(parent, M("モデル"), cfg, desc.ModelPresets, desc.ModelDisplayNames);
            BuildGeminiFeatures(parent, cfg);
        }

        // ─── Gemini 組み込み機能 ───

        private void BuildGeminiFeatures(VisualElement parent, ProviderConfig cfg)
        {
            AddDivider(parent);
            AddSectionLabel(parent, M("組み込み機能"),
                M("Gemini API のサーバーサイド機能を有効にします。コストが増加する場合があります。"));

            // Google Search
            AddSwitchRow(parent, cfg.GeminiGoogleSearch,
                enabled => M("Google 検索グラウンディング"),
                newVal => { cfg.GeminiGoogleSearch = newVal; SaveSettings(); return newVal; });

            // Code Execution
            AddSwitchRow(parent, cfg.GeminiCodeExecution,
                enabled => M("コード実行 (Python)"),
                newVal => { cfg.GeminiCodeExecution = newVal; SaveSettings(); return newVal; });

            // URL Context
            AddSwitchRow(parent, cfg.GeminiUrlContext,
                enabled => M("URL コンテキスト"),
                newVal => { cfg.GeminiUrlContext = newVal; SaveSettings(); return newVal; });

            // Safety level
            AddDivider(parent);
            AddSectionLabel(parent, M("安全性設定"), M("コンテンツフィルタリングのしきい値を設定します。"));

            var safetyLabels = new[] { M("デフォルト"), "Block None", "Block Only High", "Block Medium+", "Block Low+" };
            var safetyDropdown = new MD3Dropdown(M("しきい値"), safetyLabels, cfg.GeminiSafetyLevel);
            safetyDropdown.style.marginLeft = 12;
            safetyDropdown.style.marginRight = 12;
            safetyDropdown.changed += idx =>
            {
                cfg.GeminiSafetyLevel = idx;
                SaveSettings();
            };
            parent.Add(safetyDropdown);

            // Media resolution
            AddDivider(parent);
            AddSectionLabel(parent, M("画像解像度"), M("入力画像のトークン消費量を制御します。"));

            var resLabels = new[] { M("デフォルト") + " (HIGH)", "LOW (280 tokens)", "MEDIUM (560 tokens)", "HIGH (1120 tokens)" };
            var resDropdown = new MD3Dropdown(M("解像度"), resLabels, cfg.GeminiMediaResolution);
            resDropdown.style.marginLeft = 12;
            resDropdown.style.marginRight = 12;
            resDropdown.changed += idx =>
            {
                cfg.GeminiMediaResolution = idx;
                SaveSettings();
            };
            parent.Add(resDropdown);
        }

        // ─── OpenAI-compatible (API key + model selector) ───

        private void BuildOpenAICompatibleApiKeySettings(VisualElement parent, ProviderConfig cfg, ProviderDescriptor desc)
        {
            AddSectionLabel(parent, desc.SectionTitle + " " + M("設定"), M(desc.DescriptionKey));

            AddPasswordField(parent, M("API Key"), cfg.ApiKey, v =>
            {
                cfg.ApiKey = v;
                SaveSettings();
            });

            BuildModelSelector(parent, M("モデル"), cfg, desc.ModelPresets, desc.ModelDisplayNames);
        }

        // ─── OpenAI-compatible (URL-based) ───

        private void BuildOpenAICompatibleUrlSettings(VisualElement parent, ProviderConfig cfg, ProviderDescriptor desc)
        {
            AddSectionLabel(parent, desc.SectionTitle + " " + M("設定"), M(desc.DescriptionKey));

            if (desc.SettingsKeyApiKey != null)
            {
                AddPasswordField(parent, M("API Key"), cfg.ApiKey, v =>
                {
                    cfg.ApiKey = v;
                    SaveSettings();
                });
            }

            AddTextField(parent, M("ベースURL"), cfg.BaseUrl, v =>
            {
                cfg.BaseUrl = v;
                SaveSettings();
            });

            if (desc.ModelPresets != null)
            {
                BuildModelSelector(parent, M("モデル"), cfg, desc.ModelPresets, desc.ModelDisplayNames);
            }
            else
            {
                AddTextField(parent, M("モデル名"), cfg.ModelName, v =>
                {
                    cfg.ModelName = v;
                    SaveSettings();
                });
            }
        }

        // ─── Claude API ───

        private void BuildClaudeApiSettings(VisualElement parent, ProviderConfig cfg, ProviderDescriptor desc)
        {
            AddSectionLabel(parent, desc.SectionTitle + " " + M("設定"), M(desc.DescriptionKey));

            AddPasswordField(parent, M("API Key"), cfg.ApiKey, v =>
            {
                cfg.ApiKey = v;
                SaveSettings();
            });

            BuildModelSelector(parent, M("モデル"), cfg, desc.ModelPresets, desc.ModelDisplayNames);
        }

        // ─── CLI providers ───

        private void BuildCliProviderSettings(VisualElement parent, ProviderConfig cfg, ProviderDescriptor desc)
        {
            AddSectionLabel(parent, desc.SectionTitle + " " + M("設定"), M(desc.DescriptionKey));

            AddTextField(parent, M("CLIパス"), cfg.CliPath, v =>
            {
                cfg.CliPath = v;
                SaveSettings();
            });

            BuildModelSelector(parent, M("モデル"), cfg, desc.ModelPresets, desc.ModelDisplayNames);
        }

        // ─── Clipboard ───

        private void BuildClipboardSettings(VisualElement parent, ProviderDescriptor desc)
        {
            AddSectionLabel(parent, M(desc.SectionTitle) + " " + M("設定"), M(desc.DescriptionKey));

            var banner = new MD3Banner(
                M("プロンプトがクリップボードにコピーされます。外部のチャットサービスで回答を取得し、テキストエリアに貼り付けてください。"),
                MD3Icon.Info);
            banner.style.marginLeft = 12;
            banner.style.marginRight = 12;
            parent.Add(banner);
        }

        // ─── Web Browser (Gemini / ChatGPT / Copilot) ───

        private void BuildGeminiWebSettings(VisualElement parent, ProviderConfig cfg)
        {
            var desc = ProviderRegistry.Get(LLMProviderType.Gemini_Web);
            AddSectionLabel(parent, desc.SectionTitle + " " + M("設定"), M(desc.DescriptionKey));

            // Warning banner
            var banner = new MD3Banner(
                M("シークレットモード（プライベートウィンドウ）の使用を強く推奨します。" +
                  "通常モードでは会話履歴がブラウザとサービス側の両方に保存され、学習データとして利用される可能性があります。\n" +
                  "\n" +
                  "個人アカウント経由でプロジェクト情報（コード・階層構造など）がサービスに送信されます。" +
                  "機密情報を含むプロジェクトでの使用には十分注意してください。\n" +
                  "\n" +
                  "API 接続と比べて不安定です。ブラウザやサイトの更新により動作しなくなる可能性があります。" +
                  "また、サービスの利用規約により自動化アクセスが制限される場合があります。"),
                MD3Icon.Warning);
            banner.style.marginLeft = 12;
            banner.style.marginRight = 12;
            parent.Add(banner);

            // Port
            AddTextField(parent, M("WebSocket ポート"), cfg.Port.ToString(), v =>
            {
                if (int.TryParse(v, out int newPort) && newPort > 0 && newPort <= 65535)
                {
                    cfg.Port = newPort;
                    SaveSettings();
                }
            });

            // Connection status
            bool isConnected = BrowserBridgeState.IsConnected;
            bool isRunning = Providers.BrowserBridge.BrowserBridgeServerManager.IsRunning;
            string statusText = isConnected
                ? M("Chrome 拡張機能: 接続中")
                : isRunning
                    ? M("Chrome 拡張機能: 待機中 (未接続)")
                    : M("サーバー: 停止中");

            var statusLabel = new MD3Text(statusText, MD3TextStyle.LabelLarge,
                color: isConnected ? _theme.Primary : _theme.OnSurfaceVariant);
            statusLabel.style.marginLeft = 12;
            statusLabel.style.marginTop = 8;
            parent.Add(statusLabel);

            // ペアリング: 初めて接続した拡張機能は、Unity の確認で許可したときだけ受ける。
            bool isPaired = Providers.BrowserBridge.BrowserBridgeServerManager.IsPaired;
            var pairingLabel = new MD3Text(
                isPaired
                    ? M("ペアリング: 済み (この PC の拡張機能だけが接続できます)")
                    : M("ペアリング: まだ (拡張機能が初めて接続したときに確認を出します)"),
                MD3TextStyle.BodySmall, color: _theme.OnSurfaceVariant);
            pairingLabel.style.marginLeft = 12;
            pairingLabel.style.marginTop = 4;
            parent.Add(pairingLabel);

            if (isPaired)
            {
                var unpairBtn = new MD3Button(M("ペアリングを解除"), MD3ButtonStyle.Outlined);
                unpairBtn.style.marginLeft = 12;
                unpairBtn.style.marginRight = 12;
                unpairBtn.style.marginTop = 4;
                unpairBtn.clicked += () =>
                {
                    Providers.BrowserBridge.BrowserBridgeServerManager.ResetPairing();
                    RebuildContentArea();
                };
                parent.Add(unpairBtn);
            }

            // 「パッケージ化されていない拡張機能を読み込む」で入れた開発版は、ウェブストア版と ID が違う。
            AddTextField(parent, M("追加で許可する拡張機能 ID (開発版)"),
                Providers.BrowserBridge.BrowserBridgeServerManager.ExtraExtensionIds, v =>
                {
                    Providers.BrowserBridge.BrowserBridgeServerManager.ExtraExtensionIds = v;
                    // 待ち受け中のサーバーは起動時に読んだ値を使うので、次の起動から反映される。
                });

            // Chrome Web Store check (once)
            if (!_storeCheckDone && _storeCheckRequest == null)
            {
                _storeCheckRequest = UnityEngine.Networking.UnityWebRequest.Get(ChromeStoreUrl);
                _storeCheckRequest.timeout = 10;
                _storeCheckRequest.SendWebRequest();
                EditorApplication.update += PollStoreCheck;
            }

            if (_storeAvailable)
            {
                var storeBtn = new MD3Button(M("Chrome Web Store から拡張機能をインストール"),
                    MD3ButtonStyle.Filled);
                storeBtn.style.marginLeft = 12;
                storeBtn.style.marginRight = 12;
                storeBtn.style.marginTop = 8;
                storeBtn.clicked += () => Application.OpenURL(ChromeStoreUrl);
                parent.Add(storeBtn);

                var instrBanner = new MD3Banner(
                    M("セットアップ手順:\n" +
                      "1. 上のボタンから Chrome 拡張機能をインストール\n" +
                      "2. gemini.google.com / chatgpt.com / copilot.microsoft.com を開く\n" +
                      "3. 拡張機能のポップアップで接続状態を確認"),
                    MD3Icon.Info);
                instrBanner.style.marginLeft = 12;
                instrBanner.style.marginRight = 12;
                instrBanner.style.marginTop = 8;
                parent.Add(instrBanner);
            }
            else
            {
                string extPath = GetBrowserExtensionPath();

                var openBtn = new MD3Button(M("BrowserExtension~ をエクスプローラーで開く"),
                    MD3ButtonStyle.Filled);
                openBtn.style.marginLeft = 12;
                openBtn.style.marginRight = 12;
                openBtn.style.marginTop = 8;
                openBtn.clicked += () => EditorUtility.RevealInFinder(extPath);
                parent.Add(openBtn);

                var pathLabel = new MD3Text(extPath, MD3TextStyle.BodySmall,
                    color: _theme.OnSurfaceVariant);
                pathLabel.style.marginLeft = 12;
                pathLabel.style.marginRight = 12;
                parent.Add(pathLabel);

                var instrBanner = new MD3Banner(
                    M("セットアップ手順:\n" +
                      "1. chrome://extensions を開き「デベロッパーモード」を有効にする\n" +
                      "2. 「パッケージ化されていない拡張機能を読み込む」→ 上記フォルダを選択\n" +
                      "3. gemini.google.com / chatgpt.com / copilot.microsoft.com を開く\n" +
                      "4. 拡張機能のポップアップで接続状態を確認"),
                    MD3Icon.Info);
                instrBanner.style.marginLeft = 12;
                instrBanner.style.marginRight = 12;
                instrBanner.style.marginTop = 8;
                parent.Add(instrBanner);
            }
        }

        private double _bridgePollDeadline;
        private bool? _bridgePollLastConnected;
        private bool? _bridgePollLastStarting;

        /// <summary>
        /// Bridge トグル/モード切替直後、UI の status テキストが
        /// "starting…" → "connected" に自動で遷移するように数秒 polling する。
        /// </summary>
        private void SchedulePollBridgeStatus()
        {
            _bridgePollDeadline = EditorApplication.timeSinceStartup + 8.0;
            _bridgePollLastConnected = null;
            _bridgePollLastStarting = null;
            EditorApplication.update -= PollBridgeStatus;
            EditorApplication.update += PollBridgeStatus;
        }

        private void PollBridgeStatus()
        {
            bool connected = AgentMCPBridgeClient.Shared.IsConnected;
            bool starting = AgentMCPBridgeClient.Shared.IsStarting;

            if (_bridgePollLastConnected != connected || _bridgePollLastStarting != starting)
            {
                _bridgePollLastConnected = connected;
                _bridgePollLastStarting = starting;
                if (_settingsTabIndex == 4) RebuildContentArea();
            }

            if (connected || EditorApplication.timeSinceStartup > _bridgePollDeadline)
            {
                EditorApplication.update -= PollBridgeStatus;
            }
        }

        private void PollStoreCheck()
        {
            if (_storeCheckRequest == null || !_storeCheckRequest.isDone) return;
            _storeAvailable = _storeCheckRequest.responseCode == 200;
            _storeCheckDone = true;
            _storeCheckRequest.Dispose();
            _storeCheckRequest = null;
            EditorApplication.update -= PollStoreCheck;
            if (_settingsTabIndex == 1) RebuildContentArea();
        }

        private static string GetBrowserExtensionPath()
        {
            string packageRoot = System.IO.Path.GetFullPath("Assets/紫陽花広場/UnityAgent");
            return System.IO.Path.Combine(packageRoot, "BrowserExtension~");
        }

        // ═══════════════════════════════════════════════════════
        //  Model selector (shared)
        // ═══════════════════════════════════════════════════════

        private void BuildModelSelector(VisualElement parent, string label,
            ProviderConfig cfg, string[] presets, string[] displayNames)
        {
            // Model dropdown (when not custom)
            if (!cfg.UseCustomModel)
            {
                int idx = presets != null ? Array.IndexOf(presets, cfg.ModelName) : -1;
                if (idx < 0) idx = 0;
                var modelDropdown = new MD3Dropdown(label, displayNames ?? presets, idx);
                modelDropdown.style.marginLeft = 12;
                modelDropdown.style.marginRight = 12;
                modelDropdown.style.marginTop = 12;
                modelDropdown.changed += i =>
                {
                    if (presets != null)
                    {
                        cfg.ModelName = presets[i];
                        SaveSettings();
                        // 思考の指定方法も選べる強さもモデルで変わるので、思考モードの節を作り直す。
                        // これが無いと、モデルを変えても前のモデル向けの UI が残る。
                        RebuildContentArea();
                    }
                };
                parent.Add(modelDropdown);
            }

            // Custom model toggle
            var customRow = new MD3Row(8);
            customRow.style.marginLeft = 12;
            customRow.style.marginRight = 12;
            customRow.style.marginTop = 8;

            var customSwitch = new MD3Switch(cfg.UseCustomModel);
            customRow.Add(customSwitch);
            customRow.Add(new MD3Text(M("カスタムモデル"), MD3TextStyle.Body));
            parent.Add(customRow);

            customSwitch.changed += newVal =>
            {
                cfg.UseCustomModel = newVal;
                if (!newVal && presets != null && presets.Length > 0 && Array.IndexOf(presets, cfg.ModelName) < 0)
                    cfg.ModelName = presets[0];
                SaveSettings();
                RebuildContentArea();
            };

            // Custom model text field
            if (cfg.UseCustomModel)
            {
                var tf = new MD3TextField(M("モデル名"));
                tf.Value = cfg.ModelName;
                tf.style.marginLeft = 12;
                tf.style.marginRight = 12;
                tf.style.marginTop = 4;
                parent.Add(tf);

                // 廃止済み / 未登録のモデル名を黙って通すと、後で 429 や 404 になって初めて気付くことになる。
                //
                // Google AI のチャットに限る。Vertex AI はバージョン付き ID を受け付け、
                // OpenAI 互換の先が Gemini を中継していることもあるので、
                // そこに当てると正常な設定に赤い警告を出してしまう。
                bool checksModelName = _providerType == LLMProviderType.Gemini;
                MD3Text modelWarning = null;
                if (checksModelName)
                {
                    modelWarning = new MD3Text("", MD3TextStyle.BodySmall, color: _theme.Error);
                    modelWarning.style.marginLeft = 12;
                    modelWarning.style.marginRight = 12;
                    modelWarning.style.marginTop = 4;
                    modelWarning.style.whiteSpace = WhiteSpace.Normal;
                    parent.Add(modelWarning);
                    UpdateModelWarning(modelWarning, cfg.ModelName);
                }

                tf.changed += v =>
                {
                    cfg.ModelName = v;
                    if (modelWarning != null) UpdateModelWarning(modelWarning, v);
                    SaveSettings();
                };
            }
        }

        /// <summary>カスタムモデル名がレジストリから見て怪しい場合に注意を出す。問題なければ隠す。</summary>
        private void UpdateModelWarning(MD3Text label, string modelId)
        {
            string note;
            switch (ModelCapabilityRegistry.ClassifyGeminiModel(modelId))
            {
                case ModelCapabilityRegistry.GeminiModelStatus.Retired:
                    note = string.Format(
                        M("モデル '{0}' は Google が提供を終了しています。現行のモデルに変更してください。"), modelId);
                    break;
                case ModelCapabilityRegistry.GeminiModelStatus.Unlisted:
                    note = string.Format(
                        M("モデル '{0}' は一覧にありません。綴り違いか、提供が終了した可能性があります。"), modelId);
                    break;
                default:
                    note = null;
                    break;
            }

            label.Text = note ?? "";
            label.style.display = note == null ? DisplayStyle.None : DisplayStyle.Flex;
        }

        /// <summary>
        /// 保存されたコンテキスト上限がモデルの上限を超えている場合に、実際に使う値を伝える。
        /// 問題なければ隠す。
        ///
        /// 上限の設定キー (UnityAgent_{type}_MaxContextTokens) はプロバイダー単位でモデル単位ではない。
        /// コンテキストの大きいモデルで上限いっぱいに設定したあと、同じプロバイダー内で小さいモデルに
        /// 切り替えると過大な保存値が残るが、スライダーは操作した瞬間にしかクランプしないので
        /// 設定画面を開いただけでは直らない。実際に使う値は AgentSettings.ResolveMaxContextTokens が
        /// モデルの上限に収める。
        /// </summary>
        private void UpdateContextNote(MD3Text label, int configValue, int modelInputLimit)
        {
            bool over = configValue > 0 && modelInputLimit > 0 && configValue > modelInputLimit;
            label.Text = over
                ? string.Format(
                    M("設定値 {0} はこのモデルの上限 {1} を超えています。実際には {1} で打ち切ります。"),
                    FormatTokenCount(configValue), FormatTokenCount(modelInputLimit))
                : "";
            label.style.display = over ? DisplayStyle.Flex : DisplayStyle.None;
        }

        /// <summary>画像モデルと imageConfig の組み合わせに問題があれば注意を出す。問題なければ隠す。</summary>
        private void UpdateImageIssue()
        {
            if (_imageIssueLabel == null) return;
            string note = DescribeImageModelIssue();
            _imageIssueLabel.Text = note ?? "";
            _imageIssueLabel.style.display = note == null ? DisplayStyle.None : DisplayStyle.Flex;
        }

        /// <summary>提供終了モデル / 対応外の解像度なら注意文を返す。問題なければ null。</summary>
        private string DescribeImageModelIssue()
        {
            if (Array.IndexOf(ProviderRegistry.RetiredGeminiImageModels, _imageModelName) >= 0)
                return string.Format(
                    M("モデル '{0}' は Google が提供を終了しています。現行のモデルに変更してください。"), _imageModelName);

            if (string.IsNullOrEmpty(_imageSize)) return null;

            // 一覧に無いモデル名は判断材料が無いので何も言わない
            var sizes = ProviderRegistry.GeminiImageSizesFor(_imageModelName);
            if (sizes == null || Array.IndexOf(sizes, _imageSize) >= 0) return null;

            return string.Format(
                M("解像度 {0} はモデル '{1}' では使えません。このモデルが受け付けるのは {2} です。"),
                _imageSize, _imageModelName, string.Join(" / ", sizes));
        }

        // ═══════════════════════════════════════════════════════
        //  Theme tab
        // ═══════════════════════════════════════════════════════

        private void BuildThemeTab(VisualElement parent)
        {
            AddHeading(parent, M("テーマ設定"));
            AddSectionLabel(parent, M("カラーモード"),
                M("UIのカラーテーマを選択します。「カスタム」で自由に配色を調整できます。"));

            // Theme mode
            var themeLabels = new[] { M("自動"), M("ダーク"), M("ライト"), M("カスタム") };
            var themeSeg = new MD3SegmentedButton(themeLabels, _themeMode);
            themeSeg.style.marginLeft = 12;
            themeSeg.style.marginRight = 12;
            themeSeg.style.maxWidth = 360;
            themeSeg.changed += idx =>
            {
                _themeMode = idx;
                AgentSettings.ThemeMode = idx;
                if (idx == 3 && !_customThemeLoaded)
                    LoadCustomTheme();
                NotifyMainWindowTheme();
                // テーマ変更を自身にも反映
                _theme = ResolveTheme();
                _theme.ApplyTo(rootVisualElement);
                _rightPanel.style.backgroundColor = _theme.SurfaceContainerHigh;
                BuildRightPanel();
                RebuildContentArea();
            };
            parent.Add(themeSeg);

            // Custom palette editor
            if (_themeMode == 3)
            {
                if (!_customThemeLoaded || _customTheme == null)
                    LoadCustomTheme();

                AddDivider(parent);
                AddSectionLabel(parent, M("色から生成"),
                    M("1色を選ぶだけでMaterial Design 3のカラーパレットを自動生成します。"));

                // Seed color (using Unity's built-in ColorField via IMGUIContainer)
                var seedRow = new MD3Row(8);
                seedRow.style.marginLeft = 12;
                seedRow.style.marginRight = 12;

                var seedLabel = new MD3Text(M("シードカラー"), MD3TextStyle.Body);
                seedRow.Add(seedLabel);

                var seedImgui = new IMGUIContainer(() =>
                {
                    var newSeed = EditorGUILayout.ColorField(GUIContent.none, _seedColor, true, false, false,
                        GUILayout.Width(60), GUILayout.Height(24));
                    if (newSeed != _seedColor)
                    {
                        _seedColor = newSeed;
                        AgentSettings.SeedColor = newSeed;
                    }
                });
                seedImgui.style.width = 64;
                seedImgui.style.height = 28;
                seedRow.Add(seedImgui);
                parent.Add(seedRow);

                // Generate buttons
                var genRow = new MD3Row(8);
                genRow.style.marginLeft = 12;
                genRow.style.marginRight = 12;
                genRow.style.marginTop = 8;

                var genDarkBtn = new MD3Button(M("ダークで生成"), MD3ButtonStyle.Filled);
                genDarkBtn.clicked += () => ApplyBaseTheme(AgentSettings.GenerateThemeFromSeed(_seedColor, true));
                genRow.Add(genDarkBtn);

                var genLightBtn = new MD3Button(M("ライトで生成"), MD3ButtonStyle.Filled);
                genLightBtn.clicked += () => ApplyBaseTheme(AgentSettings.GenerateThemeFromSeed(_seedColor, false));
                genRow.Add(genLightBtn);
                parent.Add(genRow);

                // Manual edit
                AddDivider(parent);
                AddSectionLabel(parent, M("カスタムカラー"),
                    M("パレットの各色を個別に編集します。既存テーマをベースに調整することもできます。"));

                // Copy/reset buttons
                var copyRow = new MD3Row(8, wrap: true);
                copyRow.style.marginLeft = 12;
                copyRow.style.marginRight = 12;

                var darkCopyBtn = new MD3Button(M("ダークから複製"), MD3ButtonStyle.Outlined);
                darkCopyBtn.clicked += () => ApplyBaseTheme(MD3Theme.Dark());
                copyRow.Add(darkCopyBtn);

                var lightCopyBtn = new MD3Button(M("ライトから複製"), MD3ButtonStyle.Outlined);
                lightCopyBtn.clicked += () => ApplyBaseTheme(MD3Theme.Light());
                copyRow.Add(lightCopyBtn);

                var resetBtn = new MD3Button(M("デフォルトに戻す"), MD3ButtonStyle.Outlined);
                resetBtn.clicked += () =>
                {
                    AgentSettings.ClearAllThemeColors();
                    _customTheme = MD3Theme.Auto();
                    NotifyMainWindowTheme();
                    RebuildContentArea();
                };
                copyRow.Add(resetBtn);
                parent.Add(copyRow);

                // Color groups as foldouts
                var groups = AgentSettings.PaletteColorGroups;
                var names = AgentSettings.PaletteColorNames;

                for (int g = 0; g < groups.Length; g++)
                {
                    var group = groups[g];
                    var foldout = new MD3Foldout(group.label, false);
                    foldout.style.marginLeft = 12;
                    foldout.style.marginRight = 12;
                    foldout.style.marginTop = 4;

                    for (int i = group.start; i < group.start + group.count; i++)
                    {
                        var colorName = names[i];
                        var color = AgentSettings.GetThemeColorField(_customTheme, colorName);

                        var colorRow = new MD3Row(8);
                        colorRow.style.paddingTop = 4;
                        colorRow.style.paddingBottom = 4;

                        var colorLabel = new MD3Text(colorName, MD3TextStyle.Body);
                        colorLabel.style.minWidth = 160;
                        colorRow.Add(colorLabel);

                        string cn = colorName; // capture for closure
                        var colorImgui = new IMGUIContainer(() =>
                        {
                            var currentColor = AgentSettings.GetThemeColorField(_customTheme, cn);
                            var newColor = EditorGUILayout.ColorField(GUIContent.none, currentColor, true, false, false,
                                GUILayout.Width(60), GUILayout.Height(20));
                            if (newColor != currentColor)
                            {
                                AgentSettings.SetThemeColorField(_customTheme, cn, newColor);
                                AgentSettings.SetThemeColor(cn, newColor);
                                NotifyMainWindowTheme();
                            }
                        });
                        colorImgui.style.width = 64;
                        colorImgui.style.height = 24;
                        colorRow.Add(colorImgui);

                        foldout.Content.Add(colorRow);
                    }

                    parent.Add(foldout);
                }
            }
        }

        // ═══════════════════════════════════════════════════════
        //  MCP tab
        // ═══════════════════════════════════════════════════════

        private void BuildMCPTab(VisualElement parent)
        {
            if (!_mcpLoaded)
            {
                var configs = MCPManager.GetServerConfigs();
                _mcpServers = configs != null ? new List<MCPServerConfig>(configs) : new List<MCPServerConfig>();
                _mcpLoaded = true;
            }

            // ── MCP Server (UnityAgent 自身を MCP サーバーとして公開) ──
            BuildMCPServerSection(parent);
            AddDivider(parent);

            AddSectionLabel(parent, "MCP " + M("サーバー設定"),
                M("MCP (Model Context Protocol) サーバーを設定して、AIエージェントに外部ツールを追加します。"));

            // Preset buttons (dynamic from MCPManager.GetPresets)
            var existingNames = new HashSet<string>();
            foreach (var s in _mcpServers)
                if (!string.IsNullOrEmpty(s.name)) existingNames.Add(s.name);

            var presets = MCPManager.GetPresets();
            var presetRow = new MD3Row(6);
            presetRow.style.marginLeft = 12;
            presetRow.style.marginRight = 12;
            presetRow.style.flexWrap = Wrap.Wrap;

            foreach (var preset in presets)
            {
                bool alreadyAdded = existingNames.Contains(preset.Id);
                var btn = new MD3Button($"+ {preset.DisplayName}", MD3ButtonStyle.Tonal);
                btn.tooltip = preset.Description;
                if (alreadyAdded) btn.SetEnabled(false);
                var p = preset; // capture
                btn.clicked += () =>
                {
                    _mcpServers.Add(p.Create());
                    SaveMCPServers();
                    RebuildContentArea();
                };
                presetRow.Add(btn);
            }

            // カスタム追加ボタン
            var customBtn = new MD3Button(M("+ カスタム"), MD3ButtonStyle.Outlined);
            customBtn.tooltip = M("カスタム MCP サーバーを手動設定");
            customBtn.clicked += () =>
            {
                _mcpServers.Add(new MCPServerConfig
                {
                    name = "custom",
                    command = "",
                    args = Array.Empty<string>(),
                    envKeys = Array.Empty<string>(),
                    envValues = Array.Empty<string>(),
                    enabled = true,
                });
                SaveMCPServers();
                RebuildContentArea();
            };
            presetRow.Add(customBtn);
            parent.Add(presetRow);

            if (_mcpServers.Count == 0)
            {
                var infoBanner = new MD3Banner(
                    M("MCP サーバーが設定されていません。上のボタンからプリセットを追加するか、手動で設定してください。"),
                    MD3Icon.Info);
                infoBanner.style.marginLeft = 12;
                infoBanner.style.marginRight = 12;
                infoBanner.style.marginTop = 8;
                parent.Add(infoBanner);
            }

            // Server list
            for (int i = 0; i < _mcpServers.Count; i++)
            {
                BuildMCPServerEntry(parent, i);
                if (i < _mcpServers.Count - 1)
                    AddDivider(parent);
            }

            // 接続ボタン / 合計ステータス
            if (_mcpServers.Count > 0)
            {
                AddDivider(parent);
                var actionRow = new MD3Row(8);
                actionRow.style.marginLeft = 16;
                actionRow.style.marginRight = 12;
                actionRow.style.marginTop = 4;
                actionRow.style.alignItems = Align.Center;

                if (!MCPManager.IsInitialized)
                {
                    actionRow.Add(new MD3Text(M("未接続"),
                        MD3TextStyle.BodySmall, color: _theme.OnSurfaceVariant));
                    actionRow.Add(new MD3Spacer());

                    var connectBtn = new MD3Button(M("接続"), MD3ButtonStyle.Filled);
                    connectBtn.clicked += () =>
                    {
                        connectBtn.SetEnabled(false);
                        connectBtn.Text = M("接続中...");
                        EditorCoroutineUtility.StartCoroutineOwnerless(ConnectMCPAndRefresh());
                    };
                    actionRow.Add(connectBtn);
                }
                else
                {
                    var allTools = MCPManager.GetAllTools();
                    actionRow.Add(new MD3Text($"{allTools.Count} MCP tools active",
                        MD3TextStyle.BodySmall, color: _theme.OnSurfaceVariant));
                    actionRow.Add(new MD3Spacer());

                    var reconnectBtn = new MD3Button(M("再接続"), MD3ButtonStyle.Text);
                    reconnectBtn.clicked += () =>
                    {
                        MCPManager.Shutdown();
                        _mcpLoaded = false;
                        NotifyMainWindow();
                        reconnectBtn.SetEnabled(false);
                        reconnectBtn.Text = M("接続中...");
                        EditorCoroutineUtility.StartCoroutineOwnerless(ConnectMCPAndRefresh());
                    };
                    actionRow.Add(reconnectBtn);
                }

                parent.Add(actionRow);
            }

            // ── Logging section ──
            if (MCPManager.IsInitialized && _mcpServers.Count > 0)
            {
                AddDivider(parent);
                var logFoldout = new MD3Foldout(M("ログ"), false);
                logFoldout.style.marginLeft = 4;
                logFoldout.style.marginRight = 4;

                var logContent = logFoldout.Content;

                // ログ表示エリア
                var logScroll = new ScrollView(ScrollViewMode.Vertical);
                logScroll.style.maxHeight = 300;
                logScroll.style.minHeight = 100;
                logScroll.style.backgroundColor = _theme.SurfaceContainerLowest;
                logScroll.style.borderTopLeftRadius = 8;
                logScroll.style.borderTopRightRadius = 8;
                logScroll.style.borderBottomLeftRadius = 8;
                logScroll.style.borderBottomRightRadius = 8;
                logScroll.style.marginTop = 4;
                logScroll.style.paddingLeft = 8;
                logScroll.style.paddingRight = 8;
                logScroll.style.paddingTop = 4;
                logScroll.style.paddingBottom = 4;

                var logLabel = new Label();
                logLabel.style.fontSize = 11;
                logLabel.style.color = _theme.OnSurfaceVariant;
                logLabel.style.whiteSpace = WhiteSpace.Normal;
                logLabel.enableRichText = false;
                logScroll.Add(logLabel);
                logContent.Add(logScroll);

                // ログテキストを設定
                string allLogs = MCPManager.GetAllLogs();
                logLabel.text = string.IsNullOrEmpty(allLogs) ? M("ログはありません") : allLogs;

                // ボタン行
                var logBtnRow = new MD3Row(8);
                logBtnRow.style.marginTop = 6;

                var refreshLogBtn = new MD3Button(M("更新"), MD3ButtonStyle.Text, size: MD3ButtonSize.Small);
                refreshLogBtn.clicked += () =>
                {
                    string logs = MCPManager.GetAllLogs();
                    logLabel.text = string.IsNullOrEmpty(logs) ? M("ログはありません") : logs;
                };
                logBtnRow.Add(refreshLogBtn);

                var clearLogBtn = new MD3Button(M("クリア"), MD3ButtonStyle.Text, size: MD3ButtonSize.Small);
                clearLogBtn.clicked += () =>
                {
                    MCPManager.ClearAllLogs();
                    logLabel.text = M("ログはありません");
                };
                logBtnRow.Add(clearLogBtn);

                logBtnRow.Add(new MD3Spacer());

                var saveLogBtn = new MD3Button(M("ファイルに保存"), MD3ButtonStyle.Tonal, size: MD3ButtonSize.Small);
                saveLogBtn.clicked += () =>
                {
                    string logs = MCPManager.GetAllLogs();
                    if (string.IsNullOrEmpty(logs))
                    {
                        ShowSnackbar(M("保存するログがありません"));
                        return;
                    }
                    string defaultName = $"MCP_Log_{System.DateTime.Now:yyyyMMdd_HHmmss}";
                    string path = EditorUtility.SaveFilePanel(M("MCP ログを保存"), "", defaultName, "txt");
                    if (!string.IsNullOrEmpty(path))
                    {
                        System.IO.File.WriteAllText(path, logs, System.Text.Encoding.UTF8);
                        ShowSnackbar(M("ログを保存しました"));
                    }
                };
                logBtnRow.Add(saveLogBtn);

                logContent.Add(logBtnRow);

                // サーバー統計
                var statuses = MCPManager.GetServerStatuses();
                if (statuses.Count > 0)
                {
                    var statsCol = new MD3Column(2);
                    statsCol.style.marginTop = 8;

                    foreach (var st in statuses)
                    {
                        string uptime = st.IsConnected && st.IsAlive ? M("稼働中") : M("停止");
                        var statLine = new MD3Text(
                            $"{st.Name}: {uptime} | {st.ToolCount} tools" +
                            (!string.IsNullOrEmpty(st.LastError) ? $" | Error: {st.LastError}" : ""),
                            MD3TextStyle.BodySmall, color: _theme.OnSurfaceVariant);
                        statLine.style.marginLeft = 4;
                        statsCol.Add(statLine);
                    }

                    logContent.Add(statsCol);
                }

                parent.Add(logFoldout);
            }
        }

        // ═══════════════════════════════════════════════════════
        //  MCP Server (UnityAgent を MCP サーバーとして他エージェントに公開)
        // ═══════════════════════════════════════════════════════

        private void BuildMCPServerSection(VisualElement parent)
        {
            AddSectionLabel(parent, "UnityAgent " + M("を MCP サーバーとして公開"),
                M("他のエージェント (Claude Code, Cursor 等) から HTTP 経由で UnityAgent のツールを呼び出せるようにします。"));

            bool running = AgentMCPServer.Shared.IsRunning;
            var exposeRisk = AgentSettings.MCPServerExposeRisk;

            // Enabled switch
            AddSwitchRow(parent, AgentSettings.MCPServerEnabled,
                enabled => enabled
                    ? M("有効 — 他のエージェントからアクセスできます")
                    : M("無効"),
                newVal =>
                {
                    AgentSettings.MCPServerEnabled = newVal;
                    if (newVal)
                    {
                        AgentSettings.EnsureMCPServerToken();
                        // InProc / Bridge 共通: Bootstrap のエントリを再呼び出しする。
                        // Bootstrap は [InitializeOnLoad] 時に一度だけ動くが、UI からの再有効化時にも
                        // ここから同じ経路を踏ませることで、bridge process spawn + TCP Connect をやり直す。
                        AgentMCPServerBootstrap.StartIfEnabled();
                    }
                    else
                    {
                        AgentMCPServer.StopShared();
                        AgentMCPBridgeClient.Shared.Disconnect("user_disabled");
                    }
                    EditorApplication.delayCall += RebuildContentArea;
                    if (newVal && AgentSettings.MCPServerMode == MCPServerMode.Bridge)
                        SchedulePollBridgeStatus();
                    return AgentSettings.MCPServerEnabled;
                });

            // Server Mode (InProc / Bridge)
            var modeOptions = new[]
            {
                "InProc — Editor 内で HTTP listener (legacy)",
                "Bridge — 別プロセス (推奨、reload を生き残る)",
            };
            int modeIdx = (int)AgentSettings.MCPServerMode;
            var modeDropdown = new MD3Dropdown(M("サーバーモード"), modeOptions, modeIdx);
            modeDropdown.style.marginLeft = 12;
            modeDropdown.style.marginRight = 12;
            modeDropdown.style.marginTop = 8;
            modeDropdown.changed += idx =>
            {
                var newMode = (MCPServerMode)idx;
                if (newMode == AgentSettings.MCPServerMode) return;

                // Stop both before switching
                if (AgentMCPServer.Shared.IsRunning)
                    AgentMCPServer.StopShared();
                AgentMCPBridgeClient.Shared.Disconnect("mode_change");

                AgentSettings.MCPServerMode = newMode;

                // Restart in new mode if enabled — both InProc/Bridge を同じ経路で起動する
                if (AgentSettings.MCPServerEnabled)
                {
                    AgentMCPServerBootstrap.StartIfEnabled();
                    if (newMode == MCPServerMode.Bridge)
                    {
                        ShowSnackbar(M("Bridge モードに切替えました。ブリッジプロセスを起動しています…"));
                        SchedulePollBridgeStatus();
                    }
                }
                EditorApplication.delayCall += RebuildContentArea;
            };
            parent.Add(modeDropdown);

            // Port settings
            if (AgentSettings.MCPServerMode == MCPServerMode.InProc)
            {
                var portField = new MD3TextField(M("ポート"));
                portField.Value = AgentSettings.MCPServerPort.ToString();
                portField.style.marginLeft = 12;
                portField.style.marginRight = 12;
                portField.style.marginTop = 8;
                portField.changed += v =>
                {
                    if (int.TryParse(v, out int port) && port > 0 && port < 65536)
                        AgentSettings.MCPServerPort = port;
                };
                parent.Add(portField);
            }
            else
            {
                string publicText = AgentSettings.MCPBridgePublicPort.ToString();
                string internalText = AgentSettings.MCPBridgeInternalPort.ToString();
                AddTextField(parent, M("公開ポート (MCP)"), publicText, v => publicText = v);
                AddTextField(parent, M("内部ポート (Unity)"), internalText, v => internalText = v);

                void ApplyPorts(int publicPort, int internalPort)
                {
                    if (!AgentMCPServerBootstrap.TryApplyBridgePorts(publicPort, internalPort))
                    {
                        ShowSnackbar(M("ポートを変更できません。使用状況と Bridge のログを確認してください。"));
                        return;
                    }
                    if (AgentSettings.MCPServerEnabled) SchedulePollBridgeStatus();
                    EditorApplication.delayCall += RebuildContentArea;
                    ShowSnackbar(M("Bridge のポートを保存しました。"));
                }

                var actions = new VisualElement();
                actions.style.flexDirection = FlexDirection.Row;
                actions.style.marginLeft = 12;
                actions.style.marginTop = 8;
                var apply = new MD3Button(M("適用"), MD3ButtonStyle.Tonal, size: MD3ButtonSize.Small);
                apply.clicked += () =>
                {
                    if (!int.TryParse(publicText, out int publicPort) || publicPort < 1 || publicPort > 65535 ||
                        !int.TryParse(internalText, out int internalPort) || internalPort < 1 || internalPort > 65535 ||
                        publicPort == internalPort)
                    {
                        ShowSnackbar(M("公開・内部ポートには 1～65535 の異なる整数を指定してください。"));
                        return;
                    }
                    ApplyPorts(publicPort, internalPort);
                };
                actions.Add(apply);
                var reset = new MD3Button(M("自動設定に戻す"), MD3ButtonStyle.Outlined, size: MD3ButtonSize.Small);
                reset.style.marginLeft = 6;
                reset.clicked += () =>
                {
                    int port = AgentSettings.DefaultBridgePublicPort;
                    ApplyPorts(port, port + 1);
                };
                actions.Add(reset);
                parent.Add(actions);

                var bridgeNote = new MD3Text(
                    M("変更すると稼働中の Bridge が再起動します。公開ポートを変更した場合はクライアントの URL も更新してください。"),
                    MD3TextStyle.BodySmall, color: _theme.OnSurfaceVariant);
                bridgeNote.style.marginLeft = 12;
                bridgeNote.style.marginRight = 12;
                bridgeNote.style.marginTop = 4;
                parent.Add(bridgeNote);
            }

            // Risk selector
            var riskOptions = new[] { "Safe", "Caution (Recommended)", "Dangerous" };
            int riskIdx = Mathf.Clamp((int)exposeRisk, 0, 2);
            var riskDropdown = new MD3Dropdown(M("公開するツールのリスク上限"), riskOptions, riskIdx);
            riskDropdown.style.marginLeft = 12;
            riskDropdown.style.marginRight = 12;
            riskDropdown.style.marginTop = 8;
            riskDropdown.changed += idx =>
            {
                AgentSettings.MCPServerExposeRisk = (AjisaiFlow.UnityAgent.SDK.ToolRisk)idx;
            };
            parent.Add(riskDropdown);

            AddSwitchRow(parent, AgentSettings.MCPAllowPrivateAvatarUpload,
                _ => M("VRChatアバターの非公開アップロードを許可"),
                value =>
                {
                    AgentSettings.MCPAllowPrivateAvatarUpload = value;
                    EditorApplication.delayCall += RebuildContentArea;
                    return value;
                });
            if (AgentSettings.MCPAllowPrivateAvatarUpload)
                AddSwitchRow(parent, Tools.AvatarUploadConsent.Enabled,
                    _ => M("非公開テスト用の著作権確認に自動同意（再起動後も有効）"),
                    Tools.AvatarUploadConsent.SetEnabled);

            // Token row
            string token = AgentSettings.MCPServerToken;
            if (string.IsNullOrEmpty(token)) token = "(not generated yet)";
            var tokenLabel = new MD3Text(M("トークン") + ": " + MaskToken(token),
                MD3TextStyle.BodySmall, color: _theme.OnSurfaceVariant);
            tokenLabel.style.marginLeft = 12;
            tokenLabel.style.marginRight = 12;
            tokenLabel.style.marginTop = 12;
            parent.Add(tokenLabel);

            var tokenRow = new MD3Row(8);
            tokenRow.style.marginLeft = 12;
            tokenRow.style.marginRight = 12;
            tokenRow.style.marginTop = 4;

            var copyBtn = new MD3Button(M("トークンをコピー"), MD3ButtonStyle.Tonal, size: MD3ButtonSize.Small);
            copyBtn.clicked += () =>
            {
                string t = AgentSettings.EnsureMCPServerToken();
                EditorGUIUtility.systemCopyBuffer = t;
                ShowSnackbar(M("トークンをクリップボードにコピーしました"));
            };
            tokenRow.Add(copyBtn);

            var regenBtn = new MD3Button(M("再生成"), MD3ButtonStyle.Outlined, size: MD3ButtonSize.Small);
            regenBtn.clicked += () =>
            {
                if (EditorUtility.DisplayDialog(
                    M("トークンを再生成"),
                    M("トークンを再生成すると既存の外部エージェントは再接続が必要になります。続行しますか?"),
                    M("OK"), M("キャンセル")))
                {
                    AgentSettings.RegenerateMCPServerToken();
                    if (AgentMCPServer.Shared.IsRunning)
                    {
                        AgentMCPServer.StopShared();
                        AgentMCPServer.StartShared();
                    }
                    RebuildContentArea();
                }
            };
            tokenRow.Add(regenBtn);
            parent.Add(tokenRow);

            // Status (mode-aware)
            string statusText;
            string endpointForSnippet = null;
            bool isLive;
            if (AgentSettings.MCPServerMode == MCPServerMode.Bridge)
            {
                bool bridgeConnected = AgentMCPBridgeClient.Shared.IsConnected;
                bool bridgeStarting = AgentMCPBridgeClient.Shared.IsStarting;
                isLive = bridgeConnected;
                if (bridgeConnected)
                {
                    endpointForSnippet = $"http://127.0.0.1:{AgentSettings.MCPBridgePublicPort}/mcp";
                    statusText = $"● Bridge connected — {endpointForSnippet}  (internal={AgentSettings.MCPBridgeInternalPort})";
                }
                else if (bridgeStarting)
                {
                    statusText = $"◐ Bridge starting… (internal={AgentSettings.MCPBridgeInternalPort})";
                }
                else
                {
                    statusText = "○ Bridge not connected (binary may be missing or disabled)";
                }
            }
            else
            {
                isLive = running;
                if (running)
                {
                    endpointForSnippet = AgentMCPServer.Shared.Endpoint;
                    statusText = $"● Running — {endpointForSnippet}  (calls: {AgentMCPServer.Shared.TotalCallsServed})";
                }
                else
                {
                    statusText = "○ Stopped";
                }
            }
            var statusLabel = new MD3Text(statusText, MD3TextStyle.LabelLarge,
                color: isLive ? _theme.Primary : _theme.OnSurfaceVariant);
            statusLabel.style.marginLeft = 12;
            statusLabel.style.marginRight = 12;
            statusLabel.style.marginTop = 12;
            parent.Add(statusLabel);

            // Client config snippet
            if (isLive && !string.IsNullOrEmpty(endpointForSnippet))
            {
                string snippet =
                    "{\n" +
                    "  \"mcpServers\": {\n" +
                    "    \"unity-agent\": {\n" +
                    "      \"type\": \"http\",\n" +
                    "      \"url\": \"" + endpointForSnippet + "\",\n" +
                    "      \"headers\": { \"Authorization\": \"Bearer " + AgentSettings.MCPServerToken + "\" }\n" +
                    "    }\n" +
                    "  }\n" +
                    "}";

                AddSnippetFoldout(parent, M("クライアント設定例 (claude_desktop_config.json)"),
                    snippet, snippet, M("設定をコピー"));

                // Antigravity CLI (agy) also reads mcpServers, but the endpoint key is serverUrl, and its
                // docs reject url / httpUrl, so the snippet above does not load there. `agy mcp add`
                // writes the right shape by itself, so the command comes first and is what gets copied.
                string agyCommand = "agy mcp add --header \"Authorization: Bearer " + AgentSettings.MCPServerToken +
                                    "\" unity-agent " + endpointForSnippet;
                string agyJson =
                    "{\n" +
                    "  \"mcpServers\": {\n" +
                    "    \"unity-agent\": {\n" +
                    "      \"serverUrl\": \"" + endpointForSnippet + "\",\n" +
                    "      \"headers\": { \"Authorization\": \"Bearer " + AgentSettings.MCPServerToken + "\" }\n" +
                    "    }\n" +
                    "  }\n" +
                    "}";
                AddSnippetFoldout(parent, M("Antigravity CLI (agy) の設定例"),
                    agyCommand + "\n\n" + M("または ~/.gemini/config/mcp_config.json に次を書く:") + "\n" + agyJson,
                    agyCommand, M("コマンドをコピー"));
            }
        }

        private void AddSnippetFoldout(VisualElement parent, string title, string text, string copyText, string copyLabel)
        {
            var foldout = new MD3Foldout(title, false);
            foldout.style.marginLeft = 4;
            foldout.style.marginRight = 4;
            foldout.style.marginTop = 8;

            var label = new Label(text);
            label.style.fontSize = 11;
            label.style.color = _theme.OnSurfaceVariant;
            label.style.backgroundColor = _theme.SurfaceContainerLowest;
            label.style.paddingLeft = 8;
            label.style.paddingRight = 8;
            label.style.paddingTop = 6;
            label.style.paddingBottom = 6;
            label.style.borderTopLeftRadius = 6;
            label.style.borderTopRightRadius = 6;
            label.style.borderBottomLeftRadius = 6;
            label.style.borderBottomRightRadius = 6;
            label.style.whiteSpace = WhiteSpace.Normal;
            label.enableRichText = false;
            foldout.Content.Add(label);

            var copyBtn = new MD3Button(copyLabel, MD3ButtonStyle.Text, size: MD3ButtonSize.Small);
            copyBtn.clicked += () =>
            {
                EditorGUIUtility.systemCopyBuffer = copyText;
                ShowSnackbar(M("設定をコピーしました"));
            };
            foldout.Content.Add(copyBtn);

            parent.Add(foldout);
        }

        private static string MaskToken(string token)
        {
            if (string.IsNullOrEmpty(token)) return "(empty)";
            if (token.Length <= 12) return new string('•', token.Length);
            return token.Substring(0, 4) + new string('•', 8) + token.Substring(token.Length - 4);
        }

        private void BuildMCPServerEntry(VisualElement parent, int index)
        {
            var cfg = _mcpServers[index];
            int idx = index;

            // ── ステータス情報を取得 ──
            var statuses = MCPManager.IsInitialized ? MCPManager.GetServerStatuses() : null;
            MCPServerStatus? status = null;
            if (statuses != null)
                foreach (var s in statuses)
                    if (s.Name == cfg.name) { status = s; break; }

            // ステータスラベルを構築
            string statusText;
            Color statusColor;
            if (status.HasValue && status.Value.IsConnected && status.Value.IsAlive)
            {
                statusText = $"\u25CF {M("接続済み")} | {status.Value.ToolCount} tools";
                statusColor = new Color(0.3f, 0.85f, 0.4f);
            }
            else if (status.HasValue)
            {
                statusText = $"\u25CF {M("切断")}";
                statusColor = _theme.Error;
            }
            else
            {
                statusText = $"\u25CB {M("未接続")}";
                statusColor = _theme.OnSurfaceVariant;
            }

            string displayName = string.IsNullOrEmpty(cfg.name) ? "(unnamed)" : cfg.name;
            string foldLabel = $"{displayName}  {statusText}";
            var foldout = new MD3Foldout(foldLabel, false);
            foldout.style.marginLeft = 4;
            foldout.style.marginRight = 4;
            foldout.style.marginTop = 4;

            // Foldout のヘッダーにステータス + スイッチ + 削除ボタンを挿入
            var header = foldout.Q(className: "md3-foldout__header");
            if (header != null)
            {
                header.Add(new MD3Spacer());

                var actions = new MD3Row(4);
                actions.style.flexShrink = 0;
                actions.style.alignItems = Align.Center;

                var enableSwitch = new MD3Switch(cfg.enabled);
                enableSwitch.style.scale = new Scale(new Vector3(0.8f, 0.8f, 1f));
                enableSwitch.changed += newVal =>
                {
                    var c = _mcpServers[idx];
                    c.enabled = newVal;
                    _mcpServers[idx] = c;
                    SaveMCPServers();
                };
                enableSwitch.RegisterCallback<ClickEvent>(e => e.StopPropagation());
                actions.Add(enableSwitch);

                var removeBtn = new MD3IconButton(MD3Icon.Close, MD3IconButtonStyle.Standard, MD3IconButtonSize.Small);
                removeBtn.clicked += () =>
                {
                    _mcpServers.RemoveAt(idx);
                    SaveMCPServers();
                    RebuildContentArea();
                };
                removeBtn.RegisterCallback<ClickEvent>(e => e.StopPropagation());
                actions.Add(removeBtn);

                header.Add(actions);
            }

            // ── 折りたたみコンテンツ: 設定フィールド ──
            var content = foldout.Content;

            AddTextField(content, M("名前"), cfg.name ?? "", v =>
            {
                var c = _mcpServers[idx];
                c.name = v;
                _mcpServers[idx] = c;
                SaveMCPServers();
            }, 8);

            // コマンド形式ドロップダウン + 引数
            var cmdPresets = new[] { "npx", "uvx", "node", "python", "docker", M("カスタム") };
            int cmdIdx = Array.IndexOf(cmdPresets, cfg.command ?? "");
            if (cmdIdx < 0) cmdIdx = cmdPresets.Length - 1; // カスタム

            var cmdDropdown = new MD3Dropdown(M("コマンド形式"), cmdPresets, cmdIdx);
            cmdDropdown.style.marginLeft = 8;
            cmdDropdown.style.marginRight = 8;
            cmdDropdown.style.marginTop = 4;
            content.Add(cmdDropdown);

            // コマンドプレビュー
            var cmdPreview = new Label();
            cmdPreview.style.fontSize = 11;
            cmdPreview.style.color = _theme.OnSurfaceVariant;
            cmdPreview.style.marginLeft = 12;
            cmdPreview.style.marginTop = 2;
            cmdPreview.style.opacity = 0.7f;
            cmdPreview.enableRichText = false;
            content.Add(cmdPreview);

            // プレビュー更新関数
            Action updatePreview = () =>
            {
                var c = _mcpServers[idx];
                string cmd = c.command ?? "";
                string args = c.args != null ? string.Join(" ", c.args) : "";
                cmdPreview.text = $"$ {cmd} {args}".Trim();
            };
            updatePreview();

            // カスタムコマンド入力（カスタム選択時のみ表示）
            var customCmdContainer = new VisualElement();
            customCmdContainer.style.display = cmdIdx == cmdPresets.Length - 1 ? DisplayStyle.Flex : DisplayStyle.None;
            AddTextField(customCmdContainer, M("コマンドパス"), cfg.command ?? "", v =>
            {
                var c = _mcpServers[idx];
                c.command = v;
                _mcpServers[idx] = c;
                SaveMCPServers();
                updatePreview();
            }, 8);
            content.Add(customCmdContainer);

            cmdDropdown.changed += newIdx =>
            {
                var c = _mcpServers[idx];
                if (newIdx < cmdPresets.Length - 1)
                {
                    c.command = cmdPresets[newIdx];
                    customCmdContainer.style.display = DisplayStyle.None;
                }
                else
                {
                    customCmdContainer.style.display = DisplayStyle.Flex;
                }
                _mcpServers[idx] = c;
                SaveMCPServers();
                updatePreview();
            };

            string argsText = cfg.args != null ? string.Join(" ", cfg.args) : "";
            AddTextField(content, M("引数"), argsText, v =>
            {
                var c = _mcpServers[idx];
                c.args = v.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
                _mcpServers[idx] = c;
                SaveMCPServers();
                updatePreview();
            }, 8);

            // 環境変数
            var envContainer = new MD3Column(4);
            content.Add(envContainer);

            BuildEnvVarRows(envContainer, idx);

            // 環境変数 追加ボタン
            var addEnvBtn = new MD3Button(M("+ 環境変数"), MD3ButtonStyle.Text, size: MD3ButtonSize.Small);
            addEnvBtn.style.marginLeft = 8;
            addEnvBtn.style.marginTop = 4;
            addEnvBtn.clicked += () =>
            {
                var c = _mcpServers[idx];
                var keys = new List<string>(c.envKeys ?? Array.Empty<string>()) { "" };
                var vals = new List<string>(c.envValues ?? Array.Empty<string>()) { "" };
                c.envKeys = keys.ToArray();
                c.envValues = vals.ToArray();
                _mcpServers[idx] = c;
                SaveMCPServers();
                // Foldout を閉じずに環境変数行だけ再構築
                envContainer.Clear();
                BuildEnvVarRows(envContainer, idx);
            };
            content.Add(addEnvBtn);

            // エラー表示
            if (status.HasValue && !string.IsNullOrEmpty(status.Value.LastError))
            {
                var errLabel = new MD3Text(status.Value.LastError,
                    MD3TextStyle.BodySmall, color: _theme.Error);
                errLabel.style.marginLeft = 8;
                errLabel.style.marginTop = 4;
                content.Add(errLabel);
            }

            parent.Add(foldout);
        }

        private void SaveMCPServers()
        {
            MCPManager.SetServerConfigs(_mcpServers.ToArray());
            MCPManager.Shutdown();
            NotifyMainWindow();
        }

        private IEnumerator ConnectMCPAndRefresh()
        {
            yield return MCPManager.Reinitialize();
            NotifyMainWindow();
            RebuildContentArea();
        }

        private void BuildEnvVarRows(VisualElement container, int serverIdx)
        {
            var cfg = _mcpServers[serverIdx];
            int envCount = cfg.envKeys?.Length ?? 0;
            for (int e = 0; e < envCount; e++)
            {
                int ei = e;
                var envRow = new MD3Row(4);
                envRow.style.marginLeft = 8;
                envRow.style.marginRight = 8;
                envRow.style.alignItems = Align.Center;

                var keyTf = new MD3TextField(ei == 0 ? M("環境変数キー") : M("キー"));
                keyTf.Value = cfg.envKeys[ei] ?? "";
                keyTf.style.flexGrow = 1;
                keyTf.style.flexShrink = 1;
                keyTf.style.flexBasis = 0;
                keyTf.changed += v =>
                {
                    var c = _mcpServers[serverIdx];
                    c.envKeys[ei] = v;
                    _mcpServers[serverIdx] = c;
                    SaveMCPServers();
                };
                envRow.Add(keyTf);

                var valTf = new MD3TextField(M("値"));
                valTf.Value = cfg.envValues[ei] ?? "";
                valTf.style.flexGrow = 1;
                valTf.style.flexShrink = 1;
                valTf.style.flexBasis = 0;
                valTf.changed += v =>
                {
                    var c = _mcpServers[serverIdx];
                    c.envValues[ei] = v;
                    _mcpServers[serverIdx] = c;
                    SaveMCPServers();
                };
                envRow.Add(valTf);

                // 削除ボタン
                var delBtn = new MD3IconButton(MD3Icon.Close, MD3IconButtonStyle.Standard, MD3IconButtonSize.Small);
                delBtn.clicked += () =>
                {
                    var c = _mcpServers[serverIdx];
                    var keys = new List<string>(c.envKeys);
                    var vals = new List<string>(c.envValues);
                    if (ei < keys.Count) keys.RemoveAt(ei);
                    if (ei < vals.Count) vals.RemoveAt(ei);
                    c.envKeys = keys.ToArray();
                    c.envValues = vals.ToArray();
                    _mcpServers[serverIdx] = c;
                    SaveMCPServers();
                    container.Clear();
                    BuildEnvVarRows(container, serverIdx);
                };
                envRow.Add(delBtn);

                container.Add(envRow);
            }
        }

        // ═══════════════════════════════════════════════════════
        //  Right panel (About / Links / Supporters)
        // ═══════════════════════════════════════════════════════

        private const string DiscordUrl = "https://discord.gg/4NDgAY9HPE";

        private void BuildRightPanel()
        {
            _rightPanel.Clear();

            // ── Logo banner (scroll の外に出して右パネル幅いっぱいに広げる) ──
            var logoTexture = LoadLogoForTheme();
            if (logoTexture != null)
            {
                var logoImage = new Image
                {
                    image = logoTexture,
                    scaleMode = ScaleMode.ScaleToFit,
                };
                // 横幅は右パネル幅にフル追従、縦は元画像のアスペクト比 (2400×800 = 3:1) で算出
                logoImage.style.alignSelf = Align.Stretch;
                float texW = logoTexture.width > 0 ? logoTexture.width : 2400f;
                float texH = logoTexture.height > 0 ? logoTexture.height : 800f;
                float aspect = texH / texW;
                logoImage.RegisterCallback<GeometryChangedEvent>(evt =>
                {
                    float w = evt.newRect.width;
                    if (w <= 0f) return;
                    float h = w * aspect;
                    if (Mathf.Abs(h - logoImage.resolvedStyle.height) > 0.5f)
                        logoImage.style.height = h;
                });
                _rightPanel.Add(logoImage);
            }
            else
            {
                _rightPanel.Add(new MD3Text("UnityAgent", MD3TextStyle.DisplayLarge,
                    color: _theme.OnSurface));
            }

            var scroll = new MD3ScrollColumn(8, 16);
            _rightPanel.Add(scroll);

            var verRow = new MD3Row(8);
            verRow.Add(new MD3Text($"v{UpdateChecker.CurrentVersion}", MD3TextStyle.HeadlineSmall,
                color: _theme.OnSurfaceVariant));

            var checkBtn = new MD3Button(M("更新確認"), MD3ButtonStyle.Tonal);
            checkBtn.clicked += () =>
                UpdateChecker.CheckNow(
                    onResult: msg => ShowSnackbar(msg),
                    onUpdateAvailable: info =>
                    {
                        _updateVersionInfo = info;
                        var dialog = new MD3Dialog(
                            M("アップデート"),
                            $"v{info.version}",
                            confirmLabel: M("商品ページを開く"),
                            dismissLabel: M("閉じる"),
                            onConfirm: () => Application.OpenURL(UpdateChecker.ProductPageUrl));

                        // 更新内容はスクロール領域に入れる。カードに高さの上限が無いので、
                        // 本文にそのまま流すと長い文面でボタン行が画面外に出る。
                        if (!string.IsNullOrEmpty(info.changelog))
                            dialog.Content.Add(ChangelogView.Build(
                                info.changelog,
                                ChangelogView.MaxHeightFor(position.height, 260f),
                                _theme.OnSurfaceVariant));

                        // Add "skip this version" button to content
                        var skipBtn = new MD3Button(M("このバージョンを無視"), MD3ButtonStyle.Outlined);
                        skipBtn.clicked += () =>
                        {
                            if (_updateVersionInfo != null)
                                SettingsStore.SetString("UnityAgent_SkipVersion", _updateVersionInfo.version);
                            dialog.Dismiss();
                        };
                        dialog.Content.Add(skipBtn);

                        dialog.Show(rootVisualElement);
                    });
            verRow.Add(checkBtn);
            scroll.Add(verRow);

            AddSwitchRow(scroll, AgentSettings.AutoUpdateCheck,
                _ => M("更新を自動で確認する"),
                newVal => { AgentSettings.AutoUpdateCheck = newVal; return newVal; });
            scroll.Add(new MD3Text(
                M("オフにすると、起動時と定期的な更新確認の通信、更新のお知らせを止めます。「更新確認」ボタンはオフでも使えます。"),
                MD3TextStyle.BodySmall, color: _theme.OnSurfaceVariant));

            scroll.Add(new MD3Text(M("LLMを活用したUnity Editor操作ツール"),
                MD3TextStyle.BodySmall, color: _theme.OnSurfaceVariant));
            scroll.Add(new MD3Text("紫陽花広場", MD3TextStyle.LabelLarge,
                color: _theme.OnSurface));
            scroll.Add(new MD3Text("朔さくパンダ（さくばん）", MD3TextStyle.BodySmall,
                color: _theme.OnSurfaceVariant));

            // ── Links ──
            scroll.Add(new MD3Divider());

            var boothBtn = new MD3Button("BOOTH", MD3ButtonStyle.Outlined, icon: MD3Icon.Link);
            boothBtn.clicked += () => Application.OpenURL(UpdateChecker.ProductPageUrl);
            scroll.Add(boothBtn);

            var kofiBtn = new MD3Button(M("サポート"), MD3ButtonStyle.Outlined, icon: MD3Icon.Favorite);
            kofiBtn.clicked += () => Application.OpenURL("https://ko-fi.com/ajisaiflow");
            scroll.Add(kofiBtn);

            var discordBtn = new MD3Button("Discord", MD3ButtonStyle.Outlined, icon: MD3Icon.Share);
            discordBtn.clicked += () => Application.OpenURL(DiscordUrl);
            scroll.Add(discordBtn);

            // ── Supporters ──
            scroll.Add(new MD3Divider());
            scroll.Add(new MD3Text(M("広場に咲く花々（支援者）"), MD3TextStyle.TitleMedium,
                color: _theme.Primary));

            var supporterContainer = new MD3Row(12);
            supporterContainer.style.flexWrap = Wrap.Wrap;
            supporterContainer.style.justifyContent = Justify.Center;
            supporterContainer.style.marginTop = 12;
            scroll.Add(supporterContainer);

            LoadSupportersFromJson(supporterContainer);
        }

        private Texture2D LoadLogoForTheme()
        {
            bool dark = _theme != null && _theme.IsDark;
            string fileName = dark ? "unityagent-dark.png" : "unityagent-light.png";

            string[] candidates =
            {
                "Packages/com.ajisaiflow.unityagent/Editor/Settings/Logos/" + fileName,
                "Assets/紫陽花広場/UnityAgent/Editor/Settings/Logos/" + fileName,
            };
            foreach (var path in candidates)
            {
                var tex = AssetDatabase.LoadAssetAtPath<Texture2D>(path);
                if (tex != null) return tex;
            }
            return null;
        }

        private const string SupporterJsonUrl = "https://raw.githubusercontent.com/lighfu/ajisaiflow-assets/main/docs/supporters.json";
        private const string SupporterAvatarBaseUrl = "https://raw.githubusercontent.com/lighfu/ajisaiflow-assets/main/docs/";

        [System.Serializable]
        private struct SupporterEntry
        {
            public string name;
            public string avatar;
        }

        private void LoadSupportersFromJson(VisualElement container)
        {
            string jsonUrl = SupporterJsonUrl + "?v=" + UnityEngine.Random.Range(0, 999999);
            var request = UnityEngine.Networking.UnityWebRequest.Get(jsonUrl);
            var op = request.SendWebRequest();
            op.completed += _ =>
            {
                if (request.result != UnityEngine.Networking.UnityWebRequest.Result.Success)
                {
                    request.Dispose();
                    return;
                }

                string json = request.downloadHandler.text;
                request.Dispose();

                var entries = SupporterJsonHelper.FromJsonArray<SupporterEntry>(json);
                if (entries == null) return;

                for (int i = 0; i < entries.Length; i++)
                    container.Add(CreateSupporterCard(entries[i], i));
            };
        }

        private VisualElement CreateSupporterCard(SupporterEntry entry, int index)
        {
            var card = new MD3Column(6);
            card.style.alignItems = Align.Center;
            card.style.width = 140;

            // 桜型アバター + ゆっくり回転 (MD3ShapedAvatar)
            const int sz = 110;
            float speed = 360f / 15f;
            float offset = index * 72f;

            var shapedAvatar = new MD3ShapedAvatar(MD3Shape.Sakura, sz, speed, offset);
            card.Add(shapedAvatar);

            // Async load → テクスチャ設定
            string avatarUrl = SupporterAvatarBaseUrl + entry.avatar + "?v=" + UnityEngine.Random.Range(0, 999999);
            var imgReq = UnityEngine.Networking.UnityWebRequestTexture.GetTexture(avatarUrl);
            var imgOp = imgReq.SendWebRequest();
            imgOp.completed += _ =>
            {
                if (imgReq.result == UnityEngine.Networking.UnityWebRequest.Result.Success)
                {
                    var srcTex = UnityEngine.Networking.DownloadHandlerTexture.GetContent(imgReq);
                    // 元画像の解像度をそのまま使う（HiDPI対応）
                    int texSz = Mathf.Max(srcTex.width, srcTex.height);
                    var rt = RenderTexture.GetTemporary(texSz, texSz, 0, RenderTextureFormat.ARGB32);
                    var prev = RenderTexture.active;
                    RenderTexture.active = rt;
                    Graphics.Blit(srcTex, rt);
                    var readable = new Texture2D(texSz, texSz, TextureFormat.RGBA32, false);
                    readable.ReadPixels(new Rect(0, 0, texSz, texSz), 0, 0);
                    readable.Apply();
                    RenderTexture.active = prev;
                    RenderTexture.ReleaseTemporary(rt);
                    UnityEngine.Object.DestroyImmediate(srcTex); // ダウンロード元テクスチャを破棄
                    readable.hideFlags = HideFlags.HideAndDontSave;
                    shapedAvatar.SetTexture(readable);
                }
                imgReq.Dispose();
            };

            // Name
            var nameLabel = new MD3Text(entry.name, MD3TextStyle.TitleSmall, color: _theme.OnSurface);
            nameLabel.style.unityTextAlign = TextAnchor.MiddleCenter;
            nameLabel.style.marginTop = 8;
            card.Add(nameLabel);

            return card;
        }


        private static class SupporterJsonHelper
        {
            public static T[] FromJsonArray<T>(string json)
            {
                // BOM 除去
                if (json.Length > 0 && json[0] == '\uFEFF')
                    json = json.Substring(1);
                json = json.Trim();
                string wrapped = "{\"items\":" + json + "}";
                var wrapper = JsonUtility.FromJson<Wrapper<T>>(wrapped);
                return wrapper?.items;
            }

            [System.Serializable]
            private class Wrapper<T> { public T[] items; }
        }

        // ═══════════════════════════════════════════════════════
        //  Reusable form controls
        // ═══════════════════════════════════════════════════════

        private void AddHeading(VisualElement parent, string text)
        {
            var heading = new MD3Text(text, MD3TextStyle.HeadlineLarge,
                color: _theme.OnSurface);
            heading.style.marginLeft = 12;
            heading.style.marginRight = 12;
            heading.style.marginTop = 12;
            heading.style.marginBottom = 16;
            parent.Add(heading);
        }

        /// <summary>
        /// 節の見出しを足す。iconGlyph を渡すと、見出しの左にそのアイコンが並ぶ。
        /// </summary>
        private void AddSectionLabel(VisualElement parent, string title, string description = null,
                                     string iconGlyph = null, Color? iconColor = null)
        {
            var titleText = new MD3Text(title, MD3TextStyle.TitleMedium,
                color: _theme.Primary);
            titleText.style.marginRight = 12;
            titleText.style.marginTop = 8;

            if (iconGlyph != null)
            {
                // アイコンと見出しを 1 行に並べる。左の余白は行の側でまとめて持ち、
                // 見出しの側は 0 に戻す (両方に 12px を付けると二重になる)。
                var row = new VisualElement();
                row.style.flexDirection = FlexDirection.Row;
                row.style.alignItems = Align.Center;
                row.style.marginLeft = 12;

                var icon = MD3Icon.Create(iconGlyph, 18f, iconColor ?? _theme.Primary);
                icon.style.marginRight = 8;
                row.Add(icon);

                titleText.style.marginLeft = 0;
                row.Add(titleText);
                parent.Add(row);
            }
            else
            {
                titleText.style.marginLeft = 12;
                parent.Add(titleText);
            }

            if (description != null)
            {
                var descText = new MD3Text(description, MD3TextStyle.BodySmall,
                    color: _theme.OnSurfaceVariant);
                descText.style.marginLeft = 12;
                descText.style.marginRight = 12;
                descText.style.marginBottom = 8;
                parent.Add(descText);
            }
        }

        private void AddDivider(VisualElement parent)
        {
            var d = new MD3Divider(12);
            d.style.marginTop = 16;
            d.style.marginBottom = 16;
            parent.Add(d);
        }

        private void AddTextField(VisualElement parent, string label, string value, Action<string> onChange, float leftMargin = 12)
        {
            var tf = new MD3TextField(label);
            tf.Value = value ?? "";
            tf.style.marginLeft = leftMargin;
            tf.style.marginRight = 12;
            tf.style.marginTop = 8;
            tf.changed += onChange;
            parent.Add(tf);
        }

        private void AddPasswordField(VisualElement parent, string label, string value, Action<string> onChange)
        {
            var tf = new MD3TextField(label);
            tf.Value = value ?? "";
            tf.style.marginLeft = 12;
            tf.style.marginRight = 12;
            tf.style.marginTop = 8;

            // Make it a password field by querying the inner TextField
            tf.RegisterCallback<AttachToPanelEvent>(_ =>
            {
                var inner = tf.Q<TextField>();
                if (inner != null)
                    inner.isPasswordField = true;
            });

            tf.changed += onChange;
            parent.Add(tf);
        }

        /// <summary>
        /// Adds a switch row with label. The onChanged callback receives the new value
        /// and returns the value to actually set (allows cancellation).
        /// </summary>
        private void AddSwitchRow(VisualElement parent, bool currentValue,
            Func<bool, string> labelFunc, Func<bool, bool> onChanged)
        {
            var row = new MD3Row(8);
            row.style.marginLeft = 12;
            row.style.marginRight = 12;

            var sw = new MD3Switch(currentValue);

            var label = new MD3Text(labelFunc(currentValue), MD3TextStyle.Body);
            label.style.flexGrow = 1;

            sw.changed += newVal =>
            {
                bool result = onChanged(newVal);
                // If the callback returns a different value, update the switch
                if (result != newVal)
                {
                    // Schedule to avoid re-entrant changed event
                    sw.schedule.Execute(() => sw.Value = result);
                }
                label.Text = labelFunc(sw.Value);
            };

            row.Add(sw);
            row.Add(label);
            parent.Add(row);
        }

        private void ShowSnackbar(string message)
        {
            if (_snackbarAnchor == null) return;
            var snackbar = new MD3Snackbar(message);
            snackbar.Show(_snackbarAnchor);
        }

        // ═══════════════════════════════════════════════════════
        //  Settings Load/Save
        // ═══════════════════════════════════════════════════════

        private void LoadSettings()
        {
            _providerType = (LLMProviderType)SettingsStore.GetInt("UnityAgent_ProviderType", 0);
            // 思考モードの設定もプロバイダーごとの値なので LoadAllConfigs が読む (移行もそちら)。
            _configs = ProviderRegistry.LoadAllConfigs();
            _imageProviderType = SettingsStore.GetInt("UnityAgent_ImageProviderType", 0);
            _imageModelName = SettingsStore.GetString("UnityAgent_ImageModelName", "gemini-3.1-flash-image");
            _useCustomImageModel = Array.IndexOf(ProviderRegistry.GeminiImageModelPresets, _imageModelName) < 0;
            _imageAspectRatio = SettingsStore.GetString("UnityAgent_ImageAspectRatio", "");
            _imageSize = SettingsStore.GetString("UnityAgent_ImageSize", "");
            _imageApiKey = SettingsStore.GetString("UnityAgent_ImageApiKey", "");
            _imageConnectionMode = SettingsStore.GetInt("UnityAgent_ImageConnectionMode", 0);
            _imageApiVersion = SettingsStore.GetString("UnityAgent_ImageApiVersion", "v1beta");
            _imageCustomEndpoint = SettingsStore.GetString("UnityAgent_ImageCustomEndpoint", "");
            _imageProjectId = SettingsStore.GetString("UnityAgent_ImageProjectId", "");
            _imageLocation = SettingsStore.GetString("UnityAgent_ImageLocation", "us-central1");
            // Migration: 旧設定 (Gemini LLM の API キー共有) からの移行
            if (string.IsNullOrEmpty(_imageApiKey))
                _imageApiKey = SettingsStore.GetString("UnityAgent_ApiKey", "");
            // OpenAI 画像設定
            _openaiImageApiKey = SettingsStore.GetString("UnityAgent_OpenAI_ImageApiKey", "");
            _openaiImageModelName = SettingsStore.GetString("UnityAgent_OpenAI_ImageModelName", "gpt-image-1");
            _openaiImageBaseUrl = SettingsStore.GetString("UnityAgent_OpenAI_ImageBaseUrl", "https://api.openai.com");
            _useCustomOpenAIImageModel = Array.IndexOf(ProviderRegistry.OpenAIImageModelPresets, _openaiImageModelName) < 0;
            // ComfyUI 画像設定
            _comfyBaseUrl = SettingsStore.GetString("UnityAgent_ComfyUI_BaseUrl", "http://127.0.0.1:8188");
            _comfyWorkflowJson = SettingsStore.GetString("UnityAgent_ComfyUI_WorkflowJson", "");
            _comfyCkpt = SettingsStore.GetString("UnityAgent_ComfyUI_Ckpt", "v1-5-pruned-emaonly.safetensors");
            _comfyNegative = SettingsStore.GetString("UnityAgent_ComfyUI_Negative", "text, watermark, lowres, bad anatomy, blurry");
            _comfyDenoise = SettingsStore.GetString("UnityAgent_ComfyUI_Denoise", "0.75");
            _comfySteps = SettingsStore.GetString("UnityAgent_ComfyUI_Steps", "20");
            _comfyCfg = SettingsStore.GetString("UnityAgent_ComfyUI_Cfg", "8");
            _comfySampler = SettingsStore.GetString("UnityAgent_ComfyUI_Sampler", "euler");
            _comfyScheduler = SettingsStore.GetString("UnityAgent_ComfyUI_Scheduler", "normal");
            _comfySeed = SettingsStore.GetString("UnityAgent_ComfyUI_Seed", "-1");
            _meshyApiKey = SettingsStore.GetString("UnityAgent_MeshyApiKey", "");

            _themeMode = AgentSettings.ThemeMode;
            _seedColor = AgentSettings.SeedColor;
            if (_themeMode == 3)
                LoadCustomTheme();
        }

        private void LoadCustomTheme()
        {
            _customTheme = AgentSettings.BuildCustomTheme();
            _customThemeLoaded = true;
        }

        private void ApplyBaseTheme(MD3Theme baseTheme)
        {
            _customTheme = baseTheme;
            var names = AgentSettings.PaletteColorNames;
            for (int i = 0; i < names.Length; i++)
                AgentSettings.SetThemeColor(names[i], AgentSettings.GetThemeColorField(baseTheme, names[i]));
            AgentSettings.InvalidateThemeCache();
            NotifyMainWindowTheme();
            _theme = ResolveTheme();
            _theme.ApplyTo(rootVisualElement);
            _rightPanel.style.backgroundColor = _theme.SurfaceContainerHigh;
            BuildRightPanel();
            RebuildContentArea();
        }

        private void SaveSettings()
        {
            SettingsStore.SetInt("UnityAgent_ProviderType", (int)_providerType);
            ProviderRegistry.SaveAllConfigs(_configs, _providerType);
            SettingsStore.SetInt("UnityAgent_ImageProviderType", _imageProviderType);
            SettingsStore.SetString("UnityAgent_ImageModelName", _imageModelName);
            SettingsStore.SetString("UnityAgent_ImageAspectRatio", _imageAspectRatio);
            SettingsStore.SetString("UnityAgent_ImageSize", _imageSize);
            SettingsStore.SetString("UnityAgent_ImageApiKey", _imageApiKey);
            SettingsStore.SetInt("UnityAgent_ImageConnectionMode", _imageConnectionMode);
            SettingsStore.SetString("UnityAgent_ImageApiVersion", _imageApiVersion);
            SettingsStore.SetString("UnityAgent_ImageCustomEndpoint", _imageCustomEndpoint);
            SettingsStore.SetString("UnityAgent_ImageProjectId", _imageProjectId);
            SettingsStore.SetString("UnityAgent_ImageLocation", _imageLocation);
            // OpenAI 画像設定
            SettingsStore.SetString("UnityAgent_OpenAI_ImageApiKey", _openaiImageApiKey);
            SettingsStore.SetString("UnityAgent_OpenAI_ImageModelName", _openaiImageModelName);
            SettingsStore.SetString("UnityAgent_OpenAI_ImageBaseUrl", _openaiImageBaseUrl);
            // ComfyUI 画像設定
            SettingsStore.SetString("UnityAgent_ComfyUI_BaseUrl", _comfyBaseUrl);
            SettingsStore.SetString("UnityAgent_ComfyUI_WorkflowJson", _comfyWorkflowJson);
            SettingsStore.SetString("UnityAgent_ComfyUI_Ckpt", _comfyCkpt);
            SettingsStore.SetString("UnityAgent_ComfyUI_Negative", _comfyNegative);
            SettingsStore.SetString("UnityAgent_ComfyUI_Denoise", _comfyDenoise);
            SettingsStore.SetString("UnityAgent_ComfyUI_Steps", _comfySteps);
            SettingsStore.SetString("UnityAgent_ComfyUI_Cfg", _comfyCfg);
            SettingsStore.SetString("UnityAgent_ComfyUI_Sampler", _comfySampler);
            SettingsStore.SetString("UnityAgent_ComfyUI_Scheduler", _comfyScheduler);
            SettingsStore.SetString("UnityAgent_ComfyUI_Seed", _comfySeed);
            SettingsStore.SetString("UnityAgent_MeshyApiKey", _meshyApiKey);

            // Notify the main window to reload settings and reinitialize agent
            NotifyMainWindow();
        }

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

        /// <summary>Lightweight: reload settings + reinitialize agent. No UI rebuild.</summary>
        private static void NotifyMainWindow()
        {
            var mainWindows = Resources.FindObjectsOfTypeAll<UnityAgentWindow>();
            foreach (var w in mainWindows)
                w.ReloadSettingsFromPrefs();
        }

        /// <summary>Full rebuild: reload settings + recreate all UI (theme change).</summary>
        private static void NotifyMainWindowTheme()
        {
            var mainWindows = Resources.FindObjectsOfTypeAll<UnityAgentWindow>();
            foreach (var w in mainWindows)
                w.ReloadSettingsAndTheme();

            var capWindows = Resources.FindObjectsOfTypeAll<ModelCapabilityWindow>();
            foreach (var w in capWindows)
                w.CreateGUI();
        }
    }
}
