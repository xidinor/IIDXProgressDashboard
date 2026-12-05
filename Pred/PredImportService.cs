using System.Globalization;
using System.Text.Json;
using IIDXProgressDashboard.Database;
using IIDXProgressDashboard.Matching;
using Microsoft.Data.Sqlite;

namespace IIDXProgressDashboard.Pred;

public sealed record PredUnmatched(long CpiChartId, string Title, string Difficulty, string Reason);

/// <param name="ImportRunId">取込の監査行。内容が前回と同一で取り込まなかった場合はnull。</param>
public sealed record PredImportResult(long? ImportRunId, string? BackupPath, string Status, int Read, int Matched,
    int Unmatched, int AliasesAdded, int AliasesSkipped, IReadOnlyList<PredUnmatched> UnmatchedRows);

/// <summary>
/// CPI:Next data.js をPredとして保存し、譜面（chart_id）へ照合し、曲名を別名として登録する。
/// </summary>
/// <remarks>
/// <para>照合はurlのTextage tag＋SPの譜面種別の完全一致。曲名では照合しない。urlが空の行は、
/// 同じ曲名の他の行からtagが一意に決まる場合だけ使う。照合できない行も元行を保存する（chart_id=NULL）。</para>
/// <para>曲名の別名は、INFINITAS入力（旧履歴・Reflux）用に登録する。正式曲名と同じ照合キー、
/// 複数tagに対応する曲名、他の曲の正式曲名と同じキー、既存の別tagの別名と衝突するものは登録しない。</para>
/// <para>バックアップ後、保存・照合・別名・監査を1つのtransactionで確定する。失敗時はすべて戻す。</para>
/// </remarks>
public sealed class PredImportService(DatabaseInitializer database, string backupDirectory)
{
    public const string SourceType = "PRED";
    public const string SourceName = "CPI_NEXT_DATA_JS";
    public const string AliasNote = "CPI:Next data.js由来";

    public async Task<PredImportResult> ImportFileAsync(string path, CancellationToken token = default)
    {
        path = Path.GetFullPath(path);
        var info = new FileInfo(path);
        if (!info.Exists) throw new FileNotFoundException("data.jsが見つかりません。", path);
        if (info.Length is 0 or > CpiNextDataParser.MaximumBytes) throw new InvalidDataException("data.jsのサイズが不正です。");
        byte[] bytes;
        // 入力は読取専用で開く。原本を変更しない。
        await using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
        using (var buffer = new MemoryStream())
        {
            await stream.CopyToAsync(buffer, token).ConfigureAwait(false);
            bytes = buffer.ToArray();
        }
        return await Task.Run(() => Import(CpiNextDataParser.Parse(bytes), path, token), token).ConfigureAwait(false);
    }

    public PredImportResult Import(CpiNextSnapshot snapshot, string? sourcePath = null, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        using var connection = Open();
        using var transaction = connection.BeginTransaction(deferred: false);
        var previous = Scalar(connection, transaction, """
            SELECT p.sha256 FROM pred_imports p JOIN import_runs r USING(import_run_id)
            WHERE r.status IN ('SUCCESS','PARTIAL') ORDER BY p.import_run_id DESC LIMIT 1;
            """) as string;
        if (previous == snapshot.Sha256)
            return new(null, null, "UNCHANGED", snapshot.Rows.Count, 0, 0, 0, 0, []);
        var backup = DatabaseBackup.Create(database, backupDirectory);
        var now = DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture);
        var run = Convert.ToInt64(Scalar(connection, transaction, """
            INSERT INTO import_runs(source_type,source_name,source_path,source_fingerprint,status,records_read,started_at)
            VALUES ($type,$name,$path,$hash,'RUNNING',$read,$now) RETURNING import_run_id;
            """, ("$type", SourceType), ("$name", SourceName), ("$path", sourcePath), ("$hash", snapshot.Sha256),
            ("$read", snapshot.Rows.Count), ("$now", now)), CultureInfo.InvariantCulture);
        Execute(connection, transaction, "INSERT INTO pred_imports(import_run_id,feature_data_id,sha256,row_count) VALUES ($run,$feature,$hash,$count);",
            ("$run", run), ("$feature", snapshot.FeatureDataId), ("$hash", snapshot.Sha256), ("$count", snapshot.Rows.Count));

