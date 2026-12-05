using System.Collections.ObjectModel;
using System.Globalization;
using System.Net.Http;
using System.Text;
using System.Text.Json;

namespace IIDXProgressDashboard.Master;

public sealed record IidxDataTableMasterFile(string Name, string Url, string Sha256, int ByteLength);

/// <summary>IIDX関連データから作った検証済みマスター候補。生成はProviderに限定する。</summary>
/// <remarks>
/// 元入力のバイト列を内部で複製保持し、MasterUpdateServiceが反映前に再解析して一致を確認する。
/// 呼出し側が配列を後から書き換えても、承認済みの候補は変わらない。
/// </remarks>
public sealed class IidxDataTableMasterSnapshot
{
    public const string ScopeName = "IIDX_DATA_TABLE_TEXTAGE_V1";
    internal const string CurrentParserVersion = "1";

    public IReadOnlyList<MasterSong> Songs { get; }
    public IReadOnlyList<MasterChart> Charts { get; }
    public IReadOnlyList<MasterDiagnostic> Diagnostics { get; }
    public IReadOnlyList<IidxDataTableMasterFile> Files { get; }
    public DateTimeOffset AcquiredAt { get; }
    public string Scope => ScopeName;
    public string ParserVersion => CurrentParserVersion;
    internal IReadOnlyDictionary<string, byte[]> Content { get; }

    internal IidxDataTableMasterSnapshot(IEnumerable<MasterSong> songs, IEnumerable<MasterChart> charts,
        IEnumerable<MasterDiagnostic> diagnostics, IReadOnlyDictionary<string, byte[]> content, Uri baseUri, DateTimeOffset acquiredAt)
    {
        Songs = Array.AsReadOnly(songs.ToArray());
        Charts = Array.AsReadOnly(charts.ToArray());
        Diagnostics = Array.AsReadOnly(diagnostics.ToArray());
        Content = new ReadOnlyDictionary<string, byte[]>(IidxDataTableMasterProvider.FileNames.ToDictionary(
            name => name, name => content[name].ToArray(), StringComparer.Ordinal));
        Files = Array.AsReadOnly(IidxDataTableMasterProvider.FileNames.Select(name => new IidxDataTableMasterFile(name,
            new Uri(baseUri, name).AbsoluteUri, IidxDataTableProvider.Hash(Content[name]), Content[name].Length)).ToArray());
        AcquiredAt = acquiredAt;
    }
}

/// <summary>
/// IIDX関連データ（chinimuruhi/IIDX-Data-Table）のtextage系JSONから楽曲・譜面マスター候補を作る。
/// </summary>
/// <remarks>
/// <para>all.jsonは配信時点で大半の行がtitle等を欠くため使わず、ID共通の個別ファイルを結合する。</para>
/// <para>曲の識別は既存と同じTextage tag。外部IDは結合用で、DBの主キーにしない。</para>
/// <para>収録フラグ（in_ac/in_inf）は曲単位。譜面単位の収録はCPI:Next側で扱う。</para>
/// </remarks>
public sealed class IidxDataTableMasterProvider
{
    public const int MaximumBytes = 8 * 1024 * 1024;
    public static Uri BaseUri { get; } = new("https://chinimuruhi.github.io/IIDX-Data-Table/textage/");
    internal static readonly string[] FileNames = ["title.json", "textage-tag.json", "song-info.json", "chart-info.json", "version.json"];
    private static readonly string[] Difficulties = ["B", "N", "H", "A", "L"];

    public async Task<IidxDataTableMasterSnapshot> ReadLocalAsync(string directory, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        var content = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        foreach (var name in FileNames)
        {
            var path = Path.Combine(Path.GetFullPath(directory), name);
            var info = new FileInfo(path);
            if (!info.Exists) throw new FileNotFoundException($"必須ファイル不足: {name}", path);
            if (info.Length is 0 or > MaximumBytes) throw new InvalidDataException($"{name}: 入力サイズが不正です。");
            // 原本は読取専用で開き、書き込みを伴う共有を拒否する。
            await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            using var buffer = new MemoryStream();
            await stream.CopyToAsync(buffer, cancellationToken).ConfigureAwait(false);
            content.Add(name, buffer.ToArray());
        }
        return await Task.Run(() => Parse(content, DateTimeOffset.UtcNow, cancellationToken), cancellationToken).ConfigureAwait(false);
    }

