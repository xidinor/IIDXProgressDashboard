using IIDXProgressDashboard.Difficulty;
using IIDXProgressDashboard.Import;
using IIDXProgressDashboard.Matching;

namespace IIDXProgressDashboard.Dashboard;

/// <summary>難易度表の元行を確認し、表全体の変更案を提示してから保存する。</summary>
public sealed class DifficultyResolutionDialog : Form
{
    private readonly DifficultyManualResolution service;
    private readonly PendingImport sourceRow;
    private readonly DataGridView candidates = Form1.NewGrid();
    private readonly DataGridView changes = Form1.NewGrid();
    private readonly TextBox detail = new() { Dock = DockStyle.Fill, Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Both };
    private readonly TextBox search = new() { Width = 360, PlaceholderText = "曲名・アーティスト・収録Ver・tagで検索" };
    private readonly TextBox note = new() { Width = 430, PlaceholderText = "同一譜面と判断した根拠（必須）" };
    private readonly Button prepare = new() { Text = "選択した譜面で変更案を確認", AutoSize = true, Enabled = false };
    private readonly Button retry = new() { Text = "現在世代を再照合", AutoSize = true, Enabled = false };
    private readonly Button save = new() { Text = "この変更案を保存", AutoSize = true, Enabled = false };
    private readonly Label information = new() { AutoSize = true, MaximumSize = new Size(1050, 0) };
    private DifficultyManualReview? review;
    private DifficultyUpdatePlan? plan;
    private bool saving;
    private bool busy;

