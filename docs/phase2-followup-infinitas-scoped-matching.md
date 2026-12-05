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

## 追加規則（同日、保留行の再照合結果から）

`PendingRematchAudit`で移行後DBの保留130行を再照合した結果（解決44行）から、次の2つの課題を確認した。

1. **記号の抜けた曲名**：旧履歴の曲名は、♡・♥・☆などの記号が抜けたり（LOVE♡SHINE→LOVE SHINE、Sweet Sweet♡Magic→Sweet Sweet Magic）、合成文字が基底文字になったり（Präludium→Praludium、Mächö Mönky→Macho Monky、Übertreffen→Ubertreffen）、空白の位置が違ったり（`Anisakis -somatic mutation type"Forza"-`）する。
2. **同名の別曲**：SHOOTING STAR（10th style初出`shotstar`と33 Sparkle Shower初出`shoot_rg`）は、どちらもINFINITAS収録で、曲名だけでは区別できない。

対応（どちらもINFINITAS入力に限る）：

- **緩い照合キー**（`TitleNormalizer.LooseKey`）：NFKC→NFKDで結合文字を外し、文字と数字以外（記号・句読点・空白）を除いて大文字化する。通常のキーで曲が見つからない、または旧履歴の指定tagが曲名候補に含まれないときだけ使う。一致した証拠は`SourceName=LOOSE_TITLE_KEY`で区別する。複数一致は曖昧、level/Notesの矛盾は確定しない点は通常と同じ。保存はしない。
  - 実データでの確認：保留行の曲名（LOVE SHINE、Sweet Sweet Magic、Praludium、Macho Monky、Raspberry Heart、Ubertreffen、Raison d'etre、Miserables、Geirskogul、!Viva!、超!!遠距離らぶメ～ル、A MINSTREL、Anisakis、STARS☆☆☆、零 - ZERO -、Colors、Blind Justice、i feel ...、LOVE WILL・・・ など）は、IIDX関連データの曲に一意に対応した（Python上の同等実装で確認）。
  - 対象外：文字自体の置換（BLO§OM→BLOSSOM、CODE:Ø→CODE:0、POLꞰAMAИIA、RINИE、VØID）。CPI:Nextの曲名を別名として登録して対応する（Pred取込と同時）。
- **同名別曲のlevel/Notes一致**：INFINITAS収録・有効の候補が複数残ったとき、入力のlevelとNotesの**両方**が一致する譜面がちょうど1つなら、その曲に決める。片方だけ・どれにも合わない場合は曖昧のまま。Refluxはlevelとnotecountを持つため、SHOOTING STARのような例を解消できる。

## 検証

- 合成テスト：[ChartResolverTests](../tests/IIDXProgressDashboard.Tests/Matching/ChartResolverTests.cs)の`InfinitasSourcesPreferTheSingleActiveInfinitasTagAmongSameTitles`（改定旧tag、AC/INF別tag、level矛盾、INF収録の二重tag、収録未取得、INF削除曲、非INF入力）、`InfinitasSourcesUseLooseTitleKeyOnlyWhenTheExactKeyMisses`、`SameTitleDifferentInfinitasSongsNeedExactLevelAndNotes`。
- 最初の規則（3e6fd7a）は利用者環境で`dotnet test`全565件成功。実データの保留130行の再照合で、`AMBIGUOUS_SONG`の5.1.1.・Beyond The EarthはINF収録tagに確定し、SHOOTING STARは曖昧のままだった。
- 緩いキーとlevel/Notes一致の追加規則（edae0fa）：利用者環境で`dotnet test`全567件成功。保留130行の再照合で107行が解決（最初の規則のみでは44行）。SHOOTING STARはlevel/Notesから`shotstar`（10th style）に確定した。
- 実DBへの反映（2026-12-06、利用者環境）：移行後DBを配置先DBに置き換え、`--reimport-legacy`を実行。`PARTIAL: read=5020, imported=104, duplicate=4893, unresolved=23, invalid=0, conflict=0`。重複がほぼ全件で、INIの移行元GUIDとDBの組が正しいことを確認した。旧履歴の解決104行・未解決23行は、複製での再照合結果と一致した。
- 残る23行：`BLOSSOM`（`BLO§OM`、文字置換。CPI:Net別名で対応予定）、旧履歴に保存されたtag自体の誤り（CODE:0→`code_2`、DENIM・GUILTY・VANESSA・GRADIUSIC CYBER・Make A Differenceの`CHART_NOT_FOUND`）、記録時Notesが現行譜面と合わない行（jelly kiss DPH、.59 SPA、MAX 300 SPN、THE SHINING POLARIS SPH、PARANOIA survivor MAX SPH）。いずれも手動確定の対象とする。

## 残課題

- CPI:Next `official_title_inf`（INFINITAS表記の曲名）の別名登録は、Pred取込（data.js）と同時に行う。
- 譜面単位の収録（LEGGENDARIAだけAC等）はCPI:Nextのplatformsで扱う予定。現時点の絞り込みは曲単位の`in_inf`。
