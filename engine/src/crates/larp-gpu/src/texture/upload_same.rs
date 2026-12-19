//! An event that would upload into a texture object's host copy exactly
//! the bytes its last upload carried is not uploaded again
//! (`LARP_U6_OBJECT_UPLOAD_SAME`).
//!
//! A texture object the title fills goes up whole at every event that says
//! its memory written (`crate::texevents` `feed_made`: the last Unmap of a
//! lock that may write, read from title memory, detiled into upload memory,
//! copied ahead of the next submission's lists). "No event is skipped as a
//! repeat": a texture locked and unlocked every frame with the same contents
//! is read, detiled and copied every frame.
//!
//! An upload is left out when all of this holds, for one host copy:
//! - its last upload that was queued came from the same title texture, the
//!   same first level and the same runs of memory, and every byte of those
//!   runs is the same now ([`Store::check`]: the bytes themselves are kept and
//!   compared, not a hash); detiling is a function of the layout (the title
//!   texture's) and those bytes, so the upload would be the same;
//! - nothing but these uploads writes that host copy: only the title's own
//!   objects are checked (not the textures of views placed in their memory,
//!   which `crate::texture::alias` may bring up to date from a texture the
//!   host writes), never one the host wrote by a copy or resolve
//!   (`crate::texture::host_wrote`, which a lock's write path also takes),
//!   never a video plane;
//! - no upload of it is under way on another thread ([`Store`]'s `busy`):
//!   one under way may still land after the last one kept; the left-out
//!   event then stands where an earlier queue order would have put it, an
//!   order two events at once could have had before.
//!
//! The kept bytes are bounded ([`BYTES_MOST`], oldest idle first); a host
//! copy not kept, or gone (its `Weak`), is uploaded as before.
//!
//! `LARP_U6_OBJECT_UPLOAD_SAME`: unset, `0` or `off` as before; `count`
//! keeps and compares, counts what would be left out, uploads as before;
//! `1`, `on` or `true` leaves those uploads out. An INFO line every 5 s.

use std::collections::HashMap;
use std::sync::atomic::{AtomicU64, Ordering::Relaxed};
use std::sync::{Arc, Mutex, OnceLock, Weak};

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub(crate) enum Mode {
    Off,
    Count,
    On,
}

pub(crate) fn parse_mode(value: Option<&str>) -> Mode {
    match value.map(str::trim) {
        Some(v) if v.eq_ignore_ascii_case("count") => Mode::Count,
        Some(v) if v == "1" || v.eq_ignore_ascii_case("on") || v.eq_ignore_ascii_case("true") || v.eq_ignore_ascii_case("yes") => {
            Mode::On
        }
        _ => Mode::Off,
    }
}

pub(crate) fn mode() -> Mode {
    static MODE: OnceLock<Mode> = OnceLock::new();
    *MODE.get_or_init(|| {
        let mode = parse_mode(std::env::var("LARP_U6_OBJECT_UPLOAD_SAME").ok().as_deref());
        tracing::info!(
            ?mode,
            "texture objects: an event carrying exactly the bytes of its texture's last upload is not uploaded again \
             (LARP_U6_OBJECT_UPLOAD_SAME, default off)"
        );
        mode
    })
}

/// The most bytes kept for comparison in all.
pub(crate) const BYTES_MOST: usize = 128 << 20;
/// The largest texture memory kept for comparison.
pub(crate) const ONE_MOST: usize = 16 << 20;

/// What one host copy's last queued upload carried.
struct Entry<T> {
    host: Weak<T>,
    resource: usize,
    first: u32,
    runs: Vec<(u64, u64)>,
    /// The texture memory as read for it (only its runs count); empty while
    /// none is kept.
    bytes: Vec<u8>,
    /// Uploads of it decided and not yet queued or dropped.
    busy: u32,
    used: u64,
}

/// What [`Store::check`] says of an event.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub(crate) enum Check {
    /// The last queued upload carried these very bytes: no upload needed.
    Same,
    /// Upload as before; [`Store::queued`] or [`Store::dropped`] follows.
    Upload,
}

/// The last uploads, by host copy (`Arc` address, its `Weak` to tell a
/// new one at the same address apart).
pub(crate) struct Store<T> {
    entries: HashMap<usize, Entry<T>>,
    bytes: usize,
    clock: u64,
    most: usize,
}

fn same_runs(a: &[u8], b: &[u8], runs: &[(u64, u64)]) -> bool {
    runs.iter().all(|&(at, len)| {
        let (at, end) = (at as usize, (at + len) as usize);
        a.get(at..end).is_some_and(|x| b.get(at..end).is_some_and(|y| x == y))
    })
}

