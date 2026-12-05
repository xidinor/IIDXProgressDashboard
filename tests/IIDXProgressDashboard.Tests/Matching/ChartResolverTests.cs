using IIDXProgressDashboard.Database;
using IIDXProgressDashboard.Matching;
using Xunit;

namespace IIDXProgressDashboard.Tests;

public sealed class ChartResolverTests : IDisposable
{
    private readonly string directory = Path.Combine(Path.GetTempPath(), "IIDXProgressDashboard.Tests", Guid.NewGuid().ToString("N"));
    private DatabaseInitializer Database => new(Path.Combine(directory, "output.db"));
    private ChartResolver Resolver => new(Database);

    public ChartResolverTests()
    {
        Database.Initialize();
        // 全10種の譜面と、非アクティブ・同名・任意値不明の境界を合成DBに用意する。
        Execute("""
            INSERT INTO songs(tag,title,normalized_title,is_active) VALUES
            ('one','Ａ Song','old',1),('two','Other','OTHER',0),('unknown','Unknown','UNKNOWN',1);
            INSERT INTO charts(tag,play_style,difficulty,level,total_notes,is_active)
            SELECT 'one',s.column1,d.column1,12,1000,1
            FROM (VALUES ('SP'),('DP')) s CROSS JOIN (VALUES ('B'),('N'),('H'),('A'),('L')) d;
            INSERT INTO charts(tag,play_style,difficulty,level,total_notes,is_active) VALUES
            ('two','SP','A',11,900,0),('unknown','SP','A',NULL,NULL,1);
            INSERT INTO song_aliases(tag,alias_title,normalized_alias,source_name) VALUES
            ('one','Alias','ALIAS','reflux'),('two','Alias','ALIAS','legacy');
            """);
    }

    public static IEnumerable<object[]> ChartKinds()
    {
        var names = new[] { "BEGINNER", "NORMAL", "HYPER", "ANOTHER", "LEGGENDARIA" };
        foreach (var style in new[] { "SP", "DP" })
            for (var i = 0; i < 5; i++)
                yield return new object[] { style, "BNHAL"[i].ToString(), names[i] };
    }

    [Theory]
    [MemberData(nameof(ChartKinds))]
    public void EveryChartKindResolvesToItsOwnStableId(string style, string difficulty, string longName)
    {
        var result = Resolver.Resolve(new(" a　song ", style + difficulty, Level: 12, TotalNotes: 1000));
        Assert.True(result.IsResolved);
        Assert.Empty(result.Issues);
        var candidate = Assert.Single(result.Candidates);
        Assert.Equal(style, candidate.PlayStyle);
        Assert.Equal(difficulty, candidate.Difficulty);
        Assert.Equal(candidate.ChartId, result.ChartId);
        Assert.Equal(result.ChartId, Resolver.Resolve(new("A Song", difficulty, style)).ChartId);
        Assert.Equal(result.ChartId, Resolver.Resolve(new(null, longName, style, Tag: "one")).ChartId);
    }

    [Theory]
    [InlineData("SB")]
    [InlineData("SBo")]
    [InlineData("SPX")]
    [InlineData("spa")]
    [InlineData(" SPA ")]
    [InlineData("A")]
    [InlineData(null)]
    public void InvalidDifficultyNeverFallsBack(string? difficulty) =>
        AssertFailure(new("A Song", difficulty), "INVALID_DIFFICULTY");

    [Fact]
    public void ConflictingStyleAndInvalidOptionalInputReturnSpecificReasons()
    {
        AssertFailure(new("A Song", "SPA", "DP"), "INVALID_DIFFICULTY");
        AssertFailure(new("A Song", "A", "XX"), "INVALID_DIFFICULTY");
        AssertFailure(new("A Song", "SPA", Level: 0), "INVALID_LEVEL");
        AssertFailure(new("A Song", "SPA", Level: 13), "INVALID_LEVEL");
        AssertFailure(new("A Song", "SPA", TotalNotes: -1), "INVALID_NOTES");
        AssertFailure(new("A Song", "SPA", SourceName: " manual "), "INVALID_SOURCE");
        AssertFailure(new("A Song", "SPA", Tag: ""), "INVALID_TAG");
        AssertFailure(new(null, "SPA"), "INVALID_TITLE");
        AssertFailure(new("　", "SPA", Tag: "one"), "INVALID_TITLE");
        AssertFailure(new("\ud800", "SPA"), "INVALID_TITLE");
    }

