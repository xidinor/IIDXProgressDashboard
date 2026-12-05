using System.Globalization;
using System.Text.Json;
using IIDXProgressDashboard.Database;
using Microsoft.Data.Sqlite;

namespace IIDXProgressDashboard.Import;

/// <summary>譜面改定前のtagに付いた、改定後の期間のINFINITAS履歴を現行tagへ付け替える規則。</summary>
/// <param name="PlayedFrom">この日時（UTC）以降のプレイだけを対象にする。</param>
public sealed record ChartRevisionRule(string FromTag, string ToTag, DateTimeOffset PlayedFrom, string Reason);

public sealed record ChartRevisionRelinkItem(long PlayId, string SourceSystem, string SourceRecordKey, string PlayedAt,
    string PlayStyle, string Difficulty, string FromTag, long FromChartId, string ToTag, long ToChartId,
    int? LevelAtPlay, int? NotesAtPlay, int? ToLevel, int? ToNotes);

/// <summary>反映前に確認する付替え案。生成後にDBが変わった場合は反映を拒否する。</summary>
public sealed class ChartRevisionRelinkPlan
{
    public IReadOnlyList<ChartRevisionRelinkItem> Items { get; }
    public IReadOnlyList<ChartRevisionRule> Rules { get; }
    internal string DatabasePath { get; }
    internal string Revision { get; }

    internal ChartRevisionRelinkPlan(string databasePath, string revision, ChartRevisionRule[] rules, ChartRevisionRelinkItem[] items)
    {
        DatabasePath = databasePath;
        Revision = revision;
        Rules = Array.AsReadOnly(rules);
        Items = Array.AsReadOnly(items);
    }
}

public sealed record ChartRevisionRelinkResult(long ImportRunId, string BackupPath, int Relinked);

/// <summary>
/// 登録済み履歴の限定的な訂正。譜面改定で旧tagと現行tagに分かれた曲について、
/// 改定後（INFINITAS稼働後）のプレイが旧tagへ照合されていたものだけを現行tagへ移す。
/// </summary>
/// <remarks>
/// <para>汎用の履歴訂正ではない。規則は利用者が改定時期を確認した曲だけを明示し、未知の曲へ一般化しない。</para>
/// <para>記録時level/Notesが移動先の譜面と矛盾する行が1件でもあれば、全体を拒否する（推測で付け替えない）。</para>
/// <para>元行キー・raw_data・スコア等は変えず、chart_idだけを更新する。変更前後はimport_runsの監査に残す。</para>
/// </remarks>
public sealed class ChartRevisionRelink(DatabaseInitializer database, string backupDirectory)
{
    public const string SourceType = "HISTORY_CORRECTION";
    public const string SourceName = "CHART_REVISION_RELINK_V1";

