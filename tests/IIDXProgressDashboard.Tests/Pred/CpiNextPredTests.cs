using System.Text;
using System.Text.Json;
using IIDXProgressDashboard.Database;
using IIDXProgressDashboard.Import;
using IIDXProgressDashboard.Matching;
using IIDXProgressDashboard.Pred;
using Xunit;

namespace IIDXProgressDashboard.Tests;

public sealed class CpiNextPredTests : IDisposable
{
    private const string Header = "chart_id,title,difficulty,original_level,easy_pred_skill,calibrated_pred_skill,hard_pred_skill,features,bpm_min,bpm_max,official_title,official_version,url,platforms,official_title_inf";
    private readonly string directory = Path.Combine(Path.GetTempPath(), "IIDXProgressDashboard.Tests", Guid.NewGuid().ToString("N"));
    private DatabaseInitializer Database => new(Path.Combine(directory, "output.db"));
    private string Backups => Path.Combine(directory, "backups");

    public CpiNextPredTests()
    {
        Database.Initialize();
        // 合成マスター：alpha（☆12 A・☆10 H）、beta（☆11 A）、gamma（正式曲名が別名候補と衝突する曲）。
        Execute("""
            INSERT INTO songs(tag,title,normalized_title,is_active) VALUES
            ('alpha','Alpha Song','ALPHA SONG',1),('beta','Beta','BETA',1),('gamma','Gamma Pre','GAMMA PRE',1);
            INSERT INTO charts(tag,play_style,difficulty,level,total_notes,is_active) VALUES
            ('alpha','SP','A',12,1500,1),('alpha','SP','H',10,1000,1),('alpha','DP','A',12,1600,1),
            ('beta','SP','A',11,1200,1),('gamma','SP','A',9,800,1);
            """);
    }

    private static byte[] DataJs(params string[] rows) => DataJsCsv(Header + "\r\n" + string.Join("\r\n", rows) + "\r\n");

    private static byte[] DataJsCsv(string csv, string feature = "abc123") => Encoding.UTF8.GetBytes(
        "window.__CSV_BUNDLE__ = " + JsonSerializer.Serialize(csv) + ";\nwindow.__FEATURE_DATA_ID__ = \"" + feature + "\";\n");

    private static string Url(string tag, string chart = "A", string version = "33") => $"https://textage.cc/score/{version}/{tag}.html?1{chart}00";

    [Fact]
    public void ParserReadsQuotedFieldsTagsAndEmptyPred()
    {
        var snapshot = CpiNextDataParser.Parse(DataJs(
            $"1,\"Alpha, \"\"Song\"\"\",ANOTHER,12,12.5,12.9,13.4,\"皿\n連打\",150,150,Alpha Song,33,{Url("alpha")},ac|inf,Alpha INF",
            $"2,Beta,HYPER,10,,,,,,,,,,inf,",
            $"3,Gamma,LEGGENDARIA,12,11,11.5,12,,,,,,{Url("gamma", "X", "s")},ac,"));
        Assert.Equal("abc123", snapshot.FeatureDataId);
        Assert.Equal(64, snapshot.Sha256.Length);
        Assert.Equal(3, snapshot.Rows.Count);
        var first = snapshot.Rows[0];
        Assert.Equal("Alpha, \"Song\"", first.Title);
        Assert.Equal("A", first.Difficulty);
        Assert.Equal(12.9, first.NormalPred);
        Assert.Equal("皿\n連打", first.Features);
        Assert.Equal("alpha", first.UrlTag);
        Assert.True(first.InAc && first.InInf);
        Assert.Equal("Alpha INF", first.OfficialTitleInf);
        var second = snapshot.Rows[1];
        Assert.Null(second.EasyPred);
        Assert.Null(second.UrlTag);
        Assert.False(second.InAc);
        Assert.True(second.InInf);
        Assert.Equal("L", snapshot.Rows[2].Difficulty);
        Assert.Equal("gamma", snapshot.Rows[2].UrlTag);
    }

    public static IEnumerable<object[]> InvalidInputs()
    {
        yield return [DataJsCsv("chart_id,title\r\n1,A\r\n")];
        yield return [DataJs($"1,A,EXTRA,12,1,1,1,,,,,,{Url("alpha")},ac,")];
        yield return [DataJs($"1,A,ANOTHER,13,1,1,1,,,,,,{Url("alpha")},ac,")];
        yield return [DataJs($"1,A,ANOTHER,12,1,1,1,,,,,,{Url("alpha")},pc,")];
        yield return [DataJs($"1,A,ANOTHER,12,1,1,1,,,,,,{Url("alpha")},ac|ac,")];
        yield return [DataJs($"1,A,ANOTHER,12,x,1,1,,,,,,{Url("alpha")},ac,")];
        yield return [DataJs($"1,A,ANOTHER,12,1,1,1,,,,,,https://example.com/a,ac,")];
        yield return [DataJs($"1,A,ANOTHER,12,1,1,1,,,,,,{Url("alpha")},ac,", $"1,B,ANOTHER,12,1,1,1,,,,,,{Url("beta")},ac,")];
        yield return [DataJs($"1,A,ANOTHER,12,1,1,1,,,,,,{Url("alpha")},ac")];
        yield return [DataJs($"1,A\"x,ANOTHER,12,1,1,1,,,,,,{Url("alpha")},ac,")];
        yield return [Encoding.UTF8.GetBytes("var x = 1;")];
        yield return [DataJs($"1,A,ANOTHER,12,1,1,1,,,,,,{Url("alpha")},ac,").Concat(DataJs($"2,B,ANOTHER,11,1,1,1,,,,,,{Url("beta")},ac,")).ToArray()];
    }

