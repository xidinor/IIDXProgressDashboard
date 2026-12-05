-- ============================================================
-- v5: 非公式難易度表の廃止
--
-- 譜面の分類はCPI:Next Pred（v4）へ移行した。難易度表の3表と、難易度表取込で
-- 保留・解決済みになった未解決行を削除する。移行前のDBはMigrationRunnerがバックアップする。
-- 難易度表取込の監査行（import_runs）は取込履歴として残す。
-- ============================================================

DELETE FROM unresolved_imports
WHERE source_system = 'DIFFICULTY_TABLE';

DROP INDEX idx_difficulty_entries_rank;
DROP TABLE difficulty_table_entries;

DROP INDEX idx_difficulty_ranks_sort;
DROP TABLE difficulty_ranks;

DROP INDEX idx_difficulty_tables_lookup;
DROP TABLE difficulty_tables;
