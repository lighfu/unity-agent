# Animator Graph API

Unity 2022.3 の Editor で、Unity 標準の AnimatorController を読み書きします。Animator As Code（AAC）は任意です。既存の AAC セッションやコンテナにはアクセスしません。

## 最初の Controller を作る

1. Edit モードで、保存先に `Assets/Example.controller` を指定します。親フォルダーは先に作成してください。
2. `PreviewAnimatorChanges` に `controllerPath` と下記の JSON を文字列にした `graphJson` を渡します。`changes` に変更箇所ごとの `target`、`before`、`after` が返ります。
3. 同じ引数で `CreateAnimatorGraph` を呼びます。新規作成時は Unity の `Base Layer` が必ずあります。同じ定義を再度渡すと `{"changes":[]}` が返ります。既存ファイルに変更が必要な場合、Create は失敗します。
4. `ReadAnimatorGraph` と `ValidateAnimatorGraph` に `controllerPath` を渡し、保存したグラフと診断結果を確認します。

```json
{
  "parameters": [
    {"name": "Speed", "type": "Float", "default": 0}
  ],
  "layers": [{
    "name": "Base Layer",
    "states": [{"name": "Idle"}, {"name": "Walk", "writeDefaults": false}],
    "defaultState": "Idle",
    "transitions": [{
      "name": "Start walking",
      "from": "Idle",
      "to": "Walk",
      "duration": 0.1,
      "conditions": [{"parameter": "Speed", "mode": "Greater", "threshold": 0.1}]
    }],
    "machines": [{"name": "Jump", "states": [{"name": "Up"}, {"name": "Down"}]}]
  }]
}
```

## 部分編集と復元

既存 Controller の変更は `PreviewAnimatorChanges` → `PatchAnimatorGraph` の順で行います。次は MCP のツール引数の例です。Walk の再生速度だけを変えます。

```json
{
  "controllerPath": "Assets/Example.controller",
  "graphJson": "{\"layers\":[{\"name\":\"Base Layer\",\"states\":[{\"name\":\"Walk\",\"speed\":1.25}]}]}"
}
```

- Patch でファイルを変更すると、戻り値に `snapshotId` が含まれます。`RestoreAnimatorSnapshot(controllerPath, snapshotId)` は、GUID とファイルの内容がどちらも Patch 直後と同じ場合に限り、変更前のファイル全体を復元します。その後に手で編集したファイルは復元できません。
- スナップショットはメモリ上にあり、復元に成功すると消えます。ドメインのリロードや Unity の終了でも消えます。新規作成時や変更がない場合は作成しません。作成済みアセットを自動削除する機能はありません。
- Preview、Create、Patch、Restore は既存 Controller とサブアセットに未保存の変更がある場合に停止します。読み書き対象のパスは表記を正確に合わせてください。適用時に差分を計算し直すため、プレビューの後にファイルが変わると結果も変わります。
- Patch は一時コピーで保存と再読込を試し、既存オブジェクトの型とファイル ID を確認してから元ファイルを置換します。`.meta` は維持します。置換後の検証失敗時は元の内容を書き戻します。Unity のクラッシュやストレージ障害、外部のインポート処理の副作用まで復旧する保証はありません。
- MCP 権限は Read、Validate、Preview が Safe、Create と Patch が Caution、Restore が Dangerous です。設定の「公開するツールのリスク上限」が Dangerous より低いと、MCP から Restore を実行できません。成功時は JSON、失敗時は `Error:` で始まる文字列が返ります。

## 記述規則

| 要素 | 指定方法 |
| --- | --- |
| パラメータ | `name` と `type` が必須。型は Bool、Int、Float、Trigger。任意の `default` は型に合う JSON 値。Trigger は指定不可。既存の型は変更不可。 |
| レイヤーと子マシン | `name` が必須。`machines` で再帰的に子を指定。`defaultState` は直下の State 名。空のマシンに初めて State を追加すると、指定がなければ先頭を既定にします。 |
| State | `name` が必須。`speed` は数値、`writeDefaults` は真偽値、`motion` は空でない非 Legacy の AnimationClip が一つあるアセットのパス。例は `Assets/Walk.anim`。既存の BlendTree はクリップに置き換えられません。 |
| 遷移 | 同じマシンの State 同士を `from` と `to` で指定。遷移の `name` は配列内で一意にし、更新時は同じ始点と名前を指定。既存の終点の変更は不可。`duration`、`hasExitTime`、`exitTime` は任意。新規の既定値は順に 0、false、0.75。条件が空なら `hasExitTime: true` が必要です。 |
| 条件 | `conditions` を指定すると対象遷移の条件リスト全体を置換。各項目に `parameter` と `mode` を指定。Bool は If / IfNot、Trigger は If。Float は Greater / Less、Int はさらに Equals / NotEqual。数値型のみ `threshold` が必須です。 |

名前は大文字と小文字、空白、アンダースコアを区別します。省略した要素は残ります。削除・改名、同期レイヤーの直接編集、Any State・Entry・Exit・マシン間遷移の生成、Behaviour や BlendTree の内部編集には対応していません。未知の入力キー、重複、曖昧な参照はエラーになります。

## 読み取りと診断の範囲

Read は `parameters`、`layers`、各階層の State・遷移・Motion、オブジェクト参照（GUID と文字列の fileId）、`valid`、`issues` を返します。BlendTree の子もたどります。Read の出力には調査用の情報が含まれるため、編集には上記の入力形式を使ってください。

Validate は `valid` と `issues` を返します。既定 State、遷移先、条件の型、State や BlendTree のパラメータ参照、空や Legacy のクリップなどを再生せずにチェックします。Motion が未設定でも問題ありません。空のクリップを割り当てた場合は、意図的に空にしていても指摘されます。アバター上でのカーブのバインド、Behaviour の内部処理、同期レイヤーで実際に適用されるオーバーライド、再生時に各 State に到達できるかどうかは確認しません。

AAC 固有の fluent API が必要な場合は従来の `AacBeginSystem`、`AacExecuteScript`、`AacCommitSystem` を使えます。AAC の Begin は空白をアンダースコアに変換し、同じパスの既存コンテナを削除するため、専用の保存先と重複しない名前を使ってください。スクリプトの実行失敗時も途中の変更が残る場合があります。上記の復元機能はネイティブ API の Patch 専用です。
