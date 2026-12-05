namespace IIDXProgressDashboard.Master;

/// <summary>マスター入力元に関係なく、スコア管理候補から除外する承認済みtag。</summary>
/// <remarks>Textage直接解析とIIDX関連データで同じ判断を使う。未知tagへ一般化しない。</remarks>
internal static class MasterExclusions
{
    public const string DiagnosticCode = "NON_PLAYABLE_EXCLUDED";

    // 2026-09-12のユーザー確認：CS DistorteDのTUTORIAL専用曲で通常プレイ不可。
    // 2026-09-21承認：調査済みのカタログ外17タグも同じ経路で除外する。
    public static string? Reason(string tag) => tag switch
    {
        "firstemo" => "first emotion: CS IIDX 13 DistorteDのTUTORIAL専用曲。通常プレイ対象外",
        "conficer" or "dirty_lt" or "elpis" or "era_phat" or "evermess" or
        "evermesu" or "fujimori" or "gambol_a" or "popteam" or "_100mnm_g" or
        "_begin13" or "_b_start" or "_c_demae" or "_dltamax" or "_himawri" or
        "_hnmrpp" or "_meumeu" => "2026-09-21承認のカタログ外tag。過去・未収録・用途未確定のデータとして保持し、AC/INFINITASスコア管理の候補から除外",
        _ => null
    };
}