    [Fact]
    public void MissingSongChartAndTagHaveDifferentReasons()
    {
        AssertFailure(new("A-Song", "SPA"), "SONG_NOT_FOUND");
        AssertFailure(new("Other", "SPH"), "CHART_NOT_FOUND");
        AssertFailure(new("A Song", "SPA", Tag: "missing"), "TAG_NOT_FOUND");
        AssertFailure(new("A Song", "SPA", Tag: "two"), "TAG_TITLE_MISMATCH");
        AssertFailure(new("missing", "SPA", Tag: "one"), "TAG_TITLE_MISMATCH");
    }

    [Fact]
    public void AmbiguityIsNotFilteredByLevelNotesChartExistenceOrActiveState()
    {
        Execute("UPDATE songs SET title='a song' WHERE tag='two';");
        var ambiguous = AssertFailure(new("Ａ Song", "SPA", Level: 12, TotalNotes: 1000), "AMBIGUOUS_SONG");
        Assert.Equal(2, ambiguous.Candidates.Count);
        Assert.Equal(2, ambiguous.TitleEvidence.Count);
        AssertFailure(new("A Song", "SPH"), "AMBIGUOUS_SONG");
        // 明示tagは同名候補の一つなら利用できるが、任意値矛盾を無視しない。
        Assert.True(Resolver.Resolve(new("A Song", "SPA", Tag: "one")).IsResolved);
        AssertFailure(new("A Song", "SPA", Tag: "two", Level: 12), "LEVEL_MISMATCH");
    }

    [Fact]
    public void AliasSourceAndManualCollisionsUseSharedTitlePolicy()
    {
        Assert.True(Resolver.Resolve(new("Alias", "SPA", SourceName: "reflux")).IsResolved);
        AssertFailure(new("Alias", "SPA"), "AMBIGUOUS_SONG");
        AssertFailure(new("Alias", "SPA", SourceName: "unknown"), "SONG_NOT_FOUND");
        Execute("INSERT INTO song_aliases(tag,alias_title,normalized_alias,source_name) VALUES ('two','Alias','ALIAS','manual');");
        AssertFailure(new("Alias", "SPA", SourceName: "reflux"), "AMBIGUOUS_SONG");
        Execute("INSERT INTO song_aliases(tag,alias_title,normalized_alias,source_name) VALUES ('two','A Song','A SONG','manual');");
        AssertFailure(new("A Song", "SPA"), "AMBIGUOUS_SONG");
    }

    [Fact]
    public void MismatchesKeepBothReasonsAndNeverSubstituteAnotherChart()
    {
        var request = new ChartResolutionRequest("A Song", "SPA", Level: 11, TotalNotes: 900);
        var result = Resolver.Resolve(request);
        Assert.False(result.IsResolved);
        Assert.Null(result.ChartId);
        Assert.Same(request, result.Request);
        Assert.Equal(new[] { "LEVEL_MISMATCH", "NOTES_MISMATCH" }, result.Issues.Select(i => i.Code));
        Assert.All(result.Issues, issue => Assert.False(string.IsNullOrWhiteSpace(issue.Detail)));
        Assert.Equal("one", Assert.Single(result.Candidates).Tag);
        AssertFailure(new("A Song", "SPA", TotalNotes: 0), "NOTES_MISMATCH");
    }

    [Fact]
    public void UnknownOptionalValuesAndInactiveChartsAreValidForHistory()
    {
        Assert.True(Resolver.Resolve(new("A Song", "SPA")).IsResolved);
        Assert.True(Resolver.Resolve(new("Unknown", "SPA", Level: 12, TotalNotes: 1000)).IsResolved);
        var inactive = Resolver.Resolve(new("Other", "SPA"));
        Assert.True(inactive.IsResolved);
        Assert.False(Assert.Single(inactive.Candidates).SongIsActive);
        Assert.False(Assert.Single(inactive.Candidates).ChartIsActive);
        Execute("UPDATE charts SET total_notes=0 WHERE tag='unknown';");
        Assert.True(Resolver.Resolve(new("Unknown", "SPA", TotalNotes: 0)).IsResolved);
        AssertFailure(new("Unknown", "SPA", TotalNotes: 1), "NOTES_MISMATCH");
    }

