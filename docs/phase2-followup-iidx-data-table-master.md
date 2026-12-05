# マスター入力元のIIDX関連データへの切替（Phase 2追補）

対象：2026-12-05の再編方針（非公式難易度表からCPI:Nextへの移行の前段）。ブランチ`claude/idt-master-source`。今回はAPI・Migration・合成テスト・監査ツールまでで、画面への接続とPred区分は後続。

## 目的と背景

これまでの楽曲・譜面マスターは、Textageの配信JSを独自に解析して作っていた。そのため曲単位のAC/INFINITAS収録が分からず、INFINITASに旧譜面が残る曲の扱いが不明確だった。[IIDX関連データ](https://chinimuruhi.github.io/IIDX-Data-Table/)（以下IDT）は、同じTextage由来のデータを曲ID付きで配信している。収録フラグ`in_ac`/`in_inf`を持ち、INFINITAS旧譜面は別tag（例：DEEP ROAR `deeproar`=INF、`dproar30`=AC）として分けている。CPI:Nextも譜面URLにこのtagを使っているため、曲名を使わない突合の基盤になる。

## 構成

```mermaid
flowchart LR
  F[title / textage-tag / song-info / chart-info / version.json] --> P[IidxDataTableMasterProvider]
  P --> S[IidxDataTableMasterSnapshot]
  S --> U[MasterUpdateService.PrepareIidxDataTableAsync]
  T[Textage直接解析（従来）] --> U2[MasterUpdateService.PrepareAsync]
  U --> A[ApplyAsync（共通）]
  U2 --> A
  A --> D[(songs + in_ac/in_inf, charts)]
```

- [IidxDataTableMasterProvider](../Master/IidxDataTableMasterProvider.cs)：5ファイルを取得（2巡取得でバイト一致を確認）またはローカルから読み、全件検証して候補を作る。
- [MasterUpdateService](../Master/MasterUpdateService.cs)：入力元ごとの検証のあと、所有範囲・差分・反映を共通処理`PrepareCore`/`ApplyAsync`で行う。
- [003_song_availability.sql](../Database/Migrations/003_song_availability.sql)：`songs.in_ac`/`in_inf`を追加（スキーマv3）。
- [MasterExclusions](../Master/MasterExclusions.cs)：承認済みの除外18tagを両入力元で共有。
- [IidxMasterAudit](../tests/IidxMasterAudit/Program.cs)：実DBの一時複製に対して変更案を作り、差分を表示する任意ツール。

## 設計判断

| 項目 | 判断 | 理由 |
| --- | --- | --- |
| 入力ファイル | `all.json`を使わず、ID共通の個別ファイルを結合 | 2026-12-04配信の`all.json`は2,715件中2,713件がtitle・tag等を欠いていた。個別ファイルはID集合が一致する |
| 曲キー | 引き続き`songs.tag`（Textage tag）。IDT IDは主キーにしない | 既存の`chart_id`・履歴・aliasをそのまま維持するため |
| 収録フラグ | 曲単位の`in_ac`/`in_inf`。NULL=未取得、0=未収録 | IDTの値は曲単位。譜面単位の収録（LEGGENDARIAだけAC等）はCPI:Nextで扱う |
| 収録を持たない入力元 | Textage直接解析の反映では既存フラグを消さない（`COALESCE`） | 入力元を戻しても、取得済みの情報を失わない |
| level | AC/INFのどちらにも無い曲は候補をNULL＋`LEVEL_SCALE_UNVERIFIED`診断とし、反映時は既存の値を残す（`PreserveExistingLevel`）。新規の譜面はNULL | IDTはTextageの12段階flagを持たず、CS専用曲の旧段階値を12段階として保存しないため。Textage直接解析時にflagで確認した既存値（INFINITAS削除曲の旧履歴照合に使う）は消さない |
| notes欠落 | 総ノーツ数NULL＋`NOTES_MISSING`診断 | 新曲などで未記載の場合がある。0や推測値で埋めない |
| 所有範囲 | Textage版とIDT版の最新成功runをまたいで引き継ぐ | 同じtag・譜面キーの意味を共有する。旧入力元が所有した曲がIDTに無ければ「欠落候補」として確認を求める |
| 監査 | 変更案に`TitleChanges`（曲名の変化）と`UncoveredSongs`（入力に無く、所有範囲外のため変更しない有効曲）を追加 | 入力元切替の影響を、反映前に確認するため。どちらも反映では変更しない |
| version | IDTの-1を`CS`、0以上を`version.json`の名前。`sort_index`はIDTの値 | 従来のTextage版番号とは並び順が異なる場合がある |

欠落の無効化は従来どおり`confirmMissing`の明示が必要で、取得失敗・不完全入力から推測しない。

## 移行時の注意

- 既存の新形式DB（v2）は、初回接続時にバックアップを作ってからv3へ移行する。既存行の`in_ac`/`in_inf`はNULLのまま。
- IDTの曲名はTextageの「主題＋副題」を空白なしで連結しているため、従来の解析結果と表記が変わる曲がある。照合キー（正規化曲名）も変わるので、反映前に`TitleChanges`を確認する。過去の旧名で取り込む履歴にはaliasが必要になる場合がある。
- IDTはTextageの`†LEGGENDARIA`単独の曲エントリーを取り込んでいない。従来DBにこの種のtagがあれば`MissingSongs`か`UncoveredSongs`に出る。確認前に無効化はしない。

監査ツールの例（原本DBは読取専用で複製し、一時複製だけを変更する）：

```powershell
dotnet run --project tests/IidxMasterAudit -- --db <iidx-progress.db> --fetch
dotnet run --project tests/IidxMasterAudit -- --db <iidx-progress.db> --input <title.json等を保存したフォルダ>
```

## 実DB監査の結果（2026-12-06、利用者環境）

`IidxMasterAudit --fetch`をBeta用マスターDBの複製に対して実行した。IDT 2,714曲（除外1）・17,267譜面、新規72曲。

- 曲名の変化は、主に「主題 副題」の間の空白の有無だけだった。利用者が確認し、実用上支障なしと判断した。
- 欠落候補は104曲（99譜面）。内訳は†LEGGENDARIA単独エントリー、CS 5th style等の別tag（末尾`5`など）のほか、`almagest`・`pinkrose`・`route80s`・`doitdoit`・`vanessa0`・`photon`など、同名の別tagがある曲。IDTの生成処理（textage_fetcher.py）は、正規化曲名が衝突したとき優先度の低いtagを登録しないことがあるため、これらは配信に含まれない。**確認付き無効化（`confirmMissing`）は、各tagの履歴・alias・難易度表の参照数を監査で確認してから判断する。**参照数は監査ツールの`missingSongsWithReferences`に出す。
- 2回目の監査（level保持・参照数追加後）：`levelsPreservedFromDatabase`=2,503。欠落候補のうち履歴を持つのは5曲（`concertd` 2件、`doitdoit` 4件、`lights` 1件、`loveterc` 14件、`route80s` 1件）で、alias・難易度表の参照はない。利用者がRemyWikiで確認した結果、これらは過去の譜面変更（DPのみ／SPのみの難易度変更、譜面差し替え、その組合せ）による旧譜面のtagだった。IDTにはそれぞれ同名の現行tag（`concert`、`doit_emp`、`lightscs`、`loveter`、`r80s_emp`。いずれもAC/INF収録）がある。
- ChartResolverは非アクティブ譜面も過去履歴の候補に含めるため、旧tagを無効化しても既存履歴と照合結果は変わらない。旧譜面の正当な履歴か誤照合かは、監査ツールの`missingSongPlayChecks`（記録時level/Notesと旧tag・現行tagの比較）で判定する。
- 3回目の監査：5曲・22件はすべて`INDISTINGUISHABLE`（記録時level/Notesが旧tag・現行tagの両方と一致）。利用者がRemyWikiで改定時期を確認した結果、改定はIIDX11 RED〜19 Lincle（2004〜2011年頃）で、22件のプレイ日時（2025-09〜2026-07、INFINITAS）より前だった。INFINITASでは改定後の譜面しか遊べないため、**22件は現行tagの履歴**と判断した（2026-12-06、利用者承認）。旧Textage DBで同名複数tagの手動選択時に旧tagが選ばれた経緯と考えられる。
- 欠落候補104曲の扱い（2026-12-06、利用者判断）：末尾`5`のtagは過去CSの5KEY譜面（5keyオプションで遊べた譜面）で不要。残りは†LEGGENDARIA単独エントリーと、現行バージョンで遊べない曲（初期の当時AC 5KEY相当、版権で収録不可など）。すべて無効化してよい。
- `LEVEL_SCALE_UNVERIFIED`は2,503譜面。上記の`PreserveExistingLevel`により、既存の検証済みlevelは反映後も残る（`levelsPreservedFromDatabase`）。

## 譜面改定前tagの履歴付替え

[ChartRevisionRelink](../Import/ChartRevisionRelink.cs)は、登録済み履歴の限定的な訂正である。汎用の訂正機能ではなく、利用者が改定時期を確認した5曲の規則（`Confirmed20261206`）だけを持つ。

| 旧tag | 現行tag | 改定 |
| --- | --- | --- |
| `concertd` | `concert` | IIDX14 GOLD：SPA 11→12、DPH 11→10 |
| `doitdoit` | `doit_emp` | IIDX16 EMPRESS：SPN 7→8、DPA 11→12 |
| `lights` | `lightscs` | IIDX12 HAPPY SKY：DPH 8→9／IIDX13 DistorteD：DPN 6→7 |
| `loveterc` | `loveter` | IIDX11 RED：DPH 8→8+／IIDX12 HAPPY SKY：SPH 8→9、DPN 5→6、DPH 8+→10、DPA →12 |
| `route80s` | `r80s_emp` | IIDX16 EMPRESS：SPN 5→6、SPH 7→8、SPA →9、DPH 7+→10、DPA →11／IIDX17 SIRIUS：DPN 6→7／IIDX19 Lincle：DPH 10→11、DPA 11→12 |

- 対象：旧tagの譜面に付いた、`LEGACY_INFINITAS_LOG`・`REFLUX_SESSION_TSV`由来で2015-01-01（UTC）以降のプレイ。それ以外の行は旧tagに残す。
- 記録時のlevel/Notesが付替え先の譜面と矛盾する行、付替え先の譜面・tagが無い場合は、全体を拒否する。
- 書込予約ロック中にバックアップを取り、確認・`chart_id`更新・監査記録（`import_runs`の`HISTORY_CORRECTION`／`CHART_REVISION_RELINK_V1`。変更前後のchart_idを含む）を1つのtransactionで確定する。付替え案の作成後に履歴が変わっていたら反映しない。
- 元行キー・raw_data・スコア等は変更しない。

移行は[IidxMasterMigrate](../tests/IidxMasterMigrate/Program.cs)で、既存DBの**新しい複製**に対して行う。原本は読取専用で開くだけである。

```powershell
dotnet run --project tests/IidxMasterMigrate -- --db <既存DB> --out <新しいDBのパス> --fetch
```

手順は、複製 → v3移行 → IDTマスター反映（無効化なし） → 5曲の付替え → 欠落候補の参照確認 → 参照が無ければ確認付き無効化。参照が残る場合は無効化せず、終了コード2で止まる。

## 移行の実施結果（2026-12-06、利用者環境）

`IidxMasterMigrate --fetch`で、Beta用DBの新しい複製へ移行した（原本は変更なし）。マスター反映run 27、付替えrun 28で22件を現行tagへ付け替え、`referencedMissingSongs`は空、104曲・99譜面を確認付きで無効化した。無効化したtagは監査時の欠落候補と同一。内訳は、†LEGGENDARIA単独時代のエントリー、譜面改定で古い情報になった旧tag（付替え済みの5曲を含む）、過去CSの5KEY譜面、現行バージョンで遊べない曲（利用者確認）。

## 検証

- 合成fixture：[IidxDataTableMasterTests](../tests/IIDXProgressDashboard.Tests/Master/IidxDataTableMasterTests.cs)（解析、収録フラグ、旧段階level、除外tag、不正入力の全体拒否、Textageからの切替でのchart_id・履歴保持、所有範囲の引き継ぎと確認付き無効化、フラグ保持、元バイト列の変更耐性、2巡取得、ローカル原本の非変更）。[DatabaseTests](../tests/IIDXProgressDashboard.Tests/DatabaseTests.cs)はv3の版数と、移行後の既存曲のフラグがNULLであることに更新した。
- 実データ：2026-12-04配信のIDT（2,715曲）とCPI:Next data.js（4,172譜面）を別途スクリプトで突合した。url付き4,088行のtagはすべてIDTに存在し、levelも一致した。url空欄の84行も、同名の他譜面から一意にtagが決まった。
- 初回コミット（9b09c85・cf32aed）：利用者のWindows環境で`dotnet test`全558件成功、監査ツールの実行も確認済み。
- level保持（`PreserveExistingLevel`）と監査の参照数追加（6f215d5）：利用者環境で監査ツールの実行を確認済み。
- 履歴付替え（`ChartRevisionRelink`、[テスト](../tests/IIDXProgressDashboard.Tests/Import/ChartRevisionRelinkTests.cs)）と移行ツール（5ed24bc）：利用者環境で`dotnet build`成功、`dotnet test`全564件成功、実DB複製への移行を確認。

## 残課題

- マスター更新を画面から実行する導線（従来のTextage版にも未接続）。
- IDTの二重tag（PALETTE `palette`/`pallete`、Τέλος、TEKNO KEISER、二人ノ廃城幽踊宴、uen）の同一曲扱い。既存履歴がどちらに付いているかを監査結果で確認してから決める。
- Reflux照合でINFINITAS収録曲を優先する処理（`in_inf`の利用）と、CPI:Next data.jsの取込・Pred区分は後続。
