using IIDXProgressDashboard.Database;
using IIDXProgressDashboard.Dashboard;
using IIDXProgressDashboard.Import;

namespace IIDXProgressDashboard;

public partial class Form1 : Form
{
    private readonly DataGridView chartsGrid = NewGrid();
    private readonly TextBox search = new() { Width = 230, PlaceholderText = "曲名（Pred対象外も検索）" };
    private readonly ComboBox bandWidth = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 90 };
    private readonly ComboBox platform = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 100 };
    private readonly ComboBox style = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 70 };
    private readonly ComboBox difficulty = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 70 };
    private readonly Label status = new() { Dock = DockStyle.Fill, AutoSize = true };
    private readonly Dictionary<long, GraphForm> graphs = [];
    private DashboardSnapshot? snapshot;
    private BetaSettings? settings;
    private bool loading;
    private readonly Button importReflux = new() { Text = "Reflux取込", AutoSize = true };
    private readonly Button resolvePending = new() { Text = "未解決行を確認", AutoSize = true, Enabled = false };
    private bool startupAuditDone;
    private bool importing;
    private bool searching;
    private bool renderingBands;
    // 選択中の区分。Pred種類・幅・収録区分を変えたら先頭の区分へ戻す。
    private decimal? selectedBand;
    private bool selectedMissingBand;
    private IReadOnlyList<PredBand> bands = [];

    public Form1()
    {
        InitializeComponent();
        Text = "IIDX Progress Dashboard — Beta4（CPI:Next Pred）";
        MinimumSize = new Size(1050, 640); Size = new Size(1350, 850);
        Controls.Clear();
        cmbPredKind.Items.Clear(); cmbPredKind.DropDownStyle = ComboBoxStyle.DropDownList; cmbPredKind.Width = 110;
        foreach (var kind in Enum.GetValues<PredKind>()) cmbPredKind.Items.Add(new Choice<PredKind>(kind, "Pred " + PredBands.KindName(kind)));
        cmbPredKind.SelectedIndex = (int)PredKind.Normal;
        foreach (var width in PredBands.Widths) bandWidth.Items.Add(new Choice<decimal>(width, $"幅 {width:0.00}"));
        bandWidth.SelectedIndex = Array.IndexOf(PredBands.Widths, 0.5m);
        foreach (var value in Enum.GetValues<PlatformFilter>()) platform.Items.Add(new Choice<PlatformFilter>(value, PredBands.PlatformName(value)));
        platform.SelectedIndex = (int)PlatformFilter.Infinitas;
        style.Items.AddRange(new object[] { "全SP/DP", "SP", "DP" }); style.SelectedIndex = 0;
        difficulty.Items.AddRange(new object[] { "全譜面", "B", "N", "H", "A", "L" }); difficulty.SelectedIndex = 0;
        var find = new Button { Text = "検索", AutoSize = true };
        var ranks = new Button { Text = "区分へ戻る", AutoSize = true };
        var toolbar = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, WrapContents = true };
        toolbar.Controls.AddRange([cmbPredKind, bandWidth, platform, btnLoad, importReflux, resolvePending, search, style, difficulty, find, ranks]);
        importReflux.Click += async (_, _) => await ImportRefluxAsync();
        resolvePending.Click += async (_, _) => await ResolvePendingAsync();
        FormClosing += (_, e) => { if (importing) e.Cancel = true; };
        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, RowCount = 3, ColumnCount = 1, Padding = new Padding(10) };
        layout.RowStyles.Add(new(SizeType.AutoSize)); layout.RowStyles.Add(new(SizeType.Percent, 100)); layout.RowStyles.Add(new(SizeType.AutoSize));
        var split = new SplitContainer { Dock = DockStyle.Fill, Orientation = Orientation.Horizontal, Size = new Size(1200, 700), SplitterDistance = 280 };
        ConfigureGrid(dgvStats); dgvStats.Dock = DockStyle.Fill;
        // 見出しの文字色（選択中のPred種類）を反映するため、OSの見出しスタイルを使わない。
        chartsGrid.EnableHeadersVisualStyles = false;
        split.Panel1.Controls.Add(dgvStats); split.Panel2.Controls.Add(chartsGrid);
        layout.Controls.Add(toolbar, 0, 0); layout.Controls.Add(split, 0, 1); layout.Controls.Add(status, 0, 2); Controls.Add(layout);
        foreach (var box in new[] { cmbPredKind, bandWidth, platform })
            box.SelectedIndexChanged += (_, _) => { searching = false; selectedBand = null; selectedMissingBand = false; RenderBands(); };
        dgvStats.SelectionChanged += (_, _) =>
        {
            if (renderingBands) return;
            if (dgvStats.CurrentRow?.Tag is PredBand band)
            {
                selectedBand = band.Lower; selectedMissingBand = band.Lower is null; searching = false; RenderCharts();
            }
        };
        find.Click += (_, _) => { searching = true; RenderCharts(); };
        search.KeyDown += (_, e) => { if (e.KeyCode == Keys.Enter) { searching = true; RenderCharts(); e.SuppressKeyPress = true; } };
        ranks.Click += (_, _) => { searching = false; RenderCharts(); };
        chartsGrid.CellClick += (_, e) => { if (e.RowIndex >= 0 && e.ColumnIndex == 0) OpenGraph(); };
        chartsGrid.KeyDown += (_, e) => { if (e.KeyCode == Keys.Enter) { OpenGraph(); e.SuppressKeyPress = true; } };
    }

    internal static DataGridView NewGrid()
    {
        var grid = new DataGridView { Dock = DockStyle.Fill }; ConfigureGrid(grid); return grid;
    }
    private static void ConfigureGrid(DataGridView grid)
    {
        grid.ReadOnly = true; grid.AllowUserToAddRows = false; grid.AllowUserToDeleteRows = false;
        grid.RowHeadersVisible = false; grid.MultiSelect = false; grid.SelectionMode = DataGridViewSelectionMode.FullRowSelect;
        grid.AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.DisplayedCells;
        grid.ColumnHeadersDefaultCellStyle.WrapMode = DataGridViewTriState.False;
        grid.BackgroundColor = SystemColors.Window;
        grid.DefaultCellStyle.NullValue = "—";
    }
    private async void Form1_Load(object? sender, EventArgs e)
    {
        await LoadDataAsync();
        if (IsDisposed || startupAuditDone || snapshot is null) return;
        startupAuditDone = true;
        if (snapshot.Pending > 0 && MessageBox.Show(this,
            $"未解決の記録が{snapshot.Pending}件あります（再試行の記録を含みます）。\n確認画面で元データと候補を確認し、履歴の譜面を手動で確定できます。\n今すぐ確認しますか？",
            "未解決行の確認", MessageBoxButtons.OKCancel, MessageBoxIcon.Information) == DialogResult.OK)
            await ResolvePendingAsync();
    }
    private async void btnLoad_Click(object? sender, EventArgs e) => await LoadDataAsync();

    private async Task LoadDataAsync()
    {
        if (loading) return;
        loading = true; btnLoad.Enabled = false; importReflux.Enabled = false; resolvePending.Enabled = false; status.Text = "読み込み中…";
        try
        {
            var result = await Task.Run(() =>
            {
                var config = BetaSettings.Read(AppContext.BaseDirectory);
                if (!File.Exists(config.DatabasePath)) throw new FileNotFoundException("表示用DBが未準備です。ベータ版準備手順を参照してください。");
                // 空DBや旧DBを起動時に初期化しない。既知DBだけ既存Runnerで検査する。
                var database = new DatabaseInitializer(config.DatabasePath);
                using var connection = database.OpenConnection();
                using var check = connection.CreateCommand(); check.CommandText = "SELECT count(*) FROM sqlite_schema WHERE name='schema_migrations';";
                if (Convert.ToInt64(check.ExecuteScalar()) != 1) throw new InvalidDataException("旧形式または未準備のDBです。原本は変更していません。");
                new MigrationRunner().Run(connection);
                return (Config: config, Data: new DashboardRepository(config.DatabasePath).Read());
            });
            if (IsDisposed) return;
            settings = result.Config; snapshot = result.Data; RenderBands();
            foreach (var pair in graphs.ToArray())
                if (snapshot.Charts.FirstOrDefault(c => c.ChartId == pair.Key) is { } chart) pair.Value.UpdateChart(chart);
        }
        catch (Exception ex)
        {
            if (IsDisposed) return;
            snapshot = null; dgvStats.Rows.Clear(); chartsGrid.Rows.Clear(); status.Text = "読み込み失敗：" + ex.Message;
            MessageBox.Show(this, ex.Message + "\n本体横のINIと表示用DBを確認してください。", "ベータ版の読み込み", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
        finally { loading = false; if (!IsDisposed) { btnLoad.Enabled = !importing; importReflux.Enabled = !importing && snapshot != null; resolvePending.Enabled = !importing && snapshot?.Pending > 0; } }
    }

    private async Task ResolvePendingAsync()
    {
        if (loading || importing || settings is null) return;
        var service = new ManualPlayResolution(new DatabaseInitializer(settings.DatabasePath), Path.Combine(settings.Directory, "backups"));
        using var dialog = new UnresolvedImportDialog(service);
        if (dialog.ShowDialog(this) == DialogResult.OK) await LoadDataAsync();
    }

    private async Task ImportRefluxAsync()
    {
        if (loading || importing || settings is null) return;
        try
        {
            var importer = new BetaRefluxImport(settings);
            using var dialog = new RefluxImportDialog(importer.ReadSessions());
            if (dialog.ShowDialog(this) != DialogResult.OK) return;
            importing = true; importReflux.Enabled = false; btnLoad.Enabled = false; resolvePending.Enabled = false;
            status.Text = "Reflux取込中… 完了までお待ちください。";
            var path = dialog.SourcePath; var id = dialog.SessionId; var options = dialog.Options;
            var result = await Task.Run(() => importer.ImportAsync(path, id, options));
            // 一覧と開いているグラフへ、旧履歴を含む同一DBのsnapshotを再配信する。
            await LoadDataAsync();
            MessageBox.Show(this, $"{result.Status}{(result.SessionHeld ? "（Session全体を保留）" : "")}\n読込 {result.Read} / 登録 {result.Imported} / 重複 {result.Duplicates}\n未解決 {result.Unresolved} / 不正 {result.Invalid} / 競合 {result.Conflicts}",
                "Reflux取込結果", MessageBoxButtons.OK, result.Status == "SUCCESS" ? MessageBoxIcon.Information : MessageBoxIcon.Warning);
        }
        catch (Exception ex) { MessageBox.Show(this, ex.Message, "Reflux取込失敗", MessageBoxButtons.OK, MessageBoxIcon.Error); status.Text = "Reflux取込失敗：" + ex.Message; }
        finally { importing = false; importReflux.Enabled = snapshot != null; btnLoad.Enabled = true; resolvePending.Enabled = snapshot?.Pending > 0; }
    }

    private PredKind Kind => ((Choice<PredKind>)cmbPredKind.SelectedItem!).Value;
    private decimal BandWidth => ((Choice<decimal>)bandWidth.SelectedItem!).Value;
    private PlatformFilter Platform => ((Choice<PlatformFilter>)platform.SelectedItem!).Value;

    private void RenderBands()
    {
        if (snapshot is null) return;
        renderingBands = true;
        dgvStats.Columns.Clear();
        foreach (var name in new[] { $"Pred {PredBands.KindName(Kind)}", "譜面数", "プレイ済み", "未プレイ", "プレイ回数", "最終プレイ" })
            dgvStats.Columns.Add(name, name);
        bands = PredBands.Build(snapshot.Charts, Kind, BandWidth, Platform);
        foreach (var band in bands)
        {
            var last = band.Charts.Select(c => c.Latest).Where(p => p is not null).MaxBy(p => p!.PlayedAt, StringComparer.Ordinal);
            var row = dgvStats.Rows[dgvStats.Rows.Add(band.Label, band.Charts.Count, band.Played, band.Charts.Count - band.Played,
                band.Plays, last?.LocalDate)];
            row.Tag = band;
        }
        var selected = dgvStats.Rows.Cast<DataGridViewRow>().FirstOrDefault(r => r.Tag is PredBand b
                && (selectedMissingBand ? b.Lower is null : b.Lower is not null && b.Lower == selectedBand))
            ?? dgvStats.Rows.Cast<DataGridViewRow>().FirstOrDefault();
        if (selected?.Tag is PredBand current)
        {
            dgvStats.CurrentCell = selected.Cells[0]; selectedBand = current.Lower; selectedMissingBand = current.Lower is null;
        }
        else { selectedBand = null; selectedMissingBand = false; }
        renderingBands = false;
        RenderCharts();
    }

    // 譜面一覧のPred E/N/H列の先頭位置。PredKindの順（Easy, Normal, Hard）に並べる。
    private const int PredColumn = 3;

    private PredBand? CurrentBand => bands.FirstOrDefault(b => selectedMissingBand ? b.Lower is null : b.Lower is not null && b.Lower == selectedBand);

    private void RenderCharts()
    {
        if (snapshot is null) return;
        if (searching && string.IsNullOrWhiteSpace(search.Text))
        {
            status.Text = "曲名の一部を入力して検索してください（Pred対象外の譜面も対象）。";
            return;
        }
        long? selectedId = (chartsGrid.CurrentRow?.Tag as ChartView)?.ChartId;
        chartsGrid.Columns.Clear();
        foreach (var name in new[] { "曲名（クリックで履歴）", "譜面", "☆", "Pred E", "Pred N", "Pred H", "収録",
                     "直近ランプ", "直近スコア", "直近BP", "回数", "最高スコア", "最小BP", "最終プレイ", "状態" })
            chartsGrid.Columns.Add(name, name);
        var band = CurrentBand;
        IEnumerable<ChartView> candidates = searching
            ? snapshot.Charts.Where(c => c.Title.Contains(search.Text.Trim(), StringComparison.CurrentCultureIgnoreCase)
                && (style.SelectedIndex == 0 || c.Style == style.Text) && (difficulty.SelectedIndex == 0 || c.Difficulty == difficulty.Text)
                && PredBands.Matches(c, Platform))
            : band?.Charts ?? [];
        foreach (var chart in candidates)
        {
            var latest = chart.Latest;
            var pred = chart.Pred;
            var row = chartsGrid.Rows[chartsGrid.Rows.Add(chart.Title, chart.Style + chart.Difficulty, chart.Level,
                pred?.Easy, pred?.Normal, pred?.Hard, pred?.Platforms ?? "Pred対象外",
                DisplayValues.Lamp(latest?.Lamp), latest?.Score, latest?.MissCount, chart.History.Count, chart.BestScore, chart.MinimumBp,
                latest?.LocalDate, (chart.Active ? "" : "非アクティブ / ") + (chart.Notes is null or <= 0 ? "マスターデータ不完全" : "通常"))];
            row.Tag = chart;
            row.Cells[0].Style.ForeColor = Color.RoyalBlue;
            if (chart.ChartId == selectedId) chartsGrid.CurrentCell = row.Cells[0];
        }
        // 選択中のPred種類は列を増やさず、E/N/Hの見出しを曲名と同じ色にして示す。
        foreach (var kind in Enum.GetValues<PredKind>())
        {
            var column = chartsGrid.Columns[PredColumn + (int)kind];
            column.DefaultCellStyle.Format = "0.00";
            column.HeaderCell.Style.ForeColor = kind == Kind ? Color.RoyalBlue : SystemColors.ControlText;
        }
        var predText = snapshot.PredImport is { } import
            ? $"Pred：取込#{import.ImportRunId}（{LocalTime(import.CompletedAt)}）"
            : "Pred未取込（--import-pred で取り込んでください）";
        status.Text = $"{(searching ? "検索結果" : band is null ? "区分なし" : "選択区分 " + band.Label)}：{chartsGrid.Rows.Count}譜面　{predText}　"
            + $"未解決（通常表示対象外）：{snapshot.Pending}件　日時：{TimeZoneInfo.Local.DisplayName}";
    }

    private static string LocalTime(string? utc) =>
        DateTimeOffset.TryParse(utc, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal, out var time)
            ? time.ToLocalTime().ToString("yyyy/MM/dd HH:mm") : "日時不明";

    private sealed record Choice<T>(T Value, string Text)
    {
        public override string ToString() => Text;
    }

    private void OpenGraph()
    {
        if (chartsGrid.CurrentRow?.Tag is not ChartView chart) return;
        if (graphs.TryGetValue(chart.ChartId, out var existing)) { existing.Activate(); return; }
        var graph = new GraphForm(chart, settings?.ExcludeMissingBp ?? false);
        graphs.Add(chart.ChartId, graph); graph.FormClosed += (_, _) => graphs.Remove(chart.ChartId); graph.Show(this);
    }
}