    [Theory]
    [MemberData(nameof(InvalidInputs))]
    public void ParserRejectsUnexpectedContentAsAWhole(byte[] bytes) =>
        Assert.Throws<InvalidDataException>(() => CpiNextDataParser.Parse(bytes));

    [Fact]
    public void ImportMatchesByTagAndKeepsUnmatchedRows()
    {
        var snapshot = CpiNextDataParser.Parse(DataJs(
            $"10,Alpha Song,ANOTHER,12,12.1,12.6,13.0,,,,Alpha Song,33,{Url("alpha")},ac|inf,",
            "11,Alpha Song,HYPER,10,,,,,,,,,,ac|inf,",
            $"12,Beta,ANOTHER,12,11,11.5,12,,,,Beta,33,{Url("beta")},ac,",
            $"13,Missing,ANOTHER,12,11,11.5,12,,,,,,{Url("missing")},ac,",
            $"14,Beta,LEGGENDARIA,12,11,11.5,12,,,,,,{Url("beta", "X")},ac,",
            "15,Lonely,ANOTHER,12,,,,,,,,,,ac,"));
        var result = new PredImportService(Database, Backups).Import(snapshot, "data.js");
        Assert.Equal("PARTIAL", result.Status);
        Assert.Equal(6, result.Read);
        Assert.Equal(2, result.Matched);
        Assert.True(File.Exists(result.BackupPath));
        Assert.Equal(new[] { (12L, "LEVEL_MISMATCH"), (13L, "TAG_NOT_IN_MASTER"), (14L, "CHART_NOT_IN_MASTER"), (15L, "URL_MISSING") },
            result.UnmatchedRows.Select(r => (r.CpiChartId, r.Reason)).ToArray());
        Assert.Equal(1L, Scalar("SELECT COUNT(*) FROM pred_imports;"));
        Assert.Equal(6L, Scalar("SELECT COUNT(*) FROM pred_entries;"));
        // url空欄のHYPERは同じ曲名の行からtagを補い、DPではなくSPの譜面へ照合する。
        Assert.Equal(Scalar("SELECT chart_id FROM charts WHERE tag='alpha' AND play_style='SP' AND difficulty='H';"),
            Scalar("SELECT chart_id FROM pred_entries WHERE cpi_chart_id=11;"));
        Assert.Equal(12.6, Scalar("SELECT normal_pred FROM pred_entries WHERE cpi_chart_id=10;"));
        // ExecuteScalarはSQLのNULLをDBNull.Valueで返す。
        Assert.Equal(DBNull.Value, Scalar("SELECT normal_pred FROM pred_entries WHERE cpi_chart_id=11;"));
        Assert.Equal("PARTIAL", Scalar($"SELECT status FROM import_runs WHERE import_run_id={result.ImportRunId};"));
        Assert.Contains("\"line\":2", (string)Scalar("SELECT raw_row FROM pred_entries WHERE cpi_chart_id=10;")!);
    }

    [Fact]
    public void SameBytesAreUnchangedAndNewBytesAddAnImport()
    {
        var bytes = DataJs($"10,Alpha Song,ANOTHER,12,12.1,12.6,13.0,,,,,,{Url("alpha")},ac|inf,");
        var service = new PredImportService(Database, Backups);
        Assert.Equal("SUCCESS", service.Import(CpiNextDataParser.Parse(bytes)).Status);
        var again = service.Import(CpiNextDataParser.Parse(bytes));
        Assert.Equal("UNCHANGED", again.Status);
        Assert.Null(again.ImportRunId);
        Assert.Null(again.BackupPath);
        Assert.Single(Directory.GetFiles(Backups));
        var next = service.Import(CpiNextDataParser.Parse(DataJs($"10,Alpha Song,ANOTHER,12,12.2,12.7,13.1,,,,,,{Url("alpha")},ac|inf,")));
        Assert.Equal("SUCCESS", next.Status);
        Assert.Equal(2L, Scalar("SELECT COUNT(*) FROM pred_imports;"));
    }

