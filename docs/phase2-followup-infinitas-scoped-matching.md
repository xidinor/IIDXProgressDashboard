# INFINITAS入力の同名tag解消（Phase 2追補）

対象：2026-12-06、ブランチ`claude/inf-scoped-matching`。[マスター入力元の切替](phase2-followup-iidx-data-table-master.md)の後続。

## 背景

[ChartResolver](../Matching/ChartResolver.cs)は過去履歴のため、非アクティブな曲・譜面も候補に含め、曲名が複数tagに一致すれば`AMBIGUOUS_SONG`で保留する。IIDX関連データへの切替後は、同じ曲名で次のtagが並ぶ。

- 譜面改定の旧tag（無効化済み）と現行tag：`doitdoit`／`doit_emp`、`loveterc`／`loveter`など
- AC改訂版とINFINITAS旧譜面の別tag：DEEP ROAR `dproar30`（AC）／`deeproar`（INF）など10曲

このままでは、旧履歴DB・Refluxから取り込むINFINITASのプレイが、これらの曲で毎回保留になる。

## 変更

INFINITASの入力元（`ChartResolver.InfinitasSourceNames`＝`LEGACY_INFINITAS_LOG`、`REFLUX_SESSION_TSV`。各ImporterがSourceNameに設定）に限り、曲名が複数tagに一致したとき、次をすべて満たすtagがちょうど1つならその曲に決める。

- `songs.in_inf=1`（収録情報が未取得のNULLは選ばない）
- 曲が有効（`songs.is_active=1`）
- 指定の譜面（SP/DP・B/N/H/A/L）が存在し有効

その後のlevel/Notesの検証は従来どおり。絞り込んだ曲の値と矛盾すれば確定しない（AC改訂版の値で来た行を、INF旧譜面へ寄せない）。

変えないこと：

- 曲名が1つのtagにだけ一致する場合は、非アクティブ・INF未収録でも従来どおり候補にする（INFINITASから削除された曲の旧履歴のため）。
- 該当が0件・複数件（例：両方INF収録の二重tag uen、収録未取得だけの同名曲）は`AMBIGUOUS_SONG`のまま。推測で決めない。
- INFINITAS以外の入力（難易度表、出典なし、任意の別出典）は、従来どおり同名複数tagを曖昧とする。
- 手動確定画面の候補一覧は従来どおり全候補を出す。ただし自動照合が確定する行は、手動で別譜面へ付け替えられない（既存規則）。保留中の行は、再照合時に自動で確定するようになる場合がある。

## 検証

- 合成テスト：[ChartResolverTests](../tests/IIDXProgressDashboard.Tests/Matching/ChartResolverTests.cs)の`InfinitasSourcesPreferTheSingleActiveInfinitasTagAmongSameTitles`（改定旧tag、AC/INF別tag、level矛盾、INF収録の二重tag、収録未取得、INF削除曲、非INF入力）。
- **未実施**：.NET SDKのない環境で作成したため、ビルド・テストは未実行。

## 残課題

- CPI:Next `official_title_inf`（INFINITAS表記の曲名）の別名登録は、Pred取込（data.js）と同時に行う。
- 譜面単位の収録（LEGGENDARIAだけAC等）はCPI:Nextのplatformsで扱う予定。現時点の絞り込みは曲単位の`in_inf`。
