using IIDXProgressDashboard.Matching;

namespace IIDXProgressDashboard.Difficulty;

/// <summary>表・受理世代の状態内に保持する元行限定の判断。別名辞書や原本は変更しない。</summary>
public sealed record DifficultyManualSelection(string RecordKey, ChartCandidate Chart, string Note, string AutomaticEvidence);
