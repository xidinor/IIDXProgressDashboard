using Microsoft.Data.Sqlite;

namespace IIDXProgressDashboard.Dashboard;

/// <summary>表示は読取専用の一貫したsnapshot。曲名で履歴を結合しない。</summary>
public sealed class DashboardRepository(string path)
{
    public DashboardSnapshot Read()
    {
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        { DataSource = Path.GetFullPath(path), Mode = SqliteOpenMode.ReadOnly, ForeignKeys = true, Pooling = false }.ToString());
        connection.Open();
        using var transaction = connection.BeginTransaction(deferred: true);
        SqliteCommand Query(string sql)
        {
            var cmd = connection.CreateCommand(); cmd.Transaction = transaction; cmd.CommandText = sql; return cmd;
        }
        var histories = new Dictionary<long, List<HistoryPoint>>();
        using (var cmd = Query("SELECT play_id,chart_id,played_at,clear_lamp,score,miss_count,raw_data,option_style_1,option_style_2 FROM play_history ORDER BY played_at,play_id;"))
        using (var r = cmd.ExecuteReader())
            while (r.Read())
            {
                long id = r.GetInt64(1);
                if (!histories.TryGetValue(id, out var list)) histories[id] = list = [];
                list.Add(new(r.GetInt64(0), id, list.Count + 1, r.GetString(2), r.GetInt32(3), r.GetInt32(4),
                    r.IsDBNull(5) ? null : r.GetInt32(5), DisplayValues.IsMinute(r.IsDBNull(6) ? null : r.GetString(6)),
                    DisplayValues.Options(r.IsDBNull(7) ? null : r.GetString(7), r.IsDBNull(8) ? null : r.GetString(8),
                        r.IsDBNull(6) ? null : r.GetString(6))));
            }
        // Predは最新の成功取込（SUCCESS/PARTIAL）だけを使う。照合できた行のみ。
        PredImportInfo? predImport = null;
        using (var cmd = Query("""
            SELECT p.import_run_id,p.feature_data_id,r.completed_at FROM pred_imports p JOIN import_runs r USING(import_run_id)
            WHERE r.status IN ('SUCCESS','PARTIAL') ORDER BY p.import_run_id DESC LIMIT 1;
            """))
        using (var r = cmd.ExecuteReader())
            if (r.Read()) predImport = new(r.GetInt64(0), r.IsDBNull(1) ? null : r.GetString(1), r.IsDBNull(2) ? null : r.GetString(2));
        var preds = new Dictionary<long, PredValues>();
        if (predImport is not null)
        {
            using var cmd = Query("""
                SELECT chart_id,easy_pred,normal_pred,hard_pred,in_ac,in_inf FROM pred_entries
                WHERE import_run_id=$run AND match_status='MATCHED' ORDER BY cpi_chart_id;
                """);
            cmd.Parameters.AddWithValue("$run", predImport.ImportRunId);
            using var r = cmd.ExecuteReader();
            // 同じ譜面に複数行が照合された場合は、CPI:Next側のchart_idが小さい行を使う。
            while (r.Read()) preds.TryAdd(r.GetInt64(0), new(r.IsDBNull(1) ? null : r.GetDouble(1), r.IsDBNull(2) ? null : r.GetDouble(2),
                r.IsDBNull(3) ? null : r.GetDouble(3), r.GetInt64(4) == 1, r.GetInt64(5) == 1));
        }
        var charts = new List<ChartView>();
        using (var cmd = Query("SELECT c.chart_id,s.title,c.play_style,c.difficulty,c.level,c.total_notes,c.is_active AND s.is_active FROM charts c JOIN songs s ON s.tag=c.tag ORDER BY s.title,c.play_style,c.difficulty;"))
        using (var r = cmd.ExecuteReader())
            while (r.Read()) charts.Add(new(r.GetInt64(0), r.GetString(1), r.GetString(2), r.GetString(3),
                r.IsDBNull(4) ? null : r.GetInt32(4), r.IsDBNull(5) ? null : r.GetInt32(5), r.GetInt32(6) != 0,
                histories.GetValueOrDefault(r.GetInt64(0)) ?? [], preds.GetValueOrDefault(r.GetInt64(0))));
        using var pending = Query("SELECT count(*) FROM unresolved_imports WHERE status='PENDING';");
        return new(charts, predImport, Convert.ToInt32(pending.ExecuteScalar()));
    }
}
