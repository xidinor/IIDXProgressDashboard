using System.Text;
using System.Text.Json;
using IIDXProgressDashboard.Database;
using IIDXProgressDashboard.Difficulty;
using IIDXProgressDashboard.Import;
using IIDXProgressDashboard.Matching;
using Microsoft.Data.Sqlite;
using Xunit;

namespace IIDXProgressDashboard.Tests.Difficulty;

/// <summary>実更新APIのPENDINGから手動判断・表示用DBまで、合成原本と一時DBだけで検証する。</summary>
public sealed class DifficultyManualResolutionTests : IDisposable
{
    private readonly string directory = Path.Combine(Path.GetTempPath(), "IIDXProgressDashboard.Tests", Guid.NewGuid().ToString("N"));
    private DatabaseInitializer Database => new(Path.Combine(directory, "output.db"));
    private DifficultyUpdateService Updates => new(Database, Path.Combine(directory, "backups"));
    private DifficultyManualResolution Manual => new(Database, Path.Combine(directory, "backups"));
    private ManualPlayResolution Pending => new(Database, Path.Combine(directory, "backups"));

    public DifficultyManualResolutionTests()
    {
        Database.Initialize();
        Execute("""
            INSERT INTO songs(tag,title,normalized_title) VALUES('one','Same','SAME'),('two','Same','SAME'),('other','Other','OTHER');
            INSERT INTO charts(tag,play_style,difficulty,level,total_notes) VALUES
              ('one','SP','A',12,1000),('two','SP','A',12,1000),('other','SP','A',12,1000),
              ('one','DP','A',12,1000),('one','SP','H',12,1000),('other','SP','H',11,1000);
            INSERT INTO import_runs(source_type,source_name,status) VALUES('TEST','fixture','SUCCESS');
            INSERT INTO play_history(chart_id,played_at,clear_lamp,score,source_system,source_record_key,import_run_id)
              VALUES(1,'2026-01-01T00:00:00Z',0,100,'TEST','fixture',1);
            """);
    }

    private static DifficultyParseResult Input(string title, DifficultyTableKind kind = DifficultyTableKind.Sp12Normal,
        string? second = null, string rank = "")
    {
        string Row(string name) => JsonSerializer.Serialize(new { name, difficulty = "A", version = 30, d_value = 2,
            normal = rank, hard = "地力S", n_value = rank == "" ? 0 : 9, h_value = 9 });
        return new DifficultyTableParser().Parse(kind, DifficultySource.FromUtf8(DifficultyTableDefinition.Get(kind).Url,
            Encoding.UTF8.GetBytes("[" + Row(title) + (second is null ? "" : "," + Row(second)) + "]")));
    }
    private Task<DifficultyUpdateResult> Import(DifficultyParseResult input) => Apply(input);
    private async Task<DifficultyUpdateResult> Apply(DifficultyParseResult input)
    { var plan = await Updates.PrepareAsync(input); return await Updates.ApplyAsync(plan, plan.RequiresMissingConfirmation ? plan.PlanId : null); }
    private PendingImport Row(string title) => Pending.ReadPending().First(r => r.Title == title);
    private ChartCandidate Chart(DifficultyManualReview review, string tag = "one", string style = "SP", string difficulty = "A")
        => review.Charts.Single(c => c.Tag == tag && c.PlayStyle == style && c.Difficulty == difficulty);
    private async Task<DifficultyUpdatePlan> Choose(string title, string tag = "one")
    { var review = Manual.Review(Row(title)); Assert.Null(review.BlockedReason); return await Manual.PrepareAsync(review, Chart(review, tag), "取得元と譜面情報を確認した合成判断"); }

