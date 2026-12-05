using IIDXProgressDashboard.Database;
using Microsoft.Data.Sqlite;
using IIDXProgressDashboard.Master;
using System.Text.Json;

namespace IIDXProgressDashboard.Matching;

/// <summary>過去履歴用の照合。非アクティブも含め、一意性と入力の整合性が揃う場合だけIDを返す。</summary>
/// <remarks>
/// INFINITASの履歴（<see cref="InfinitasSourceNames"/>）だけは、同名の複数tagを
/// 「INFINITAS収録・有効で、指定譜面が有効な曲」が1つに絞れる場合に限ってその曲へ決める。
/// 譜面改定で旧tag（無効）と現行tagが並ぶ曲、AC版とINFINITAS旧譜面が別tagの曲を想定する。
/// 1曲だけに一致する場合は従来どおり非アクティブ・INF未収録も候補にする（削除曲の旧履歴のため）。
/// </remarks>
public sealed class ChartResolver
{
    /// <summary>INFINITASのプレイとして扱う入力元。ImporterがSourceNameに設定する値。</summary>
    public static IReadOnlyList<string> InfinitasSourceNames { get; } = Array.AsReadOnly(new[]
        { Import.LegacyInfinitasLogImporter.SourceSystem, Import.RefluxSessionTsvImporter.SourceSystem });

    private readonly DatabaseInitializer database;

    public ChartResolver(DatabaseInitializer database) =>
        this.database = database ?? throw new ArgumentNullException(nameof(database));

    public ChartResolution Resolve(ChartResolutionRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        using var connection = database.OpenConnection();
        // 空DBを暗黙に初期化しない。単独利用ではここで既存スキーマを検証する。
        using (var check = connection.CreateCommand())
        {
            check.CommandText = "SELECT COUNT(*) FROM sqlite_schema WHERE name NOT LIKE 'sqlite_%';";
            if ((long)check.ExecuteScalar()! == 0) throw new InvalidOperationException("先に出力用DBを初期化してください。");
        }
        new MigrationRunner().Run(connection);
        using var transaction = connection.BeginTransaction(deferred: true);
        return Resolve(request, connection, transaction);
    }