impl<T> Store<T> {
    pub(crate) fn new(most: usize) -> Store<T> {
        Store { entries: HashMap::new(), bytes: 0, clock: 0, most }
    }

    /// An event of `host` from title texture `resource`, levels from
    /// `first`, its memory read as `tiled` over `runs`.
    pub(crate) fn check(&mut self, host: &Arc<T>, resource: usize, first: u32, runs: &[(u64, u64)], tiled: &[u8]) -> Check {
        self.clock += 1;
        let key = Arc::as_ptr(host) as *const () as usize;
        let clock = self.clock;
        let entry = self.entries.entry(key).or_insert_with(|| Entry {
            host: Arc::downgrade(host),
            resource,
            first,
            runs: Vec::new(),
            bytes: Vec::new(),
            busy: 0,
            used: clock,
        });
        if !Weak::ptr_eq(&entry.host, &Arc::downgrade(host)) || entry.host.strong_count() == 0 {
            // Another host copy at the address: what was kept is not its.
            self.bytes -= entry.bytes.len();
            *entry = Entry { host: Arc::downgrade(host), resource, first, runs: Vec::new(), bytes: Vec::new(), busy: 0, used: clock };
        }
        entry.used = clock;
        if entry.busy == 0
            && !entry.bytes.is_empty()
            && entry.resource == resource
            && entry.first == first
            && entry.runs == runs
            && same_runs(&entry.bytes, tiled, runs)
        {
            return Check::Same;
        }
        entry.busy += 1;
        Check::Upload
    }

    /// The upload [`Store::check`] allowed was queued: its bytes are the
    /// host copy's last (kept when they fit).
    #[cfg_attr(not(test), allow(dead_code))]
    pub(crate) fn queued(&mut self, host: &Arc<T>, resource: usize, first: u32, runs: &[(u64, u64)], tiled: &[u8]) {
        let bytes = if tiled.len() <= ONE_MOST.min(self.most) { tiled.to_vec() } else { Vec::new() };
        self.queued_owned(host, resource, first, runs, bytes);
    }

    /// [`Store::queued`] with the bytes already taken (`Vec::new()` where
    /// they were too many to keep): called where the upload is queued, in
    /// the queue's order.
    pub(crate) fn queued_owned(&mut self, host: &Arc<T>, resource: usize, first: u32, runs: &[(u64, u64)], bytes: Vec<u8>) {
        let key = Arc::as_ptr(host) as *const () as usize;
        let Some(entry) = self.entries.get_mut(&key) else { return };
        if !Weak::ptr_eq(&entry.host, &Arc::downgrade(host)) {
            return;
        }
        entry.busy = entry.busy.saturating_sub(1);
        self.bytes -= entry.bytes.len();
        entry.bytes = Vec::new();
        entry.resource = resource;
        entry.first = first;
        entry.runs.clear();
        entry.runs.extend_from_slice(runs);
        if bytes.len() <= ONE_MOST.min(self.most) {
            self.bytes += bytes.len();
            entry.bytes = bytes;
        }
        self.trim();
    }

    /// The upload [`Store::check`] allowed was not queued (no upload memory,
    /// not detiled): the host copy holds what it held.
    pub(crate) fn dropped(&mut self, host: &Arc<T>) {
        let key = Arc::as_ptr(host) as *const () as usize;
        if let Some(entry) = self.entries.get_mut(&key)
            && Weak::ptr_eq(&entry.host, &Arc::downgrade(host))
        {
            entry.busy = entry.busy.saturating_sub(1);
        }
    }

    /// Back under the bound: gone host copies first, then the idle ones used
    /// longest ago.
    fn trim(&mut self) {
        if self.bytes <= self.most && self.entries.len() < 1 << 16 {
            return;
        }
        let mut gone = 0;
        self.entries.retain(|_, e| {
            let keep = e.busy > 0 || e.host.strong_count() > 0;
            if !keep {
                gone += e.bytes.len();
            }
            keep
        });
        self.bytes -= gone;
        while self.bytes > self.most {
            let Some((&key, _)) = self.entries.iter().filter(|(_, e)| e.busy == 0 && !e.bytes.is_empty()).min_by_key(|(_, e)| e.used)
            else {
                break;
            };
            if let Some(e) = self.entries.get_mut(&key) {
                self.bytes -= e.bytes.len();
                e.bytes = Vec::new();
            }
        }
    }

    /// The bytes kept (tests).
    #[cfg(test)]
    fn kept(&self) -> usize {
        self.bytes
    }
}

