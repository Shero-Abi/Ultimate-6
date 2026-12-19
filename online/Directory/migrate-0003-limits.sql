-- One-time migration to the abuse limits (registration caps, idle clean-up). Run it before the new
-- Worker, exactly once. Adds two nullable columns, three indexes and one table; changes no data
-- except dating existing profiles (seen today, created yesterday, so they do not use up today's
-- registration limit) so the idle clean-up starts counting from now.
ALTER TABLE profiles ADD COLUMN created INTEGER;
ALTER TABLE profiles ADD COLUMN seen INTEGER;
CREATE INDEX IF NOT EXISTS profiles_created ON profiles(created);
CREATE INDEX IF NOT EXISTS profiles_seen ON profiles(seen);
UPDATE profiles SET created=CAST(strftime('%s','now') AS INTEGER)/86400-1, seen=CAST(strftime('%s','now') AS INTEGER)/86400 WHERE seen IS NULL;
CREATE TABLE IF NOT EXISTS throttle (key TEXT PRIMARY KEY, day INTEGER NOT NULL, n INTEGER NOT NULL);
CREATE INDEX IF NOT EXISTS throttle_day ON throttle(day);
