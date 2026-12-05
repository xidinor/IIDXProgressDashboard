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

    var titles = new Dictionary<string, string>(StringComparer.Ordinal);
    using (var connection = database.OpenConnection())
    using (var command = connection.CreateCommand())
    {
        command.CommandText = "SELECT tag,title FROM songs;";
        using var reader = command.ExecuteReader();
        while (reader.Read()) titles[reader.GetString(0)] = reader.GetString(1);
    }
    Console.WriteLine(JsonSerializer.Serialize(new
    {
        note = "一時複製に対する変更案です。原本DBは変更していません。",
        files = snapshot!.Files,
        songs = plan.Songs.Count,
        charts = plan.Charts.Count,
        newSongs = plan.Songs.Count(s => !titles.ContainsKey(s.Tag)),
        missingSongs = plan.MissingSongs.Select(tag => new { tag, title = titles.GetValueOrDefault(tag) }),
        missingCharts = plan.MissingCharts.Count,
        uncoveredSongs = plan.UncoveredSongs.Select(tag => new { tag, title = titles.GetValueOrDefault(tag) }),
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