        var songs = ReadSongs(connection, transaction);
        var charts = ReadCharts(connection, transaction);
        // urlが空の行のため、同じ曲名の他の行のtagを集める。複数のtagがある曲名は使わない。
        var tagsByTitle = snapshot.Rows.Where(r => r.UrlTag is not null).GroupBy(r => r.Title, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.Select(r => r.UrlTag!).Distinct(StringComparer.Ordinal).ToArray(), StringComparer.Ordinal);
        var unmatched = new List<PredUnmatched>();
        var matchedTags = new List<(CpiNextRow Row, string Tag)>();
        foreach (var row in snapshot.Rows)
        {
            token.ThrowIfCancellationRequested();
            string? tag = row.UrlTag;
            string? reason = null;
            if (tag is null)
            {
                if (tagsByTitle.TryGetValue(row.Title, out var siblings) && siblings.Length == 1) tag = siblings[0];
                else reason = "URL_MISSING";
            }
            long? chartId = null;
            if (reason is null)
            {
                if (!songs.ContainsKey(tag!)) reason = "TAG_NOT_IN_MASTER";
                else if (!charts.TryGetValue((tag!, row.Difficulty), out var chart)) reason = "CHART_NOT_IN_MASTER";
                else if (chart.Level.HasValue && chart.Level != row.OriginalLevel) reason = "LEVEL_MISMATCH";
                else chartId = chart.ChartId;
            }
            if (reason is not null) unmatched.Add(new(row.CpiChartId, row.Title, row.Difficulty, reason));
            else matchedTags.Add((row, tag!));
            Execute(connection, transaction, """
                INSERT INTO pred_entries(import_run_id,cpi_chart_id,chart_id,tag,title,difficulty,original_level,easy_pred,normal_pred,hard_pred,
                    features,in_ac,in_inf,official_title,official_title_inf,url,match_status,match_detail,raw_row)
                VALUES ($run,$id,$chart,$tag,$title,$difficulty,$level,$easy,$normal,$hard,$features,$ac,$inf,$official,$officialInf,$url,$status,$detail,$raw);
                """, ("$run", run), ("$id", row.CpiChartId), ("$chart", chartId), ("$tag", tag), ("$title", row.Title),
                ("$difficulty", row.Difficulty), ("$level", row.OriginalLevel), ("$easy", row.EasyPred), ("$normal", row.NormalPred),
                ("$hard", row.HardPred), ("$features", row.Features), ("$ac", row.InAc ? 1L : 0L), ("$inf", row.InInf ? 1L : 0L),
                ("$official", row.OfficialTitle), ("$officialInf", row.OfficialTitleInf), ("$url", row.Url),
                ("$status", chartId is null ? "UNMATCHED" : "MATCHED"), ("$detail", reason),
                ("$raw", JsonSerializer.Serialize(new { version = 1, line = row.LineNumber, row = row.Raw })));
        }

