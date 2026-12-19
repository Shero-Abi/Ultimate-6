-- Fresh directories only. Existing directories run the migrate-*.sql files they lack, in order.
CREATE TABLE IF NOT EXISTS profiles (
    id TEXT PRIMARY KEY, digest TEXT NOT NULL UNIQUE, name TEXT NOT NULL, server_id TEXT,
    created INTEGER, seen INTEGER
);
CREATE UNIQUE INDEX IF NOT EXISTS listing_identity ON profiles(server_id);
CREATE INDEX IF NOT EXISTS profiles_created ON profiles(created);
CREATE INDEX IF NOT EXISTS profiles_seen ON profiles(seen);
CREATE TABLE IF NOT EXISTS contacts (
    sender TEXT NOT NULL REFERENCES profiles(id) ON DELETE CASCADE,
    recipient TEXT NOT NULL REFERENCES profiles(id) ON DELETE CASCADE,
    state TEXT NOT NULL CHECK(state IN ('pending','friends','blocked')),
    CHECK(sender <> recipient), PRIMARY KEY(sender,recipient)
);
CREATE UNIQUE INDEX IF NOT EXISTS pair ON contacts(min(sender,recipient),max(sender,recipient));
CREATE INDEX IF NOT EXISTS incoming ON contacts(recipient);
CREATE TABLE IF NOT EXISTS sessions (
    owner TEXT PRIMARY KEY REFERENCES profiles(id) ON DELETE CASCADE,
    session TEXT NOT NULL UNIQUE,
    scope TEXT NOT NULL CHECK(scope IN ('public','friends','code')),
    title TEXT, slots INTEGER, target TEXT NOT NULL, expires INTEGER NOT NULL, description TEXT
);
CREATE INDEX IF NOT EXISTS expiry ON sessions(expires);
-- Registrations per address and day under a keyed hash (no address stored); rows last one day.
CREATE TABLE IF NOT EXISTS throttle (key TEXT PRIMARY KEY, day INTEGER NOT NULL, n INTEGER NOT NULL);
CREATE INDEX IF NOT EXISTS throttle_day ON throttle(day);
