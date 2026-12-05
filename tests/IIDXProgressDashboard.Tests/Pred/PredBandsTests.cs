using IIDXProgressDashboard.Dashboard;
using Xunit;

namespace IIDXProgressDashboard.Tests;

public sealed class PredBandsTests
{
    private static ChartView Chart(long id, string title, PredValues? pred, int plays = 0) =>
        new(id, title, "SP", "A", 12, 1000, true,
            Enumerable.Range(1, plays).Select(n => new HistoryPoint(id * 100 + n, id, n, $"2026-01-0{n}T00:00:00Z", 3, 1500, 10, false, "—")).ToArray(),
            pred);

    private static PredValues Pred(double? easy, double? normal, double? hard, bool ac = true, bool inf = true) => new(easy, normal, hard, ac, inf);

    [Fact]
    public void ChartsAreGroupedByLowerInclusiveBoundsInDescendingOrder()
    {
        var charts = new[]
        {
            Chart(1, "A", Pred(11, 12.0, 13), plays: 2), Chart(2, "B", Pred(11, 12.49, 13)), Chart(3, "C", Pred(11, 12.5, 13), plays: 1),
            Chart(4, "D", Pred(11, 11.99, 13)), Chart(5, "E", Pred(11, null, 13)), Chart(6, "Out of CPI", null, plays: 3),
            // doubleでは12.3/0.1が122.99…になり得る。境界ちょうどの値を下の区分へ落とさない。
            Chart(7, "F", Pred(11, 12.3, 13))
        };
        var bands = PredBands.Build(charts, PredKind.Normal, 0.5m, PlatformFilter.All);
        Assert.Equal(new decimal?[] { 12.5m, 12.0m, 11.5m, null }, bands.Select(b => b.Lower));
        Assert.Equal(new[] { "12.50〜13.00", "12.00〜12.50", "11.50〜12.00", "Pred値なし" }, bands.Select(b => b.Label));
        Assert.Equal(new long[] { 2, 7, 1 }, bands[1].Charts.Select(c => c.ChartId));
        Assert.Equal((3, 1, 2), (bands[1].Charts.Count, bands[1].Played, bands[1].Plays));
        Assert.Equal(5, Assert.Single(bands[3].Charts).ChartId);
        Assert.DoesNotContain(bands.SelectMany(b => b.Charts), c => c.ChartId == 6);

        var fine = PredBands.Build(charts, PredKind.Normal, 0.1m, PlatformFilter.All);
        Assert.Equal(7, Assert.Single(fine, b => b.Lower == 12.3m).Charts.Single().ChartId);
    }

    [Fact]
    public void KindAndPlatformSelectTheValueAndCharts()
    {
        var charts = new[]
        {
            Chart(1, "Both", Pred(10.2, 11, 12.7)), Chart(2, "AC only", Pred(10.8, 11, 12.1, inf: false)),
            Chart(3, "INF only", Pred(9.9, 11, 11.2, ac: false)), Chart(4, "Out of CPI", null)
        };
        Assert.Equal(new decimal?[] { 10m, 9m }, PredBands.Build(charts, PredKind.Easy, 1m, PlatformFilter.All).Select(b => b.Lower));
        Assert.Equal(new long[] { 1, 2 }, PredBands.Build(charts, PredKind.Hard, 1m, PlatformFilter.All)[0].Charts.Select(c => c.ChartId));
        Assert.Equal(new long[] { 1, 3 }, PredBands.Build(charts, PredKind.Normal, 1m, PlatformFilter.Infinitas).SelectMany(b => b.Charts).Select(c => c.ChartId));
        Assert.Equal(new long[] { 2, 1 }, PredBands.Build(charts, PredKind.Normal, 1m, PlatformFilter.Ac).SelectMany(b => b.Charts).Select(c => c.ChartId));
        // 検索では、CPI:Next対象外の譜面は「全収録」のときだけ表示する。
        Assert.True(PredBands.Matches(charts[3], PlatformFilter.All));
        Assert.False(PredBands.Matches(charts[3], PlatformFilter.Infinitas));
        Assert.Equal("AC / INF", charts[0].Pred!.Platforms);
        Assert.Equal("INF", charts[2].Pred!.Platforms);
        Assert.Throws<ArgumentOutOfRangeException>(() => PredBands.Build(charts, PredKind.Normal, 0m, PlatformFilter.All));
    }
}
