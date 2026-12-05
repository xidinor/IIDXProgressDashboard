using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using IIDXProgressDashboard.Database;
using IIDXProgressDashboard.Master;
using Microsoft.Data.Sqlite;
using Xunit;

namespace IIDXProgressDashboard.Tests.Master;

/// <summary>IIDX関連データを入力元とするマスター更新を、合成JSONだけで検証する。</summary>
public sealed class IidxDataTableMasterTests : IDisposable
{
    private readonly string directory = Path.Combine(Path.GetTempPath(), "IIDXProgressDashboard.Tests", Guid.NewGuid().ToString("N"));
    private DatabaseInitializer Database => new(Path.Combine(directory, "output.db"));
    private MasterUpdateService Service => new(Database, Path.Combine(directory, "backups"));

    public IidxDataTableMasterTests() => Database.Initialize();

    internal sealed record Row(long Id, string Tag, string Title, bool InAc, bool InInf, int[] SpLevels, int[]? SpNotes, int Version = 1);

    internal static Dictionary<string, byte[]> Fixture(params Row[] rows)
    {
        byte[] Json(object value) => JsonSerializer.SerializeToUtf8Bytes(value);
        var key = (Row r) => r.Id.ToString(System.Globalization.CultureInfo.InvariantCulture);
        return new()
        {
            ["title.json"] = Json(rows.ToDictionary(key, r => r.Title)),
            ["textage-tag.json"] = Json(rows.ToDictionary(key, r => r.Tag)),
            ["song-info.json"] = Json(rows.ToDictionary(key, r => new { artist = "artist", genre = "genre", version = r.Version })),
            ["chart-info.json"] = Json(rows.ToDictionary(key, r => r.SpNotes is null
                ? (object)new { in_ac = r.InAc, in_inf = r.InInf, level = new { sp = r.SpLevels, dp = new int[5] } }
                : new { bpm = 150, in_ac = r.InAc, in_inf = r.InInf, level = new { sp = r.SpLevels, dp = new int[5] },
                    notes = new { sp = r.SpNotes, dp = new int[5] } })),
            ["version.json"] = Json(new[] { "1st style", "substream", "2nd style" })
        };
    }

    // AC改訂譜面とINFINITAS旧譜面を別tagで持つ構成（DEEP ROAR型）を含める。
    private static readonly Row InfOld = new(1315, "deeproar", "DEEP ROAR", false, true, [0, 0, 7, 9, 0], [0, 0, 726, 976, 0]);
    private static readonly Row AcNew = new(1361, "dproar30", "DEEP ROAR", true, false, [0, 0, 7, 11, 0], [0, 0, 726, 1387, 0]);
    private static readonly Row CsOnly = new(1, "20nov1st", "2O,November", false, false, [0, 0, 5, 7, 0], [0, 0, 301, 370, 0], -1);

    private static IidxDataTableMasterSnapshot Parse(params Row[] rows) =>
        new IidxDataTableMasterProvider().Parse(Fixture(rows), DateTimeOffset.UtcNow);

    [Fact]
    public void ParseKeepsSeparateTagsAndAvailabilityPerSong()
    {
        var snapshot = Parse(InfOld, AcNew, CsOnly);
        Assert.Equal(new[] { "20nov1st", "deeproar", "dproar30" }, snapshot.Songs.Select(s => s.Tag));
        var inf = snapshot.Songs.Single(s => s.Tag == "deeproar");
        Assert.Equal((false, true), (inf.InAc!.Value, inf.InInf!.Value));
        Assert.Equal("substream", inf.VersionName);
        Assert.Equal("CS", snapshot.Songs.Single(s => s.Tag == "20nov1st").VersionName);
        Assert.Equal(9, snapshot.Charts.Single(c => c.Tag == "deeproar" && c.Difficulty == "A").Level);
        Assert.Equal(1387, snapshot.Charts.Single(c => c.Tag == "dproar30" && c.Difficulty == "A").TotalNotes);
        // AC/INFのどちらにも無い曲は旧段階の可能性があるため、levelを照合条件にしない。
        Assert.All(snapshot.Charts.Where(c => c.Tag == "20nov1st"), c => Assert.Null(c.Level));
        Assert.Contains(snapshot.Diagnostics, d => d.Code == "LEVEL_SCALE_UNVERIFIED" && d.Tag == "20nov1st");
        Assert.Equal(5, snapshot.Files.Count);
    }