    // HttpClientの寿命は呼出し側が管理する。合成HttpMessageHandlerで通信境界をテストできる。
    public async Task<IidxDataTableMasterSnapshot> FetchAsync(HttpClient client, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(client);
        var content = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        foreach (var name in FileNames)
            content.Add(name, await IidxDataTableProvider.ReadAsync(client, new Uri(BaseUri, name), cancellationToken).ConfigureAwait(false));
        // 配信元に一式のrevision保証がないため、全ファイルを再取得し同じバイト列か検証する。
        foreach (var name in FileNames)
        {
            var repeated = await IidxDataTableProvider.ReadAsync(client, new Uri(BaseUri, name), cancellationToken).ConfigureAwait(false);
            if (!content[name].AsSpan().SequenceEqual(repeated))
                throw new InvalidDataException($"{name}: 取得中に配信データが変化しました。反映しません。");
        }
        return await Task.Run(() => Parse(content, DateTimeOffset.UtcNow, cancellationToken), cancellationToken).ConfigureAwait(false);
    }

    /// <summary>全入力が有効なときだけ候補を返す。一部の不正行を飛ばして部分候補にしない。</summary>
    public IidxDataTableMasterSnapshot Parse(IReadOnlyDictionary<string, byte[]> content, DateTimeOffset acquiredAt,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(content);
        foreach (var name in FileNames)
        {
            if (!content.TryGetValue(name, out var bytes)) throw new InvalidDataException($"必須ファイル不足: {name}");
            if (bytes.Length is 0 or > MaximumBytes) throw new InvalidDataException($"{name}: 入力サイズが不正です。");
        }
        var titles = ReadDictionary("title.json", content, cancellationToken);
        var tags = ReadDictionary("textage-tag.json", content, cancellationToken);
        var songInfo = ReadDictionary("song-info.json", content, cancellationToken);
        var chartInfo = ReadDictionary("chart-info.json", content, cancellationToken);
        var versions = ReadVersions(content["version.json"]);
        var ids = titles.Keys.ToHashSet();
        if (!ids.SetEquals(tags.Keys) || !ids.SetEquals(songInfo.Keys) || !ids.SetEquals(chartInfo.Keys))
            throw new InvalidDataException("曲名・tag・楽曲情報・譜面情報のID集合が一致しません。");

        var diagnostics = new List<MasterDiagnostic>();
        var songs = new List<MasterSong>();
        var charts = new List<MasterChart>();
        var seenTags = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (var id in ids.Order())
        {
            cancellationToken.ThrowIfCancellationRequested();
            var context = $"id={id.ToString(CultureInfo.InvariantCulture)}";
            var tag = RequiredString(tags[id], context + ":tag");
            if (tag != tag.Trim()) throw new InvalidDataException($"{context}: tagの前後空白は許可しません。");
            // 別IDが同じtagを指すと、songs.tagへの対応が一意にならない。
            if (!seenTags.TryAdd(tag, id)) throw new InvalidDataException($"{context}: tag {tag} がID={seenTags[tag]}と重複しています。");
            var title = RequiredString(titles[id], context + ":title").Trim();
            var info = RequiredObject(songInfo[id], context + ":song-info");
            var artist = RequiredString(info, "artist", context, allowEmpty: true);
            var genre = RequiredString(info, "genre", context, allowEmpty: true);
            var version = RequiredInt(info, "version", context);
            if (version < -1 || version >= versions.Count) throw new InvalidDataException($"{context}: 未知version {version}");
            var chart = RequiredObject(chartInfo[id], context + ":chart-info");
            var inAc = RequiredBool(chart, "in_ac", context);
            var inInf = RequiredBool(chart, "in_inf", context);
            // 除外tagも上の構造検証を通してから外す。不正行の黙示スキップを防ぐ。
            var excluded = MasterExclusions.Reason(tag);
            if (excluded is not null)
            {
                diagnostics.Add(new(MasterExclusions.DiagnosticCode, "song-info.json", tag, excluded));
                continue;
            }
            var levels = StyleArrays(chart, "level", context, required: true, maximum: 12)!;
            var notes = StyleArrays(chart, "notes", context, required: false, maximum: int.MaxValue);
            if (notes is null) diagnostics.Add(new("NOTES_MISSING", "chart-info.json", tag, "notesがありません。総ノーツ数はNULLとします。"));
            // IDT -1はCS専用。versionの名前はversion.jsonの配列順。
            songs.Add(new(tag, title, artist, genre, version >= 0 ? versions[version] : "CS", version, inAc, inInf));
            foreach (var (style, index) in new[] { ("SP", 0), ("DP", 1) })
            {
                for (var difficulty = 0; difficulty < Difficulties.Length; difficulty++)
                {
                    var level = levels[index][difficulty];
                    var count = notes?[index][difficulty] ?? 0;
                    if (level == 0 && count == 0) continue;
                    // IDTはTextageの12段階flagを持たない。AC/INFのどちらにも無い曲は旧段階の値を
                    // 12段階として保存しないようlevelをNULLにする。ただし既存DBの検証済みlevel
                    // （Textage直接解析時にflagで確認した値）は反映時に残す。
                    int? stored = level > 0 && (inAc || inInf) ? level : null;
                    var unverified = level > 0 && stored is null;
                    if (unverified)
                        diagnostics.Add(new("LEVEL_SCALE_UNVERIFIED", "chart-info.json", tag, $"{style}{Difficulties[difficulty]} level={level}"));
                    charts.Add(new(tag, style, Difficulties[difficulty], stored, count > 0 ? count : null, unverified));
                }
            }
        }
        if (songs.Count == 0 || charts.Count == 0) throw new InvalidDataException("曲・譜面候補が空です。");
        cancellationToken.ThrowIfCancellationRequested();
        return new(songs.OrderBy(s => s.Tag, StringComparer.Ordinal),
            charts.OrderBy(c => c.Tag, StringComparer.Ordinal).ThenBy(c => c.PlayStyle, StringComparer.Ordinal)
                .ThenBy(c => Array.IndexOf(Difficulties, c.Difficulty)),
            diagnostics, content, BaseUri, acquiredAt);
    }