    [Theory]
    [InlineData("Unknown", "SONG_NOT_FOUND")]
    [InlineData("Same", "AMBIGUOUS_SONG")]
    public async Task SelectionResolvesOnlyThisRowKeepsOriginalAndSurvivesSameGeneration(string title, string reason)
    {
        var input = Input(title);
        var initial = await Import(input);
        var row = Row(title); Assert.Equal(reason, row.Reason);
        var original = row.Raw;
        var immutable = Dump("songs", "charts", "song_aliases", "play_history");
        var runs = Scalar("SELECT count(*) FROM import_runs;");
        var bytes = File.ReadAllBytes(Database.DatabasePath);
        var plan = await Choose(title);
        // 閲覧・候補選択・準備のキャンセルは、監査・バックアップも含めて書込みゼロ。
        Assert.Equal(bytes, File.ReadAllBytes(Database.DatabasePath));
        Assert.Equal(runs, Scalar("SELECT count(*) FROM import_runs;"));
        var backupCount = Directory.GetFiles(Path.Combine(directory, "backups")).Length;
        await Choose(title);
        Assert.Equal(backupCount, Directory.GetFiles(Path.Combine(directory, "backups")).Length);
        var result = await Manual.ApplyAsync(plan);
        Assert.Equal("SUCCESS", result.Status); Assert.Equal(1, result.Counts.Added);
        Assert.Equal(1L, Scalar("SELECT resolved_chart_id FROM unresolved_imports WHERE status='RESOLVED';"));
        Assert.Equal(original, Scalar("SELECT raw_data FROM unresolved_imports WHERE unresolved_id=" + row.Id));
        Assert.Equal(immutable, Dump("songs", "charts", "song_aliases", "play_history"));
        var options = Options(result.ImportRunId);
        Assert.Equal(2, options.GetProperty("difficultyState").GetProperty("version").GetInt32());
        Assert.Equal(initial.ImportRunId, options.GetProperty("difficultyState").GetProperty("acceptedGenerationId").GetInt64());
        var selection = options.GetProperty("difficultyState").GetProperty("manualSelections").EnumerateObject().Single().Value;
        Assert.Contains(reason, selection.GetProperty("automaticEvidence").GetString());
        Assert.False(string.IsNullOrWhiteSpace(selection.GetProperty("note").GetString()));
        var repeat = await Import(input);
        Assert.Equal("SUCCESS", repeat.Status); Assert.Equal(new(0, 0, 1), repeat.Counts);
        var current = await Updates.PrepareCurrentAsync(input.Table.Kind, repeat.ImportRunId, initial.ImportRunId);
        Assert.Equal(1L, current.Rows.Single().ChartId);
        // 共通Resolverへ規則を登録していないため、別取込は未解決のまま。
        Assert.False(new ChartResolver(Database).Resolve(new(title, "A", "SP", Level: 12)).IsResolved);
        Assert.Null(Scalar("PRAGMA foreign_key_check;"));
    }

    [Fact]
    public async Task OtherTableAndNewGenerationDoNotInheritSelectionOrRevertOldAssessment()
    {
        var input = Input("Unknown");
        var initial = await Import(input);
        await Manual.ApplyAsync(await Choose("Unknown"));
        await Import(Input("Unknown", DifficultyTableKind.Sp12Hard));
        Assert.Equal(1L, Scalar("SELECT count(*) FROM difficulty_table_entries;"));
        await Import(Input("Unknown", rank: "地力S"));
        Assert.Equal("UNRATED", Scalar("SELECT rank_code FROM difficulty_table_entries;"));
        Assert.Equal(2L, Scalar("SELECT count(*) FROM unresolved_imports WHERE status='PENDING';"));
        var old = Row("Unknown"); // HARDの未解決も、NORMALの判断では解決していない。
        Assert.NotNull(Manual.Review(old).Request);
        var last = await Import(input); // A→B→Aでも新しい世代。昔の判断は復活しない。
        Assert.NotEqual(initial.ImportRunId, Options(last.ImportRunId).GetProperty("difficultyState").GetProperty("acceptedGenerationId").GetInt64());
        Assert.Equal(1, last.Unresolved);
        Assert.Equal(JsonValueKind.Null, Options(last.ImportRunId).GetProperty("difficultyState").GetProperty("manualSelections").ValueKind);
    }

    [Fact]
    public async Task StaleReviewAndPastPendingCannotBeSelected()
    {
        var input = Input("Unknown");
        await Import(input);
        var row = Row("Unknown"); var review = Manual.Review(row);
        await Import(input);
        await Assert.ThrowsAsync<InvalidOperationException>(() => Manual.PrepareAsync(review, Chart(review), "根拠"));
        await Import(Input("Different"));
        Assert.Contains("過去世代", Manual.Review(row).BlockedReason);
    }

