using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace IIDXProgressDashboard.Pred;

/// <summary>CPI:Next data.js の1行。値は元のCSVのまま保持し、解釈済みの値を併せて持つ。</summary>
public sealed record CpiNextRow(int LineNumber, long CpiChartId, string Title, string Difficulty, int OriginalLevel,
    double? EasyPred, double? NormalPred, double? HardPred, string? Features, bool InAc, bool InInf,
    string? OfficialTitle, string? OfficialTitleInf, string? Url, string? UrlTag, IReadOnlyDictionary<string, string> Raw);

public sealed record CpiNextSnapshot(IReadOnlyList<CpiNextRow> Rows, string? FeatureDataId, string Sha256);

/// <summary>
/// CPI:Next がページ表示時に配信する data.js（<c>window.__CSV_BUNDLE__ = "&lt;CSV&gt;";</c>）を解析する。
/// </summary>
/// <remarks>
/// <para>JavaScriptは実行しない。代入された文字列リテラルだけをJSON文字列として復号し、RFC 4180のCSVとして読む。</para>
/// <para>列の構成・難易度・収録区分・数値のどれかが想定外なら全体を拒否する（一部の行だけを取り込まない）。</para>
/// </remarks>
public static class CpiNextDataParser
{
    public const int MaximumBytes = 16 * 1024 * 1024;
    public static readonly string[] Columns =
    [
        "chart_id", "title", "difficulty", "original_level", "easy_pred_skill", "calibrated_pred_skill", "hard_pred_skill",
        "features", "bpm_min", "bpm_max", "official_title", "official_version", "url", "platforms", "official_title_inf"
    ];
    private static readonly Regex BundleStart = new(@"window\.__CSV_BUNDLE__\s*=\s*""",
        RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
    private static readonly Regex FeatureId = new(@"window\.__FEATURE_DATA_ID__\s*=\s*""([^""\\]*)""\s*;",
        RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
    // https://textage.cc/score/<版>/<tag>.html?1<譜面>... 版には s（substream）等の数字以外もある。
    private static readonly Regex TextageUrl = new(@"^https://textage\.cc/score/[^/]+/([^/.?#]+)\.html\?1[NHAXB]",
        RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

    public static CpiNextSnapshot Parse(byte[] bytes)
    {
        ArgumentNullException.ThrowIfNull(bytes);
        if (bytes.Length is 0 or > MaximumBytes) throw new InvalidDataException("data.jsのサイズが不正です。");
        string text;
        try { text = new UTF8Encoding(false, true).GetString(bytes); }
        catch (DecoderFallbackException error) { throw new InvalidDataException("data.jsをUTF-8として読めません。", error); }
        var matches = BundleStart.Matches(text);
        if (matches.Count != 1) throw new InvalidDataException("data.jsに __CSV_BUNDLE__ の代入が1つだけ必要です。");
        // 1MB超の文字列リテラルを正規表現で囲むとバックトラックが重いため、閉じ引用符は1文字ずつ探す。
        var start = matches[0].Index + matches[0].Length - 1;
        var end = start + 1;
        while (end < text.Length && text[end] != '"') end += text[end] == '\\' ? 2 : 1;
        if (end >= text.Length) throw new InvalidDataException("__CSV_BUNDLE__ の文字列が閉じていません。");
        string csv;
        try { csv = JsonSerializer.Deserialize<string>(text.AsSpan(start, end - start + 1)) ?? throw new InvalidDataException("CSVが空です。"); }
        catch (JsonException error) { throw new InvalidDataException("__CSV_BUNDLE__ の文字列を復号できません。", error); }
        var feature = FeatureId.Match(text);
        var records = ReadCsv(csv);
        if (records.Count < 2) throw new InvalidDataException("CSVにデータ行がありません。");
        if (!records[0].SequenceEqual(Columns))
            throw new InvalidDataException("CSVの列構成が想定と異なります: " + string.Join(",", records[0]));
        var rows = new List<CpiNextRow>();
        var ids = new HashSet<long>();
        for (var i = 1; i < records.Count; i++)
        {
            var record = records[i];
            var line = i + 1;
            if (record.Count != Columns.Length) throw new InvalidDataException($"{line}行目: 列数が{record.Count}です。");
            var raw = Columns.Zip(record).ToDictionary(p => p.First, p => p.Second, StringComparer.Ordinal);
            if (!long.TryParse(raw["chart_id"], NumberStyles.None, CultureInfo.InvariantCulture, out var id) || !ids.Add(id))
                throw new InvalidDataException($"{line}行目: chart_idが不正または重複しています。");
            var difficulty = raw["difficulty"] switch
            {
                "BEGINNER" => "B", "NORMAL" => "N", "HYPER" => "H", "ANOTHER" => "A", "LEGGENDARIA" => "L",
                var other => throw new InvalidDataException($"{line}行目: 未知のdifficulty {other}")
            };
            if (!int.TryParse(raw["original_level"], NumberStyles.None, CultureInfo.InvariantCulture, out var level) || level is < 1 or > 12)
                throw new InvalidDataException($"{line}行目: original_levelが不正です。");
            var platforms = raw["platforms"].Split('|');
            if (platforms.Length == 0 || platforms.Any(p => p is not ("ac" or "inf")) || platforms.Distinct().Count() != platforms.Length)
                throw new InvalidDataException($"{line}行目: platformsが不正です。");
            var url = Empty(raw["url"]);
            string? tag = null;
            if (url is not null)
            {
                var match = TextageUrl.Match(url);
                if (!match.Success) throw new InvalidDataException($"{line}行目: urlからTextage tagを読めません。");
                tag = match.Groups[1].Value;
            }
            if (string.IsNullOrWhiteSpace(raw["title"])) throw new InvalidDataException($"{line}行目: titleが空です。");
            rows.Add(new(line, id, raw["title"], difficulty, level, Number(raw["easy_pred_skill"], line),
                Number(raw["calibrated_pred_skill"], line), Number(raw["hard_pred_skill"], line), Empty(raw["features"]),
                platforms.Contains("ac"), platforms.Contains("inf"), Empty(raw["official_title"]), Empty(raw["official_title_inf"]),
                url, tag, raw));
        }
        return new(rows.AsReadOnly(), feature.Success ? feature.Groups[1].Value : null, Convert.ToHexString(SHA256.HashData(bytes)));
    }

    private static string? Empty(string value) => string.IsNullOrWhiteSpace(value) ? null : value;

    private static double? Number(string value, int line)
    {
        if (string.IsNullOrEmpty(value)) return null;
        return double.TryParse(value, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var number) && double.IsFinite(number)
            ? number : throw new InvalidDataException($"{line}行目: Pred値が数値ではありません。");
    }

    // RFC 4180：カンマ区切り、ダブルクォートで囲んだ値の中ではカンマ・改行を含み、"" は " を表す。行末はCRLFまたはLF。
    internal static List<List<string>> ReadCsv(string csv)
    {
        var records = new List<List<string>>();
        var record = new List<string>();
        var field = new StringBuilder();
        var quoted = false;
        var fieldStarted = false;
        for (var i = 0; i < csv.Length; i++)
        {
            var c = csv[i];
            if (quoted)
            {
                if (c == '"')
                {
                    if (i + 1 < csv.Length && csv[i + 1] == '"') { field.Append('"'); i++; }
                    else quoted = false;
                }
                else field.Append(c);
                continue;
            }
            switch (c)
            {
                case '"' when field.Length == 0 && !fieldStarted:
                    quoted = true; fieldStarted = true; break;
                case '"':
                    throw new InvalidDataException("CSVの値の途中にダブルクォートがあります。");
                case ',':
                    record.Add(field.ToString()); field.Clear(); fieldStarted = false; break;
                case '\r' when i + 1 < csv.Length && csv[i + 1] == '\n':
                    break;
                case '\n':
                    record.Add(field.ToString()); field.Clear(); fieldStarted = false;
                    records.Add(record); record = [];
                    break;
                default:
                    field.Append(c); fieldStarted = true; break;
            }
        }
        if (quoted) throw new InvalidDataException("CSVのダブルクォートが閉じていません。");
        if (field.Length > 0 || record.Count > 0) { record.Add(field.ToString()); records.Add(record); }
        return records;
    }
}
