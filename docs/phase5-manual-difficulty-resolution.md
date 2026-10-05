# Phase 5追補：難易度表の未解決元行を手動で関連付ける

対象は[Issue #37 第2項](https://github.com/xidinor/IIDXProgressDashboard/issues/37)の手動判断と、第1項の現在世代再照合への画面接続。表の新規取得・消失確認・配布や、個人DBの全件解決は今回の実装範囲に含まない。

## 判断方式と操作

従来の予定はalias・マスター整備後の共通Resolverによる再照合だった。今回、ユーザーの選択により**表・受理世代・元行に限定した明示的な譜面選択**も追加した。同名曲はaliasを追加しても正式タイトルの複数候補が残るため、この判断を全入力へ波及する曲名規則にはしない。元行・元評価・元tagを保持し、判断理由と選択先を別の監査情報として保存する。自動alias登録や元tag差替えは行わない。

1. 「未解決行を確認」で難易度表の行を選び、「難易度表の関連付けを確認」を開く。履歴の確定予定がある場合は先に保存または取消する。
2. 取得原本、元評価、保存時の理由、現在の照合根拠、受理世代と基準runを確認する。過去世代・未受理入力・取得障害は理由を示して操作を止める。
3. 曲名・アーティスト・収録Ver・tagで候補を検索し、曲名の隣に表示した作者・Verを見比べる。「同じ譜面種別をすべて表示」で表記の異なる候補も確認する。候補を自動選択しない。
4. 同一譜面である判断根拠を入力し、「選択した譜面で変更案を確認」を押す。選択元行だけでなく現在の表全体を再照合し、関連付け先・評価・残る理由・追加/更新/変更なし件数を表示する。
5. 「この変更案を保存」で確定する。成功後は未解決画面を閉じ、通常一覧とグラフを再読込する。複数の行は1元行ずつ確認する。

alias・マスターを既存の整備API等で更新済みの場合は「現在世代を再照合」から既存APIの変更案を確認・保存できる。alias登録そのものの画面は追加していない。

SP/DP、B/N/H/A/L、取得できたlevel/Notesの矛盾、元tagの差替え、既に関連付けた元行の別chart_idへの付替えを拒否する。非アクティブ曲・譜面も候補に含め、活動状態は変更しない。Notes不一致やマスターにない譜面はこの操作だけでは解決しない。[Issue #16](https://github.com/xidinor/IIDXProgressDashboard/issues/16)等の訂正・マスター整備で扱う。

同じ原本・入力種別の受理世代内では判断を維持する。原本が変われば判断を次の世代へ持ち越さず、従来の評価を保持して未解決に戻す。A→B→Aでも昔の判断を復活させない。新しい世代で同じ元行識別が再登場した場合は、以前と同じchart_idだけを再確認できる。同世代の受理済み手動判断の訂正・消去は対象外。選択時のマスターsnapshotが変わった場合は未解決として保持し、マスター・原本の確認が必要になる。

## 構成とデータの流れ

```mermaid
flowchart TD
  U[UnresolvedImportDialog: 難易度表の元行] --> D[DifficultyResolutionDialog]
  D --> R[DifficultyManualResolution: 読取専用の元行・受理原本確認]
  R --> P[PrepareManualAsync / PrepareCurrentAsync]
  P --> C[共通ChartResolver: 自動根拠と選択先条件の検証]
  C --> W[表全体の変更案・重複chart検査]
  W -->|キャンセル| X[書込みなし]
  W -->|保存| B[書込予約・バックアップ・RUNNING]
  B --> T[世代・DB改変・元行・譜面を再検証]
  T --> E[表エントリー・所有状態・監査・PENDINGを一括commit]
  T -->|障害| F[rollback・別transactionでFAILED]
  E --> S[DashboardRepositoryを再読込]
```

| 主なファイル | 責務 |
| --- | --- |
| [DifficultyResolutionDialog](../Dashboard/DifficultyResolutionDialog.cs) | 候補検索、理由、変更案と保存、結果表示 |
| [DifficultyManualResolution](../Difficulty/DifficultyManualResolution.cs) | DB内PENDINGと受理原本の同一性・世代確認、読取専用レビュー |
| [DifficultyManualSelection](../Difficulty/DifficultyManualSelection.cs) | 元行キー、選択譜面snapshot、判断理由、選択前の自動照合根拠 |
| [ChartResolver](../Matching/ChartResolver.cs) | 共通の手動選択検証。通常の自動照合の契約は維持 |
| [DifficultyUpdateService](../Difficulty/DifficultyUpdateService.cs) | 変更案の束縛、既存Applyと同一のバックアップ・表別原子性 |
| [DifficultyMatchingAudit](../Difficulty/DifficultyMatchingAudit.cs) / [DifficultyUpdateStorage](../Difficulty/DifficultyUpdateStorage.cs) | 現在世代の判断再利用、監査版・所有状態整合性、PENDING解決 |
| [検証](../tests/IIDXProgressDashboard.Tests/Difficulty/DifficultyManualResolutionTests.cs) | 合成原本→実更新API→PENDING→手動選択→表・監査・再照合 |

## 保存、障害、互換性

判断は`import_runs`の`source_type=DIFFICULTY_TABLE`、`options_json`内の`difficultyState.manualSelections`と`snapshot.manualSelections`へ保存する。表単位の状態内で`SourceKey`をキーとし、原本SHA256・入力種別・受理世代と、個別`RecordKey`に束縛する。選択先のsnapshot・必須の判断理由・選択前の自動照合結果を記録する。未解決の原本・理由は上書きしない。

保存は既存`DifficultyUpdateService.ApplyAsync`を使う。PENDING行が変化・解決された場合や、候補・表・所有状態・基準runが変化した場合は再準備を求める。元行単独の強制INSERTを追加せず、共通照合結果と明示選択を表全体で検査する。同じchart_idへの重複が発生する選択は準備時に拒否する。

表エントリー・受理状態・終了ログ・現在世代PENDINGのRESOLVEDを同じtransactionで確定する。途中障害・キャンセルはrollbackし、可能なら独立のFAILEDを残す。バックアップ失敗ではRUNNINGを開始しない。ログ保存も失敗した場合は残存RUNNINGとバックアップの確認が必要。保持した過去世代のPENDINGや、未受理試行を今回の成功で解決しない。

DDLと`schema_migrations`はv2のままでMigration追加はない。旧v1の表監査を読み込める。手動判断のあるsnapshotと所有状態は監査版2を使い、その後の状態も版2を維持する。**この版を知らない旧アプリでの難易度表更新は拒否される**ため、更新後のDBを旧版へ戻す場合は、接続をすべて閉じて操作前のバックアップから別ファイルへ復旧・検査する。復旧すると操作後の履歴等も戻るため、後から追加したデータを保全してから行う。版番号だけを手編集して旧版へ戻してはいけない。

## 今回の検証と残課題

合成fixtureと一時DBで、同名曲・曲名差、Wikiの元tagとNotes矛盾、SP/DP・譜面種別・level、非アクティブ、閲覧・準備の書込みゼロ、同一世代再適用、別表分離、A→B→A、新世代での同一譜面再確認、付替え拒否、古い画面・変更案の拒否、重複chart、alias整備後の再照合、監査破損、途中SQL障害・キャンセル・バックアップ失敗を確認する。個人データやネットワークは使用しない。

今回の追加テストは25件。新世代での再確認追加前の対象テスト24件が成功し、追加後の全件回帰で532件すべて成功（失敗・スキップ0）を確認した。難易度表の既存監査APIのテストが一度失敗したため、再照合で所有更新層を呼ばず、受理済み監査から判断を読む形へ修正した。初回のビルド・Wiki fixtureの元曲名表記に関する失敗も修正し、最終全件回帰に含めた。既存のNuGet互換性・旧ソースの警告は残る。

```powershell
dotnet build IIDXProgressDashboard.sln --no-restore
dotnet test tests/IIDXProgressDashboard.Tests/IIDXProgressDashboard.Tests.csproj --no-restore --filter FullyQualifiedName~DifficultyManualResolutionTests --logger 'console;verbosity=minimal'
dotnet test tests/IIDXProgressDashboard.Tests/IIDXProgressDashboard.Tests.csproj --no-restore --verbosity minimal
```

実画面のクリック・個人DBの手動解決・実表での判断根拠確認・配布環境の起動は未実施。`data/`原本は操作していない。#37の更新/消失確認の通常UI、マスター/alias整備UI、Notes改訂と登録済み対応の訂正、取得障害・復旧UI、WebView2配布は引き続き残る。Phase 5全体やv1の完了とはしない。

## 2026-10-06追補：曲の同一性・譜面改訂・収録環境の境界

ユーザーからVJ ARMY、MAX 300、SHOOTING STAR / Shooting Starの例が提示された。[追加テスト](../tests/IIDXProgressDashboard.Tests/Difficulty/DifficultyIdentityEdgeCaseTests.cs)はその関係を合成fixtureで検証する。曲名と提示された版の関係を題材にしているが、tag・Notes・level・アーティストは検証用の値であり、実マスターや実入力の検証ではない。特に同名別曲は両方を同じlevel/Notesにし、これらの値で曖昧候補を間引かない境界を確かめる。

| 例 | 今回確認した動作 | 残る設計 |
| --- | --- | --- |
| VJ ARMY：同曲の新旧譜面 | 同じtagの新旧Notesが異なれば共通Resolverが保留し、手動選択でも矛盾を解除しない。上流が別tagを与える場合は別chart_idとして併存できる（下の訂正・追加確認を参照） | 同じtag・SP/DP・譜面種別の旧版と新版を同時に保存する譜面版識別。同じtagでNotes数が同じ配置変更も識別できない。別tag同士が同曲の改訂版である関係や環境適用は保持しない |
| MAX 300：N改訂・A追加と環境差 | Nの不一致を同曲のH/Aへ波及させず、NをAへ代替しない。SP☆12表へSPAだけを登録し、DPAや架空のINFINITASプレイを生成しない | 曲の初出版と譜面追加版を分け、譜面単位でAC/INFINITASの収録可否・適用版を持つ。現行モデルは「INFINITASにAがない」を検査できない |
| SHOOTING STAR / Shooting Star：別曲 | 大小文字の正規化で同じ候補キーになっても別tagを維持する。JSONのversion、level、Notesで自動確定せずPENDINGにし、明示選択した片方だけを関連付ける。aliasも二曲を統合しない。後続追補で候補へアーティスト・収録Verの表示・検索を追加 | 表示情報を根拠に人が選択する。アーティスト・Verによる自動照合の追加は今回の対象外 |

`ChartResolutionRequest.SourceName`はaliasの出典であり、ゲーム環境ではない。`songs.version_name`は曲の情報であり、譜面版や譜面追加版ではない。現在の`UNIQUE(tag, play_style, difficulty)`には版・環境が含まれないため、title/tag/level/Notesが一致しても旧版/新版・環境対応の確認済みとはしない。

難易度表のエントリーとしてAC用Aを正しく関連付けることと、INFINITASでその譜面を進捗の母数へ含めることも別問題である。現行表示には環境別の収録可否による除外がないため、未収録Aを未プレイとして表示・集計してしまう余地がある。後続設計では「未収録」と「収録済みだが履歴なし」を区別する必要がある。

今後は、曲識別と独立した譜面版・環境別の適用/収録状態、履歴と難易度表が参照する版、版間の進捗比較を設計する必要がある。安易に別曲tagを増やしたり、履歴を現行譜面へ付け替えたり、Notes不一致を無視したりして解決しない。[Issue #16](https://github.com/xidinor/IIDXProgressDashboard/issues/16)の譜面改訂判断と[Issue #39](https://github.com/xidinor/IIDXProgressDashboard/issues/39)の環境別運用に関わる後続設計であり、今回DBスキーマを拡張していない。

今回の追加検証は対象9件すべて成功（失敗・スキップ0）、ソリューションのビルド成功。前節の全532件はこの追補前の結果であり、追加後の全件回帰は未再実行。製品コード・個人DBはこの追補では変更していない。

```powershell
dotnet test tests/IIDXProgressDashboard.Tests/IIDXProgressDashboard.Tests.csproj --no-restore --filter FullyQualifiedName~DifficultyIdentityEdgeCaseTests --logger 'console;verbosity=minimal'
dotnet build IIDXProgressDashboard.sln --no-restore --verbosity quiet
```

### 同日訂正・追加確認：上流が新旧へ別tagを与える場合

先の制約説明は同じtagのまま譜面が改訂される場合に限る。VJ ARMYにも全面的に適用するように説明した点を訂正する。2026-10-06に配信元を読取取得したところ、[Textage titletbl.js](https://textage.cc/score/titletbl.js)には`vjarmy`と`vjarmy26`の二行があり、タイトル・アーティスト・versionIndex（6）は同じだった。[actbl.js](https://textage.cc/score/actbl.js)にも両tagの譜面がある。[IIDX-Data-Tableのtag対応](https://chinimuruhi.github.io/IIDX-Data-Table/textage/textage-tag.json)は外部ID 637を`vjarmy`、644を`vjarmy26`に対応させ、[title.json](https://chinimuruhi.github.io/IIDX-Data-Table/textage/title.json)ではどちらも`VJ ARMY`となっている。この確認は掲載内容の確認であり、全マスターの取得・反映やINFINITAS適用版の独立検証ではない。末尾26から改訂版を自動抽出する規則は持たない。

`TextageMasterParser`は両tagを除外せず、`MasterUpdateService`は別songs行・別chart_idとして保持する。Notes数が同じでもtagが違えば併存でき、元行tagが既知なら主経路で識別できる。ただし、外部対応を登録済みの場合、タイトル由来の補助照合が両tagを返して`EXTERNAL_ID_AMBIGUOUS`となる。主経路のtagと元行に直接含まれる外部IDが一致する場合は解決するが、外部IDだけでは曖昧な主経路を確定せず`EXTERNAL_ID_REVIEW_REQUIRED`になる。手動選択では元tagを保ち、条件一致を確認して選択できる。GitHubにだけ存在しTextageマスターにない独自tagは、外部対応の取込時に元行を保全して保留し、別曲への振替や新規songsの自動作成は行わない。

別tag保存は新旧データの分離を可能にするが、「同じ曲の改訂版」「ACでは新版、INFINITASでは旧版」という関係はDBにない。曲情報のversion_nameも両方6th styleなので改訂時期の識別に使えない。新旧の履歴・進捗は別chart_idで集計し、自動統合・参照付替えを行わない。

上流の別tag構造を模した合成テスト2件を追加し、Parser→マスター反映→共通Resolver→外部補助照合→手動選択を確認した。追加時の配列長誤りを修正し、対象11件すべて成功（失敗・スキップ0）。Notes・level・作者等は合成値であり、個人DBと実曲履歴は使用しない。全件回帰は再実行していない。

### 同日追補：候補のアーティスト・収録Ver表示

ユーザーの依頼で、難易度表・履歴の両候補画面へ曲名の隣に「アーティスト」「収録Ver」を追加した。曲名・tagに加え、作者とVerでも部分一致検索できる。表示値は選択先の`songs.artist`と`songs.version_name`を使い、未取得・空白は「—」とする。「収録Ver」の列説明は「楽曲の初出Ver」とし、VJ ARMYのように新旧両tagで同じ初出Verとなる場合も元情報のまま表示する。

```mermaid
flowchart LR
  S[songs.artist / version_name] --> R[同じ読取transaction内でReview.SongInfoへ取得]
  R --> P[ChartCandidatePresentation: 表示・検索・欠損表示]
  P --> D[難易度表 / 履歴の候補画面]
```

両Reviewの`SongInfo`はchart_idごとの読取専用辞書であり、既存`ChartCandidate`とは分けた表示補助情報である。[共通表示](../Dashboard/ChartCandidatePresentation.cs)を使って列・検索・欠損表示を揃えた。選択snapshotの等値判定・通常Resolver・既存監査JSONを拡張しないため、過去の手動判断を表示項目追加によって無効化しない。DBスキーマ・個人DB・自動照合規則・履歴の関連付けは変更していない。

検証では同名別曲の合成fixtureから各候補の作者・Verが表示へ渡ることと、各項目による検索が対応する候補だけを返すことを確認した。旧履歴・Refluxの接合検証でNULL/空白表示、閲覧中のDB無変更、Notes矛盾拒否、保存・再取込も確認した。実画面のクリック、個人DB、実曲データでの表示確認は未実施。

この表示追補での実行結果：関連39件すべて成功後、最終ビルド成功（既存NuGet互換性警告6件、エラー0）、全件543件すべて成功（失敗・スキップ0）。前節の「未再実行」は表示追補前の記録であり、今回はVJ ARMYの別tagケースも含めて全件回帰を実行した。

```powershell
dotnet test tests/IIDXProgressDashboard.Tests/IIDXProgressDashboard.Tests.csproj --no-restore --filter 'FullyQualifiedName~DifficultyIdentityEdgeCaseTests|FullyQualifiedName~DifficultyManualResolutionTests|FullyQualifiedName~ManualPlayResolutionTests' --logger 'console;verbosity=minimal'
dotnet build IIDXProgressDashboard.sln --no-restore --verbosity quiet
dotnet test tests/IIDXProgressDashboard.Tests/IIDXProgressDashboard.Tests.csproj --no-build --no-restore --logger 'console;verbosity=minimal'
```