    [Theory]
    [InlineData("UPDATE charts SET total_notes=999 WHERE chart_id=1;")]
    [InlineData("UPDATE unresolved_imports SET status='IGNORED';")]
    [InlineData("UPDATE unresolved_imports SET reason_detail='changed';")]
    public async Task ChangesAfterPreparationRejectSaveWithoutChangingEntries(string sql)
    {
        await Import(Input("Unknown")); var plan = await Choose("Unknown");
        Execute(sql);
        await Assert.ThrowsAnyAsync<Exception>(() => Manual.ApplyAsync(plan));
        Assert.Equal(0L, Scalar("SELECT count(*) FROM difficulty_table_entries;"));
        Assert.Equal("FAILED", Scalar("SELECT status FROM import_runs ORDER BY import_run_id DESC LIMIT 1;"));
    }

    [Theory]
    [InlineData("level")]
    [InlineData("notes")]
    [InlineData("style")]
    [InlineData("difficulty")]
    [InlineData("tag")]
    public async Task IncompatibleAndForgedSelectionsAreRejectedBeforeWriting(string field)
    {
        await Import(Input("Unknown")); var review = Manual.Review(Row("Unknown")); var chart = Chart(review);
        chart = field switch { "level" => chart with { Level = 11 }, "notes" => chart with { TotalNotes = 999 },
            "style" => chart with { PlayStyle = "DP" }, "difficulty" => chart with { Difficulty = "H" }, _ => chart with { Tag = "other" } };
        var before = Dump("import_runs", "unresolved_imports", "difficulty_table_entries");
        await Assert.ThrowsAsync<InvalidDataException>(() => Manual.PrepareAsync(review, chart, "根拠"));
        Assert.Equal(before, Dump("import_runs", "unresolved_imports", "difficulty_table_entries"));
        await Assert.ThrowsAsync<InvalidDataException>(() => Manual.PrepareAsync(review, Chart(review), " "));
    }

    [Fact]
    public async Task DuplicateChartAndRegisteredSourceReassignmentAreRejected()
    {
        await Import(Input("Unknown", second: "Second"));
        await Manual.ApplyAsync(await Choose("Unknown"));
        await Assert.ThrowsAsync<InvalidDataException>(() => Choose("Second")); // 同じchart_idへの二重関連付け。
        Execute("UPDATE charts SET total_notes=999 WHERE chart_id=1;");
        var retry = await Import(Input("Unknown", second: "Second"));
        Assert.Equal(2, retry.Unresolved);
        Assert.Equal(1L, Scalar("SELECT count(*) FROM difficulty_table_entries;"));
        Assert.Contains("関連付け済み", Manual.Review(Row("Unknown")).BlockedReason);
    }

    [Fact]
    public async Task PreparationSupportsAliasMaintenanceAndReprocessWithoutManualOverride()
    {
        await Import(Input("Unknown"));
        new SongAliasRepository(Database, Path.Combine(directory, "backups")).Register("one", "Unknown", "IIDX_SP12_GITHUB", "表記差の確認");
        var review = Manual.Review(Row("Unknown"));
        var result = await Manual.ApplyAsync(await Manual.PrepareCurrentAsync(review));
        Assert.Equal("SUCCESS", result.Status);
        Assert.Equal(1L, Scalar("SELECT count(*) FROM unresolved_imports WHERE status='RESOLVED';"));
        Assert.Equal(1, Options(result.ImportRunId).GetProperty("difficultyState").GetProperty("version").GetInt32());
    }

    [Fact]
    public async Task NonActiveSelectionIsPreservedAndUnknownGenerationIsBlocked()
    {
        Execute("UPDATE charts SET is_active=0 WHERE chart_id=1; UPDATE songs SET is_active=0 WHERE tag='one';");
        await Import(Input("Unknown"));
        await Manual.ApplyAsync(await Choose("Unknown"));
        Assert.Equal(0L, Scalar("SELECT is_active FROM charts WHERE chart_id=1;"));
        Assert.Equal(0L, Scalar("SELECT is_active FROM songs WHERE tag='one';"));
        var invalid = Input("Invalid") with { Source = DifficultySource.FromUtf8(DifficultyTableDefinition.Get(DifficultyTableKind.Sp12Normal).Url, Encoding.UTF8.GetBytes("[]")) };
        await Import(invalid);
        var pending = Pending.ReadPending().First();
        Assert.NotNull(Manual.Review(pending).BlockedReason);
    }