    [Fact]
    public void AliasesAreRegisteredForInfinitasSourcesOnlyWhenUnambiguous()
    {
        Execute($"""
            INSERT INTO song_aliases(tag,alias_title,normalized_alias,source_name) VALUES
            ('beta','Taken','TAKEN','{LegacyInfinitasLogImporter.SourceSystem}');
            """);
        var result = new PredImportService(Database, Backups).Import(CpiNextDataParser.Parse(DataJs(
            // alpha：CPI表記「ALPHA-SONG」とINF表記を別名に。正式曲名と同じ表記は登録不要。
            $"10,ALPHA-SONG,ANOTHER,12,1,1,1,,,,Alpha Song,33,{Url("alpha")},ac|inf,Alpha Inf",
            // beta：他の曲（gamma）の正式曲名と同じ表記は登録しない。
            $"20,Gamma Pre,ANOTHER,11,1,1,1,,,,,,{Url("beta")},ac,",
            // 「Taken」はLEGACYでは既にbetaの別名。alphaへは上書きせず、REFLUXだけ登録する。
            $"21,Taken,HYPER,10,1,1,1,,,,,,{Url("alpha", "H")},ac,",
            // 同じ表記が複数tagに対応する場合は登録しない。
            $"30,Twin,ANOTHER,12,1,1,1,,,,,,{Url("alpha")},ac,",
            $"31,Twin,ANOTHER,11,1,1,1,,,,,,{Url("beta")},ac,")));
        var aliases = Rows("SELECT source_name,normalized_alias,tag FROM song_aliases WHERE note IS NOT NULL ORDER BY source_name,normalized_alias;");
        var legacy = LegacyInfinitasLogImporter.SourceSystem;
        var reflux = RefluxSessionTsvImporter.SourceSystem;
        Assert.Equal(new[]
        {
            $"{legacy}|{TitleNormalizer.Normalize("ALPHA-SONG")}|alpha", $"{legacy}|{TitleNormalizer.Normalize("Alpha Inf")}|alpha",
            $"{reflux}|{TitleNormalizer.Normalize("ALPHA-SONG")}|alpha", $"{reflux}|{TitleNormalizer.Normalize("Alpha Inf")}|alpha",
            $"{reflux}|{TitleNormalizer.Normalize("Taken")}|alpha",
        }.Order(StringComparer.Ordinal), aliases.Order(StringComparer.Ordinal));
        Assert.Equal(5, result.AliasesAdded);
        Assert.Equal("beta", Scalar($"SELECT tag FROM song_aliases WHERE source_name='{legacy}' AND normalized_alias='TAKEN';"));
        // 登録した別名はINFINITAS入力の照合で使われる。
        var resolved = new ChartResolver(Database).Resolve(new("Alpha Inf", "SPA", Level: 12, SourceName: reflux));
        Assert.True(resolved.IsResolved);
        Assert.Equal(Scalar("SELECT chart_id FROM charts WHERE tag='alpha' AND play_style='SP' AND difficulty='A';"), resolved.ChartId);
    }

    [Fact]
    public async Task FileImportDoesNotChangeTheInputAndRejectsUninitializedDatabase()
    {
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "data.js");
        var bytes = DataJs($"10,Alpha Song,ANOTHER,12,12.1,12.6,13.0,,,,,,{Url("alpha")},ac|inf,");
        await File.WriteAllBytesAsync(path, bytes);
        var result = await new PredImportService(Database, Backups).ImportFileAsync(path);
        Assert.Equal("SUCCESS", result.Status);
        Assert.Equal(bytes, await File.ReadAllBytesAsync(path));
        Assert.Equal(path, Scalar($"SELECT source_path FROM import_runs WHERE import_run_id={result.ImportRunId};"));

        var empty = new DatabaseInitializer(Path.Combine(directory, "empty.db"));
        using (var connection = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={empty.DatabasePath}")) connection.Open();
        await Assert.ThrowsAsync<InvalidOperationException>(() => new PredImportService(empty, Backups).ImportFileAsync(path));
    }

    private List<string> Rows(string sql)
    {
        using var connection = Database.OpenConnection();
        using var query = connection.CreateCommand();
        query.CommandText = sql;
        using var reader = query.ExecuteReader();
        var rows = new List<string>();
        while (reader.Read()) rows.Add(string.Join("|", Enumerable.Range(0, reader.FieldCount).Select(reader.GetValue)));
        return rows;
    }

    private object? Scalar(string sql)
    {
        using var connection = Database.OpenConnection();
        using var query = connection.CreateCommand();
        query.CommandText = sql;
        return query.ExecuteScalar();
    }

    private void Execute(string sql)
    {
        using var connection = Database.OpenConnection();
        using var query = connection.CreateCommand();
        query.CommandText = sql;
        query.ExecuteNonQuery();
    }

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        Directory.Delete(directory, recursive: true);
    }
}
