namespace IIDXProgressDashboard
{
    internal static class Program
    {
        /// <summary>
        ///  The main entry point for the application.
        /// </summary>
        [STAThread]
        static void Main(string[] args)
        {
            // 事前準備は明示指定時だけ実行する。通常起動は旧履歴・Refluxを取り込まない。
            // 再取込も明示指定時だけ実行する。INIの移行元GUIDを使い、新しいGUIDを発行しない。
            if (args is ["--reimport-legacy"])
            {
                try
                {
                    var result = Dashboard.BetaLegacyReimport.ReimportAsync(AppContext.BaseDirectory).GetAwaiter().GetResult();
                    File.WriteAllText(Path.Combine(AppContext.BaseDirectory, "legacy-reimport-result.txt"),
                        $"{result.Status}: read={result.Read}, imported={result.Imported}, duplicate={result.Duplicates}, unresolved={result.Unresolved}, invalid={result.Invalid}, conflict={result.Conflicts}, backup={result.BackupPath}\n");
                }
                catch (Exception ex)
                {
                    try { File.WriteAllText(Path.Combine(AppContext.BaseDirectory, "legacy-reimport-error.txt"), ex.ToString()); }
                    catch (Exception) { Console.Error.WriteLine(ex.Message); }
                    Environment.ExitCode = 1;
                }
                return;
            }
            if (args is ["--import-pred", var predPath])
            {
                try
                {
                    var result = Dashboard.BetaPredImport.ImportAsync(AppContext.BaseDirectory, predPath).GetAwaiter().GetResult();
                    var lines = new List<string>
                    {
                        $"{result.Status}: read={result.Read}, matched={result.Matched}, unmatched={result.Unmatched}, aliasesAdded={result.AliasesAdded}, aliasesSkipped={result.AliasesSkipped}, backup={result.BackupPath}"
                    };
                    lines.AddRange(result.UnmatchedRows.Select(r => $"UNMATCHED\t{r.CpiChartId}\t{r.Difficulty}\t{r.Reason}\t{r.Title}"));
                    File.WriteAllLines(Path.Combine(AppContext.BaseDirectory, "pred-import-result.txt"), lines);
                }
                catch (Exception ex)
                {
                    try { File.WriteAllText(Path.Combine(AppContext.BaseDirectory, "pred-import-error.txt"), ex.ToString()); }
                    catch (Exception) { Console.Error.WriteLine(ex.Message); }
                    Environment.ExitCode = 1;
                }
                return;
            }
            if (args.Length > 0)
            {
                try
                {
                    if (args.Length != 3 || args[0] != "--prepare-beta")
                        throw new ArgumentException("Usage: --prepare-beta <新形式マスター・4表DB> <旧履歴DB> | --reimport-legacy | --import-pred <CPI:Next data.js>");
                    var result = Dashboard.BetaPreparation.PrepareAsync(AppContext.BaseDirectory, args[1], args[2]).GetAwaiter().GetResult();
                    File.WriteAllText(Path.Combine(AppContext.BaseDirectory, "beta-preparation-result.txt"),
                        $"{result.Status}: read={result.Read}, imported={result.Imported}, duplicate={result.Duplicates}, unresolved={result.Unresolved}, invalid={result.Invalid}, conflict={result.Conflicts}\n");
                    return;
                }
                catch (Exception ex)
                {
                    try { File.WriteAllText(Path.Combine(AppContext.BaseDirectory, "beta-preparation-error.txt"), ex.ToString()); }
                    catch (Exception) { Console.Error.WriteLine(ex.Message); }
                    Environment.ExitCode = 1;
                    return;
                }
            }
            // To customize application configuration such as set high DPI settings or default font,
            // see https://aka.ms/applicationconfiguration.
            ApplicationConfiguration.Initialize();
            Application.Run(new Form1());
        }
    }
}
