namespace IIDXProgressDashboard.Master;

/// <param name="PreserveExistingLevel">
/// trueのとき、Levelがnullでも既存の値を消さない。入力元が段階（旧7段階か12段階か）を確認できない
/// levelをnullにした場合に使い、検証済みの既存値を残す。新規行はnullのまま作る。
/// </param>
public sealed record MasterChart(string Tag, string PlayStyle, string Difficulty, int? Level, int? TotalNotes,
    bool PreserveExistingLevel = false);
