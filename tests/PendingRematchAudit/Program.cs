using System.Text.Encodings.Web;
using System.Text.Json;
using IIDXProgressDashboard.Database;
using IIDXProgressDashboard.Import;
using IIDXProgressDashboard.Matching;
using Microsoft.Data.Sqlite;

// 任意の実データ監査。保留中（PENDING）のINFINITAS履歴行を現在の照合規則で再照合した場合の結果を表示する。
// 指定DBは読取専用で開いて一時複製し、複製に対してだけ照合する。履歴の登録・保留の解決は行わない。
// 使い方: PendingRematchAudit --db <新形式DB>
if (args is not ["--db", var databasePath]) { Console.Error.WriteLine("使い方: PendingRematchAudit --db <新形式DB>"); return 1; }
var source = Path.GetFullPath(databasePath);
if (!File.Exists(source)) { Console.Error.WriteLine("DBが見つかりません。"); return 1; }
var work = Path.Combine(Path.GetTempPath(), "PendingRematchAudit", Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(work);
var copy = Path.Combine(work, "audit-copy.db");
using (var original = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = source, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString()))
using (var target = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = copy, Mode = SqliteOpenMode.ReadWriteCreate, Pooling = false }.ToString()))
{
    original.Open();
    target.Open();
    original.BackupDatabase(target);
}
try
{
    var database = new DatabaseInitializer(copy);
    database.Initialize();
    var manual = new ManualPlayResolution(database, Path.Combine(work, "backups"));
    var resolver = new ChartResolver(database);
    var rows = new List<object>();
    var resolvedCount = 0;
    foreach (var row in manual.ReadPending().Where(r => ChartResolver.InfinitasSourceNames.Contains(r.Source, StringComparer.Ordinal)))
    {
        var review = manual.Review(row);
        if (review.Request is null) { rows.Add(new { row.Id, row.Source, row.Title, row.Difficulty, before = row.Reason, after = "UNREADABLE", review.BlockedReason }); continue; }
        var result = resolver.Resolve(review.Request);
        if (result.IsResolved) resolvedCount++;
        var chosen = result.ChartId is { } id ? result.Candidates.FirstOrDefault(c => c.ChartId == id) : null;
        rows.Add(new
        {
            row.Id, row.Source, row.Title, row.Difficulty, before = row.Reason,
            after = result.IsResolved ? "RESOLVED" : string.Join(",", result.Issues.Select(i => i.Code)),
            tag = chosen?.Tag,
            candidates = result.Candidates.Select(c => new { c.Tag, c.Level, notes = c.TotalNotes, c.SongIsActive, c.ChartIsActive })
        });
    }
    Console.WriteLine(JsonSerializer.Serialize(new
    {
        note = "一時複製に対する再照合の結果です。原本DBは変更していません。",
        pending = rows.Count,
        nowResolved = resolvedCount,
        rows
    }, new JsonSerializerOptions { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));
    return 0;
}
finally
{
    SqliteConnection.ClearAllPools();
    Directory.Delete(work, true);
}