    [Theory]
    [InlineData("BEFORE_ENTRIES")]
    [InlineData("BEFORE_FINISH")]
    public async Task FailureRollsBackSelectionEntryPendingAndStateTogether(string stage)
    {
        await Import(Input("Unknown")); var plan = await Choose("Unknown");
        var before = Dump("difficulty_tables", "difficulty_ranks", "difficulty_table_entries", "unresolved_imports");
        var failing = new DifficultyUpdateService(Database, Path.Combine(directory, "backups"), (c, t, point) =>
        {
            if (point != stage) return;
            using var q = c.CreateCommand(); q.Transaction = t;
            q.CommandText = stage == "BEFORE_ENTRIES" ? "CREATE TEMP TRIGGER fail BEFORE INSERT ON main.difficulty_table_entries BEGIN SELECT RAISE(ABORT,'fixture'); END;"
                : "CREATE TEMP TRIGGER fail BEFORE UPDATE ON main.import_runs WHEN NEW.status IN ('SUCCESS','PARTIAL') BEGIN SELECT RAISE(ABORT,'fixture'); END;";
            q.ExecuteNonQuery();
        });
        var ex = await Assert.ThrowsAsync<SqliteException>(() => failing.ApplyAsync(plan));
        Assert.Equal(before, Dump("difficulty_tables", "difficulty_ranks", "difficulty_table_entries", "unresolved_imports"));
        Assert.True(File.Exists((string)ex.Data["DifficultyBackupPath"]!));
        Assert.False(Options((long)ex.Data["DifficultyImportRunId"]!).GetProperty("stateCommitted").GetBoolean());
        Assert.Equal("SUCCESS", (await Manual.ApplyAsync(await Choose("Unknown"))).Status);
    }