    private static Dictionary<long, JsonElement> ReadDictionary(string name, IReadOnlyDictionary<string, byte[]> content, CancellationToken token)
    {
        using var json = JsonDocument.Parse(Decode(name, content[name]));
        if (json.RootElement.ValueKind != JsonValueKind.Object) throw new InvalidDataException($"{name}: ID辞書が必要です。");
        var entries = new Dictionary<long, JsonElement>();
        foreach (var property in json.RootElement.EnumerateObject())
        {
            token.ThrowIfCancellationRequested();
            // JSONのキーは文字列だがIDは整数。先頭ゼロ・符号・重複キーを拒否する。
            if (!long.TryParse(property.Name, NumberStyles.None, CultureInfo.InvariantCulture, out var id) ||
                id.ToString(CultureInfo.InvariantCulture) != property.Name || !entries.TryAdd(id, property.Value.Clone()))
                throw new InvalidDataException($"{name}: 外部楽曲IDが不正または重複しています。");
        }
        if (entries.Count == 0) throw new InvalidDataException($"{name}: 空の入力は反映できません。");
        return entries;
    }

    private static List<string> ReadVersions(byte[] bytes)
    {
        using var json = JsonDocument.Parse(Decode("version.json", bytes));
        if (json.RootElement.ValueKind != JsonValueKind.Array) throw new InvalidDataException("version.json: 配列が必要です。");
        var result = json.RootElement.EnumerateArray().Select(e => RequiredString(e, "version.json")).ToList();
        if (result.Count == 0) throw new InvalidDataException("version.json: 空です。");
        return result;
    }

    // [SP, DP]それぞれ[B,N,H,A,L]の非負整数5件。
    private static int[][]? StyleArrays(JsonElement chart, string property, string context, bool required, int maximum)
    {
        if (!chart.TryGetProperty(property, out var value))
            return required ? throw new InvalidDataException($"{context}: {property}がありません。") : null;
        if (value.ValueKind != JsonValueKind.Object) throw new InvalidDataException($"{context}: {property}の構造が不正です。");
        var result = new int[2][];
        foreach (var (style, index) in new[] { ("sp", 0), ("dp", 1) })
        {
            if (!value.TryGetProperty(style, out var array) || array.ValueKind != JsonValueKind.Array || array.GetArrayLength() != 5)
                throw new InvalidDataException($"{context}: {property}.{style}は5要素の配列が必要です。");
            result[index] = array.EnumerateArray().Select(e => e.ValueKind == JsonValueKind.Number && e.TryGetInt32(out var n) && n >= 0 && n <= maximum
                ? n : throw new InvalidDataException($"{context}: {property}.{style}の値が範囲外です。")).ToArray();
        }
        return result;
    }

    private static string Decode(string name, byte[] bytes)
    {
        try { return new UTF8Encoding(false, true).GetString(bytes); }
        catch (DecoderFallbackException error) { throw new InvalidDataException($"{name}: UTF-8として読めません。", error); }
    }

    private static JsonElement RequiredObject(JsonElement element, string context) =>
        element.ValueKind == JsonValueKind.Object ? element : throw new InvalidDataException($"{context}: objectが必要です。");

    private static string RequiredString(JsonElement element, string context) =>
        element.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(element.GetString())
            ? element.GetString()! : throw new InvalidDataException($"{context}: 空でない文字列が必要です。");

    private static string RequiredString(JsonElement owner, string property, string context, bool allowEmpty) =>
        owner.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String &&
        (allowEmpty || !string.IsNullOrWhiteSpace(value.GetString()))
            ? value.GetString()!.Trim() : throw new InvalidDataException($"{context}: {property}は文字列が必要です。");

    private static int RequiredInt(JsonElement owner, string property, string context) =>
        owner.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number)
            ? number : throw new InvalidDataException($"{context}: {property}は整数が必要です。");

    private static bool RequiredBool(JsonElement owner, string property, string context) =>
        owner.TryGetProperty(property, out var value) && value.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? value.GetBoolean() : throw new InvalidDataException($"{context}: {property}は真偽値が必要です。");
}
