namespace IIDXProgressDashboard.Master;

/// <param name="InAc">AC収録。入力元が持たない場合はnull（既存値を上書きしない）。</param>
/// <param name="InInf">INFINITAS収録。入力元が持たない場合はnull（既存値を上書きしない）。</param>
public sealed record MasterSong(string Tag, string Title, string Artist, string Genre, string VersionName, int SortIndex,
    bool? InAc = null, bool? InInf = null);
