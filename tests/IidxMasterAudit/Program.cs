using System.Net.Http;
using System.Text.Encodings.Web;
using System.Text.Json;
using IIDXProgressDashboard.Database;
using IIDXProgressDashboard.Master;
using Microsoft.Data.Sqlite;

// 任意の実データ監査。IIDX関連データへ切り替えた場合の差分を、DBの一時複製に対して変更案まで作って表示する。
// 指定DBは読取専用で開いてSQLiteのバックアップAPIで複製し、原本へは書き込まない。反映（Apply）は行わない。
// 使い方: IidxMasterAudit --db <新形式DB> (--fetch | --input <title.json等のあるフォルダ>)
string? databasePath = null, input = null;
var fetch = false;
for (var i = 0; i < args.Length; i++)
{
    switch (args[i])
    {
        case "--db" when i + 1 < args.Length: databasePath = args[++i]; break;
        case "--input" when i + 1 < args.Length: input = args[++i]; break;
        case "--fetch": fetch = true; break;
        default: return Usage();
    }
}
if (databasePath is null || fetch == (input is not null)) return Usage();
var source = Path.GetFullPath(databasePath);
if (!File.Exists(source)) { Console.Error.WriteLine("DBが見つかりません。"); return 1; }

var work = Path.Combine(Path.GetTempPath(), "IidxMasterAudit", Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(work);
var copy = Path.Combine(work, "audit-copy.db");
if (string.Equals(Path.GetFullPath(copy), source, StringComparison.OrdinalIgnoreCase)) { Console.Error.WriteLine("複製先が原本と同じです。"); return 1; }
using (var original = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = source, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString()))
using (var target = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = copy, Mode = SqliteOpenMode.ReadWriteCreate, Pooling = false }.ToString()))
{
    original.Open();
    target.Open();
    original.BackupDatabase(target);
}

try
{
    // 一時複製だけをMigration・変更案作成の対象にする（v3への移行も複製側で起きる）。
    var database = new DatabaseInitializer(copy);
    var service = new MasterUpdateService(database, Path.Combine(work, "backups"));
    var provider = new IidxDataTableMasterProvider();
    using var client = new HttpClient();
    IidxDataTableMasterSnapshot? snapshot = null;
    var plan = await service.PrepareIidxDataTableAsync(async token =>
        snapshot = fetch ? await provider.FetchAsync(client, token) : await provider.ReadLocalAsync(input!, token));

    // 欠落候補を確認付きで無効化した場合の影響を見るため、tagごとの履歴・alias・難易度表参照数を集計する。
    var titles = new Dictionary<string, string>(StringComparer.Ordinal);
    var references = new Dictionary<string, (long Plays, long Aliases, long TableEntries)>(StringComparer.Ordinal);
    using (var connection = database.OpenConnection())
    using (var command = connection.CreateCommand())
    {
        command.CommandText = """
            SELECT s.tag,s.title,
                (SELECT COUNT(*) FROM play_history h JOIN charts c USING(chart_id) WHERE c.tag=s.tag),
                (SELECT COUNT(*) FROM song_aliases a WHERE a.tag=s.tag),
                (SELECT COUNT(*) FROM difficulty_table_entries e JOIN charts c USING(chart_id) WHERE c.tag=s.tag)
            FROM songs s;
            """;
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            titles[reader.GetString(0)] = reader.GetString(1);
            references[reader.GetString(0)] = (reader.GetInt64(2), reader.GetInt64(3), reader.GetInt64(4));
        }
    }
    object Describe(string tag)
    {
        var r = references.GetValueOrDefault(tag);
        return new { tag, title = titles.GetValueOrDefault(tag), plays = r.Plays, aliases = r.Aliases, tableEntries = r.TableEntries };
    }
    Console.WriteLine(JsonSerializer.Serialize(new
    {
        note = "一時複製に対する変更案です。原本DBは変更していません。",
        files = snapshot!.Files,
        songs = plan.Songs.Count,
        charts = plan.Charts.Count,
        newSongs = plan.Songs.Count(s => !titles.ContainsKey(s.Tag)),
        missingSongsWithReferences = plan.MissingSongs.Where(tag => references.TryGetValue(tag, out var r) && r.Plays + r.Aliases + r.TableEntries > 0).Select(Describe),
        missingSongs = plan.MissingSongs.Select(Describe),
        missingCharts = plan.MissingCharts.Count,
        uncoveredSongs = plan.UncoveredSongs.Select(Describe),
        levelsPreservedFromDatabase = plan.Charts.Count(c => c.PreserveExistingLevel),
        titleChanges = plan.TitleChanges,
        diagnostics = snapshot.Diagnostics.GroupBy(d => d.Code).Select(g => new { code = g.Key, count = g.Count(), tags = g.Select(d => d.Tag).Take(20) })
    }, new JsonSerializerOptions { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));
    return 0;
}
finally
{
    SqliteConnection.ClearAllPools();
    Directory.Delete(work, true);
}

static int Usage()
{
    Console.Error.WriteLine("使い方: IidxMasterAudit --db <新形式DB> (--fetch | --input <フォルダ>)");
    return 1;
}