static CHECKED: AtomicU64 = AtomicU64::new(0);
static SAME: AtomicU64 = AtomicU64::new(0);
static SAME_BYTES: AtomicU64 = AtomicU64::new(0);
static LEFT_OUT: AtomicU64 = AtomicU64::new(0);
static LAST_LINE_MS: AtomicU64 = AtomicU64::new(0);

/// Counts one checked event: whether it was the same, its upload bytes, and
/// whether it was left out.
pub(crate) fn counted(same: bool, bytes: u64, left_out: bool) {
    CHECKED.fetch_add(1, Relaxed);
    if same {
        SAME.fetch_add(1, Relaxed);
        SAME_BYTES.fetch_add(bytes, Relaxed);
        LEFT_OUT.fetch_add(u64::from(left_out), Relaxed);
    }
    static START: OnceLock<std::time::Instant> = OnceLock::new();
    let now = START.get_or_init(std::time::Instant::now).elapsed().as_millis() as u64;
    let last = LAST_LINE_MS.load(Relaxed);
    if now < last + 5000 || LAST_LINE_MS.compare_exchange(last, now, Relaxed, Relaxed).is_err() {
        return;
    }
    tracing::info!(
        mode = ?mode(),
        checked = CHECKED.swap(0, Relaxed),
        same_as_last = SAME.swap(0, Relaxed),
        same_bytes = SAME_BYTES.swap(0, Relaxed),
        left_out = LEFT_OUT.swap(0, Relaxed),
        "texture objects: events checked in the last 5 s, those carrying exactly their texture's last upload (left out \
         with LARP_U6_OBJECT_UPLOAD_SAME=1: no read-out, detile or copy)"
    );
}

/// The process's store of last uploads.
pub(crate) fn store() -> &'static Mutex<Store<crate::resource::HostTexture>> {
    static STORE: OnceLock<Mutex<Store<crate::resource::HostTexture>>> = OnceLock::new();
    STORE.get_or_init(|| Mutex::new(Store::new(BYTES_MOST)))
}

#[cfg(test)]
mod tests {
    use super::*;

    const ALL: [(u64, u64); 1] = [(0, 16)];

    #[test]
    fn mode_is_off_unless_asked() {
        assert_eq!(parse_mode(None), Mode::Off);
        assert_eq!(parse_mode(Some("count")), Mode::Count);
        assert_eq!(parse_mode(Some("1")), Mode::On);
    }

    #[test]
    fn the_same_bytes_again_are_not_uploaded() {
        let mut s = Store::new(1 << 20);
        let host = Arc::new(());
        let a = [7u8; 16];
        assert_eq!(s.check(&host, 1, 0, &ALL, &a), Check::Upload, "nothing kept yet");
        s.queued(&host, 1, 0, &ALL, &a);
        assert_eq!(s.check(&host, 1, 0, &ALL, &a), Check::Same);
        let mut b = a;
        b[15] = 8;
        assert_eq!(s.check(&host, 1, 0, &ALL, &b), Check::Upload, "one byte differs");
        s.queued(&host, 1, 0, &ALL, &b);
        assert_eq!(s.check(&host, 1, 0, &ALL, &a), Check::Upload, "the last is b, not a");
        s.queued(&host, 1, 0, &ALL, &a);
        assert_eq!(s.check(&host, 2, 0, &ALL, &a), Check::Upload, "another title texture (layout)");
        s.queued(&host, 2, 0, &ALL, &a);
        assert_eq!(s.check(&host, 2, 1, &ALL, &a), Check::Upload, "another first level");
        s.dropped(&host);
        assert_eq!(s.check(&host, 2, 0, &[(0, 8)], &a), Check::Upload, "other runs");
        s.dropped(&host);
        assert_eq!(s.check(&host, 2, 0, &ALL, &a), Check::Same);
    }

    /// Only the runs count: bytes outside them may differ (they are not
    /// read); a run past the bytes is never the same.
    #[test]
    fn only_the_runs_are_compared() {
        let mut s = Store::new(1 << 20);
        let host = Arc::new(());
        let runs = [(0u64, 4u64), (8, 4)];
        let a = [1u8, 1, 1, 1, 9, 9, 9, 9, 2, 2, 2, 2];
        let mut b = a;
        b[5] = 0;
        s.check(&host, 1, 2, &runs, &a);
        s.queued(&host, 1, 2, &runs, &a);
        assert_eq!(s.check(&host, 1, 2, &runs, &b), Check::Same);
        let short = [(0u64, 64u64)];
        s.check(&host, 1, 2, &short, &a);
        s.queued(&host, 1, 2, &short, &a);
        assert_eq!(s.check(&host, 1, 2, &short, &a), Check::Upload, "a run past the bytes");
    }