    public DifficultyResolutionDialog(DifficultyManualResolution service, PendingImport row)
    {
        this.service = service; sourceRow = row;
        Text = "難易度表の未解決行・譜面の関連付け";
        Size = new(1200, 950); MinimumSize = new(1000, 700); StartPosition = FormStartPosition.CenterParent;
        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 7, Padding = new(10) };
        foreach (var style in new[] { new RowStyle(SizeType.AutoSize), new(SizeType.Percent, 30), new(SizeType.AutoSize),
            new(SizeType.Percent, 35), new(SizeType.AutoSize), new(SizeType.Percent, 35), new(SizeType.AutoSize) }) layout.RowStyles.Add(style);
        layout.Controls.Add(new Label { AutoSize = true, MaximumSize = new(1100, 0), Text =
            "判断はこの表・受理世代・元行だけに保存します。次の取得世代では再確認が必要です。譜面の選択 → 変更案の確認 → 保存の順に進めてください。" }, 0, 0);
        layout.Controls.Add(detail, 0, 1);
        var filter = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true };
        var all = new Button { Text = "同じ譜面種別をすべて表示", AutoSize = true };
        filter.Controls.AddRange([search, all]); layout.Controls.Add(filter, 0, 2);
        layout.Controls.Add(candidates, 0, 3);
        var actions = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true };
        actions.Controls.AddRange([note, prepare, retry]); layout.Controls.Add(actions, 0, 4);
        layout.Controls.Add(changes, 0, 5);
        var footer = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true };
        var cancel = new Button { Text = "キャンセル", AutoSize = true, DialogResult = DialogResult.Cancel };
        footer.Controls.AddRange([save, cancel, information]); layout.Controls.Add(footer, 0, 6);
        Controls.Add(layout); CancelButton = cancel;
        ChartCandidatePresentation.AddColumns(candidates);
        foreach (var name in new[] { "元曲名", "譜面", "評価", "状態", "関連付け先", "残る理由" }) changes.Columns.Add(name, name);
        search.TextChanged += (_, _) => RenderCandidates();
        all.Click += (_, _) => search.Clear();
        candidates.SelectionChanged += (_, _) => InvalidatePlan();
        note.TextChanged += (_, _) => InvalidatePlan();
        prepare.Click += async (_, _) => await PrepareAsync(false);
        retry.Click += async (_, _) => await PrepareAsync(true);
        save.Click += async (_, _) => await SaveAsync();
        FormClosing += (_, e) => { if (saving) e.Cancel = true; };
        Shown += async (_, _) => await LoadAsync();
    }

    private async Task LoadAsync()
    {
        busy = true; information.Text = "受理原本と譜面候補を確認中…";
        try
        {
            var value = await Task.Run(() => service.Review(sourceRow));
            if (IsDisposed) return;
            review = value;
            detail.Text = $"元曲名：{sourceRow.Title} / 譜面：{sourceRow.Difficulty}\r\n保存時の理由：{sourceRow.Reason}\r\n"
                + (value.BlockedReason is null ? "" : "手動選択不可：" + value.BlockedReason + "\r\n")
                + value.Explanation.Replace("\n", "\r\n") + "\r\n元データ：\r\n" + sourceRow.Raw;
            search.Text = sourceRow.Title ?? ""; RenderCandidates();
            information.Text = "同一譜面である根拠を入力して変更案を確認してください。Notes不一致・関連付け済み元行の付替えはできません。";
        }
        catch (Exception ex) { if (!IsDisposed) information.Text = "確認失敗：" + ex.Message; }
        finally { busy = false; if (!IsDisposed) UpdateButtons(); }
    }

    private void RenderCandidates()
    {
        candidates.Rows.Clear();
        if (review?.Request is { } request)
            foreach (var chart in review.Charts)
            {
                var info = review.SongInfo?.GetValueOrDefault(chart.ChartId);
                if (!ChartCandidatePresentation.Matches(chart, info, search.Text.Trim())) continue;
                var error = Incompatibility(chart);
                var row = candidates.Rows[candidates.Rows.Add(ChartCandidatePresentation.Cells(chart, info, error))];
                row.Tag = chart;
                if (error is not null) row.DefaultCellStyle.ForeColor = Color.Gray;
            }
        candidates.ClearSelection(); candidates.CurrentCell = null; InvalidatePlan();
    }

    private void InvalidatePlan()
    {
        plan = null; changes.Rows.Clear(); UpdateButtons();
    }

    private void UpdateButtons()
    {
        prepare.Enabled = !busy && review?.BlockedReason is null && review?.Request is { } request
            && candidates.CurrentRow?.Tag is ChartCandidate chart && !string.IsNullOrWhiteSpace(note.Text)
            && Incompatibility(chart) is null;
        retry.Enabled = !busy && review?.Kind is not null;
        save.Enabled = !busy && plan?.CanApply == true && !plan.RequiresMissingConfirmation;
    }

    private string? Incompatibility(ChartCandidate chart) => review?.PreviousChartId is { } previous && previous != chart.ChartId
        ? "以前に関連付けた譜面の付替えはできません。" : ChartResolver.ManualIncompatibility(review!.Request!, chart);

    private async Task PrepareAsync(bool reprocess)
    {
        if (busy || review is null) return;
        var value = review; var chart = candidates.CurrentRow?.Tag as ChartCandidate; var reason = note.Text.Trim();
        busy = true; Enabled = false; plan = null; information.Text = "表全体の変更案を確認中…";
        try
        {
            var prepared = reprocess ? await service.PrepareCurrentAsync(value)
                : await service.PrepareAsync(value, chart!, reason);
            if (IsDisposed) return;
            changes.Rows.Clear();
            foreach (var row in prepared.Rows)
                changes.Rows.Add(row.Source.OriginalTitle, row.Source.Candidate?.Difficulty, row.Source.Candidate?.RankCode,
                    row.Status == DifficultyRowStatus.Resolved ? "解決" : "未解決・保留",
                    row.ChartId.HasValue ? $"{row.Resolution!.Candidates.Single(c => c.ChartId == row.ChartId).Title} / chart_id {row.ChartId}" : "",
                    string.Join(" / ", row.Diagnostics.Select(d => d.Code + ": " + d.Detail)));
            plan = prepared;
            information.Text = $"表全体：追加 {prepared.PlannedCounts.Added} / 更新 {prepared.PlannedCounts.Updated} / 変更なし {prepared.PlannedCounts.Unchanged} / 未解決 {prepared.Rows.Count(r => !r.ChartId.HasValue)}。"
                + (prepared.CanApply && !prepared.RequiresMissingConfirmation ? "保存するまでDBへ反映されません。" : "この変更案は反映できません。保留理由を確認してください。");
        }
        catch (Exception ex) { if (!IsDisposed) information.Text = "変更案を作成できません：" + ex.Message; }
        finally { busy = false; if (!IsDisposed) { Enabled = true; UpdateButtons(); } }
    }

    private async Task SaveAsync()
    {
        if (busy || plan is null) return;
        busy = saving = true; Enabled = false;
        try
        {
            var result = await service.ApplyAsync(plan);
            saving = false;
            MessageBox.Show(this, $"{result.Status} / {result.ApplyStatus}\n追加 {result.Counts.Added} / 更新 {result.Counts.Updated} / 未解決 {result.Unresolved} / 保持評価 {result.Retained}\nバックアップ：{result.BackupPath}",
                "難易度表の関連付け結果", MessageBoxButtons.OK, MessageBoxIcon.Information);
            DialogResult = DialogResult.OK; Close();
        }
        catch (Exception ex)
        {
            saving = false; plan = null;
            MessageBox.Show(this, ex.Message + "\n難易度表への反映はロールバックされました。再確認してください。失敗ログ・残存RUNNINGとバックアップも確認してください。",
                "関連付けの保存失敗", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
        finally { busy = saving = false; if (!IsDisposed) { Enabled = true; UpdateButtons(); } }
    }
}
