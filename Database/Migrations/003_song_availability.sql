-- ============================================================
-- v3: 曲単位のAC / INFINITAS収録フラグ
--
-- IIDX関連データ（Textage actbl由来）の in_ac / in_inf を保持する。
-- NULLは「入力元が収録情報を持たない・未取得」で、0（未収録）と区別する。
-- 既存行・chart_id・履歴は変更しない。譜面単位の収録はこの列で表さない。
-- ============================================================

ALTER TABLE songs ADD COLUMN in_ac INTEGER
    CHECK (in_ac IS NULL OR in_ac IN (0, 1));

ALTER TABLE songs ADD COLUMN in_inf INTEGER
    CHECK (in_inf IS NULL OR in_inf IN (0, 1));
