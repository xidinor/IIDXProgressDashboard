namespace IIDXProgressDashboard.Master;

/// <summary>反映前に確認する曲名の変化。照合キーが変わるため、aliasの要否判断に使う。</summary>
public sealed record MasterTitleChange(string Tag, string OldTitle, string NewTitle);

/// <summary>取得・全件検証済みの変更案。生成後の入力変更や別DBへの流用を許さない。</summary>
public sealed class MasterUpdatePlan
{
    public string Scope => State.Scope;
    public IReadOnlyList<MasterSong> Songs { get; }
    public IReadOnlyList<MasterChart> Charts { get; }
    public IReadOnlyList<string> MissingSongs { get; }
    public IReadOnlyList<MasterChartKey> MissingCharts { get; }
    /// <summary>既存の曲名から変わる曲。</summary>
    public IReadOnlyList<MasterTitleChange> TitleChanges { get; }
    /// <summary>今回の入力に無いが、所有範囲外のため無効化候補にもならない有効曲。監査用で、反映では変更しない。</summary>
    public IReadOnlyList<string> UncoveredSongs { get; }
    internal string DatabasePath { get; }
    internal string Revision { get; }
    internal string[] NormalizedTitles { get; }
    internal MasterUpdateState State { get; }

    internal MasterUpdatePlan(string databasePath, string revision, MasterSong[] songs, MasterChart[] charts,
        string[] normalizedTitles, string[] missingSongs, MasterChartKey[] missingCharts, MasterUpdateState state,
        MasterTitleChange[]? titleChanges = null, string[]? uncoveredSongs = null)
    {
        DatabasePath = databasePath;
        Revision = revision;
        Songs = Array.AsReadOnly(songs);
        Charts = Array.AsReadOnly(charts);
        NormalizedTitles = normalizedTitles;
        MissingSongs = Array.AsReadOnly(missingSongs);
        MissingCharts = Array.AsReadOnly(missingCharts);
        State = state;
        TitleChanges = Array.AsReadOnly(titleChanges ?? []);
        UncoveredSongs = Array.AsReadOnly(uncoveredSongs ?? []);
    }
}