        var (added, skipped) = RegisterAliases(connection, transaction, matchedTags, songs, now);
        var status = unmatched.Count == 0 ? "SUCCESS" : "PARTIAL";
        Execute(connection, transaction, """
            UPDATE import_runs SET status=$status,records_imported=$matched,records_unresolved=$unmatched,options_json=$options,completed_at=$now
            WHERE import_run_id=$run;
            """, ("$status", status), ("$matched", snapshot.Rows.Count - unmatched.Count), ("$unmatched", unmatched.Count),
            ("$options", JsonSerializer.Serialize(new { version = 1, snapshot.FeatureDataId, snapshot.Sha256, backup,
                aliasesAdded = added, aliasesSkipped = skipped, unmatched })), ("$now", now), ("$run", run));
        token.ThrowIfCancellationRequested();
        transaction.Commit();
        return new(run, backup, status, snapshot.Rows.Count, snapshot.Rows.Count - unmatched.Count, unmatched.Count, added, skipped,
            unmatched.AsReadOnly());
    }

    private static (int Added, int Skipped) RegisterAliases(SqliteConnection connection, SqliteTransaction transaction,
        List<(CpiNextRow Row, string Tag)> matched, Dictionary<string, string> songs, string now)
    {
        // 照合キー → そのキーを正式曲名に持つtag。他の曲の正式曲名と同じキーの別名は曖昧さを増やすため登録しない。
        var officialKeys = songs.GroupBy(p => TitleNormalizer.Normalize(p.Value), StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.Select(p => p.Key).ToHashSet(StringComparer.Ordinal), StringComparer.Ordinal);
        var titles = matched.SelectMany(m => new[] { m.Row.Title, m.Row.OfficialTitle, m.Row.OfficialTitleInf }
                .Where(t => !string.IsNullOrWhiteSpace(t)).Select(t => (Title: t!, m.Tag)))
            .Distinct().GroupBy(p => TitleNormalizer.Normalize(p.Title), StringComparer.Ordinal);
        // 既存の別名は、保存キーと原表記の再正規化の両方で突き合わせる（SongAliasRepositoryと同じ判定）。
        var existingAliases = ChartResolver.InfinitasSourceNames.ToDictionary(source => source, source =>
        {
            var map = new Dictionary<string, string>(StringComparer.Ordinal);
            using var command = Command(connection, transaction, "SELECT tag,alias_title,normalized_alias FROM song_aliases WHERE source_name=$source ORDER BY alias_id;",
                ("$source", source));
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                map.TryAdd(reader.GetString(2), reader.GetString(0));
                map.TryAdd(TitleNormalizer.Normalize(reader.GetString(1)), reader.GetString(0));
            }
            return map;
        }, StringComparer.Ordinal);
        int added = 0, skipped = 0;
        foreach (var group in titles)
        {
            var key = group.Key;
            var tags = group.Select(p => p.Tag).Distinct(StringComparer.Ordinal).ToArray();
            if (key.Length == 0 || tags.Length != 1) { skipped++; continue; }
            var tag = tags[0];
            if (officialKeys.TryGetValue(key, out var owners) && owners.Contains(tag)) continue; // 正式曲名と同じ：不要
            if (owners is not null) { skipped++; continue; }
            var title = group.First().Title;
            foreach (var source in ChartResolver.InfinitasSourceNames)
            {
                if (existingAliases[source].TryGetValue(key, out var existing))
                {
                    if (existing != tag) skipped++;
                    continue;
                }
                Execute(connection, transaction, """
                    INSERT INTO song_aliases(tag,alias_title,normalized_alias,source_name,note,created_at)
                    VALUES ($tag,$title,$key,$source,$note,$now);
                    """, ("$tag", tag), ("$title", title), ("$key", key), ("$source", source), ("$note", AliasNote), ("$now", now));
                added++;
                existingAliases[source][key] = tag;
            }
        }
        return (added, skipped);
    }

    private static Dictionary<string, string> ReadSongs(SqliteConnection connection, SqliteTransaction transaction)
    {
        using var command = Command(connection, transaction, "SELECT tag,title FROM songs;");
        using var reader = command.ExecuteReader();
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        while (reader.Read()) result.Add(reader.GetString(0), reader.GetString(1));
        return result;
    }

    private static Dictionary<(string Tag, string Difficulty), (long ChartId, int? Level)> ReadCharts(SqliteConnection connection, SqliteTransaction transaction)
    {
        using var command = Command(connection, transaction, "SELECT tag,difficulty,chart_id,level FROM charts WHERE play_style='SP';");
        using var reader = command.ExecuteReader();
        var result = new Dictionary<(string, string), (long, int?)>();
        while (reader.Read())
            result.Add((reader.GetString(0), reader.GetString(1)), (reader.GetInt64(2), reader.IsDBNull(3) ? null : reader.GetInt32(3)));
        return result;
    }

    private SqliteConnection Open()
    {
        var connection = database.OpenConnection();
        try
        {
            // 空DBを暗黙に初期化しない。既存DBはスキーマ検証と既知のMigrationだけ行う。
            if (Scalar(connection, null, "SELECT COUNT(*) FROM sqlite_schema WHERE name NOT LIKE 'sqlite_%';") is not long n || n == 0)
                throw new InvalidOperationException("先に出力用DBを初期化してください。");
            new MigrationRunner().Run(connection);
            return connection;
        }
        catch { connection.Dispose(); throw; }
    }

    private static SqliteCommand Command(SqliteConnection connection, SqliteTransaction? transaction, string sql, params (string Name, object? Value)[] parameters)
    {
        var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        foreach (var (name, value) in parameters) command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        return command;
    }

    private static object? Scalar(SqliteConnection connection, SqliteTransaction? transaction, string sql, params (string Name, object? Value)[] parameters)
    {
        using var command = Command(connection, transaction, sql, parameters);
        return command.ExecuteScalar();
    }

    private static void Execute(SqliteConnection connection, SqliteTransaction? transaction, string sql, params (string Name, object? Value)[] parameters)
    {
        using var command = Command(connection, transaction, sql, parameters);
        command.ExecuteNonQuery();
    }
}
