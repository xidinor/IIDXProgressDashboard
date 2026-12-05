using IIDXProgressDashboard.Database;
using IIDXProgressDashboard.Import;

namespace IIDXProgressDashboard.Dashboard;

/// <summary>
/// 準備済みの配置先で、保存済みの旧履歴コピーを同じ移行元GUIDのまま再取込する明示操作。
/// </summary>
/// <remarks>
/// <para>INIのSourceId・Legacy・Databaseだけを使い、新しいGUIDを発行しない。別GUIDで取り込むと
/// 同じプレイが別の元行として二重登録されるため、INIが無い・不正な場合は何もしない。</para>
/// <para>登録済みの元行は重複、保留中で元行が不変の行は現在の照合規則で再照合される（既存Importerの契約）。
/// バックアップ・トランザクション・監査はImporterが行う。原本の旧履歴DB（data/等）には触れない。</para>
/// </remarks>
public static class BetaLegacyReimport
{
    public const string LockFileName = "legacy-reimport.lock";

    public static async Task<LegacyImportResult> ReimportAsync(string directory)
    {
        directory = Path.GetFullPath(directory);
        // 事前準備・再取込の同時実行を拒否する。ロックファイルの存在だけでは実行中と判定しない。
        using var gate = new FileStream(Path.Combine(directory, LockFileName), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        var settings = BetaSettings.Read(directory);
        if (!File.Exists(settings.DatabasePath))
            throw new FileNotFoundException("INIのDatabaseが見つかりません。新しいDBを作らずに中止します。", settings.DatabasePath);
        if (!File.Exists(settings.LegacyPath))
            throw new FileNotFoundException("INIのLegacy（準備時に保存した旧履歴のコピー）が見つかりません。", settings.LegacyPath);
        var database = new DatabaseInitializer(settings.DatabasePath);
        // 既存DBのスキーマ検証と必要な移行（移行前バックアップ付き）。未知スキーマはここで拒否される。
        database.Initialize();
        return await new LegacyInfinitasLogImporter(database, Path.Combine(settings.Directory, "backups"))
            .ImportAsync(settings.LegacyPath, settings.SourceId).ConfigureAwait(false);
    }
}
