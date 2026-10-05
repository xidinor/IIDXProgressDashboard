using System.Text.Json;
using IIDXProgressDashboard.Database;
using IIDXProgressDashboard.Import;
using IIDXProgressDashboard.Matching;
using Microsoft.Data.Sqlite;
using static IIDXProgressDashboard.Difficulty.DifficultyUpdateStorage;

namespace IIDXProgressDashboard.Difficulty;

public sealed record DifficultyManualReview(PendingImport Row, ChartResolutionRequest? Request,
    IReadOnlyList<ChartCandidate> Charts, string Explanation, string? BlockedReason,
    long? CurrentRunId = null, long? GenerationId = null, DifficultyTableKind? Kind = null, long? PreviousChartId = null,
    IReadOnlyDictionary<long, ChartCandidateSongInfo>? SongInfo = null);

/// <summary>現在受理した表だけを読み取り、世代に束縛した手動判断と再照合を準備する。</summary>
public sealed class DifficultyManualResolution(DatabaseInitializer database, string backupDirectory)
{
    private readonly DifficultyUpdateService updates = new(database, backupDirectory);

    public DifficultyManualReview Review(PendingImport row)
    {
        try
        {
            using var c = new SqliteConnection(new SqliteConnectionStringBuilder
            { DataSource = database.DatabasePath, Mode = SqliteOpenMode.ReadOnly, ForeignKeys = true, Pooling = false }.ToString());
            c.Open();
            using var t = c.BeginTransaction(deferred: true);
            var context = ReadContext(c, t, row);
            var source = context.SourceRow.Candidate!;
            var request = new ChartResolutionRequest(source.Title, source.Difficulty, source.PlayStyle,
                source.Tag, context.Input.Table.Level, source.Notes, context.Input.Table.SourceName);
            var resolution = ChartResolver.Resolve(request, c, t);
            using var q = Command(c, t, """
                SELECT c.chart_id,c.tag,s.title,c.play_style,c.difficulty,c.level,c.total_notes,s.is_active,c.is_active,s.artist,s.version_name
                FROM charts c JOIN songs s ON s.tag=c.tag WHERE c.play_style=$style AND c.difficulty=$difficulty ORDER BY s.title,c.tag;
                """, ("$style", source.PlayStyle), ("$difficulty", source.Difficulty));
            using var r = q.ExecuteReader();
            var charts = new List<ChartCandidate>();
            var songInfo = new Dictionary<long, ChartCandidateSongInfo>();
            while (r.Read())
            {
                charts.Add(new(r.GetInt64(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetString(4),
                    r.IsDBNull(5) ? null : r.GetInt32(5), r.IsDBNull(6) ? null : r.GetInt32(6), r.GetInt64(7) == 1, r.GetInt64(8) == 1));
                songInfo.Add(r.GetInt64(0), new(r.IsDBNull(9) ? null : r.GetString(9), r.IsDBNull(10) ? null : r.GetString(10)));
            }
            var explanation = $"表：{context.Input.Table.DisplayName}\n受理世代：{context.State.AcceptedGenerationId} / 基準run：{context.Run}\n"
                + $"元評価：{source.RankCode}\n原本SHA256：{context.Input.Source!.Sha256}\n"
                + JsonSerializer.Serialize(resolution, new JsonSerializerOptions { WriteIndented = true });
            long? previousChart = context.State.SourceChartIds.TryGetValue(context.SourceRow.SourceKey!, out var linked) ? linked : null;
            if (previousChart.HasValue) explanation += $"\n以前の関連付け先：chart_id {previousChart}。同じ譜面の再確認だけが可能です。";
            return new(row, request, charts, explanation,
                context.State.ManualSelections?.ContainsKey(context.SourceRow.SourceKey!) == true ? "関連付け済み元行の手動判断の訂正は対象外です。" : null,
                context.Run, context.State.AcceptedGenerationId, context.Input.Table.Kind, previousChart,
                new System.Collections.ObjectModel.ReadOnlyDictionary<long, ChartCandidateSongInfo>(songInfo));
        }
        catch (Exception ex) when (ex is InvalidDataException or InvalidOperationException or JsonException or ArgumentException or KeyNotFoundException)
        { return new(row, null, [], row.Detail ?? "", ex.Message); }
    }

    public Task<DifficultyUpdatePlan> PrepareAsync(DifficultyManualReview review, ChartCandidate chart, string note,
        CancellationToken token = default) => updates.PrepareManualAsync(review.Row, review.CurrentRunId!.Value,
            review.GenerationId!.Value, chart, note, token);

    public Task<DifficultyUpdatePlan> PrepareCurrentAsync(DifficultyManualReview review, CancellationToken token = default)
        => updates.PrepareCurrentAsync(review.Kind!.Value, review.CurrentRunId!.Value, review.GenerationId!.Value, token);

    public Task<DifficultyUpdateResult> ApplyAsync(DifficultyUpdatePlan plan, CancellationToken token = default)
        => updates.ApplyAsync(plan, cancellationToken: token);

    internal sealed record Context(long Run, DifficultyUpdateState State, DifficultyParseResult Input, DifficultySourceRow SourceRow);

    internal static Context ReadContext(SqliteConnection c, SqliteTransaction t, PendingImport row, long? ownRun = null)
    {
        if (row.Source != "DIFFICULTY_TABLE" || row.Entity != "DIFFICULTY_TABLE_ENTRY" || row.Key is null || row.Raw is null)
            throw new InvalidDataException("難易度表の照合未解決行だけが対象です。取得障害や表全体の保留は対象外です。");
        using (var q = Command(c, t, """
            SELECT 1 FROM unresolved_imports WHERE unresolved_id=$id AND import_run_id=$run AND status='PENDING'
              AND source_system=$source AND entity_type=$entity AND source_record_key=$key AND raw_data=$raw
              AND raw_song_name IS $title AND raw_difficulty_type IS $difficulty AND reason_code=$reason AND reason_detail IS $detail;
            """, ("$id", row.Id), ("$run", row.RunId), ("$source", row.Source), ("$entity", row.Entity), ("$key", row.Key),
            ("$raw", row.Raw), ("$title", row.Title), ("$difficulty", row.Difficulty), ("$reason", row.Reason), ("$detail", row.Detail)))
            if (q.ExecuteScalar() is null) throw new InvalidDataException("未解決行が変更されています。画面を開き直してください。");
        using var doc = JsonDocument.Parse(row.Raw);
        var root = doc.RootElement;
        if (root.GetProperty("version").GetInt32() != 1 || root.GetProperty("acceptedGenerationId").ValueKind != JsonValueKind.Number)
            throw new InvalidDataException("未受理の入力は関連付けできません。表の取得・保留理由を確認してください。");
        var table = root.GetProperty("tableCode").GetString()!;
        var current = ReadState(c, t, table, ownRun);
        if (current.State is null || current.Input is null || current.Run is null
            || current.State.AcceptedGenerationId != root.GetProperty("acceptedGenerationId").GetInt64()
            || current.State.InputSha256 != root.GetProperty("inputSha256").GetString())
            throw new InvalidDataException("過去世代の未解決行です。現在受理している表の元行を確認してください。");
        var parsed = new DifficultyTableParser().Parse(current.Input.Table.Kind, current.Input.Source!);
        var sourceRow = parsed.Rows.SingleOrDefault(r => r.RecordKey == row.Key);
        var stored = root.GetProperty("row").Deserialize<DifficultySourceRow>(DifficultyMatchingAudit.JsonOptions);
        if (!parsed.IsValid || !parsed.ReadComplete || sourceRow?.Candidate is null || sourceRow != stored)
            throw new InvalidDataException("受理原本と未解決元行が一致しません。");
        return new(current.Run.Value, current.State, parsed, sourceRow);
    }
}
