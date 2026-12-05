-- ============================================================
-- v4: CPI:Next Pred（譜面の推定難易度）
--
-- CPI:Nextの data.js（CSV）を取込単位（import_runs）ごとに保存する。
-- 表示は最新の成功取込を使い、過去の取込は監査用に残す。
-- chart_idはurlのTextage tag＋譜面種別で照合した結果。照合できない行もNULLで元行を保持する。
-- Pred値はCPI:Next側で空の行（url空欄のHYPER等）があるためNULLを許す。
-- ============================================================

CREATE TABLE pred_imports (
    import_run_id       INTEGER PRIMARY KEY,

    feature_data_id     TEXT,
    sha256              TEXT NOT NULL,
    row_count           INTEGER NOT NULL
                        CHECK (row_count >= 0),

    FOREIGN KEY(import_run_id)
        REFERENCES import_runs(import_run_id)
        ON DELETE RESTRICT
);

CREATE TABLE pred_entries (
    import_run_id       INTEGER NOT NULL,
    cpi_chart_id        INTEGER NOT NULL,

    chart_id            INTEGER,
    tag                 TEXT,

    title               TEXT NOT NULL,
    difficulty          TEXT NOT NULL
                        CHECK (difficulty IN ('B', 'N', 'H', 'A', 'L')),
    original_level      INTEGER NOT NULL
                        CHECK (original_level BETWEEN 1 AND 12),

    easy_pred           REAL,
    normal_pred         REAL,
    hard_pred           REAL,

    features            TEXT,
    in_ac               INTEGER NOT NULL
                        CHECK (in_ac IN (0, 1)),
    in_inf              INTEGER NOT NULL
                        CHECK (in_inf IN (0, 1)),

    official_title      TEXT,
    official_title_inf  TEXT,
    url                 TEXT,

    match_status        TEXT NOT NULL
                        CHECK (match_status IN ('MATCHED', 'UNMATCHED')),
    match_detail        TEXT,

    raw_row             TEXT NOT NULL,

    PRIMARY KEY (
        import_run_id,
        cpi_chart_id
    ),

    FOREIGN KEY(import_run_id)
        REFERENCES pred_imports(import_run_id)
        ON DELETE RESTRICT,

    FOREIGN KEY(chart_id)
        REFERENCES charts(chart_id)
        ON DELETE RESTRICT,

    CHECK (
        (match_status = 'MATCHED' AND chart_id IS NOT NULL)
        OR (match_status = 'UNMATCHED' AND chart_id IS NULL)
    )
);

CREATE INDEX idx_pred_entries_chart
    ON pred_entries(chart_id);