    // Importerでは書込トランザクションと同じsnapshotで照合し、照合後のマスター変更を防ぐ。
    internal static ChartResolution Resolve(ChartResolutionRequest request, SqliteConnection connection, SqliteTransaction transaction)
    {
        ArgumentNullException.ThrowIfNull(request);
        var primary = ResolvePrimary(request, connection, transaction);
        // 外部IDの名前空間はaliasのSourceNameと独立。別サービスの同じ数値を混ぜない。
        if (request.ExternalSongId is < 0 ||
            (request.ExternalSongId.HasValue && string.IsNullOrWhiteSpace(request.ExternalSourceName)) ||
            (request.ExternalSourceName is not null && (string.IsNullOrWhiteSpace(request.ExternalSourceName) ||
                request.ExternalSourceName != request.ExternalSourceName.Trim())))
            return new(request, null, [new("INVALID_EXTERNAL_ID", "外部IDは非負整数、直接IDには空白のない出典名が必要です。")],
                primary.Candidates, primary.TitleEvidence);
        if (primary.Issues.Any(i => i.Code.StartsWith("INVALID_", StringComparison.Ordinal))) return primary;

        var source = request.ExternalSourceName ?? IidxDataTableProvider.SourceName;
        var evidence = new List<ExternalSongEvidence>();
        using (var query = connection.CreateCommand())
        {
            query.Transaction = transaction;
            query.CommandText = """
                SELECT external_song_id,tag,title FROM external_song_ids
                WHERE source_name=$source AND is_active=1
                  AND (($id IS NOT NULL AND external_song_id=$id) OR ($id IS NULL AND normalized_title=$title))
                ORDER BY external_song_id;
                """;
            query.Parameters.AddWithValue("$source", source);
            query.Parameters.AddWithValue("$id", (object?)request.ExternalSongId ?? DBNull.Value);
            query.Parameters.AddWithValue("$title", request.Title is null ? DBNull.Value : TitleNormalizer.Normalize(request.Title));
            using var reader = query.ExecuteReader();
            while (reader.Read()) evidence.Add(new(source, reader.GetInt64(0), reader.GetString(1), reader.GetString(2),
                request.ExternalSongId.HasValue ? "DIRECT_ID" : "TITLE_DERIVED"));
        }
        // 補助経路がない場合、理由コードを含め従来の結果をそのまま返す。
        if (evidence.Count == 0) return primary;
        var tags = evidence.Select(e => e.Tag).Distinct(StringComparer.Ordinal).ToArray();
        string? primaryTag = primary.ChartId.HasValue
            ? primary.Candidates.Single(c => c.ChartId == primary.ChartId).Tag : null;
        // 譜面不存在・level/notes矛盾でも曲の確定自体は済んでいる。譜面検証は弱めない。
        if (primaryTag is null && primary.Issues.All(i => i.Code is "CHART_NOT_FOUND" or "LEVEL_MISMATCH" or "NOTES_MISMATCH"))
            primaryTag = request.Tag ?? primary.TitleEvidence.Select(e => e.Tag).Distinct().SingleOrDefault();
        if (tags.Length == 1 && primaryTag == tags[0])
            return new(request, primary.ChartId, primary.Issues, primary.Candidates, primary.TitleEvidence, evidence);

        var candidates = primary.Candidates.ToList();
        TryParseChart(request.Difficulty, request.PlayStyle, out var style, out var difficulty);
        using (var query = connection.CreateCommand())
        {
            query.Transaction = transaction;
            query.CommandText = """
                SELECT c.chart_id,c.tag,s.title,c.play_style,c.difficulty,c.level,c.total_notes,s.is_active,c.is_active
                FROM charts c JOIN songs s ON s.tag=c.tag WHERE c.play_style=$style AND c.difficulty=$difficulty ORDER BY c.chart_id;
                """;
            query.Parameters.AddWithValue("$style", style);
            query.Parameters.AddWithValue("$difficulty", difficulty);
            using var reader = query.ExecuteReader();
            while (reader.Read())
                if (tags.Contains(reader.GetString(1), StringComparer.Ordinal) && candidates.All(c => c.ChartId != reader.GetInt64(0)))
                    candidates.Add(new(reader.GetInt64(0), reader.GetString(1), reader.GetString(2), reader.GetString(3), reader.GetString(4),
                        reader.IsDBNull(5) ? null : reader.GetInt32(5), reader.IsDBNull(6) ? null : reader.GetInt32(6),
                        reader.GetInt64(7) == 1, reader.GetInt64(8) == 1));
        }
        var code = tags.Length > 1 ? "EXTERNAL_ID_AMBIGUOUS" : primaryTag is null ? "EXTERNAL_ID_REVIEW_REQUIRED" : "EXTERNAL_ID_CONFLICT";
        // Importer既存のreason_detail保存だけでも外部ID・候補・元経路の不一致理由を追える。
        var detail = JsonSerializer.Serialize(new { message = "補助照合の候補を手動確認してください。自動確定しません。",
            primaryTag, externalEvidence = evidence, primaryIssues = primary.Issues });
        return new(request, null, new[] { new ChartResolutionIssue(code, detail) }.Concat(primary.Issues), candidates, primary.TitleEvidence, evidence);
    }

