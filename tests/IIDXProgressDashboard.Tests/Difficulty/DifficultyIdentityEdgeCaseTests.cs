using System.Text;
using System.Text.Json;
using IIDXProgressDashboard.Dashboard;
using IIDXProgressDashboard.Database;
using IIDXProgressDashboard.Difficulty;
using IIDXProgressDashboard.Import;
using IIDXProgressDashboard.Master;
using IIDXProgressDashboard.Matching;
using Microsoft.Data.Sqlite;
using Xunit;

namespace IIDXProgressDashboard.Tests.Difficulty;

/// <summary>
/// ユーザー提示の曲の関係を合成する。VJの別tag確認を除くtag、Notes・level・作者は検証用であり実マスターの転載ではない。
/// 版・収録環境の未対応も現行APIの制約として記録し、実曲の新旧譜面を扱える証拠にはしない。
/// </summary>
public sealed class DifficultyIdentityEdgeCaseTests : IDisposable
{
    private readonly string directory = Path.Combine(Path.GetTempPath(), "IIDXProgressDashboard.Tests", Guid.NewGuid().ToString("N"));
    private DatabaseInitializer Database => new(Path.Combine(directory, "output.db"));
    private ChartResolver Resolver => new(Database);
    private DifficultyUpdateService Updates => new(Database, Path.Combine(directory, "backups"));
    private DifficultyManualResolution Manual => new(Database, Path.Combine(directory, "backups"));

    public DifficultyIdentityEdgeCaseTests() => Database.Initialize();

    [Theory]
    [InlineData("vjarmy", 637L)]
    [InlineData("vjarmy26", 644L)]
    public async Task VjArmySeparateSourceTagsKeepDistinctChartsAndRequireConsistentExternalEvidence(string tag, long externalId)
    {
        // 配信元で確認した二つのtagの関係を合成。Notesを同じにし、tagで新旧を保持する境界を検証する。
        var slots = new int[23]; slots[9] = 10; slots[10] = 7;
        slots[0] = 2; var oldSlots = string.Join(",", slots);
        slots[0] = 1; var newSlots = string.Join(",", slots);
        var data = new Dictionary<string, string>
        {
            ["titletbl.js"] = "titletbl={'vjarmy':[6,1,1,'合成ジャンル','合成作者','VJ ARMY'],'vjarmy26':[6,2,1,'合成ジャンル','合成作者','VJ ARMY']};",
            ["scrlist.js"] = "vertbl=['CS']; vertbl[6]='6th style';",
            ["actbl.js"] = "actbl={'vjarmy':[" + oldSlots + "],'vjarmy26':[" + newSlots + "]};",
            ["datatbl.js"] = "datatbl={'vjarmy':[0,0,0,0,1000,0,0,0,0,0,0,'120'],'vjarmy26':[0,0,0,0,1000,0,0,0,0,0,0,'120']};"
        };
        var snapshot = TextageMasterParserTests.Parse(data);
        var master = new MasterUpdateService(Database, Path.Combine(directory, "backups"));
        await master.ApplyAsync(await master.PrepareAsync(_ => Task.FromResult(snapshot)));
        var selected = Resolver.Resolve(new("VJ ARMY", "A", "SP", Tag: tag, TotalNotes: 1000));
        Assert.True(selected.IsResolved);
        Assert.Equal(2L, Scalar("SELECT count(DISTINCT chart_id) FROM charts;"));
        Assert.Contains(Resolver.Resolve(new("VJ ARMY", "A", "SP")).Issues, i => i.Code == "AMBIGUOUS_SONG");

        Execute("INSERT INTO external_song_ids(external_song_id,title,normalized_title,tag) VALUES(637,'VJ ARMY','VJ ARMY','vjarmy'),(644,'VJ ARMY','VJ ARMY','vjarmy26');");
        // titleからの外部逆引きには新旧とも現れる。主経路のtagがあっても補助証拠の曖昧さを黙殺しない。
        var ambiguous = Resolver.Resolve(selected.Request);
        Assert.False(ambiguous.IsResolved);
        Assert.Contains(ambiguous.Issues, i => i.Code == "EXTERNAL_ID_AMBIGUOUS");
        var consistent = Resolver.Resolve(selected.Request with { ExternalSongId = externalId, ExternalSourceName = IidxDataTableProvider.SourceName });
        Assert.Equal(selected.ChartId, consistent.ChartId);
        // 外部ID単独で元の曖昧な主経路を自動確定しない。既存参照の付替えもしない。
        var externalOnly = Resolver.Resolve(new("VJ ARMY", "A", "SP", ExternalSongId: externalId, ExternalSourceName: IidxDataTableProvider.SourceName));
        Assert.False(externalOnly.IsResolved);
        Assert.Contains(externalOnly.Issues, i => i.Code == "EXTERNAL_ID_REVIEW_REQUIRED");
        using var c = Database.OpenConnection(); using var t = c.BeginTransaction(deferred: true);
        Assert.Equal(selected.ChartId, ChartResolver.ResolveManual(ambiguous.Request, ambiguous.Candidates.Single(x => x.Tag == tag), c, t).ChartId);
        Assert.Equal(0L, Scalar("SELECT count(*) FROM play_history;"));
    }

