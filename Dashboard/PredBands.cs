namespace IIDXProgressDashboard.Dashboard;

public enum PredKind { Easy, Normal, Hard }

public enum PlatformFilter { All, Infinitas, Ac }

/// <summary>Pred区分の1行。<see cref="Lower"/>以上<see cref="Upper"/>未満。Pred値なしの区分は両方null。</summary>
public sealed record PredBand(decimal? Lower, decimal? Upper, IReadOnlyList<ChartView> Charts)
{
    public string Label => Lower is null ? "Pred値なし"
        : string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{Lower:0.00}〜{Upper:0.00}");
    public int Played => Charts.Count(c => c.History.Count > 0);
    public int Plays => Charts.Sum(c => c.History.Count);
}

/// <summary>CPI:Next Predの区分分け。DBは読まず、表示用Snapshotだけを使う。</summary>
public static class PredBands
{
    public static readonly decimal[] Widths = [1.0m, 0.5m, 0.25m, 0.1m];

    public static string KindName(PredKind kind) => kind switch
    {
        PredKind.Easy => "イージー", PredKind.Normal => "ノーマル", PredKind.Hard => "ハード",
        _ => throw new ArgumentOutOfRangeException(nameof(kind))
    };

    public static string PlatformName(PlatformFilter platform) => platform switch
    {
        PlatformFilter.All => "全収録", PlatformFilter.Infinitas => "INFINITAS", PlatformFilter.Ac => "AC",
        _ => throw new ArgumentOutOfRangeException(nameof(platform))
    };

    /// <summary>収録区分の絞込み。CPI:Next対象外の譜面（Predなし）は「全収録」のときだけ通す。</summary>
    public static bool Matches(ChartView chart, PlatformFilter platform) => platform switch
    {
        PlatformFilter.All => true,
        PlatformFilter.Infinitas => chart.Pred?.InInf == true,
        PlatformFilter.Ac => chart.Pred?.InAc == true,
        _ => throw new ArgumentOutOfRangeException(nameof(platform))
    };

    /// <summary>
    /// Predを持つ譜面を区分に分ける。区分は高い順、各区分の譜面はPredの高い順・曲名順。
    /// 選んだ種類のPred値が空欄の譜面は最後の「Pred値なし」区分に入れる。譜面がない区分は作らない。
    /// </summary>
    public static IReadOnlyList<PredBand> Build(IEnumerable<ChartView> charts, PredKind kind, decimal width, PlatformFilter platform)
    {
        ArgumentNullException.ThrowIfNull(charts);
        if (width <= 0) throw new ArgumentOutOfRangeException(nameof(width));
        var groups = new SortedDictionary<decimal, List<ChartView>>();
        var missing = new List<ChartView>();
        foreach (var chart in charts)
        {
            if (chart.Pred is null || !Matches(chart, platform)) continue;
            var value = chart.Pred.Get(kind);
            if (value is not { } pred || !double.IsFinite(pred)) { missing.Add(chart); continue; }
            // doubleの境界誤差で12.5が12.0〜12.5側へ入らないよう、10進数に直してから切り捨てる。
            var lower = Math.Floor(decimal.Round((decimal)pred, 6) / width) * width;
            if (!groups.TryGetValue(lower, out var list)) groups[lower] = list = [];
            list.Add(chart);
        }
        var bands = groups.Reverse().Select(pair => new PredBand(pair.Key, pair.Key + width, Order(pair.Value, kind))).ToList();
        if (missing.Count > 0) bands.Add(new(null, null, Order(missing, kind)));
        return bands;
    }

    private static ChartView[] Order(IEnumerable<ChartView> charts, PredKind kind) => charts
        .OrderByDescending(c => c.Pred?.Get(kind) ?? double.MinValue)
        .ThenBy(c => c.Title, StringComparer.CurrentCulture).ThenBy(c => c.ChartId).ToArray();
}
