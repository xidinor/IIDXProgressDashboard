# Pred区分表示と非公式難易度表の廃止（2026-12-06）

[Pred取込](phase7-cpi-pred-import.md)で保存したCPI:Next Predを使い、メイン画面の分類を非公式難易度表からPred区分へ置き換えた。あわせて、非公式難易度表に関する機能とデータを削除した（利用者の判断：「非公式難易度表の扱いは、すべて削除でOK」）。

## 画面

上段の区分一覧と、下段の譜面一覧の2段構成は従来のまま。

- **Pred種類**：イージー／ノーマル（初期値）／ハード。区分と並び順に使う。
- **区分の幅**：1.00／0.50（初期値）／0.25／0.10。区分は「下限以上・上限未満」。高い区分から並べる。
- **収録区分**：全収録／INFINITAS（初期値）／AC。CPI:Nextの譜面単位の`platforms`で絞り込む。
- 区分一覧の列：区分、譜面数、プレイ済み、未プレイ、プレイ回数、最終プレイ。クリアランプの集計はしない（クリア管理はCPI:Next側で行う）。
- 選んだ種類のPred値がCPI:Next側で空欄の譜面は、最後の「Pred値なし」区分に入る。
- 譜面一覧の列：曲名（クリックで履歴グラフ）、譜面、☆、Pred E/N/H、収録、直近ランプ・スコア・BP、回数、最高スコア、最小BP、最終プレイ、状態。区分内はPredの高い順。選択中のPred種類は専用の列を持たず、E/N/Hのうち選択していない種類の数値を薄いグレー（DarkGray）にして示す。見出しはOS標準の表示のまま（利用者の要望、2026-12-06）。
- 曲名検索はCPI:Next対象外の譜面（☆7以下、DPなど）も対象にする。ただし収録区分をINFINITAS/ACにした場合は、Predを持つ譜面だけが該当する。
- 状態行に表示中のPred取込（`import_runs`のID、取込日時）を示す。未取込なら`--import-pred`の案内を出す。

区分分けは[PredBands](../Dashboard/PredBands.cs)で行う。doubleの境界誤差で12.5が下の区分に入らないよう、10進数に直してから切り捨てる。表示はDBを変更しない。

## 削除したもの

- 難易度表の取得・解析・照合・更新・手動関連付け（`Difficulty/`一式、WebView2取得、`DifficultyResolutionDialog`）と、未解決画面の「難易度表の関連付けを確認」
- NuGet依存：`Microsoft.Web.WebView2`、`AngleSharp`（難易度表の解析だけが使用）と、それぞれの`ThirdParty/`ライセンス文書、WebView2用の`Directory.Build.targets`
- Phase 5の任意検証プログラム（`tests/Phase5Validation`、`tests/Phase5BrowserValidation`）と難易度表のテスト
- DB（スキーマv5、[005_drop_difficulty_tables.sql](../Database/Migrations/005_drop_difficulty_tables.sql)）：
  - `difficulty_tables`、`difficulty_ranks`、`difficulty_table_entries`と各index
  - `unresolved_imports`のうち`source_system='DIFFICULTY_TABLE'`の行（保留・解決済みとも）

残したもの：難易度表取込の監査行（`import_runs`の`source_type='DIFFICULTY_TABLE'`）は取込履歴として残す。Phase 5の文書は当時の設計記録として残す（現行仕様ではない）。

## 移行と復旧

v5への移行は、既存DBを開いたとき（アプリ起動・各取込）に既存のMigrationRunnerが行う。移行前にDBと同じ場所へ`*.pre-v5-*.bak`を作り、削除と版の記録を1つのtransactionで確定する。難易度表のデータが必要になった場合は、アプリを閉じてこのバックアップから取り出す。

## 実装

- [DashboardRepository](../Dashboard/DashboardRepository.cs)：最新の成功Pred取込から、照合できた行だけを譜面へ付ける（同じ譜面に複数行あればCPI:Next側のchart_idが小さい行）。
- [DashboardModels](../Dashboard/DashboardModels.cs)：`PredValues`、`PredImportInfo`。
- [Form1](../Form1.cs)：区分一覧・譜面一覧・絞込み。
- テスト：[PredBandsTests](../tests/IIDXProgressDashboard.Tests/Pred/PredBandsTests.cs)、v5移行（`DatabaseTests`）、表示Snapshot（`BetaDisplayTests`）。

## 検証範囲

利用者環境（2026-12-06）：テスト439件すべて成功（難易度表のテスト削除により件数は減少）。実DBのv5移行と`*.pre-v5-*.bak`の作成を確認。この環境には.NET SDKが無く、画面操作の確認は利用者に依頼している。

## 残課題

- Pred種類・幅・収録区分の選択はINIに保存しない（起動時は初期値）。
- 区分ごとの成長（スコア・BPの推移）を区分単位でまとめて見る画面は未実装。現状は譜面ごとの履歴グラフ。