    [Theory]
    [InlineData("SP")]
    [InlineData("DP")]
    public void VjArmyOldNotesCannotBeForcedIntoTheCurrentChart(string style)
    {
        AddSong("fixture_vj", "VJ ARMY", "6th style", "合成アーティスト");
        AddChart("fixture_vj", style, "A", 10, 1100);
        // 新旧Notesの値は合成。Lv11/12表を使わず、共通Resolverの拒否境界を検証する。
        var request = new ChartResolutionRequest("VJ ARMY", "A", style, "fixture_vj", 10, 1000);
        var automatic = Resolver.Resolve(request);
        Assert.False(automatic.IsResolved);
        Assert.Contains(automatic.Issues, i => i.Code == "NOTES_MISMATCH");
        using var c = Database.OpenConnection(); using var t = c.BeginTransaction(deferred: true);
        var selected = Assert.Single(automatic.Candidates);
        var manual = ChartResolver.ResolveManual(request, selected, c, t);
        Assert.False(manual.IsResolved);
        Assert.Contains(manual.Issues, i => i.Code == "MANUAL_SELECTION_INVALID");
        Assert.Equal(1L, Scalar("SELECT count(*) FROM charts;"));
    }

    [Fact]
    public void SameNotesAndAliasSourceDoNotRepresentChartRevisionOrGameEnvironment()
    {
        AddSong("fixture_vj", "VJ ARMY", "6th style", "合成アーティスト");
        AddChart("fixture_vj", "SP", "A", 10, 1000);
        // SourceNameはaliasの出典。AC/INFINITASの譜面版指定として機能するフィールドではない。
        // 同一Notesの配置変更は現行モデルで識別できない。この成功は新版/旧版対応の成功ではない。
        var ac = Resolver.Resolve(new("VJ ARMY", "A", "SP", "fixture_vj", 10, 1000, "AC"));
        var infinitas = Resolver.Resolve(new("VJ ARMY", "A", "SP", "fixture_vj", 10, 1000, "INFINITAS"));
        Assert.True(ac.IsResolved); Assert.True(infinitas.IsResolved);
        Assert.Equal(ac.ChartId, infinitas.ChartId);
        // 同じtag・SP/DP・譜面種別で旧版を別chart_idとして追加することも現在のDDLは許さない。
        Assert.Throws<SqliteException>(() => AddChart("fixture_vj", "SP", "A", 10, 1000));
    }

    [Theory]
    [InlineData("SP")]
    [InlineData("DP")]
    public void Max300RevisionIsCheckedPerChartAndNeverSubstitutesTheNewAnother(string style)
    {
        AddSong("fixture_max", "MAX 300", "7th style", "合成アーティスト");
        AddChart("fixture_max", style, "N", 6, 600);
        AddChart("fixture_max", style, "H", 8, 800);
        AddChart("fixture_max", style, "A", 12, 1600);
        var normal = Resolver.Resolve(new("MAX 300", "N", style, "fixture_max", 6, 500));
        var hyper = Resolver.Resolve(new("MAX 300", "H", style, "fixture_max", 8, 800));
        var another = Resolver.Resolve(new("MAX 300", "A", style, "fixture_max", 12, 1600));
        Assert.False(normal.IsResolved); Assert.Contains(normal.Issues, i => i.Code == "NOTES_MISMATCH");
        Assert.True(hyper.IsResolved); Assert.True(another.IsResolved);
        Assert.NotEqual(hyper.ChartId, another.ChartId);
        using var c = Database.OpenConnection(); using var t = c.BeginTransaction(deferred: true);
        // 同曲だからといってNを新規Aへ結び付けない。曲全体を不一致扱いしてH/Aも止めない。
        Assert.False(ChartResolver.ResolveManual(normal.Request, another.Candidates.Single(), c, t).IsResolved);
        Assert.Equal(3L, Scalar("SELECT count(*) FROM charts;"));
    }

