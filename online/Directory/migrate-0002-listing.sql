-- One-time migration of a 1.1.0 directory. Run it before the new Worker, exactly once.
-- Adds two nullable columns and one index. No drop, no rewrite, no change to existing rows.
-- The 1.1.0 Worker names its columns explicitly and keeps working on the migrated schema.
ALTER TABLE profiles ADD COLUMN server_id TEXT;
ALTER TABLE sessions ADD COLUMN description TEXT;
CREATE UNIQUE INDEX IF NOT EXISTS listing_identity ON profiles(server_id);
