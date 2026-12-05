using IIDXProgressDashboard.Database;
using IIDXProgressDashboard.Import;
using Microsoft.Data.Sqlite;
using Xunit;

namespace IIDXProgressDashboard.Tests.Import;

/// <summary>譜面改定前tagに照合された履歴の限定付替えを、合成DBで検証する。</summary>
public sealed class ChartRevisionRelinkTests : IDisposable
{
    private readonly string directory = Path.Combine(Path.GetTempPath(), "IIDXProgressDashboard.Tests", Guid.NewGuid().ToString("N"));
    private DatabaseInitializer Database => new(Path.Combine(directory, "output.db"));
    private ChartRevisionRelink Service => new(Database, Path.Combine(directory, "backups"));
    private static readonly ChartRevisionRule[] Rules = [new("doitdoit", "doit_emp", new(2015, 1, 1, 0, 0, 0, TimeSpan.Zero), "test")];

    public ChartRevisionRelinkTests()
    {
        Database.Initialize();
        Execute("""
            INSERT INTO import_runs(import_run_id,source_type,source_name,status) VALUES (1,'TEST','test','SUCCESS');
            INSERT INTO songs(tag,title,normalized_title) VALUES ('doitdoit','Do it!! Do it!!','DO IT!! DO IT!!'),('doit_emp','Do it!! Do it!!','DO IT!! DO IT!!');
            INSERT INTO charts(chart_id,tag,play_style,difficulty,level,total_notes) VALUES
                (10,'doitdoit','SP','H',10,816),(11,'doitdoit','SP','N',8,538),
                (20,'doit_emp','SP','H',10,816),(21,'doit_emp','SP','N',8,538);
            INSERT INTO play_history(play_id,chart_id,played_at,clear_lamp,score,level_at_play,total_notes_at_play,source_system,source_record_key,import_run_id,raw_data) VALUES
                (1,10,'2026-02-21T07:48:00Z',4,1200,10,816,'LEGACY_INFINITAS_LOG','g:1',1,'{"keep":1}'),
                (2,11,'2026-03-30T14:50:00Z',3,700,8,538,'REFLUX_SESSION_TSV','s:2',1,'{"keep":2}'),
                (3,10,'2014-06-01T00:00:00Z',2,900,NULL,NULL,'LEGACY_INFINITAS_LOG','g:3',1,NULL),
                (4,10,'2026-04-01T00:00:00Z',2,900,10,816,'OTHER_SOURCE','o:4',1,NULL);
            """);
    }

    [Fact]
    public void RelinksOnlyInfinitasEraPlaysAndKeepsSourceRowsAndAudit()
    {
        var plan = Service.Prepare(Rules);
        Assert.Equal(new long[] { 1, 2 }, plan.Items.Select(i => i.PlayId));
        var result = Service.Apply(plan);
        Assert.Equal(2, result.Relinked);
        Assert.Equal(20L, Scalar("SELECT chart_id FROM play_history WHERE play_id=1;"));
        Assert.Equal(21L, Scalar("SELECT chart_id FROM play_history WHERE play_id=2;"));
        // INFINITAS以前・INFINITAS以外の行は旧tagのまま残す。
        Assert.Equal(10L, Scalar("SELECT chart_id FROM play_history WHERE play_id=3;"));
        Assert.Equal(10L, Scalar("SELECT chart_id FROM play_history WHERE play_id=4;"));
        // 元行キー・raw_data・スコアは変えない。
        Assert.Equal("g:1", Scalar("SELECT source_record_key FROM play_history WHERE play_id=1;"));
        Assert.Equal("{\"keep\":1}", Scalar("SELECT raw_data FROM play_history WHERE play_id=1;"));
        Assert.Equal(1200L, Scalar("SELECT score FROM play_history WHERE play_id=1;"));
        Assert.Equal(ChartRevisionRelink.SourceType, Scalar($"SELECT source_type FROM import_runs WHERE import_run_id={result.ImportRunId};"));
        Assert.Contains("\"FromChartId\":10", (string)Scalar($"SELECT options_json FROM import_runs WHERE import_run_id={result.ImportRunId};")!);
        // バックアップには付替え前の状態が残る。
        using var backup = new SqliteConnection($"Data Source={result.BackupPath};Mode=ReadOnly;Pooling=False");
        backup.Open();
        using var command = backup.CreateCommand();
        command.CommandText = "SELECT chart_id FROM play_history WHERE play_id=1;";
        Assert.Equal(10L, command.ExecuteScalar());
        // 再実行しても対象は残らない。
        Assert.Empty(Service.Prepare(Rules).Items);
    }

    [Fact]
    public void ContradictingRecordedValuesRejectWholePlan()
    {
        Execute("UPDATE play_history SET total_notes_at_play=799 WHERE play_id=2;");
        Assert.Throws<InvalidDataException>(() => Service.Prepare(Rules));
        Assert.Equal(10L, Scalar("SELECT chart_id FROM play_history WHERE play_id=1;"));
    }

    [Fact]
    public void MissingTargetChartOrTagRejectsWholePlan()
    {
        Execute("DELETE FROM charts WHERE chart_id=21;");
        Assert.Throws<InvalidDataException>(() => Service.Prepare(Rules));
        Assert.Throws<InvalidDataException>(() => Service.Prepare([new("doitdoit", "missing", new(2015, 1, 1, 0, 0, 0, TimeSpan.Zero), "test")]));
    }

    [Fact]
    public void ChangesAfterPreparationRejectApplyAndRollBack()
    {
        var plan = Service.Prepare(Rules);
        Execute("""
            INSERT INTO play_history(play_id,chart_id,played_at,clear_lamp,score,level_at_play,total_notes_at_play,source_system,source_record_key,import_run_id)
            VALUES (5,10,'2026-05-01T00:00:00Z',4,1300,10,816,'REFLUX_SESSION_TSV','s:5',1);
            """);
        Assert.Throws<InvalidOperationException>(() => Service.Apply(plan));
        Assert.Equal(10L, Scalar("SELECT chart_id FROM play_history WHERE play_id=1;"));
        Assert.Equal(1L, Scalar("SELECT COUNT(*) FROM import_runs;"));
    }

    [Fact]
    public void ConfirmedRulesCoverTheFiveRevisedSongs()
    {
        Assert.Equal(new[] { "concertd", "doitdoit", "lights", "loveterc", "route80s" },
            ChartRevisionRelink.Confirmed20261206.Select(r => r.FromTag));
        Assert.Equal(new[] { "concert", "doit_emp", "lightscs", "loveter", "r80s_emp" },
            ChartRevisionRelink.Confirmed20261206.Select(r => r.ToTag));
    }

    private void Execute(string sql)
    {
        using var connection = Database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    private object? Scalar(string sql)
    {
        using var connection = Database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return command.ExecuteScalar();
    }

    public void Dispose() { SqliteConnection.ClearAllPools(); if (Directory.Exists(directory)) Directory.Delete(directory, true); }
}
