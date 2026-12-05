using System.Globalization;
using System.Text;

namespace IIDXProgressDashboard.Matching;

/// <summary>原表記を変更せず、マスター・外部タイトル・alias共通の照合キーを作る。</summary>
public static class TitleNormalizer
{
    public const string Version = "nfkc-invariant-upper-space-v1";

    public static string Normalize(string title)
    {
        ArgumentNullException.ThrowIfNull(title);
        // NFKCの互換文字統合は候補収集用。キーの一致だけでtagの同一性を保証しない。
        var normalized = title.Normalize(NormalizationForm.FormKC).ToUpperInvariant()
            .Normalize(NormalizationForm.FormKC);
        var result = new StringBuilder();
        var pendingSpace = false;
        foreach (var character in normalized)
        {
            if (char.IsWhiteSpace(character))
            {
                pendingSpace = result.Length > 0;
                continue;
            }
            if (pendingSpace) result.Append(' ');
            result.Append(character);
            pendingSpace = false;
        }
        return result.ToString();
    }

    /// <summary>
    /// 記号・空白・ダイアクリティカルマークを無視した緩い照合キー。保存せず、INFINITAS入力の補助照合だけに使う。
    /// </summary>
    /// <remarks>
    /// 旧履歴・Refluxの曲名は、♡・♥・☆などの記号が抜けたり（LOVE♡SHINE→LOVE SHINE）、
    /// 合成文字が基底文字になったり（Präludium→Praludium）、空白の位置が違ったりする。
    /// 文字や数字の置換（POLꞰAMAИIAなど）は扱わない。一意性とlevel/Notesの検証は呼出し側で行う。
    /// </remarks>
    public static string LooseKey(string title)
    {
        ArgumentNullException.ThrowIfNull(title);
        var decomposed = title.Normalize(NormalizationForm.FormKC).Normalize(NormalizationForm.FormKD);
        var result = new StringBuilder();
        foreach (var character in decomposed)
        {
            switch (char.GetUnicodeCategory(character))
            {
                // 文字・数字（Lo等の日本語を含む）だけを残す。合成用の結合文字・記号・句読点・空白は落とす。
                case UnicodeCategory.UppercaseLetter or UnicodeCategory.LowercaseLetter or UnicodeCategory.TitlecaseLetter
                    or UnicodeCategory.ModifierLetter or UnicodeCategory.OtherLetter
                    or UnicodeCategory.DecimalDigitNumber or UnicodeCategory.LetterNumber or UnicodeCategory.OtherNumber:
                    result.Append(character);
                    break;
            }
        }
        return result.ToString().Normalize(NormalizationForm.FormKC).ToUpperInvariant();
    }
}