    [Fact]
    public void ExcludedTagsAndMissingNotesAreDiagnosedNotGuessed()
    {
        var snapshot = Parse(InfOld, new(2, "firstemo", "first emotion", false, false, [0, 3, 0, 0, 0], [0, 100, 0, 0, 0]),
            new(3, "newsong", "New Song", true, true, [0, 0, 8, 10, 0], null));
        Assert.DoesNotContain(snapshot.Songs, s => s.Tag == "firstemo");
        Assert.Contains(snapshot.Diagnostics, d => d.Code == "NON_PLAYABLE_EXCLUDED" && d.Tag == "firstemo");
        Assert.Contains(snapshot.Diagnostics, d => d.Code == "NOTES_MISSING" && d.Tag == "newsong");
        Assert.All(snapshot.Charts.Where(c => c.Tag == "newsong"), c => Assert.Null(c.TotalNotes));
        Assert.Equal(2, snapshot.Charts.Count(c => c.Tag == "newsong"));
    }

    [Theory]
    [InlineData("idMismatch")]
    [InlineData("duplicateTag")]
    [InlineData("levelOutOfRange")]
    [InlineData("flagNotBoolean")]
    [InlineData("missingFile")]
    [InlineData("unknownVersion")]
    [InlineData("leadingZeroId")]
    public void InvalidInputIsRejectedAsWhole(string kind)
    {
        var data = kind switch
        {
            "duplicateTag" => Fixture(InfOld, AcNew with { Tag = "deeproar" }),
            "levelOutOfRange" => Fixture(InfOld with { SpLevels = [0, 0, 7, 13, 0] }),
            "unknownVersion" => Fixture(InfOld with { Version = 3 }),
            _ => Fixture(InfOld, AcNew)
        };
        switch (kind)
        {
            case "idMismatch": data["title.json"] = Encoding.UTF8.GetBytes("{\"1315\":\"DEEP ROAR\"}"); break;
            case "flagNotBoolean":
                data["chart-info.json"] = Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(data["chart-info.json"]).Replace("\"in_ac\":false", "\"in_ac\":0"));
                break;
            case "missingFile": data.Remove("version.json"); break;
            case "leadingZeroId":
                data["textage-tag.json"] = Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(data["textage-tag.json"]).Replace("\"1315\"", "\"01315\""));
                break;
        }
        Assert.Throws<InvalidDataException>(() => new IidxDataTableMasterProvider().Parse(data, DateTimeOffset.UtcNow));
    }

    [Fact]
    public async Task SwitchingFromTextageKeepsChartIdsAndReportsDifferencesWithoutRemoving()
    {
        // 旧入力元（Textage直接解析）で所有したA・Bと、由来不明のexternalがある状態から切り替える。
        await Service.ApplyAsync(await Service.PrepareAsync(_ => Task.FromResult(TextageSnapshot("deeproar", "gone"))));
        Execute("INSERT INTO songs(tag,title,normalized_title) VALUES ('external','outside','OUTSIDE');");
        Execute("""
            INSERT INTO play_history(chart_id,played_at,clear_lamp,score,miss_count,source_system,source_record_key,import_run_id)
            SELECT chart_id,'2026-01-01T00:00:00Z',4,1500,3,'synthetic','1',1 FROM charts WHERE tag='deeproar' AND difficulty='A';
            """);
        var chartId = Scalar("SELECT chart_id FROM charts WHERE tag='deeproar' AND play_style='SP' AND difficulty='A';");

        var plan = await Service.PrepareIidxDataTableAsync(_ => Task.FromResult(Parse(InfOld, AcNew)));
        Assert.Equal(IidxDataTableMasterSnapshot.ScopeName, plan.Scope);
        // 旧入力元が所有した曲は欠落候補として提示し、所有していないexternalは監査一覧だけに出す。
        Assert.Equal(new[] { "gone" }, plan.MissingSongs);
        Assert.Equal(new[] { "external" }, plan.UncoveredSongs);
        Assert.Equal(new MasterTitleChange("deeproar", "deeproar", "DEEP ROAR"), Assert.Single(plan.TitleChanges));

        var result = await Service.ApplyAsync(plan);
        Assert.Equal(0, result.SongsDeactivated);
        Assert.Equal(chartId, Scalar("SELECT chart_id FROM charts WHERE tag='deeproar' AND play_style='SP' AND difficulty='A';"));
        Assert.Equal(1L, Scalar("SELECT COUNT(*) FROM play_history h JOIN charts c USING(chart_id) WHERE c.tag='deeproar' AND h.score=1500;"));
        Assert.Equal(1L, Scalar("SELECT in_inf FROM songs WHERE tag='deeproar';"));
        Assert.Equal(0L, Scalar("SELECT in_ac FROM songs WHERE tag='deeproar';"));
        Assert.Equal(1L, Scalar("SELECT in_ac FROM songs WHERE tag='dproar30';"));
        Assert.Equal(1L, Scalar("SELECT is_active FROM songs WHERE tag='gone';"));
        Assert.Equal(1L, Scalar("SELECT is_active FROM songs WHERE tag='external';"));
        Assert.Equal(DBNull.Value, Scalar("SELECT in_ac FROM songs WHERE tag='external';"));
        Assert.Equal(IidxDataTableMasterSnapshot.ScopeName, Scalar("SELECT source_name FROM import_runs WHERE status='SUCCESS' ORDER BY import_run_id DESC LIMIT 1;"));

        // 確認後にだけ、旧入力元から引き継いだ所有範囲の欠落を無効化する。
        var confirmed = await Service.ApplyAsync(await Service.PrepareIidxDataTableAsync(_ => Task.FromResult(Parse(InfOld, AcNew))), confirmMissing: true);
        Assert.Equal(1, confirmed.SongsDeactivated);
        Assert.Equal(0L, Scalar("SELECT is_active FROM songs WHERE tag='gone';"));
        Assert.Equal(1L, Scalar("SELECT is_active FROM songs WHERE tag='external';"));
        Assert.Null(Scalar("PRAGMA foreign_key_check;"));
    }

    [Fact]
    public async Task UnverifiedLevelKeepsExistingVerifiedValueButVerifiedLevelOverwrites()
    {
        // Textage直接解析（flagで12段階を確認済み）のlevel=9を持つ状態から、IDTへ切り替える。
        await Service.ApplyAsync(await Service.PrepareAsync(_ => Task.FromResult(TextageSnapshot("20nov1st", "deeproar"))));
        Execute("UPDATE charts SET level=3 WHERE tag='deeproar';");
        var plan = await Service.PrepareIidxDataTableAsync(_ => Task.FromResult(Parse(CsOnly, InfOld)));
        Assert.True(plan.Charts.Single(c => c.Tag == "20nov1st" && c.Difficulty == "A").PreserveExistingLevel);
        await Service.ApplyAsync(plan);
        // AC/INFに無い曲：IDTの値は段階不明なので既存の検証済み値を残す。新規の譜面はNULL。
        Assert.Equal(9L, Scalar("SELECT level FROM charts WHERE tag='20nov1st' AND play_style='SP' AND difficulty='A';"));
        Assert.Equal(DBNull.Value, Scalar("SELECT level FROM charts WHERE tag='20nov1st' AND play_style='SP' AND difficulty='H';"));
        Assert.Equal(370L, Scalar("SELECT total_notes FROM charts WHERE tag='20nov1st' AND play_style='SP' AND difficulty='A';"));
        // 収録曲：IDTの値で更新する。
        Assert.Equal(9L, Scalar("SELECT level FROM charts WHERE tag='deeproar' AND play_style='SP' AND difficulty='A';"));
    }

    [Fact]
    public async Task SourceWithoutAvailabilityDoesNotEraseFlags()
    {
        await Service.ApplyAsync(await Service.PrepareIidxDataTableAsync(_ => Task.FromResult(Parse(InfOld))));
        await Service.ApplyAsync(await Service.PrepareAsync(_ => Task.FromResult(TextageSnapshot("deeproar"))));
        Assert.Equal(1L, Scalar("SELECT in_inf FROM songs WHERE tag='deeproar';"));
        Assert.Equal(0L, Scalar("SELECT in_ac FROM songs WHERE tag='deeproar';"));
        Assert.Equal("TEXTAGE_ACTBL_CATALOG_V1", Scalar("SELECT source_name FROM import_runs WHERE status='SUCCESS' ORDER BY import_run_id DESC LIMIT 1;"));
    }

    [Fact]
    public async Task CallerMutationAfterParseCannotChangeApprovedInput()
    {
        var data = Fixture(InfOld);
        var snapshot = new IidxDataTableMasterProvider().Parse(data, DateTimeOffset.UtcNow);
        // 呼出し側の元バイト列を壊しても、内部複製から再解析して同じ候補を得る。
        Array.Clear(data["title.json"]);
        var plan = await Service.PrepareIidxDataTableAsync(_ => Task.FromResult(snapshot));
        await Service.ApplyAsync(plan);
        Assert.Equal("DEEP ROAR", Scalar("SELECT title FROM songs WHERE tag='deeproar';"));
    }

    [Fact]
    public async Task AcquisitionFailureRecordsFailedRunUnderIidxDataTableSource()
    {
        await Assert.ThrowsAsync<HttpRequestException>(() => Service.PrepareIidxDataTableAsync(_ => throw new HttpRequestException("synthetic")));
        Assert.Equal("FAILED", Scalar("SELECT status FROM import_runs ORDER BY import_run_id DESC LIMIT 1;"));
        Assert.Equal(IidxDataTableMasterSnapshot.ScopeName, Scalar("SELECT source_name FROM import_runs ORDER BY import_run_id DESC LIMIT 1;"));
        Assert.Equal(0L, Scalar("SELECT COUNT(*) FROM songs;"));
    }

    [Fact]
    public async Task FetchReadsEveryFileTwiceAndRejectsChangingInput()
    {
        var stable = new Handler(Fixture(InfOld), change: false);
        using (var client = new HttpClient(stable))
            Assert.Single((await new IidxDataTableMasterProvider().FetchAsync(client)).Songs);
        Assert.Equal(10, stable.Count);
        using var changing = new HttpClient(new Handler(Fixture(InfOld), change: true));
        await Assert.ThrowsAsync<InvalidDataException>(() => new IidxDataTableMasterProvider().FetchAsync(changing));
    }

    [Fact]
    public async Task LocalReadDoesNotModifyOriginalFiles()
    {
        var input = Path.Combine(directory, "input");
        Directory.CreateDirectory(input);
        foreach (var (name, bytes) in Fixture(InfOld, AcNew)) File.WriteAllBytes(Path.Combine(input, name), bytes);
        var before = Directory.GetFiles(input).ToDictionary(p => p, File.ReadAllBytes);
        var snapshot = await new IidxDataTableMasterProvider().ReadLocalAsync(input);
        Assert.Equal(2, snapshot.Songs.Count);
        Assert.All(before, p => Assert.Equal(p.Value, File.ReadAllBytes(p.Key)));
        File.Delete(Path.Combine(input, "song-info.json"));
        await Assert.ThrowsAsync<FileNotFoundException>(() => new IidxDataTableMasterProvider().ReadLocalAsync(input));
    }

    private static MasterSnapshot TextageSnapshot(params string[] tags)
    {
        string Quote(string value) => JsonSerializer.Serialize(value);
        return TextageMasterParserTests.Parse(new Dictionary<string, string>
        {
            ["titletbl.js"] = "titletbl={" + string.Join(",", tags.Select(t => $"{Quote(t)}:[1,1,0,'genre','artist',{Quote(t)}]")) + "};",
            ["scrlist.js"] = "vertbl=['CS','1st'];",
            ["actbl.js"] = "actbl={" + string.Join(",", tags.Select(t => $"{Quote(t)}:[1,0,0,0,0,0,0,0,0,9,7,0,0,0,0,0,0,0,0,0,0,0,0]")) + "};",
            ["datatbl.js"] = "datatbl={" + string.Join(",", tags.Select(t => $"{Quote(t)}:[0,0,0,0,976,0,0,0,0,0,0,'120']")) + "};"
        });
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

    private sealed class Handler(Dictionary<string, byte[]> files, bool change) : HttpMessageHandler
    {
        public int Count { get; private set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Count++;
            var bytes = files[Path.GetFileName(request.RequestUri!.AbsolutePath)];
            // 2巡目の途中で配信内容が変わった状況を再現する。
            if (change && Count > files.Count) bytes = [.. bytes, (byte)' '];
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) });
        }
    }

    public void Dispose() { SqliteConnection.ClearAllPools(); if (Directory.Exists(directory)) Directory.Delete(directory, true); }
}
