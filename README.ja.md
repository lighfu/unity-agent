<div align="center">

<picture>
  <source media="(prefers-color-scheme: dark)" srcset="docs/assets/unityagent-dark.png">
  <img alt="UnityAgent" src="docs/assets/unityagent-light.png" width="440">
</picture>

### VRChat アバター制作特化の AI Unity Editor エージェント

自然言語で Unity Editor を操作 — VRChat アバター向けの **400+ ツール**を搭載。

[![License: MIT](https://img.shields.io/badge/License-MIT-blue.svg)](LICENSE)
[![Unity 2022.3+](https://img.shields.io/badge/Unity-2022.3%2B-black?logo=unity)](https://unity.com/)
[![Release](https://img.shields.io/github/v/release/lighfu/unity-agent?label=release&color=8a2be2)](https://github.com/lighfu/unity-agent/releases)
[![VPM](https://img.shields.io/badge/VPM-ALCOM%20%2F%20VCC-orange)](https://lighfu.github.io/vpm/)
[![Stars](https://img.shields.io/github/stars/lighfu/unity-agent?style=social)](https://github.com/lighfu/unity-agent/stargazers)

[**🌐 公式サイト**](https://lighfu.github.io/unity-agent/) · [**📦 Releases**](https://github.com/lighfu/unity-agent/releases) · [**🧩 VPM リポジトリ**](https://lighfu.github.io/vpm/)

[English](README.md) · **日本語** · [繁體中文](README.zh-TW.md) · [简体中文](README.zh-CN.md)

</div>

---

## ✨ 主な機能

| | |
|---|---|
| 🗣️ **自然言語で操作** | チャットで Unity Editor を操作 — エージェントが 400+ の専用ツールを呼び出します。 |
| 🧍 **アバター必須設定** | 視点(Viewpoint) / Eye Look / Viseme、PhysBone・Contact・Constraint、表情メニュー＆パラメータ。 |
| 🧩 **非破壊ワークフロー** | Modular Avatar / NDMF / VRCFury を本格サポート(Merge Animator/Armature、Bone Proxy、入れ子メニュー…)。 |
| 😀 **表情・アニメーション** | FaceEmo 表情、AnimationClip / Animator / AnimatorAsCode 作成。 |
| 🎨 **メッシュ・マテリアル・テクスチャ** | メッシュ/UV/BlendShape/ウェイト編集、lilToon、さらに **AI テクスチャ生成(img2img)**。 |
| 📱 **Quest・パフォーマンス** | 最適化、パフォーマンスランク診断、Quest 変換補助。 |
| 🔌 **MCP サーバー** | ツールを Model Context Protocol で公開し、外部クライアント(例: Claude Code)から Unity を操作可能。 |
| 🖱️ **Unity UI の検査・操作** | UI Toolkit・IMGUI・Canvas UI の検査、クリック、入力、ドラッグ、イベント実行。[対応範囲と使い方](docs/ui-automation.md)。 |
| 🌍 **多言語 UI** | 日本語 / English / 繁體中文 / 简体中文。 |

### 🤖 対応プロバイダー

| 種類 | プロバイダー |
|---|---|
| **LLM** | Anthropic Claude · OpenAI · Google Gemini(Vertex AI 含む) · OpenAI 互換エンドポイント · Claude / Codex / Antigravity (agy) / Gemini **CLI** |
| **画像(テクスチャ生成)** | Google Gemini · OpenAI · **ComfyUI**(ローカル img2img) |

### 🔗 連携(インストール時に自動検出)

Modular Avatar · NDMF · VRCFury · Avatar Optimizer (AAO) · lilToon · FaceEmo · VRCQuestTools · AnimatorAsCode · BlendShape Modifier · NDMF Mesh Simplifier · Gesture Manager · TexTransTool

---

## 概要

**UnityAgent** は、LLM(大規模言語モデル)を活用して Unity Editor を自然言語で操作できる AI エージェントです。VRChat アバター制作に特化した **400 以上のツール**を搭載し、「ボディに服を非破壊で着せて」「表情メニューにトグルを追加して」といった指示を実際の Editor 操作に変換します。

## インストール

### ALCOM / VCC 経由(推奨)

1. VPM リポジトリを ALCOM / VCC に追加します。[ワンクリックで追加](https://lighfu.github.io/vpm/add-repo.html)するか、次の URL を手動で追加してください。
   ```
   https://lighfu.github.io/vpm/index.json
   ```
2. プロジェクトに **UnityAgent** を追加

### 手動インストール

[Releases](https://github.com/lighfu/unity-agent/releases) から最新の zip をダウンロードし、`Packages/` フォルダに展開してください。

## 使い方

1. Unity メニュー **`UnityAgent ▸ Open Chat`** からエージェントウィンドウを開く
2. 設定で LLM プロバイダーと API キーを入力(Claude / OpenAI / Gemini / ローカル CLI 等)
3. チャットで自然言語で指示 → エージェントがツールを呼び出して Editor を操作
4. *(任意)* AI テクスチャ生成を使うなら画像プロバイダー(Gemini / OpenAI / ComfyUI)も設定

> 破壊的な操作(削除など)は実行前に確認ダイアログが表示されます。

繰り返す作業は UnityAgent SDK で独自の MCP ツールとして登録できます。 [シーン検査ツールの登録例](docs/project-tools.md)

### MCP でツールを探す・処理の続きを確認する

- `ExecuteUnityBatch` に `{"calls":[{"name":"GetEditorState"},{"name":"ListRootObjects"}]}` を渡すと、指定順に最大8件の読み取りをまとめて実行できます。利用できるツールは入力スキーマの `calls.items.properties.name.enum` にあります。各項目の `ok` を確認してください。成功時は `text` または長い結果の `snapshot`、失敗時は `error` が返り、残りの項目も処理されます。
- 同名のオブジェクトがあるときは、`FindObjectsByName` で返った `instanceId:123` を `InspectGameObject` の `gameObjectName` に渡します。同じ型のコンポーネントが複数ある場合は、検査結果のコンポーネントIDも使います。たとえば `GetProperty` の引数は `{"goName":"instanceId:123","componentType":"instanceId:456","propertyPath":"m_Enabled"}` です。IDは現在のEditorで取得したものに置き換えてください。
- Bridge モードでは `ExecuteUnityTool` に `{"name":"ApplyScriptChanges","arguments":{},"followSeconds":45}` を渡すと、再読み込みをまたいで結果を待てます。`RunEditorScriptAsync` にも使えます。初回の実行から最長50秒で、`detachAfterSeconds` が短ければそちらが優先されます。省略時と0の場合は自動追跡しません。期限に達したら、再実行の前に返された `callId` で結果を確認してください。
- `SearchUnityTool` に `{"query":"GetConsoleLogs InspectGameObject","format":"json","limit":2}` を渡すと、候補ごとにリスク、一括実行の可否（`batchable`）、必須引数、型、既定値が返ります。次の候補は同じ条件で `offset` に `page.nextOffset` を指定して取得できます。
- Bridge モードでコンパイル中や再接続中なら、`GetUnityConnectionStatus` に `{"waitSeconds":30}` を渡すと最長30秒待てます。期限が来てもその時点の状態が返るので、次の操作の前に `readiness` が `ready` か確認します。ダイアログが出た場合は `dialog_wait` がすぐに返ります。
- ドメインリロードで応答が切れたら、同じエディターに再接続し、元の `callId` を使って結果を確認します。`ApplyScriptChanges` では `resumeId` に、`RunEditorScriptAsync` の結果を読むときは `GetJobResult` の `jobId` に指定します。ID が分からない場合は `ExecuteUnityTool` に `{"name":"GetToolCallResult","arguments":{}}` を渡すと直近の呼び出しを確認できます。履歴が消えている場合は、再実行する前にプロジェクトの状態を確認してください。

### VRChat で非公開アバターを使った複数人テスト

1. SDK にログインし、UnityAgent > MCP Settings で「VRChatアバターの非公開アップロードを許可」をオンにします。初期値はオフです。リスク上限は Caution で使えます。従来の `UploadVRChatAvatar` による非公開アップロードにもこの許可が必要です。
2. 必要な場合だけ「非公開テスト用の著作権確認に自動同意」をオンにし、SDK の同意文を確認します。**同意画面のバイパスは自己責任です。アカウント凍結のリスクがあります。** 承認すると、このプロジェクトのユーザー設定に保存され、Unity の再起動後も同じアカウント・同じ同意文に限り、 `UploadPrivateVRChatAvatar` を実行するたびに SDK の著作権確認を自動で進めます。自動同意または非公開アップロードの許可をオフにすると承認を削除します。確認をキャンセルしても新しい承認は保存されません。別の文面やネイティブダイアログは手動で確認してください。
3. 未連携のアバターに `UploadPrivateVRChatAvatar(avatarRootName="Test", contentName="Private Test", thumbnailPath="Assets/Test.png")` を実行します。既存の自分の非公開アバターを更新する場合のみ、対象と一致する `expectedAvatarId` を指定します。
4. `GetVRChatAvatarUploadResult(jobId="…", waitSeconds=50)` で成功を確認します。アップロードした本人がアバターを着用し、同じインスタンスの別プレイヤーから表示や同期を確認します。許可をオフにしても開始済みの SDK 処理は取り消されません。

### VRChat のアバターを TestBuild Play で確認する（Windows）

UnityAgent に「TestBuild Play でアバター名 ○○ を Build & Test して、OSC で表情の変化を確認して」と依頼できます。SDK にログインし、ビルド先を Windows に設定してください。

1. `StartVRChatTestPlay()` で受信を開始します。VRChat も起動する場合は `launchClient=true` を指定します。Steam 経由でデスクトップ起動を要求し、`--watch-avatars` と `--enable-debug-gui` を指定します。起動済みの場合は設定を変更しません。Steam の確認画面が出ることがあります。
2. VRChat のアクションメニューで OSC を有効にします。既定の UDP ポート（送信先 9000、受信 9001）を使うため、Gesture Manager などの OSC エミュレーターとの競合に注意してください。 別ポートを使う例は `StartVRChatTestPlay(listenPort=19001, clientPort=19000)` です。起動済みの VRChat では `--osc=19000:127.0.0.1:19001` と対応します。
3. `StartVRChatBuildTest(avatarRootName="○○")` が返す jobId で `GetVRChatBuildTestResult` を確認します。ローカルワールドのテスト用クライアントでは、成功後に次の自動着用ツールを使えます。通常のクライアントでは「SDK Test Avatars」から対象を選び Apply します。
4. `GetVRChatTestPlayState()` で切り替え通知の ID と受信値を確認します。対象を確認してから、例えば `SetVRChatTestPlayParameter(name="Smile", type="Bool", value="true")` を送り、`GetVRChatTestPlayState(filter="Smile")` で再確認します。実際のパラメーター名と型に合わせてください。
5. `StopVRChatTestPlay()` で受信を終了します。Unity のドメインリロードでも受信は終了します。VRChat は起動したままです。

#### ローカルワールドで SDK Test Avatar を自動着用する

`WearVRChatTestAvatar(fileName="Example.vrca", clientPort=19000, expectedParameters="Hat,Smile")` を呼びます。ファイル名はビルド結果の `bundlePath` の末尾、ポートはテスト用 VRChat の OSC 入力先です。`expectedParameters` は対象に固有の OSC 出力名をカンマで区切って指定します。省略時も着替えログ、ローカルプレイヤーの初期化、OSCQuery のローカル ID とパラメーターの存在を確認します。着用中なら再操作しません。同名で再ビルドした内容の一致は判定できません。

- 対象は Windows のデスクトップ版で、SDK の Build & Run からローカルの `.vrcw` を開いた「Local Test」クライアントです。通常の Steam 起動だけでは対象になりません。表示領域は 1280×800、既定のメニュー配置、OSC 有効、起動例のオプションは `--no-vr --watch-avatars --osc=19000:127.0.0.1:19001 -screen-width 1280 -screen-height 800 -screen-fullscreen 0` です。
- テスト用ウィンドウにフォーカスを移し、マウス操作と Windows OCR で SDK 一覧から選択します。実行中はマウスを動かさないでください。コンパクト表示に変更する場合があります。名前が省略される場合、一覧の順序が異なる場合や先頭 27 件に含まれない場合は失敗することがあります。短い一意な英数字の名前を推奨します。日本語 UI で検証済みです。
- 初回は Windows の OCR 言語パックと Python 3.11 が必要です。パッケージのルートから次を実行して専用環境を作成します。

```powershell
$envPath = Join-Path $env:LOCALAPPDATA "AjisaiFlow/UnityAgent/TestPlay"
py -3.11 -m venv $envPath
& "$envPath/Scripts/python.exe" -m pip install -r "Editor/Python~/test-play-requirements.txt"
```

#### 全身と顔を追従撮影する

1. VRChat Worlds SDK と UdonSharp の入った別のテスト用プロジェクトの `Assets` に、[TrackedAvatarCamera](Samples~/TrackedAvatarCamera) フォルダーをコピーします。画面全体が撮影用になるので、デスクトップのローカルテスト専用シーンを使います。
2. スポーン地点と床のあるシーンで `Tools → UnityAgent → Add tracking cameras to local test scene` を一度実行して保存し、上記の設定で Build & Run します。
3. 自動着用後、メニューを閉じます。標準のフェイスミラーや HUD も写り込むため、必要に応じてテスト用ウィンドウで F4 と Ctrl+H を使って非表示にします。 `CaptureVRChatTestAvatar(fileName="Example.vrca", view="both", clientPort=19000, expectedParameters="Hat,Smile")` を呼びます。`body` は全身、`face` は顔、`both` は両方です。結果の `image` は Unity プロジェクトの `Library/UnityAgent/TestPlay` に保存した PNG の絶対パスです。

全身用はプレイヤーの位置と目の高さ、顔用は頭ボーンを使い、どちらも体の正面から撮ります。頭の位置を取得できない場合は目の高さを使います。大きな装飾や極端なポーズでは見切れる場合があります。撮影前後で着用を確認し、追従画面の識別マークがない場合や映像が単色の場合は保存しません。

#### 別クライアントから観測する

更新版の TrackedAvatarCamera でワールドを再ビルドします。カメラリグの所有者（通常は最初の入室者）が撮影対象です。後から入ったプレイヤーの画面では、観測者の頭にモニターを配置し、撮影対象の位置と向きにカメラを合わせます。リモート用レイヤーには他の参加者も描画されるため、2 人でのテストを推奨します。

1. 被写体側は上記と同じ設定で起動します。参加者の判別用に `--enable-sdk-log-levels` を指定します。
2. `StartVRChatTestObserver(profile=5, clientPort=19000, observerPort=19010)` は使用していないテスト用プロファイルで同じローカルワールドへの入室を試みます。プロファイル番号は環境に合わせて変更してください。観測側は OSC を有効にし、連続する 2 ポートを空けておきます。プロセス起動だけでは成功とせず、ログ上の観測者と対象の ID を照合します。入室拒否やタイムアウト時はウィンドウが残る場合があります。
3. `CaptureVRChatRemotePlayer(clientPort=19010, view="both")` は観測側の画面から撮影します。結果には `viewerId`、`targetId`、`image` が含まれます。対象のアバター名は特定できません。

[VRChat の仕様](https://creators.vrchat.com/avatars/#local-avatar-testing)により、未公開の SDK Test Avatar は本人にだけ表示されます。観測者には切り替え前の姿が表示されます。Local Test でもネットワーク接続と入室確認が必要です。`OnJoinRoomFailed(32752, "Unable to verify player")` の場合は 2 人の同室が成立していません。

#### 着用後の診断

`InspectVRChatTestAvatar(fileName="Example.vrca", expectedParameters="Hat,Smile", clientPort=19000, sampleSeconds=3)` は、Local Test のログと OSCQuery を読み、最後の着替え、ローカルプレイヤー初期化、アバター ID、指定したパラメーターの存在を照合します。メニュー操作や値の書き込みは行いません。

- `confirmed` は着用確認の結果です。重複定義の有無は `duplicateParameters`、警告に記載されたコライダー数は `colliderWarningCount` で別に確認します。警告がない場合は null です。
- 観測は 0～10 秒、最大 32 項目で、0 秒なら 1 回だけ取得します。約 5 Hz のため短い変化を見逃すことがあります。`changes` は観測した変化の総数、`transitions` は先頭 16 回分の経過ミリ秒と値です。
- ビルド開始時に元の Expression Parameters を取得できた場合は、`GetVRChatBuildTestResult` の `sourceParameters` に重複の総数と先頭 32 件の添字、型、保存設定、初期値が出ます。ビルド中に追加された定義は実機側の結果と照合してください。

**その他の切り替え方法**

- VRChat で利用可能なお気に入り・最近使用したアバターなどは、受信開始後に `SwitchVRChatTestPlayAvatar(avatarId="avtr_…")` で切り替えを要求できます。オンラインで着用中のアバターにも作用します。`GetVRChatTestPlayState` の `matchingIdReported` は送信後に同じ ID を受信したことだけを示します。拒否時も ID が返るため、対象固有のパラメーターやクライアントログも確認してください。
- 未公開の SDK テストアバターは、ローカル ID だけでは VRChat が着用を拒否することがあります。Unity 内では `PreviewVRChatTestAvatar(fileName="Example.vrca")` にビルド結果のファイル名を渡すと、対象を自動で読み込み、`Library/UnityAgent/TestPlay.png` に描画します。元のシーンと VRChat の着用状態は変わりません。表情や物理の再現は含みません。

SDK のローカルビルドはアップロードされません。Steam 版の通常起動ではオンラインに接続する場合があり、送信は現在着用中のアバターに作用します。受信値は最後の切り替え通知以降に届いた値で、全パラメーターの現在値やビルドの一致を保証しません。OSC の出力設定がない項目や見た目はクライアント側で確認してください。

[ローカルテストの仕様](https://creators.vrchat.com/avatars/#local-avatar-testing) ・ [OSC の仕様](https://docs.vrchat.com/docs/osc-avatar-parameters)

## 依存・必要要件

- Unity **2022.3** 以降
- [MD3 SDK](https://github.com/lighfu/unity-md3sdk)(UI コンポーネント)
- VRChat SDK(`com.vrchat.avatars`)

## リンク

[公式サイト](https://lighfu.github.io/unity-agent/) · [Releases](https://github.com/lighfu/unity-agent/releases) · [VPM リポジトリ](https://lighfu.github.io/vpm/)

## ライセンス

MIT License — 詳細は [LICENSE](LICENSE) を参照してください。

---

<div align="center">
<sub>VRChat クリエイターのために · 🤝 Claude (Anthropic) と共同開発 · © AjisaiFlow — MIT</sub>
</div>