    // INFINITASの稼働開始（2015年）より前の改定。以後のINFINITAS履歴は改定後の譜面しか遊べない。
    private static readonly DateTimeOffset InfinitasEra = new(2015, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly string[] InfinitasSources = [LegacyInfinitasLogImporter.SourceSystem, RefluxSessionTsvImporter.SourceSystem];

    /// <summary>2026-12-06に利用者がRemyWikiで改定時期を確認した5曲。</summary>
    public static IReadOnlyList<ChartRevisionRule> Confirmed20261206 { get; } = Array.AsReadOnly(new ChartRevisionRule[]
    {
        new("concertd", "concert", InfinitasEra, "IIDX14 GOLDでSPA 11→12、DPH 11→10"),
        new("doitdoit", "doit_emp", InfinitasEra, "IIDX16 EMPRESSでSPN 7→8、DPA 11→12"),
        new("lights", "lightscs", InfinitasEra, "IIDX12 HAPPY SKYでDPH 8→9、IIDX13 DistorteDでDPN 6→7"),
        new("loveterc", "loveter", InfinitasEra, "IIDX11 RED・IIDX12 HAPPY SKYでSPH・DPN・DPH・DPAを改定"),
        new("route80s", "r80s_emp", InfinitasEra, "IIDX16 EMPRESS・17 SIRIUS・19 LincleでSPN・SPH・SPA・DPN・DPH・DPAを改定")
    });

    public ChartRevisionRelinkPlan Prepare(IReadOnlyList<ChartRevisionRule> rules)
    {
        ArgumentNullException.ThrowIfNull(rules);
        if (rules.Count == 0 || rules.Any(r => string.IsNullOrWhiteSpace(r.FromTag) || string.IsNullOrWhiteSpace(r.ToTag) || r.FromTag == r.ToTag))
            throw new ArgumentException("付替え規則が不正です。", nameof(rules));
        if (rules.Select(r => r.FromTag).Distinct(StringComparer.Ordinal).Count() != rules.Count)
            throw new ArgumentException("同じ移動元tagに複数の規則があります。", nameof(rules));
        using var connection = Open();
        using var transaction = connection.BeginTransaction(deferred: true);
        var items = Collect(connection, transaction, rules);
        return new(database.DatabasePath, Revision(connection, transaction, items), rules.ToArray(), items);
    }

    public ChartRevisionRelinkResult Apply(ChartRevisionRelinkPlan plan)
    {
        ArgumentNullException.ThrowIfNull(plan);
        if (!string.Equals(plan.DatabasePath, database.DatabasePath, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("別DBで作成した付替え案は反映できません。");
        if (plan.Items.Count == 0) throw new InvalidOperationException("付替え対象がありません。");
        using var connection = Open();
        // 書込予約ロックを取ってから別接続でバックアップし、確認・更新・監査を同じtransactionで確定する。
        using var transaction = connection.BeginTransaction(deferred: false);
        var backup = DatabaseBackup.Create(database, backupDirectory);
        var current = Collect(connection, transaction, plan.Rules);
        if (Revision(connection, transaction, current) != plan.Revision || !current.SequenceEqual(plan.Items))
            throw new InvalidOperationException("付替え案の作成後に履歴または譜面が変化しました。再確認してください。");
        foreach (var item in plan.Items)
        {
            using var update = Command(connection, transaction,
                "UPDATE play_history SET chart_id=$to WHERE play_id=$id AND chart_id=$from;",
                ("$to", item.ToChartId), ("$id", item.PlayId), ("$from", item.FromChartId));
            if (update.ExecuteNonQuery() != 1) throw new InvalidOperationException($"play_id={item.PlayId}の付替えに失敗しました。");
        }
        var now = DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture);
        using (var log = Command(connection, transaction, """
            INSERT INTO import_runs(source_type,source_name,options_json,status,records_read,records_imported,started_at,completed_at,message)
            VALUES ($type,$name,$options,'SUCCESS',$count,$count,$now,$now,$message) RETURNING import_run_id;
            """, ("$type", SourceType), ("$name", SourceName), ("$count", plan.Items.Count), ("$now", now),
            ("$options", JsonSerializer.Serialize(new { version = 1, backup, rules = plan.Rules, items = plan.Items })),
            ("$message", "譜面改定前tagに照合されていたINFINITAS履歴を現行tagへ付け替えました。")))
        {
            var run = Convert.ToInt64(log.ExecuteScalar(), CultureInfo.InvariantCulture);
            transaction.Commit();
            return new(run, backup, plan.Items.Count);
        }
    }

    private static ChartRevisionRelinkItem[] Collect(SqliteConnection connection, SqliteTransaction transaction, IReadOnlyList<ChartRevisionRule> rules)
    {
        var items = new List<ChartRevisionRelinkItem>();
        foreach (var rule in rules)
        {
            if (Scalar(connection, transaction, "SELECT 1 FROM songs WHERE tag=$tag;", ("$tag", rule.ToTag)) is null)
                throw new InvalidDataException($"移動先tag {rule.ToTag} がマスターにありません。先にマスターを更新してください。");
            using var query = Command(connection, transaction, """
                SELECT h.play_id,h.source_system,h.source_record_key,h.played_at,c.play_style,c.difficulty,c.chart_id,
                       h.level_at_play,h.total_notes_at_play,t.chart_id,t.level,t.total_notes
                FROM play_history h
                JOIN charts c ON c.chart_id=h.chart_id
                LEFT JOIN charts t ON t.tag=$to AND t.play_style=c.play_style AND t.difficulty=c.difficulty
                WHERE c.tag=$from
                ORDER BY h.play_id;
                """, ("$from", rule.FromTag), ("$to", rule.ToTag));
            using var reader = query.ExecuteReader();
            while (reader.Read())
            {
                int? Int(int i) => reader.IsDBNull(i) ? null : reader.GetInt32(i);
                var playId = reader.GetInt64(0);
                var source = reader.GetString(1);
                var playedAt = reader.GetString(3);
                // 対象外の行は付け替えず、そのまま旧tagに残す（INFINITAS以外・改定前の期間）。
                if (!InfinitasSources.Contains(source, StringComparer.Ordinal)) continue;
                if (!DateTimeOffset.TryParse(playedAt, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var played))
                    throw new InvalidDataException($"play_id={playId}: played_atを解釈できません。");
                if (played < rule.PlayedFrom) continue;
                if (reader.IsDBNull(9))
                    throw new InvalidDataException($"play_id={playId}: 移動先 {rule.ToTag} に{reader.GetString(4)}{reader.GetString(5)}がありません。");
                var (level, notes, toLevel, toNotes) = (Int(7), Int(8), Int(10), Int(11));
                // 記録時の値が移動先と矛盾する場合は、改定後の譜面と断定できないため全体を拒否する。
                if ((level.HasValue && toLevel.HasValue && level != toLevel) || (notes.HasValue && toNotes.HasValue && notes != toNotes))
                    throw new InvalidDataException($"play_id={playId}: 記録時level/Notes（{level}/{notes}）が移動先（{toLevel}/{toNotes}）と一致しません。");
                items.Add(new(playId, source, reader.GetString(2), playedAt, reader.GetString(4), reader.GetString(5),
                    rule.FromTag, reader.GetInt64(6), rule.ToTag, reader.GetInt64(9), level, notes, toLevel, toNotes));
            }
        }
        return items.ToArray();
    }

    // 対象行と関係譜面の状態を要約する。確認後の別更新を検出するため。
    private static string Revision(SqliteConnection connection, SqliteTransaction transaction, IEnumerable<ChartRevisionRelinkItem> items)
    {
        var count = Scalar(connection, transaction, "SELECT COUNT(*) || ':' || COALESCE(MAX(play_id),0) FROM play_history;");
        return JsonSerializer.Serialize(new { count, items });
    }

    private SqliteConnection Open()
    {
        var connection = database.OpenConnection();
        try
        {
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
}