    [Fact]
    public void ResolutionHasNoPersistentSideEffectsAndSqlInputIsLiteral()
    {
        var before = File.ReadAllBytes(Database.DatabasePath);
        Resolver.Resolve(new("A Song", "SPA"));
        AssertFailure(new("'; DROP TABLE songs; --", "SPA", Tag: "'", SourceName: "source'"), "TAG_NOT_FOUND");
        Assert.Equal(before, File.ReadAllBytes(Database.DatabasePath));
    }

    [Fact]
    public void MissingEmptyAndUnknownDatabasesAreNotInitializedOrReportedAsUnresolved()
    {
        // 運用エラーは入力行の未解決と区別し、原本をそのまま保つ。
        var path = Path.Combine(directory, "not-initialized.db");
        var resolver = new ChartResolver(new DatabaseInitializer(path));
        Assert.Throws<Microsoft.Data.Sqlite.SqliteException>(() => resolver.Resolve(new("A Song", "SPA")));
        Assert.False(File.Exists(path));
        File.WriteAllBytes(path, []);
        Assert.Throws<InvalidOperationException>(() => resolver.Resolve(new("A Song", "SPA")));
        Assert.Empty(File.ReadAllBytes(path));
        using (var connection = new DatabaseInitializer(path).OpenConnection())
        using (var query = connection.CreateCommand())
        {
            query.CommandText = "CREATE TABLE legacy(value TEXT);";
            query.ExecuteNonQuery();
        }
        var before = File.ReadAllBytes(path);
        Assert.Throws<InvalidOperationException>(() => resolver.Resolve(new("A Song", "SPA")));
        Assert.Equal(before, File.ReadAllBytes(path));
    }

    [Theory]
    [InlineData(true, false, null)]
    [InlineData(true, true, null)]
    [InlineData(false, true, "EXTERNAL_ID_REVIEW_REQUIRED")]
    [InlineData(false, false, "SONG_NOT_FOUND")]
    public void ExternalAndPrimaryCombinationFollowsDecisionTable(bool primary, bool external, string? code)
    {
        // タイトル由来の候補も共通Resolver内で照合する。Importer側のID生成は不要。
        if (!primary) Execute("UPDATE songs SET title='Changed' WHERE tag='one';");
        if (external) AddExternal(1, "A Song", "A SONG", "one");
        var result = Resolver.Resolve(new("A Song", "SPA"));
        Assert.Equal(code is null, result.IsResolved);
        if (code is not null) Assert.Equal(code, result.Issues[0].Code);
        if (external) Assert.Equal("TITLE_DERIVED", Assert.Single(result.ExternalEvidence).MatchKind);
    }

    [Fact]
    public void ContradictionAmbiguityAndInvalidTagRequireManualReview()
    {
        AddExternal(1, "A Song", "A SONG", "two");
        var conflict = Resolver.Resolve(new("A Song", "SPA", Tag: "one"));
        Assert.Equal("EXTERNAL_ID_CONFLICT", Assert.Single(conflict.Issues).Code);
        Assert.Equal(2, conflict.Candidates.Count);
        Assert.False(conflict.IsResolved);
        Assert.Contains("IIDX_DATA_TABLE", conflict.Issues[0].Detail);
        AddExternal(2, "A Song", "A SONG", "one");
        Assert.Equal("EXTERNAL_ID_AMBIGUOUS", Resolver.Resolve(new("A Song", "SPA", Tag: "one")).Issues[0].Code);
        Execute("DELETE FROM external_song_ids WHERE external_song_id=1;");
        var badTag = Resolver.Resolve(new("A Song", "SPA", Tag: "missing"));
        Assert.Equal("EXTERNAL_ID_REVIEW_REQUIRED", badTag.Issues[0].Code);
        Assert.Contains(badTag.Issues, i => i.Code == "TAG_NOT_FOUND");
    }

