using IIDXProgressDashboard.Matching;

namespace IIDXProgressDashboard.Dashboard;

/// <summary>履歴・難易度表の候補画面で、曲の判断材料と欠損表示を揃える。</summary>
internal static class ChartCandidatePresentation
{
    internal static void AddColumns(DataGridView grid)
    {
        foreach (var name in new[] { "曲名", "アーティスト", "収録Ver", "tag", "譜面", "☆", "Notes", "活動状態", "確認結果" })
            grid.Columns.Add(name, name);
        grid.Columns["収録Ver"].ToolTipText = "楽曲の初出Ver";
    }

    internal static bool Matches(ChartCandidate chart, ChartCandidateSongInfo? info, string query)
        => chart.Title.Contains(query, StringComparison.CurrentCultureIgnoreCase)
            || chart.Tag.Contains(query, StringComparison.OrdinalIgnoreCase)
            || info?.Artist?.Contains(query, StringComparison.CurrentCultureIgnoreCase) == true
            || info?.VersionName?.Contains(query, StringComparison.CurrentCultureIgnoreCase) == true;

    internal static object[] Cells(ChartCandidate chart, ChartCandidateSongInfo? info, string? error)
        => [chart.Title, Display(info?.Artist), Display(info?.VersionName), chart.Tag, chart.PlayStyle + chart.Difficulty,
            chart.Level!, chart.TotalNotes!, chart.SongIsActive && chart.ChartIsActive ? "通常" : "非アクティブ", error ?? "選択可能"];

    private static string Display(string? value) => string.IsNullOrWhiteSpace(value) ? "—" : value;
}