    private static ChartResolution ResolvePrimary(ChartResolutionRequest request, SqliteConnection connection, SqliteTransaction transaction)
    {
        ArgumentNullException.ThrowIfNull(request);
        var issues = new List<ChartResolutionIssue>();
        var candidates = new List<ChartCandidate>();
        var evidence = new List<SongTitleEvidence>();
        ChartResolution Result(long? id = null) => new(request, id, issues, candidates, evidence);
        ChartResolution Fail(string code, string detail)
        {
            issues.Add(new(code, detail));
            return Result();
        }

        if (!TryParseChart(request.Difficulty, request.PlayStyle, out var style, out var difficulty))
            return Fail("INVALID_DIFFICULTY", "SP/DPとB/N/H/A/Lを一意に解釈できません。");
        if (request.Level is < 1 or > 12) issues.Add(new("INVALID_LEVEL", "levelは1～12またはnullで指定してください。"));
        if (request.TotalNotes is < 0) issues.Add(new("INVALID_NOTES", "total_notesは0以上またはnullで指定してください。"));
        if (request.SourceName is not null && (string.IsNullOrWhiteSpace(request.SourceName) || request.SourceName != request.SourceName.Trim()))
            issues.Add(new("INVALID_SOURCE", "出典は空・前後空白を許可しません。"));
        if (request.Tag is not null && string.IsNullOrWhiteSpace(request.Tag))
            issues.Add(new("INVALID_TAG", "指定tagが空です。"));
        if (request.Title is null && request.Tag is null && !request.ExternalSongId.HasValue)
            issues.Add(new("INVALID_TITLE", "タイトルまたはtagが必要です。"));
        if (request.Title is not null)
        {
            try
            {
                if (TitleNormalizer.Normalize(request.Title).Length == 0)
                    issues.Add(new("INVALID_TITLE", "指定タイトルが空です。"));
            }
            catch (ArgumentException) { issues.Add(new("INVALID_TITLE", "タイトルのUnicodeが不正です。")); }
        }
        if (issues.Count > 0) return Result();

        var tags = new List<string>();
        if (request.Title is not null)
        {
            var match = SongAliasRepository.FindCandidates(connection, transaction, request.Title, request.SourceName);
            evidence.AddRange(match.Evidence);
            tags.AddRange(match.Tags);
            // INFINITAS入力だけ、通常の照合キーで見つからない（または指定tagが含まれない）ときに、
            // 記号・空白・ダイアクリティカルマークを無視した緩いキーで曲名を探す。一意性とlevel/Notesは後段で検証する。
            if (IsInfinitas(request) && (tags.Count == 0 || (request.Tag is not null && !tags.Contains(request.Tag, StringComparer.Ordinal))))
            {
                var loose = LooseTitleEvidence(connection, transaction, request.Title);
                evidence.AddRange(loose);
                tags.AddRange(loose.Select(e => e.Tag).Where(t => !tags.Contains(t, StringComparer.Ordinal)).Distinct(StringComparer.Ordinal));
            }
        }
        // 候補情報は曖昧・矛盾時にも返す。level/notesや活動状態で候補を間引かない。
        using (var query = connection.CreateCommand())
        {
            query.Transaction = transaction;
            query.CommandText = """
                SELECT c.chart_id,c.tag,s.title,c.play_style,c.difficulty,c.level,c.total_notes,s.is_active,c.is_active
                FROM charts c JOIN songs s ON s.tag=c.tag
                WHERE c.play_style=$style AND c.difficulty=$difficulty ORDER BY c.tag,c.chart_id;
                """;
            query.Parameters.AddWithValue("$style", style);
            query.Parameters.AddWithValue("$difficulty", difficulty);
            using var reader = query.ExecuteReader();
            while (reader.Read())
                if (tags.Contains(reader.GetString(1), StringComparer.Ordinal) || request.Tag == reader.GetString(1))
                    candidates.Add(new(reader.GetInt64(0), reader.GetString(1), reader.GetString(2), reader.GetString(3),
                        reader.GetString(4), reader.IsDBNull(5) ? null : reader.GetInt32(5),
                        reader.IsDBNull(6) ? null : reader.GetInt32(6), reader.GetInt64(7) == 1, reader.GetInt64(8) == 1));
        }
        string tag;
        if (request.Tag is not null)
        {
            using var query = connection.CreateCommand();
            query.Transaction = transaction;
            query.CommandText = "SELECT 1 FROM songs WHERE tag=$tag;";
            query.Parameters.AddWithValue("$tag", request.Tag);
            if (query.ExecuteScalar() is null) return Fail("TAG_NOT_FOUND", "指定tagが存在しません。");
            if (request.Title is not null && !tags.Contains(request.Tag, StringComparer.Ordinal))
                return Fail("TAG_TITLE_MISMATCH", "指定tagはタイトル・対象aliasの候補に含まれません。");
            tag = request.Tag;
        }
        else
        {
            if (tags.Count == 0) return Fail("SONG_NOT_FOUND", "タイトル・対象aliasに一致する曲がありません。");
            var distinct = tags.Distinct(StringComparer.Ordinal).ToArray();
            if (distinct.Length > 1)
            {
                // 曖昧さの解消はINFINITAS入力だけに限定し、level/Notesや活動状態だけでは間引かない方針を他入力では維持する。
                var preferred = IsInfinitas(request)
                    ? PreferInfinitas(connection, transaction, distinct, style, difficulty, request.Level, request.TotalNotes) : null;
                if (preferred is null) return Fail("AMBIGUOUS_SONG", "複数tagに一致するため自動決定できません。");
                tag = preferred;
            }
            else tag = distinct[0];
        }
        var chart = candidates.SingleOrDefault(c => c.Tag == tag);
        if (chart is null) return Fail("CHART_NOT_FOUND", "確定したtagに指定譜面が存在しません。");
        if (request.Level.HasValue && chart.Level.HasValue && request.Level != chart.Level)
            issues.Add(new("LEVEL_MISMATCH", $"入力level={request.Level}、マスターlevel={chart.Level}。"));
        if (request.TotalNotes.HasValue && chart.TotalNotes.HasValue && request.TotalNotes != chart.TotalNotes)
            issues.Add(new("NOTES_MISMATCH", $"入力notes={request.TotalNotes}、マスターnotes={chart.TotalNotes}。"));
        return Result(issues.Count == 0 ? chart.ChartId : null);
    }