    [Fact]
    public void DirectIdsUseExplicitNamespaceAndDoNotSilentlyRescueMissingPrimary()
    {
        AddExternal(1, "External", "EXTERNAL", "one");
        var direct = Resolver.Resolve(new("A Song", "SPA", ExternalSongId: 1, ExternalSourceName: "IIDX_DATA_TABLE"));
        Assert.True(direct.IsResolved);
        Assert.Equal("DIRECT_ID", Assert.Single(direct.ExternalEvidence).MatchKind);
        AssertFailure(new("A Song", "SPA", ExternalSongId: 1), "INVALID_EXTERNAL_ID");
        AssertFailure(new("A Song", "SPA", ExternalSongId: -1, ExternalSourceName: "IIDX_DATA_TABLE"), "INVALID_EXTERNAL_ID");
        Assert.Empty(Resolver.Resolve(new("A Song", "SPA", ExternalSongId: 1, ExternalSourceName: "OTHER")).ExternalEvidence);
        Assert.Empty(Resolver.Resolve(new("A Song", "SPA", ExternalSongId: 999, ExternalSourceName: "IIDX_DATA_TABLE")).ExternalEvidence);
        var rescue = Resolver.Resolve(new(null, "SPA", ExternalSongId: 1, ExternalSourceName: "IIDX_DATA_TABLE"));
        Assert.False(rescue.IsResolved);
        Assert.Equal("EXTERNAL_ID_REVIEW_REQUIRED", rescue.Issues[0].Code);
        Assert.DoesNotContain(rescue.Issues, i => i.Code.StartsWith("INVALID_", StringComparison.Ordinal));
    }

    [Theory]
    [MemberData(nameof(ChartKinds))]
    public void ExternalAgreementKeepsChartBoundariesAndNumericValidation(string style, string difficulty, string longName)
    {
        AddExternal(1, "A Song", "A SONG", "one");
        Assert.True(Resolver.Resolve(new("A Song", longName, style)).IsResolved);
        AssertFailure(new("A Song", difficulty, style, Level: 11), "LEVEL_MISMATCH");
        AssertFailure(new("A Song", difficulty, style, TotalNotes: 999), "NOTES_MISMATCH");
    }

    [Fact]
    public void SameTagMultipleIdsAreNotAmbiguousAndInactiveMappingsAreNotUsed()
    {
        AddExternal(1, "A Song", "A SONG", "one");
        AddExternal(2, "A Song", "A SONG", "one");
        Assert.True(Resolver.Resolve(new("A Song", "SPA")).IsResolved);
        Assert.Equal(2, Resolver.Resolve(new("A Song", "SPA")).ExternalEvidence.Count);
        Execute("UPDATE external_song_ids SET is_active=0;");
        Assert.Empty(Resolver.Resolve(new("A Song", "SPA")).ExternalEvidence);
        AddExternal(3, "Other", "OTHER", "two");
        Assert.True(Resolver.Resolve(new("Other", "SPA")).IsResolved); // 曲・譜面の非activeは履歴用に許容する。
        AssertFailure(new("Other", "SPH"), "CHART_NOT_FOUND");
    }

    private void AddExternal(long id, string title, string normalized, string tag)
    {
        using var connection = Database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "INSERT INTO external_song_ids(external_song_id,title,normalized_title,tag) VALUES($id,$title,$key,$tag);";
        command.Parameters.AddWithValue("$id", id); command.Parameters.AddWithValue("$title", title);
        command.Parameters.AddWithValue("$key", normalized); command.Parameters.AddWithValue("$tag", tag);
        command.ExecuteNonQuery();
    }

