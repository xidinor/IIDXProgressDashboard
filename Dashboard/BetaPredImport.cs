using IIDXProgressDashboard.Database;
using IIDXProgressDashboard.Pred;

namespace IIDXProgressDashboard.Dashboard;

/// <summary>準備済みの配置先（INIのDatabase）へ、指定したCPI:Next data.jsのPredを取り込む明示操作。</summary>
/// <remarks>data.jsは読取専用で開き、変更しない。バックアップは配置先の backups/ に作る。</remarks>
public static class BetaPredImport
{
    public const string LockFileName = "pred-import.lock";

    public static async Task<PredImportResult> ImportAsync(string directory, string dataJsPath)
    {
        directory = Path.GetFullPath(directory);
        using var gate = new FileStream(Path.Combine(directory, LockFileName), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        var settings = BetaSettings.Read(directory);
        if (!File.Exists(settings.DatabasePath))
            throw new FileNotFoundException("INIのDatabaseが見つかりません。新しいDBを作らずに中止します。", settings.DatabasePath);
        var database = new DatabaseInitializer(settings.DatabasePath);
        // 既存DBのスキーマ検証と必要な移行（v4：Predテーブル追加。移行前バックアップ付き）。
        database.Initialize();
        return await new PredImportService(database, Path.Combine(settings.Directory, "backups")).ImportFileAsync(dataJsPath).ConfigureAwait(false);
    }
}