    private static bool IsInfinitas(ChartResolutionRequest request) =>
        request.SourceName is not null && InfinitasSourceNames.Contains(request.SourceName, StringComparer.Ordinal);

    /// <summary>緩い照合キーで一致した曲の証拠。SourceNameは通常の正式タイトル（null）・aliasと区別する。</summary>
    public const string LooseTitleSource = "LOOSE_TITLE_KEY";

    private static List<SongTitleEvidence> LooseTitleEvidence(SqliteConnection connection, SqliteTransaction transaction, string title)
    {
        var key = TitleNormalizer.LooseKey(title);
        var result = new List<SongTitleEvidence>();
        if (key.Length == 0) return result;
        using var query = connection.CreateCommand();
        query.Transaction = transaction;
        query.CommandText = "SELECT tag,title FROM songs ORDER BY tag;";
        using var reader = query.ExecuteReader();
        while (reader.Read())
            if (TitleNormalizer.LooseKey(reader.GetString(1)) == key)
                result.Add(new(reader.GetString(0), reader.GetString(1), LooseTitleSource));
        return result;
    }

    // 同名tagのうち、INFINITAS収録（in_inf=1）・曲が有効・指定譜面が有効なものがちょうど1つなら返す。
    // 複数残る場合（同名の別曲：SHOOTING STARなど）は、入力のlevelとNotesの両方が一致する譜面が
    // ちょうど1つのときだけ選ぶ。収録情報が未取得（NULL）の曲は選ばない。それ以外は曖昧のまま（推測で決めない）。
    private static string? PreferInfinitas(SqliteConnection connection, SqliteTransaction transaction,
        IReadOnlyList<string> tags, string style, string difficulty, int? level, int? notes)
    {
        var eligible = new List<(string Tag, int? Level, int? Notes)>();
        foreach (var tag in tags)
        {
            using var query = connection.CreateCommand();
            query.Transaction = transaction;
            query.CommandText = """
                SELECT c.level,c.total_notes FROM songs s JOIN charts c ON c.tag=s.tag
                WHERE s.tag=$tag AND s.is_active=1 AND s.in_inf=1
                  AND c.play_style=$style AND c.difficulty=$difficulty AND c.is_active=1;
                """;
            query.Parameters.AddWithValue("$tag", tag);
            query.Parameters.AddWithValue("$style", style);
            query.Parameters.AddWithValue("$difficulty", difficulty);
            using var reader = query.ExecuteReader();
            if (reader.Read())
                eligible.Add((tag, reader.IsDBNull(0) ? null : reader.GetInt32(0), reader.IsDBNull(1) ? null : reader.GetInt32(1)));
        }
        if (eligible.Count == 1) return eligible[0].Tag;
        if (eligible.Count > 1 && level.HasValue && notes.HasValue)
        {
            var exact = eligible.Where(e => e.Level == level && e.Notes == notes).ToArray();
            if (exact.Length == 1) return exact[0].Tag;
        }
        return null;
    }