    /// An upload under way blocks the same answer until it is queued or
    /// dropped: it may land after the last one kept.
    #[test]
    fn an_upload_under_way_is_never_jumped() {
        let mut s = Store::new(1 << 20);
        let host = Arc::new(());
        let (a, b) = ([1u8; 16], [2u8; 16]);
        s.check(&host, 1, 0, &ALL, &a);
        s.queued(&host, 1, 0, &ALL, &a);
        assert_eq!(s.check(&host, 1, 0, &ALL, &b), Check::Upload, "b under way");
        assert_eq!(s.check(&host, 1, 0, &ALL, &a), Check::Upload, "a again, while b is under way");
        s.queued(&host, 1, 0, &ALL, &b);
        s.queued(&host, 1, 0, &ALL, &a);
        assert_eq!(s.check(&host, 1, 0, &ALL, &a), Check::Same);
    }

    /// A new host copy at the address of a gone one is not the old one.
    #[test]
    fn a_new_host_copy_is_not_the_old_one() {
        let mut s = Store::new(1 << 20);
        let a = [3u8; 16];
        let old = Arc::new(());
        s.check(&old, 1, 0, &ALL, &a);
        s.queued(&old, 1, 0, &ALL, &a);
        let other = Arc::new(());
        assert_eq!(s.check(&other, 1, 0, &ALL, &a), Check::Upload);
        drop(old);
        // (Whatever address the allocator gives, a Weak of a gone Arc never matches.)
        let fresh = Arc::new(());
        assert_eq!(s.check(&fresh, 1, 0, &ALL, &a), Check::Upload);
    }

    /// The kept bytes stay under the bound; what is not kept is uploaded.
    #[test]
    fn the_kept_bytes_are_bounded() {
        let mut s = Store::new(64);
        let hosts: Vec<Arc<()>> = (0..10).map(|_| Arc::new(())).collect();
        let a = [5u8; 16];
        for h in &hosts {
            s.check(h, 1, 0, &ALL, &a);
            s.queued(h, 1, 0, &ALL, &a);
            assert!(s.kept() <= 64);
        }
        let same = hosts.iter().filter(|h| s.check(h, 1, 0, &ALL, &a) == Check::Same).count();
        assert!(same <= 4, "{same}");
        for h in &hosts {
            s.dropped(h);
        }
        let big = vec![0u8; 128];
        s.check(&hosts[0], 1, 0, &[(0, 128)], &big);
        s.queued(&hosts[0], 1, 0, &[(0, 128)], &big);
        assert!(s.kept() <= 64);
        assert_eq!(s.check(&hosts[0], 1, 0, &[(0, 128)], &big), Check::Upload, "too big to keep");
    }

    /// Model: a texture's contents after a sequence of events, uploads
    /// queued in order with some left out by the store, equal the contents
    /// with every event uploaded.
    #[test]
    fn leaving_out_never_changes_what_the_texture_holds() {
        let mut x = 0x0123_4567_89ab_cdefu64;
        let mut next = move |n: u64| {
            x ^= x << 13;
            x ^= x >> 7;
            x ^= x << 17;
            x % n
        };
        let (mut left_out, mut events) = (0, 0);
        for _ in 0..2_000 {
            let mut s = Store::new(1 << 20);
            let hosts = [Arc::new(()), Arc::new(())];
            let mut holds = [None::<(usize, u32, [u8; 16])>; 2];
            let mut truth = [None::<(usize, u32, [u8; 16])>; 2];
            for _ in 0..40 {
                events += 1;
                let h = next(2) as usize;
                let resource = 1 + next(2) as usize;
                let first = next(2) as u32;
                let bytes = [next(3) as u8; 16];
                truth[h] = Some((resource, first, bytes));
                match s.check(&hosts[h], resource, first, &ALL, &bytes) {
                    Check::Same => left_out += 1,
                    Check::Upload => {
                        if next(10) == 0 {
                            s.dropped(&hosts[h]);
                            // (A dropped upload leaves the copy as it was; the
                            // model's truth for it is then what it holds.)
                            truth[h] = holds[h];
                        } else {
                            s.queued(&hosts[h], resource, first, &ALL, &bytes);
                            holds[h] = Some((resource, first, bytes));
                        }
                    }
                }
                assert_eq!(holds[h].map(|(_, _, b)| b), truth[h].map(|(_, _, b)| b));
            }
        }
        assert!(left_out > 3_000 && events == 80_000, "{left_out}");
    }
}