    [Fact]
    public void InfinitasSourcesPreferTheSingleActiveInfinitasTagAmongSameTitles()
    {
        // 譜面改定の旧tag（無効・収録未取得）と現行tag、AC版とINF旧譜面の別tag、両方INF収録の二重tag、INF削除曲。
        Execute("""
            INSERT INTO songs(tag,title,normalized_title,is_active,in_ac,in_inf) VALUES
            ('doitdoit','Do it!! Do it!!','DO IT!! DO IT!!',0,NULL,NULL),('doit_emp','Do it!! Do it!!','DO IT!! DO IT!!',1,1,1),
            ('deeproar','DEEP ROAR','DEEP ROAR',1,0,1),('dproar30','DEEP ROAR','DEEP ROAR',1,1,0),
            ('_uen','uen','UEN',1,1,1),('uen','uen','UEN',1,1,1),
            ('gone','Gone Song','GONE SONG',1,1,0),
            ('nullold','Null Song','NULL SONG',1,NULL,NULL),('nullnew','Null Song','NULL SONG',1,NULL,NULL);
            INSERT INTO charts(tag,play_style,difficulty,level,total_notes,is_active) VALUES
            ('doitdoit','SP','H',10,816,0),('doit_emp','SP','H',10,816,1),
            ('deeproar','SP','A',9,976,1),('dproar30','SP','A',11,1387,1),
            ('_uen','SP','A',12,1547,1),('uen','SP','A',12,1547,1),
            ('gone','SP','A',10,900,1),('nullold','SP','A',10,900,1),('nullnew','SP','A',10,900,1);
            """);
        long ChartId(string tag, string difficulty) => (long)Scalar($"SELECT chart_id FROM charts WHERE tag='{tag}' AND play_style='SP' AND difficulty='{difficulty}';")!;

        foreach (var source in ChartResolver.InfinitasSourceNames)
        {
            Assert.Equal(ChartId("doit_emp", "H"), Resolver.Resolve(new("Do it!! Do it!!", "SPH", Level: 10, TotalNotes: 816, SourceName: source)).ChartId);
            Assert.Equal(ChartId("deeproar", "A"), Resolver.Resolve(new("DEEP ROAR", "SPA", Level: 9, TotalNotes: 976, SourceName: source)).ChartId);
            // 絞り込んだ曲でもlevel/Notesの矛盾は確定しない（AC改訂版の値ならINF旧譜面へ寄せない）。
            AssertFailure(new("DEEP ROAR", "SPA", Level: 11, SourceName: source), "LEVEL_MISMATCH");
            // INF収録が複数・収録未取得だけの場合は推測しない。
            AssertFailure(new("uen", "SPA", SourceName: source), "AMBIGUOUS_SONG");
            AssertFailure(new("Null Song", "SPA", SourceName: source), "AMBIGUOUS_SONG");
            // 1曲だけに一致するINF削除曲は従来どおり照合できる（旧履歴のため）。
            Assert.Equal(ChartId("gone", "A"), Resolver.Resolve(new("Gone Song", "SPA", SourceName: source)).ChartId);
        }
        // INFINITAS以外の入力・出典なしは、従来どおり同名複数tagを曖昧とする。
        AssertFailure(new("Do it!! Do it!!", "SPH"), "AMBIGUOUS_SONG");
        AssertFailure(new("DEEP ROAR", "SPA", SourceName: "reflux"), "AMBIGUOUS_SONG");
    }

    [Fact]
    public void InfinitasSourcesUseLooseTitleKeyOnlyWhenTheExactKeyMisses()
    {
        // 記号・ダイアクリティカルマーク・空白の差。文字自体の置換（BLO§OM→BLOSSOM）は扱わない。
        Execute("""
            INSERT INTO songs(tag,title,normalized_title,in_ac,in_inf) VALUES
            ('lvshine','LOVE♡SHINE','LOVE♡SHINE',1,1),('praludim','Präludium','PRÄLUDIUM',1,1),
            ('anisakis','Anisakis-somatic mutation type "Forza"-','X',1,1),('blossom','BLO§OM','BLO§OM',1,1),
            ('twin_a','A-B','A-B',1,1),('twin_b','A B','A B',1,1);
            INSERT INTO charts(tag,play_style,difficulty,level,total_notes) VALUES
            ('lvshine','SP','H',8,800),('praludim','SP','A',10,1000),('anisakis','SP','H',10,1089),
            ('blossom','SP','H',8,700),('twin_a','SP','A',9,900),('twin_b','SP','A',9,900);
            """);
        long ChartId(string tag, string difficulty) => (long)Scalar($"SELECT chart_id FROM charts WHERE tag='{tag}' AND play_style='SP' AND difficulty='{difficulty}';")!;
        const string reflux = "REFLUX_SESSION_TSV", legacy = "LEGACY_INFINITAS_LOG";

        var shine = Resolver.Resolve(new("LOVE SHINE", "SPH", Level: 8, TotalNotes: 800, SourceName: reflux));
        Assert.Equal(ChartId("lvshine", "H"), shine.ChartId);
        Assert.Contains(shine.TitleEvidence, e => e.SourceName == ChartResolver.LooseTitleSource && e.Tag == "lvshine");
        Assert.Equal(ChartId("praludim", "A"), Resolver.Resolve(new("Praludium", "SPA", SourceName: legacy)).ChartId);
        // 旧履歴の指定tagが、空白の違いで曲名候補に含まれなかった行も確定できる。
        Assert.Equal(ChartId("anisakis", "H"), Resolver.Resolve(new("Anisakis -somatic mutation type\"Forza\"-", "SPH",
            Tag: "anisakis", SourceName: legacy)).ChartId);
        // 緩いキーでもlevel/Notesの矛盾は確定しない。複数一致は曖昧。文字置換は対象外。
        AssertFailure(new("LOVE SHINE", "SPH", Level: 9, SourceName: reflux), "LEVEL_MISMATCH");
        AssertFailure(new("A/B", "SPA", SourceName: reflux), "AMBIGUOUS_SONG");
        AssertFailure(new("BLOSSOM", "SPH", SourceName: reflux), "SONG_NOT_FOUND");
        // INFINITAS以外の入力・出典なしでは使わない。
        AssertFailure(new("LOVE SHINE", "SPH"), "SONG_NOT_FOUND");
        AssertFailure(new("LOVE SHINE", "SPH", SourceName: "reflux"), "SONG_NOT_FOUND");
    }