    /// <summary>人が確認した元行だけの選択。自動照合の候補・矛盾も判断記録に残す。</summary>
    internal static ChartResolution ResolveManual(ChartResolutionRequest request, ChartCandidate selected,
        SqliteConnection connection, SqliteTransaction transaction)
    {
        var automatic = Resolve(request, connection, transaction);
        using var query = connection.CreateCommand();
        query.Transaction = transaction;
        query.CommandText = """
            SELECT c.chart_id,c.tag,s.title,c.play_style,c.difficulty,c.level,c.total_notes,s.is_active,c.is_active
            FROM charts c JOIN songs s ON s.tag=c.tag WHERE c.chart_id=$id;
            """;
        query.Parameters.AddWithValue("$id", selected.ChartId);
        using var reader = query.ExecuteReader();
        ChartCandidate? current = reader.Read() ? new(reader.GetInt64(0), reader.GetString(1), reader.GetString(2),
            reader.GetString(3), reader.GetString(4), reader.IsDBNull(5) ? null : reader.GetInt32(5),
            reader.IsDBNull(6) ? null : reader.GetInt32(6), reader.GetInt64(7) == 1, reader.GetInt64(8) == 1) : null;
        var error = current != selected ? "選択後に譜面マスターが変化しました。再確認してください。"
            : ManualIncompatibility(request, selected);
        if (automatic.Issues.Any(i => i.Code.StartsWith("INVALID_", StringComparison.Ordinal)))
            error = "元行の不正値は手動選択で解決できません。";
        // 入力にあるtagの差替えや、確定済み対応の変更は別の訂正工程とする。
        if (request.Tag is not null && request.Tag != selected.Tag)
            error = "元行のtagと選択譜面が一致しません。tagの訂正はこの操作ではできません。";
        if (automatic.ChartId.HasValue && automatic.ChartId != selected.ChartId)
            error = "自動照合で確定した譜面の付替えはできません。";
        return new(request, error is null ? selected.ChartId : null,
            error is null ? [] : [new("MANUAL_SELECTION_INVALID", error)],
            automatic.Candidates.Append(selected).DistinctBy(c => c.ChartId), automatic.TitleEvidence, automatic.ExternalEvidence);
    }

    public static string? ManualIncompatibility(ChartResolutionRequest request, ChartCandidate chart)
    {
        if (!TryParseChart(request.Difficulty, request.PlayStyle, out var style, out var difficulty)
            || chart.PlayStyle != style || chart.Difficulty != difficulty) return "SP/DP・譜面種別が一致しません。";
        if (request.Tag is not null && request.Tag != chart.Tag) return "元行のtagと一致しません。";
        if (request.Level.HasValue && chart.Level.HasValue && request.Level != chart.Level)
            return "levelが一致しません。マスター・元入力を確認してください。";
        if (request.TotalNotes.HasValue && chart.TotalNotes.HasValue && request.TotalNotes != chart.TotalNotes)
            return "Notesが一致しません。譜面改訂の扱いは別途確認が必要です。";
        return null;
    }

    internal static bool TryParseChart(string? value, string? suppliedStyle, out string style, out string difficulty)
    {
        style = suppliedStyle ?? "";
        difficulty = value ?? "";
        // 外部表記を列挙した範囲でのみ変換する。SB/SBo等のProvider固有slotは受理しない。
        if (difficulty.Length == 3 && (difficulty.StartsWith("SP", StringComparison.Ordinal) || difficulty.StartsWith("DP", StringComparison.Ordinal)))
        {
            var embeddedStyle = difficulty[..2];
            if (suppliedStyle is not null && suppliedStyle != embeddedStyle) return false;
            style = embeddedStyle;
            difficulty = difficulty[2..];
        }
        difficulty = difficulty switch
        {
            "BEGINNER" => "B", "NORMAL" => "N", "HYPER" => "H",
            "ANOTHER" => "A", "LEGGENDARIA" => "L", _ => difficulty
        };
        return style is "SP" or "DP" && difficulty is "B" or "N" or "H" or "A" or "L";
    }
}
