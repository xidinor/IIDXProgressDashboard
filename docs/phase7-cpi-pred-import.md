# CPI:Next Predの取込（2026-12-06）

非公式難易度表の代わりに、CPI:Nextの譜面推定難易度（Pred）を譜面へ紐付けて保存する。今回は取込側だけを実装し、画面の置き換えと非公式難易度表の削除は次の工程で行う。

## 入力

CPI:Nextがページ表示時に読み込む`data.js`を使う。サイトの取得は自動化せず、利用者が保存したファイルを指定する（入力ファイルは読取専用で開き、変更しない）。

- `window.__CSV_BUNDLE__ = "<CSV>";`の文字列だけをJSON文字列として復号する。JavaScriptは実行しない。
- `window.__FEATURE_DATA_ID__`は監査用に保存する（無くても取り込む）。
- CSVはRFC 4180（引用符内のカンマ・改行、`""`）。列は次の15列で、並びまで一致しなければ全体を拒否する。
  `chart_id, title, difficulty, original_level, easy_pred_skill, calibrated_pred_skill, hard_pred_skill, features, bpm_min, bpm_max, official_title, official_version, url, platforms, official_title_inf`
- 未知の難易度、☆1〜12以外、`ac`/`inf`以外の収録区分、数値でないPred、TextageのURLとして読めない`url`、`chart_id`の重複のどれかがあれば、一部の行だけを取り込むことはせず全体を拒否する。
- Pred値の空欄はNULLとして保存する（2026-11時点の`data.js`では84行が`url`もPredも空欄）。

Predの3区分は列名のまま保存する：`easy_pred`（イージー）、`normal_pred`（calibrated＝ノーマルゲージ）、`hard_pred`（ハード）。

## 保存（スキーマv4）

[004_cpi_pred.sql](../Database/Migrations/004_cpi_pred.sql)で2表を追加する。

- `pred_imports`：取込単位。`import_runs`と1対1で、`feature_data_id`・入力の`sha256`・行数を持つ。
- `pred_entries`：CSVの1行ごと。照合結果の`chart_id`（照合できなければNULL）、`tag`、Pred3区分、`in_ac`/`in_inf`（譜面単位の収録区分）、公式曲名、`match_status`（`MATCHED`/`UNMATCHED`）、`match_detail`（不一致の理由）、元行のJSON（`raw_row`）。

過去の取込は削除せず残す。表示は最新の成功取込（`SUCCESS`または`PARTIAL`）を使う想定。前回の成功取込と同じ`sha256`なら何もしない（`UNCHANGED`。バックアップも監査行も作らない）。

## 譜面への照合

曲名では照合しない。

1. `url`（`https://textage.cc/score/<版>/<tag>.html?1A00`等）からTextage tagを取り出す。版には`s`等の数字以外もある。
2. `url`が空の行は、同じ曲名の他の行が持つtagがただ1つの場合だけそれを使う。決まらなければ`URL_MISSING`。
3. マスターに曲が無ければ`TAG_NOT_IN_MASTER`、SPの同じ譜面種別が無ければ`CHART_NOT_IN_MASTER`。
4. マスターの☆と`original_level`が異なれば`LEVEL_MISMATCH`（☆不明の譜面は照合する）。

非アクティブの曲・譜面にも照合する（過去の履歴があるため）。照合できない行も保存し、結果ファイルに一覧を出す。

## 曲名の別名登録

INFINITAS入力（旧履歴`LEGACY_INFINITAS_LOG`、Reflux`REFLUX_SESSION_TSV`）の照合を補うため、照合できた行の`title`・`official_title`・`official_title_inf`を、その2出典の別名（`song_aliases`、注記「CPI:Next data.js由来」）として登録する。次のものは登録しない。

- 正式曲名と同じ照合キー（登録不要）
- 同じ照合キーが複数のtagに対応するもの
- 他の曲の正式曲名と同じ照合キー
- 同じ出典に別tagの別名が既にあるもの（上書きしない）

既存の別名は変更・削除しない。

## 安全性

- 取込前に配置先の`backups/`へバックアップを作る。
- 保存・照合・別名登録・監査（`import_runs`、`source_type='PRED'`、`source_name='CPI_NEXT_DATA_JS'`）を1つのtransactionで確定する。途中で失敗した場合はすべて戻り、`import_runs`にも残らない（エラーは結果ファイルに出る）。
- 空DBを初期化しない。既知DBはMigrationRunnerで検証・v4へ移行する（移行前バックアップ付き）。

## 実行

**アプリを閉じて**、準備済みの配置先で次を実行する。

```powershell
dotnet artifacts/beta-preview/IIDXProgressDashboard.dll --import-pred <保存したdata.jsのパス>
```

結果は`pred-import-result.txt`（1行目に件数、以降に照合できなかった行のタブ区切り一覧）、失敗は`pred-import-error.txt`に書く。`pred-import.lock`で同時実行を拒否する。

## 実装

- [CpiNextDataParser](../Pred/CpiNextDataParser.cs)：`data.js`の解析と検証
- [PredImportService](../Pred/PredImportService.cs)：保存・照合・別名登録
- [BetaPredImport](../Dashboard/BetaPredImport.cs)：INIの配置先での実行
- [CpiNextPredTests](../tests/IIDXProgressDashboard.Tests/Pred/CpiNextPredTests.cs)：合成入力での検証

## 検証範囲

- CSVの読取規則は、同じ手順をPythonで実装し、実際の`data.js`（4,172行）でPython標準のcsvモジュールと全行一致を確認した。
- 利用者環境（2026-12-06）：テスト584件のうち、合成入力テストの期待値誤り1件（SQLのNULLは`ExecuteScalar`で`DBNull.Value`になる）を修正。修正後の再実行結果は利用者の確認待ち。
- 利用者の実DBで`--import-pred`を実行：read=4172、matched=4172、unmatched=0、別名登録316件、登録見送り10件。

## 次の工程

- 画面：Pred区分（イージー/ノーマル/ハード）と区切り幅の選択、区分ごとの譜面一覧とスコア・BP履歴、収録区分での絞込み。
- 非公式難易度表の削除：取込・照合・画面・テーブル・保留行（Migrationとバックアップ付き）。
