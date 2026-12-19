-- The bug report database (binding REPORTS), separate from the directory: launcher 1.6.0 and later.
-- Kept 90 days, at most 5000 rows and 400 MB (see worker.mjs).
CREATE TABLE IF NOT EXISTS reports (
    id TEXT PRIMARY KEY, created INTEGER NOT NULL, day INTEGER NOT NULL,
    category TEXT NOT NULL, version TEXT NOT NULL, engine TEXT NOT NULL,
    text TEXT NOT NULL, contact TEXT, system TEXT NOT NULL, logs TEXT,
    forwarded INTEGER NOT NULL DEFAULT 0
);
CREATE INDEX IF NOT EXISTS reports_day ON reports(day);
CREATE INDEX IF NOT EXISTS reports_created ON reports(created);