    [Fact]
    public async Task TamperedManualAuditIsRejectedRatherThanAdopted()
    {
        await Import(Input("Unknown")); var applied = await Manual.ApplyAsync(await Choose("Unknown"));
        Execute($"UPDATE import_runs SET options_json=json_set(options_json,'$.difficultyState.manualSelections','broken') WHERE import_run_id={applied.ImportRunId};");
        await Assert.ThrowsAnyAsync<Exception>(() => Updates.PrepareAsync(Input("Unknown")));
        Assert.Equal(1L, Scalar("SELECT count(*) FROM difficulty_table_entries;"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WikiTitleDifferenceCanBeSelectedButNotesMismatchCannot(bool wrongNotes)
    {
        Execute($"INSERT INTO songs(tag,title,normalized_title) VALUES('synth','Different official title','DIFFERENT'); "
            + $"INSERT INTO charts(tag,play_style,difficulty,level,total_notes) VALUES('synth','SP','L',11,{(wrongNotes ? 1235 : 1234)});");
        var kind = DifficultyTableKind.Sp11Normal;
        var input = new DifficultyTableParser().Parse(kind, DifficultySource.FromUtf8(DifficultyTableDefinition.Get(kind).Url,
            Encoding.UTF8.GetBytes(DifficultyProviderTests.Wiki(kind))));
        await Import(input);
        var pending = Assert.Single(Pending.ReadPending());
        Assert.Equal("TAG_TITLE_MISMATCH", pending.Reason);
        var review = Manual.Review(pending); Assert.Null(review.BlockedReason);
        var chart = Chart(review, "synth", difficulty: "L");
        if (wrongNotes)
        {
            Assert.Contains("Notes", ChartResolver.ManualIncompatibility(review.Request!, chart));
            await Assert.ThrowsAsync<InvalidDataException>(() => Manual.PrepareAsync(review, chart, "根拠"));
            Assert.Equal(0L, Scalar("SELECT count(*) FROM difficulty_table_entries;"));
        }
        else
        {
            Assert.Equal("SUCCESS", (await Manual.ApplyAsync(await Manual.PrepareAsync(review, chart, "表記差と元tagを確認"))).Status);
            Assert.Equal(0L, Scalar("SELECT count(*) FROM song_aliases;"));
        }
        // 元tagを別tagへ変える操作はUIでも保存側でも拒否する。
        Assert.Contains("tag", ChartResolver.ManualIncompatibility(review.Request!, chart with { Tag = "one" }));
    }

    [Theory]
    [InlineData("level")]
    [InlineData("style")]
    [InlineData("difficulty")]
    public async Task RealIncompatibleChartIsRejected(string field)
    {
        Execute("INSERT INTO songs(tag,title,normalized_title) VALUES('target','Target','TARGET');");
        var style = field == "style" ? "DP" : "SP"; var difficulty = field == "difficulty" ? "H" : "A";
        Execute($"INSERT INTO charts(tag,play_style,difficulty,level,total_notes) VALUES('target','{style}','{difficulty}',{(field == "level" ? 11 : 12)},1000);");
        await Import(Input("Unknown"));
        var review = Manual.Review(Row("Unknown"));
        long id = (long)Scalar("SELECT chart_id FROM charts WHERE tag='target';")!;
        var chart = new ChartCandidate(id, "target", "Target", style, difficulty, field == "level" ? 11 : 12, 1000, true, true);
        await Assert.ThrowsAsync<InvalidDataException>(() => Manual.PrepareAsync(review, chart, "根拠"));
        Assert.Equal(0L, Scalar("SELECT count(*) FROM difficulty_table_entries;"));
    }

    [Fact]
    public async Task CancelAndBackupFailureLeaveSelectionAndPendingUnchanged()
    {
        await Import(Input("Unknown")); var plan = await Choose("Unknown");
        var before = Dump("difficulty_tables", "difficulty_ranks", "difficulty_table_entries", "unresolved_imports");
        using var cancellation = new CancellationTokenSource(); cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Manual.ApplyAsync(plan, cancellation.Token));
        Assert.Equal(before, Dump("difficulty_tables", "difficulty_ranks", "difficulty_table_entries", "unresolved_imports"));
        string blocked = Path.Combine(directory, "blocked"); File.WriteAllText(blocked, "fixture");
        var runs = Scalar("SELECT count(*) FROM import_runs;");
        var retryPlan = await Choose("Unknown");
        await Assert.ThrowsAnyAsync<IOException>(() => new DifficultyUpdateService(Database, blocked).ApplyAsync(retryPlan));
        Assert.Equal(runs, Scalar("SELECT count(*) FROM import_runs;"));
        Assert.Equal(before, Dump("difficulty_tables", "difficulty_ranks", "difficulty_table_entries", "unresolved_imports"));
    }

    [Fact]
    public async Task NewGenerationRequiresConfirmationAndAllowsOnlyThePreviouslyLinkedChart()
    {
        await Import(Input("Unknown")); await Manual.ApplyAsync(await Choose("Unknown"));
        var next = await Import(Input("Unknown", rank: "地力S"));
        Assert.Equal("UNRATED", Scalar("SELECT rank_code FROM difficulty_table_entries;"));
        var row = Pending.ReadPending().Single(r => r.RunId == next.ImportRunId);
        var review = Manual.Review(row); Assert.Null(review.BlockedReason); Assert.Equal(1, review.PreviousChartId);
        await Assert.ThrowsAsync<InvalidDataException>(() => Manual.PrepareAsync(review, Chart(review, "two"), "別譜面へは付替えない"));
        var applied = await Manual.ApplyAsync(await Manual.PrepareAsync(review, Chart(review), "新世代でも同じ譜面であることを再確認"));
        Assert.Equal("SUCCESS", applied.Status); Assert.Equal(1, applied.Counts.Updated);
        Assert.Equal("JIRIKI_S", Scalar("SELECT rank_code FROM difficulty_table_entries;"));
    }

    private JsonElement Options(long run)
    { using var doc = JsonDocument.Parse((string)Scalar($"SELECT options_json FROM import_runs WHERE import_run_id={run};")!); return doc.RootElement.Clone(); }
    private void Execute(string sql)
    { using var c = Database.OpenConnection(); using var q = c.CreateCommand(); q.CommandText = sql; q.ExecuteNonQuery(); }
    private object? Scalar(string sql)
    { using var c = Database.OpenConnection(); using var q = c.CreateCommand(); q.CommandText = sql; return q.ExecuteScalar(); }
    private string Dump(params string[] tables)
    {
        using var c = Database.OpenConnection(); var rows = new List<object?[]>();
        foreach (var table in tables)
        {
            using var q = c.CreateCommand(); q.CommandText = $"SELECT * FROM {table} ORDER BY rowid;"; using var r = q.ExecuteReader();
            while (r.Read()) rows.Add(Enumerable.Range(0, r.FieldCount).Select(i => r.IsDBNull(i) ? null : r.GetValue(i)).ToArray());
        }
        return JsonSerializer.Serialize(rows);
    }
    public void Dispose() => Directory.Delete(directory, recursive: true);
}