    [Fact]
    public async Task Max300SpAnotherCanJoinSp12TableWithoutCreatingAnInfinitasPlay()
    {
        AddSong("fixture_max", "MAX 300", "7th style", "合成アーティスト");
        AddChart("fixture_max", "SP", "A", 12, 1600);
        AddChart("fixture_max", "DP", "A", 12, 1700);
        var input = Input("MAX 300", 7);
        var result = await Updates.ApplyAsync(await Updates.PrepareAsync(input));
        Assert.Equal("SUCCESS", result.Status);
        Assert.Equal("SP", Scalar("SELECT c.play_style FROM difficulty_table_entries e JOIN charts c USING(chart_id);"));
        Assert.Equal(0L, Scalar("SELECT count(*) FROM play_history;"));
        Assert.Equal(2L, Scalar("SELECT count(*) FROM charts;"));
        // 現行4表はSP専用。DPAがLv12でもSP表へ同時登録しない。
        // また、曲の初出version=7はA譜面の追加版=30を表すものではない。
        var availabilityUnknown = Resolver.Resolve(new("MAX 300", "A", "SP", SourceName: "INFINITAS"));
        Assert.True(availabilityUnknown.IsResolved); // 収録環境の検証は未実装。プレイ生成は行われていない。
    }

    [Theory]
    [InlineData("SHOOTING STAR", "fixture_shooting10", "10th style")]
    [InlineData("Shooting Star", "fixture_shooting33", "33 Sparkle Shower")]
    public async Task ShootingStarCaseCollisionStaysPendingUntilAnExplicitSongSelection(string title, string tag, string version)
    {
        AddShootingStars();
        Assert.Equal(TitleNormalizer.Normalize("SHOOTING STAR"), TitleNormalizer.Normalize("Shooting Star"));
        var input = Input(title, tag == "fixture_shooting10" ? 10 : 33);
        var initial = await Updates.ApplyAsync(await Updates.PrepareAsync(input));
        Assert.Equal("PARTIAL", initial.Status); Assert.Equal(0, initial.Counts.Added);
        var row = Assert.Single(new ManualPlayResolution(Database, Path.Combine(directory, "backups")).ReadPending());
        Assert.Equal("AMBIGUOUS_SONG", row.Reason);
        var review = Manual.Review(row);
        Assert.Null(review.BlockedReason); Assert.Equal(2, review.Charts.Count);
        // 両候補を同じlevel/Notesにして、大小文字・☆・Notes・JSONのversionで自動選択しないことを確認する。
        var selected = review.Charts.Single(c => c.Tag == tag);
        var selectedInfo = review.SongInfo![selected.ChartId];
        Assert.Equal(version, selectedInfo.VersionName);
        Assert.Equal(tag == "fixture_shooting10" ? "旧曲の合成アーティスト" : "新曲の別の合成アーティスト", selectedInfo.Artist);
        // 実際の候補表示へ渡す値と検索を確認。同名の二曲でも作者・Verから片方を探せる。
        var cells = ChartCandidatePresentation.Cells(selected, selectedInfo, null);
        Assert.Equal(selectedInfo.Artist, cells[1]); Assert.Equal(version, cells[2]);
        Assert.Equal(selected, Assert.Single(review.Charts, c => ChartCandidatePresentation.Matches(c, review.SongInfo[c.ChartId], selectedInfo.Artist!)));
        Assert.Equal(selected, Assert.Single(review.Charts, c => ChartCandidatePresentation.Matches(c, review.SongInfo[c.ChartId], version)));
        Assert.Equal(2, review.Charts.Count(c => ChartCandidatePresentation.Matches(c, review.SongInfo[c.ChartId], "shooting star")));
        var result = await Manual.ApplyAsync(await Manual.PrepareAsync(review, selected, version + "の別曲であることを確認した合成判断"));
        Assert.Equal("SUCCESS", result.Status);
        Assert.Equal(tag, Scalar("SELECT c.tag FROM difficulty_table_entries e JOIN charts c USING(chart_id);"));
        Assert.Equal(tag, Scalar("SELECT c.tag FROM unresolved_imports u JOIN charts c ON c.chart_id=u.resolved_chart_id WHERE u.status='RESOLVED';"));
        Assert.Equal(2L, Scalar("SELECT count(*) FROM songs;"));
        Assert.Equal(2L, Scalar("SELECT count(DISTINCT artist) FROM songs;"));
        Assert.Equal(0L, Scalar("SELECT count(*) FROM song_aliases;"));
        Assert.Equal(0L, Scalar("SELECT count(*) FROM play_history;"));
        // 手動判断を別取込の全体規則として共有せず、別曲の対応も変えない。
        Assert.False(Resolver.Resolve(new(title, "A", "SP", Level: 12)).IsResolved);
        var tagged = Resolver.Resolve(new(title, "A", "SP", Tag: tag, Level: 12));
        Assert.Equal(selected.ChartId, tagged.ChartId);
    }