    [Fact]
    public void SameTitleDifferentInfinitasSongsNeedExactLevelAndNotes()
    {
        // SHOOTING STAR：10th style初出と33 Sparkle Shower初出の別曲。どちらもINF収録。
        Execute("""
            INSERT INTO songs(tag,title,normalized_title,in_ac,in_inf) VALUES
            ('shotstar','SHOOTING STAR','SHOOTING STAR',1,1),('shoot_rg','SHOOTING STAR','SHOOTING STAR',1,1);
            INSERT INTO charts(tag,play_style,difficulty,level,total_notes) VALUES
            ('shotstar','SP','A',9,1146),('shoot_rg','SP','A',10,1228);
            """);
        const string reflux = "REFLUX_SESSION_TSV";
        var old = (long)Scalar("SELECT chart_id FROM charts WHERE tag='shotstar';")!;
        var newer = (long)Scalar("SELECT chart_id FROM charts WHERE tag='shoot_rg';")!;
        Assert.Equal(old, Resolver.Resolve(new("SHOOTING STAR", "SPA", Level: 9, TotalNotes: 1146, SourceName: reflux)).ChartId);
        Assert.Equal(newer, Resolver.Resolve(new("SHOOTING STAR", "SPA", Level: 10, TotalNotes: 1228, SourceName: reflux)).ChartId);
        // levelだけ・Notesだけ・どちらにも合わない値では決めない。
        AssertFailure(new("SHOOTING STAR", "SPA", Level: 9, SourceName: reflux), "AMBIGUOUS_SONG");
        AssertFailure(new("SHOOTING STAR", "SPA", TotalNotes: 1146, SourceName: reflux), "AMBIGUOUS_SONG");
        AssertFailure(new("SHOOTING STAR", "SPA", Level: 9, TotalNotes: 1228, SourceName: reflux), "AMBIGUOUS_SONG");
        // INFINITAS以外は従来どおり。
        AssertFailure(new("SHOOTING STAR", "SPA", Level: 9, TotalNotes: 1146), "AMBIGUOUS_SONG");
    }

    private object? Scalar(string sql)
    {
        using var connection = Database.OpenConnection();
        using var query = connection.CreateCommand();
        query.CommandText = sql;
        return query.ExecuteScalar();
    }

    private ChartResolution AssertFailure(ChartResolutionRequest request, string code)
    {
        var result = Resolver.Resolve(request);
        Assert.False(result.IsResolved);
        Assert.Null(result.ChartId);
        Assert.Equal(code, Assert.Single(result.Issues).Code);
        return result;
    }

    private void Execute(string sql)
    {
        using var connection = Database.OpenConnection();
        using var query = connection.CreateCommand();
        query.CommandText = sql;
        query.ExecuteNonQuery();
    }

    public void Dispose() => Directory.Delete(directory, recursive: true);
}
