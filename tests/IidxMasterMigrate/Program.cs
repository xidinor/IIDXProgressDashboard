using System.Net.Http;
using System.Text.Encodings.Web;
using System.Text.Json;
using IIDXProgressDashboard.Database;
using IIDXProgressDashboard.Import;
using IIDXProgressDashboard.Master;
using Microsoft.Data.Sqlite;

// 任意の移行ツール。既存DBを新しいファイルへ複製し、複製側だけをIIDX関連データのマスターへ切り替える。
// 原本は読取専用で開くだけで変更しない。結果を確認してから、利用者が使用するDBを差し替える。
// 手順: 複製 → v3移行 → IDTマスター反映（無効化なし） → 譜面改定5曲の履歴付替え → 欠落の参照確認 → 確認付き無効化
// 使い方: IidxMasterMigrate --db <既存DB> --out <新しいDBのパス（存在しないこと）> (--fetch | --input <フォルダ>)
string? databasePath = null, output = null, input = null;
var fetch = false;
for (var i = 0; i < args.Length; i++)
{
    switch (args[i])
    {
        case "--db" when i + 1 < args.Length: databasePath = args[++i]; break;
        case "--out" when i + 1 < args.Length: output = args[++i]; break;
        case "--input" when i + 1 < args.Length: input = args[++i]; break;
        case "--fetch": fetch = true; break;
        default: return Usage();
    }
}
if (databasePath is null || output is null || fetch == (input is not null)) return Usage();
var source = Path.GetFullPath(databasePath);
var target = Path.GetFullPath(output);
if (!File.Exists(source)) { Console.Error.WriteLine("既存DBが見つかりません。"); return 1; }
if (File.Exists(target) || string.Equals(source, target, StringComparison.OrdinalIgnoreCase))
{
    Console.Error.WriteLine("出力先は存在しない新しいパスを指定してください（原本・既存ファイルは上書きしません）。");
    return 1;
}
Directory.CreateDirectory(Path.GetDirectoryName(target)!);
using (var original = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = source, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString()))
using (var copy = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = target, Mode = SqliteOpenMode.ReadWriteCreate, Pooling = false }.ToString()))
{
    original.Open();
    copy.Open();
    original.BackupDatabase(copy);
}

var database = new DatabaseInitializer(target);
var backups = Path.Combine(Path.GetDirectoryName(target)!, "backups");
var master = new MasterUpdateService(database, backups);
var provider = new IidxDataTableMasterProvider();
using var client = new HttpClient();
// 2回の反映で同じ配信内容を使うため、取得は1回にする。
var snapshot = fetch ? await provider.FetchAsync(client) : await provider.ReadLocalAsync(input!);

// 1. 無効化せずに反映し、付替え先の現行tagを作る。
var first = await master.ApplyAsync(await master.PrepareIidxDataTableAsync(_ => Task.FromResult(snapshot)));

// 2. 譜面改定前tagに照合されていたINFINITAS履歴を現行tagへ付け替える。
var relink = new ChartRevisionRelink(database, backups);
var relinkPlan = relink.Prepare(ChartRevisionRelink.Confirmed20261206);
var relinked = relinkPlan.Items.Count == 0 ? null : relink.Apply(relinkPlan);

// 3. 欠落候補に履歴・alias・難易度表の参照が残っていないことを確認してから、確認付きで無効化する。
var plan = await master.PrepareIidxDataTableAsync(_ => Task.FromResult(snapshot));
var referenced = new List<object>();
using (var connection = database.OpenConnection())
{
    foreach (var tag in plan.MissingSongs)
    {
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT (SELECT COUNT(*) FROM play_history h JOIN charts c USING(chart_id) WHERE c.tag=$tag),
                   (SELECT COUNT(*) FROM song_aliases WHERE tag=$tag),
                   (SELECT COUNT(*) FROM difficulty_table_entries e JOIN charts c USING(chart_id) WHERE c.tag=$tag);
            """;
        command.Parameters.AddWithValue("$tag", tag);
        using var reader = command.ExecuteReader();
        reader.Read();
        if (reader.GetInt64(0) + reader.GetInt64(1) + reader.GetInt64(2) > 0)
            referenced.Add(new { tag, plays = reader.GetInt64(0), aliases = reader.GetInt64(1), tableEntries = reader.GetInt64(2) });
    }
}
MasterUpdateResult? second = null;
if (referenced.Count == 0) second = await master.ApplyAsync(plan, confirmMissing: true);

Console.WriteLine(JsonSerializer.Serialize(new
{
    note = referenced.Count == 0
        ? "新しいDBへの移行が完了しました。原本DBは変更していません。"
        : "参照の残る欠落曲があるため、無効化を行っていません。新しいDBはマスター反映・付替えまでの状態です。",
    source, output = target,
    masterRun = first.ImportRunId,
    relinked = relinked?.Relinked ?? 0,
    relinkRun = relinked?.ImportRunId,
    relinkItems = relinkPlan.Items.Select(i => new { i.PlayId, i.PlayedAt, chart = i.PlayStyle + i.Difficulty, i.FromTag, i.ToTag }),
    referencedMissingSongs = referenced,
    deactivatedSongs = second?.SongsDeactivated ?? 0,
    deactivatedCharts = second?.ChartsDeactivated ?? 0,
    deactivatedTags = second is null ? Array.Empty<string>() : plan.MissingSongs
}, new JsonSerializerOptions { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));
return referenced.Count == 0 ? 0 : 2;

static int Usage()
{
    Console.Error.WriteLine("使い方: IidxMasterMigrate --db <既存DB> --out <新しいDBのパス> (--fetch | --input <フォルダ>)");
    return 1;
}