    [Fact]
    public async Task ShootingStarAliasDoesNotMergeTheTwoSongsOrSuppressTheOtherCandidate()
    {
        AddShootingStars();
        new SongAliasRepository(Database, Path.Combine(directory, "backups")).Register("fixture_shooting10", "Shooting Star",
            "IIDX_SP12_GITHUB", "同名候補を減らさないことの合成検証");
        var resolution = Resolver.Resolve(new("Shooting Star", "A", "SP", Level: 12, SourceName: "IIDX_SP12_GITHUB"));
        Assert.False(resolution.IsResolved); Assert.Equal(2, resolution.Candidates.Count);
        Assert.Contains(resolution.Issues, i => i.Code == "AMBIGUOUS_SONG");
        var result = await Updates.ApplyAsync(await Updates.PrepareAsync(Input("Shooting Star", 33)));
        Assert.Equal("PARTIAL", result.Status); Assert.Equal(0, result.Counts.Added);
        Assert.Equal(2L, Scalar("SELECT count(*) FROM songs;"));
    }

    private void AddShootingStars()
    {
        AddSong("fixture_shooting10", "SHOOTING STAR", "10th style", "旧曲の合成アーティスト");
        AddSong("fixture_shooting33", "Shooting Star", "33 Sparkle Shower", "新曲の別の合成アーティスト");
        AddChart("fixture_shooting10", "SP", "A", 12, 1000);
        AddChart("fixture_shooting33", "SP", "A", 12, 1000);
    }

    private static DifficultyParseResult Input(string title, int version)
    {
        var kind = DifficultyTableKind.Sp12Normal;
        var json = JsonSerializer.Serialize(new[] { new { name = title, difficulty = "A", version, d_value = 2,
            normal = "", hard = "地力S", n_value = 0, h_value = 9 } });
        return new DifficultyTableParser().Parse(kind, DifficultySource.FromUtf8(DifficultyTableDefinition.Get(kind).Url, Encoding.UTF8.GetBytes(json)));
    }

    private void AddSong(string tag, string title, string version, string artist) => Execute(
        "INSERT INTO songs(tag,title,normalized_title,version_name,artist) VALUES($tag,$title,$normalized,$version,$artist);",
        ("$tag", tag), ("$title", title), ("$normalized", TitleNormalizer.Normalize(title)), ("$version", version), ("$artist", artist));
    private void AddChart(string tag, string style, string difficulty, int level, int notes) => Execute(
        "INSERT INTO charts(tag,play_style,difficulty,level,total_notes) VALUES($tag,$style,$difficulty,$level,$notes);",
        ("$tag", tag), ("$style", style), ("$difficulty", difficulty), ("$level", level), ("$notes", notes));
    private void Execute(string sql, params (string, object?)[] parameters)
    {
        using var c = Database.OpenConnection(); using var q = c.CreateCommand(); q.CommandText = sql;
        foreach (var (key, value) in parameters) q.Parameters.AddWithValue(key, value ?? DBNull.Value);
        q.ExecuteNonQuery();
    }
    private object? Scalar(string sql)
    { using var c = Database.OpenConnection(); using var q = c.CreateCommand(); q.CommandText = sql; return q.ExecuteScalar(); }
    public void Dispose() => Directory.Delete(directory, recursive: true);
}
