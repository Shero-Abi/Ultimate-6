//! Depth twins: copies of a depth texture into its colour twin (`twin_in`)
//! or of the twin into the depth texture (`twin_out`; `HostList::twin_copy`
//! in `crate::host`, card zone "layer: depth textures and their twins")
//! that copy nothing new. After a copy between the two over a range, both
//! hold the same bytes there. A later copy over that range in either
//! direction changes nothing while neither texture was written in between.
//!
//! Two rules decide "not written in between", per list (a new list knows
//! nothing; `HostList::reset` forgets):
//!
//! * **back to back** (rule A): the list recorded no command that may write
//!   anything since the copy. The flag `HostList::twin_synced` is set after
//!   a copy and cleared by `HostList::mark_gpu_work` for every draw, dispatch,
//!   copy, clear, resolve, query, build, and every barrier that does not keep
//!   contents (discard, UNDEFINED, zeroing, pending barriers). Proven by that
//!   contract alone. The depth-plane pass writes the depth texture without it,
//!   so `twin_out` forgets after the pass.
//! * **read layouts only** (rule B, `twin_in` only): after a `twin_out` copy
//!   (the depth texture leaves UNORDERED_ACCESS), every barrier of the title's
//!   that names the depth texture took it into a layout nothing writes in
//!   (`crate::barriers` `written_layout` false, and not COMMON), with no
//!   discard and no UNDEFINED, except the barrier batch that now takes it back
//!   into UNORDERED_ACCESS (the one that calls `twin_in`). Draws that only read
//!   the depth texture do not count. The list's per-texture write epoch
//!   (`Named::write_epoch`, raised by every write use and every write-layout
//!   barrier) must also have moved only by that last batch. This rests on one
//!   assumption about the title: it writes the twin through unordered access
//!   only while the depth texture is in the UNORDERED_ACCESS layout, which is
//!   what D3D12 requires of it. Pooled depth textures (alias memory) are never
//!   armed.
//!
//! `LARP_U6_TWIN_ELIDE`: unset, `0` or `off` changes nothing (no memo, one
//! relaxed load in `mark_gpu_work`). `count` records every copy and counts
//! what each rule would leave out. `1`, `on` or `true` leaves out rule-A
//! copies. `reads` leaves out rule-A and rule-B copies. INFO line every 5 s.

use std::sync::OnceLock;
use std::sync::atomic::{AtomicU64, Ordering::Relaxed};

/// What `LARP_U6_TWIN_ELIDE` asks for.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub(crate) enum Mode {
    /// Every copy recorded, nothing tracked (the default).
    Off,
    /// Every copy recorded; what rules A and B would leave out counted.
    Count,
    /// Rule-A copies left out.
    On,
    /// Rule-A and rule-B copies left out.
    Reads,
}

pub(crate) fn parse_mode(value: Option<&str>) -> Mode {
    match value.map(str::trim) {
        Some(v) if v.eq_ignore_ascii_case("count") => Mode::Count,
        Some(v) if v.eq_ignore_ascii_case("reads") => Mode::Reads,
        Some(v) if v == "1" || v.eq_ignore_ascii_case("on") || v.eq_ignore_ascii_case("true") || v.eq_ignore_ascii_case("yes") => {
            Mode::On
        }
        _ => Mode::Off,
    }
}

/// The mode of this run, read once.
pub(crate) fn mode() -> Mode {
    static MODE: OnceLock<Mode> = OnceLock::new();
    *MODE.get_or_init(|| {
        let mode = parse_mode(std::env::var("LARP_U6_TWIN_ELIDE").ok().as_deref());
        tracing::info!(?mode, "depth twins: leave out copies that copy nothing new (LARP_U6_TWIN_ELIDE, default off)");
        mode
    })
}

/// A twin copy: the depth texture, its twin (addresses of the host
/// objects, held by the list for its life) and the barrier's range
/// (`crate::barriers` form; [`WHOLE`] the whole texture).
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub(crate) struct Key {
    pub(crate) depth: usize,
    pub(crate) twin: usize,
    pub(crate) sub: [u32; 6],
}

/// `crate::barriers::WHOLE`; a test checks the two agree.
pub(crate) const WHOLE: [u32; 6] = [0xffff_ffff, 0, 0, 0, 0, 0];
/// `D3D12_BARRIER_LAYOUT_UNDEFINED`; `_COMMON`, `_DIRECT_QUEUE_COMMON`, `_COMPUTE_QUEUE_COMMON`.
const LAYOUT_UNDEFINED: u32 = 0xffff_ffff;
const COMMON_LAYOUTS: [u32; 3] = [0, 18, 24];
/// `D3D12_TEXTURE_BARRIER_FLAG_DISCARD` (`crate::barriers` keeps its copy private).
const FLAG_DISCARD: u32 = 1;

impl Key {
    /// Whether a copy over `self`'s range made `other`'s range equal too.
    fn covers(&self, other: &Key) -> bool {
        self.depth == other.depth && self.twin == other.twin && (self.sub == other.sub || self.sub == WHOLE)
    }
}

/// One entry of a title barrier batch as `HostList::stated_all` sees it.
#[derive(Clone, Copy, Debug)]
pub(crate) struct Entry {
    /// The host texture's address.
    pub(crate) texture: usize,
    /// `written_layout` of the title's layout after (the `says` flag).
    pub(crate) written: bool,
    /// The host layouts before and after, and the barrier's flags.
    pub(crate) layout: [u32; 2],
    pub(crate) flags: u32,
}

/// Rule B's state after a `twin_out` copy.
#[derive(Clone, Copy, Debug)]
struct Reads {
    key: Key,
    /// The depth texture's write epoch right after the copy.
    epoch: u64,
    /// The batch (`stated_all`'s first entry index) that took the texture
    /// into a writable layout, and how many of its entries did.
    batch: Option<(usize, u64)>,
    killed: bool,
}

/// Whether a host layout (`D3D12_BARRIER_LAYOUT`) may be written in: the
/// write layouts of `crate::barriers` `written_layout`, the COMMON layouts
/// (copies), and UNDEFINED. A depth texture's UNORDERED_ACCESS is the
/// host's COMMON.
pub(crate) fn writable_host_layout(layout: u32) -> bool {
    matches!(layout, 2 | 3 | 4 | 8 | 10 | 20 | 23 | 26 | 29) || COMMON_LAYOUTS.contains(&layout) || layout == LAYOUT_UNDEFINED
}

/// What a list knows of its last twin copy.
#[derive(Debug, Default)]
pub(crate) struct Memo {
    last: Option<Key>,
    reads: Option<Reads>,
    /// The first entry index of the last batch stated (`stated`).
    latest_batch: usize,
}

impl Memo {
    /// Rule A: the last copy covers `key`; valid only while the list's
    /// `twin_synced` flag (cleared by any work) stands.
    pub(crate) fn back_to_back(&self, synced: bool, key: &Key) -> bool {
        synced && self.last.is_some_and(|k| k.covers(key))
    }

    /// Rule B for a `twin_in` copy of `key`, the depth texture at write
    /// epoch `epoch`, in the batch starting at entry `batch`.
    pub(crate) fn reads_only(&self, key: &Key, epoch: u64, batch: usize) -> bool {
        let Some(r) = &self.reads else { return false };
        if r.killed || !r.key.covers(key) {
            return false;
        }
        // The batch now taking it back to UNORDERED_ACCESS is the only one
        // that raised its epoch.
        matches!(r.batch, Some((b, raised)) if b == batch && epoch == r.epoch.wrapping_add(raised))
    }

    /// Whether rule B tracks anything.
    #[cfg(test)]
    fn armed(&self) -> bool {
        self.reads.is_some_and(|r| !r.killed)
    }

    /// The first entry index of the batch stated last (the one whose barrier
    /// calls `twin_in`/`twin_out` now).
    pub(crate) fn latest_batch(&self) -> usize {
        self.latest_batch
    }

    /// A copy of `key` was recorded or left out; afterwards both textures hold
    /// the same bytes over its range. `into_twin`: `twin_in`. `epoch`: the
    /// depth texture's write epoch now. `pooled`: alias memory. `writable`:
    /// the batch around a `twin_out` takes the depth texture into a layout
    /// that may be written ([`writable_host_layout`] of its entries since
    /// [`Memo::latest_batch`]). Rule B arms only after a `twin_out` into read
    /// layouts of a texture not pooled.
    pub(crate) fn copied(&mut self, key: Key, into_twin: bool, epoch: u64, pooled: bool, writable: bool) {
        self.last = Some(key);
        // After `twin_in` the shaders write the twin: rule B starts again
        // only at the next `twin_out`.
        self.reads = (!into_twin && !pooled && !writable).then_some(Reads { key, epoch, batch: None, killed: false });
    }

    /// A title barrier batch starting at entry `batch` was stated. Whether rule
    /// B is still armed.
    pub(crate) fn stated(&mut self, batch: usize, entries: impl IntoIterator<Item = Entry>) -> bool {
        self.latest_batch = batch;
        let Some(r) = &mut self.reads else { return false };
        if r.killed {
            return false;
        }
        let (mut raised, mut named) = (0u64, false);
        for e in entries {
            if e.texture != r.key.depth {
                continue;
            }
            named = true;
            if e.flags & FLAG_DISCARD != 0 || e.layout[0] == LAYOUT_UNDEFINED || e.layout[1] == LAYOUT_UNDEFINED {
                r.killed = true;
                return false;
            }
            if e.written {
                raised += 1;
            } else if COMMON_LAYOUTS.contains(&e.layout[1]) {
                // The title's COMMON (copies may write it), not its UNORDERED_ACCESS.
                r.killed = true;
                return false;
            }
        }
        if named && r.batch.is_some() {
            // It sat in a writable layout across a batch, or was written in an
            // earlier one.
            r.killed = true;
            return false;
        }
        if raised > 0 {
            r.batch = Some((batch, raised));
        }
        true
    }

    /// The depth-plane pass wrote the depth texture, or the list was reset.
    pub(crate) fn forget(&mut self) {
        self.last = None;
        self.reads = None;
    }
}

/// What to do with a twin copy.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub(crate) enum Decision {
    Record,
    Skip,
}

/// Decides a twin copy from what the two rules say; counts.
pub(crate) fn decide(mode: Mode, back_to_back: bool, reads_only: bool, into_twin: bool) -> Decision {
    if mode == Mode::Off {
        return Decision::Record;
    }
    let side = usize::from(into_twin);
    SEEN[side].fetch_add(1, Relaxed);
    if back_to_back {
        RULE_A[side].fetch_add(1, Relaxed);
    } else if reads_only {
        RULE_B.fetch_add(1, Relaxed);
    }
    report_maybe();
    match mode {
        Mode::On if back_to_back => Decision::Skip,
        Mode::Reads if back_to_back || reads_only => Decision::Skip,
        _ => Decision::Record,
    }
}

/// Copies decided `[into depth, into twin]`, rule-A redundant by side, rule-B
/// redundant (into twin only, not already rule A), since the last line.
static SEEN: [AtomicU64; 2] = [const { AtomicU64::new(0) }; 2];
static RULE_A: [AtomicU64; 2] = [const { AtomicU64::new(0) }; 2];
static RULE_B: AtomicU64 = AtomicU64::new(0);
static LAST_LINE_MS: AtomicU64 = AtomicU64::new(0);

fn report_maybe() {
    static START: OnceLock<std::time::Instant> = OnceLock::new();
    let now = START.get_or_init(std::time::Instant::now).elapsed().as_millis() as u64;
    let last = LAST_LINE_MS.load(Relaxed);
    if now < last + 5000 || LAST_LINE_MS.compare_exchange(last, now, Relaxed, Relaxed).is_err() {
        return;
    }
    let seen = [0, 1].map(|i| SEEN[i].swap(0, Relaxed));
    let rule_a = [0, 1].map(|i| RULE_A[i].swap(0, Relaxed));
    let rule_b = RULE_B.swap(0, Relaxed);
    tracing::info!(
        mode = ?mode(),
        seen_into_depth = seen[0],
        seen_into_twin = seen[1],
        back_to_back_into_depth = rule_a[0],
        back_to_back_into_twin = rule_a[1],
        read_layouts_into_twin = rule_b,
        "depth twins: copies in the last 5 s and those that copied nothing new (rule A left out with \
         LARP_U6_TWIN_ELIDE=1, rules A and B with =reads)"
    );
}

#[cfg(test)]
mod tests {
    use super::*;

    const D: usize = 0x1000;
    fn key(sub: [u32; 6]) -> Key {
        Key { depth: D, twin: 0x2000, sub }
    }
    const MIP1: [u32; 6] = [1, 0, 0, 0, 0, 0];
    const MIP2: [u32; 6] = [2, 0, 0, 0, 0, 0];
    // Host layouts as `crate::barriers` passes them (a depth texture's
    // UNORDERED_ACCESS is the host's COMMON).
    const COMMON: u32 = 0;
    const DSW: u32 = 4;
    const DSR: u32 = 5;
    const SRV: u32 = 6;

    fn entry(texture: usize, written: bool, from: u32, to: u32, flags: u32) -> Entry {
        Entry { texture, written, layout: [from, to], flags }
    }

    #[test]
    fn constants_match_the_barriers_module() {
        assert_eq!(WHOLE, crate::barriers::WHOLE);
        assert_eq!(LAYOUT_UNDEFINED, crate::barriers::LAYOUT_UNDEFINED);
    }

    #[test]
    fn mode_is_off_unless_asked() {
        assert_eq!(parse_mode(None), Mode::Off);
        for v in ["", "0", "off", "false", "no", "2", "elide"] {
            assert_eq!(parse_mode(Some(v)), Mode::Off, "{v}");
        }
        for v in ["1", "on", "ON", " true ", "yes"] {
            assert_eq!(parse_mode(Some(v)), Mode::On, "{v}");
        }
        assert_eq!(parse_mode(Some(" Count ")), Mode::Count);
        assert_eq!(parse_mode(Some("reads")), Mode::Reads);
    }

    #[test]
    fn rule_a_needs_the_flag_and_a_covering_range() {
        let mut memo = Memo::default();
        assert!(!memo.back_to_back(true, &key(WHOLE)), "a new list knows nothing");
        memo.copied(key(WHOLE), true, 0, false, false);
        assert!(memo.back_to_back(true, &key(WHOLE)));
        assert!(memo.back_to_back(true, &key(MIP1)), "the whole texture covers a mip");
        assert!(!memo.back_to_back(false, &key(WHOLE)), "work cleared the flag");
        memo.copied(key(MIP1), false, 0, false, false);
        assert!(!memo.back_to_back(true, &key(MIP2)));
        assert!(!memo.back_to_back(true, &key(WHOLE)), "a mip does not cover the whole texture");
        assert!(!memo.back_to_back(true, &Key { twin: 0x2001, ..key(MIP1) }));
        memo.forget();
        assert!(!memo.back_to_back(true, &key(MIP1)));
    }

    #[test]
    fn rule_b_takes_read_layouts_and_only_the_last_batch_into_uav() {
        // twin_out at epoch 7; UAV -> DSR (batch 10, not written); draws read;
        // DSR -> UAV (batch 20, written once: epoch 8) calls twin_in.
        let mut memo = Memo::default();
        memo.copied(key(WHOLE), false, 7, false, false);
        assert!(memo.stated(10, [entry(D, false, COMMON, DSR, 0), entry(0x9, true, SRV, DSW, 0)]));
        assert!(memo.stated(15, [entry(0x9, true, SRV, DSW, 0)]), "other textures do not matter");
        assert!(memo.stated(20, [entry(D, true, DSR, COMMON, 0)]));
        assert!(memo.reads_only(&key(WHOLE), 8, 20));
        assert!(!memo.reads_only(&key(WHOLE), 9, 20), "another write use raised the epoch");
        assert!(!memo.reads_only(&key(WHOLE), 8, 21), "not the batch that took it back");
        assert!(!memo.reads_only(&Key { twin: 1, ..key(WHOLE) }, 8, 20));
    }

    #[test]
    fn rule_b_is_killed_by_writable_layouts_discards_common_and_pools() {
        let arm = || {
            let mut m = Memo::default();
            m.copied(key(WHOLE), false, 0, false, false);
            m
        };
        // Into DEPTH_STENCIL_WRITE first, then back: written in an earlier batch.
        let mut m = arm();
        assert!(m.stated(1, [entry(D, true, COMMON, DSW, 0)]));
        assert!(!m.stated(2, [entry(D, true, DSW, COMMON, 0)]));
        assert!(!m.reads_only(&key(WHOLE), 2, 2));
        // A discard, an UNDEFINED layout, the title's COMMON.
        for e in [
            entry(D, false, COMMON, DSR, FLAG_DISCARD),
            entry(D, false, LAYOUT_UNDEFINED, DSR, 0),
            entry(D, false, DSR, COMMON, 0),
        ] {
            let mut m = arm();
            assert!(!m.stated(1, [e]));
            assert!(!m.armed());
        }
        // Pooled depth textures, and twin_in, never arm rule B.
        let mut m = Memo::default();
        m.copied(key(WHOLE), false, 0, true, false);
        assert!(!m.armed());
        m.copied(key(WHOLE), true, 0, false, false);
        assert!(!m.armed());
        // A twin_out whose own batch takes it into a writable layout.
        let mut m = Memo::default();
        m.copied(key(WHOLE), false, 0, false, true);
        assert!(!m.armed());
        assert!(writable_host_layout(DSW) && writable_host_layout(COMMON) && writable_host_layout(LAYOUT_UNDEFINED));
        assert!(!writable_host_layout(DSR) && !writable_host_layout(SRV) && !writable_host_layout(7));
        // Nothing stated since the copy: no batch took it back, not redundant.
        assert!(!arm().reads_only(&key(WHOLE), 0, 0));
    }

    #[test]
    fn decide_by_mode() {
        assert_eq!(decide(Mode::Off, true, true, true), Decision::Record);
        assert_eq!(decide(Mode::Count, true, true, true), Decision::Record);
        assert_eq!(decide(Mode::On, true, false, false), Decision::Skip);
        assert_eq!(decide(Mode::On, false, true, true), Decision::Record, "rule B only with reads");
        assert_eq!(decide(Mode::Reads, false, true, true), Decision::Skip);
        assert_eq!(decide(Mode::Reads, false, false, true), Decision::Record);
    }

    /// A model of one list, driven as `crate::barriers::title_groups` drives
    /// the host: the title's depth texture D (its layout tracked) and twin T,
    /// four subresources each, with valid commands only: barriers between
    /// layouts (a twin copy out before the batch, in after it, as
    /// `twin_barrier_actions` decides), depth writes only in
    /// DEPTH_STENCIL_WRITE, twin writes only while D is in UNORDERED_ACCESS,
    /// reads anywhere, discards, plane passes. The host side keeps
    /// `twin_synced`, the write epoch and the memo as the integration does.
    /// Final bytes with copies left out equal those with every copy
    /// recorded, for many random lists.
    #[derive(Clone, Copy, PartialEq, Eq, Debug)]
    enum L {
        Uav,
        Dsw,
        Dsr,
        Srv,
    }

    struct Host {
        d: [u32; 4],
        t: [u32; 4],
        synced: bool,
        epoch: u64,
        memo: Memo,
        skipped: u32,
    }

    impl Host {
        fn copy(&mut self, mode: Mode, into_twin: bool, batch: usize, writable: bool) {
            let k = key(WHOLE);
            if !into_twin {
                self.epoch += 1; // twin_copy raises the depth texture's epoch first
            }
            let a = self.memo.back_to_back(self.synced, &k);
            let b = into_twin && self.memo.reads_only(&k, self.epoch, batch);
            if decide(mode, a, b, into_twin) == Decision::Skip {
                self.skipped += 1;
            } else {
                if into_twin {
                    self.t = self.d;
                } else {
                    self.d = self.t;
                }
                self.synced = true; // set after the copy and its own work
            }
            self.memo.copied(k, into_twin, self.epoch, false, writable);
        }
    }

    fn host_layout(l: L) -> u32 {
        match l {
            L::Uav => COMMON,
            L::Dsw => DSW,
            L::Dsr => DSR,
            L::Srv => SRV,
        }
    }

    fn run(seed: u64, steps: usize, mode: Mode) -> ([u32; 4], [u32; 4], u32) {
        let mut x = seed.wrapping_mul(0x9e37_79b9_7f4a_7c15) | 1;
        let mut next = move |n: u64| {
            x ^= x << 13;
            x ^= x >> 7;
            x ^= x << 17;
            (x % n) as u32
        };
        let mut h = Host { d: [1, 2, 3, 4], t: [5, 6, 7, 8], synced: false, epoch: 0, memo: Memo::default(), skipped: 0 };
        let mut layout = L::Dsw;
        let mut batch = 0usize;
        for _ in 0..steps {
            match next(9) {
                0..=2 => {
                    // A barrier batch taking D into another layout.
                    let to = [L::Uav, L::Dsw, L::Dsr, L::Srv][next(4) as usize];
                    if to == layout {
                        continue;
                    }
                    batch += 10;
                    let written = matches!(to, L::Uav | L::Dsw);
                    if written {
                        h.epoch += 1; // stated_all: the batch says written
                    }
                    h.memo.stated(batch, [entry(D, written, host_layout(layout), host_layout(to), 0)]);
                    if layout == L::Uav {
                        // twin_out, ahead of the barrier; the host scans the batch's entries.
                        h.copy(mode, false, batch, writable_host_layout(host_layout(to)));
                    }
                    // The barrier keeps contents: twin_synced stays.
                    layout = to;
                    if layout == L::Uav {
                        h.copy(mode, true, batch, false); // twin_in, behind it
                    }
                }
                3 if layout == L::Dsw => {
                    h.d[next(4) as usize] = 100 + next(100); // a depth write (draw, clear)
                    h.epoch += next(2) as u64; // noted only at a change of use: maybe not raised
                    h.synced = false;
                }
                4 if layout == L::Uav => {
                    h.t[next(4) as usize] = 300 + next(100); // a shader writes the twin
                    h.epoch += next(2) as u64;
                    h.synced = false;
                }
                5 => h.synced = false, // a draw that only reads, or other work
                6 if layout != L::Uav => {
                    // A discard into DEPTH_STENCIL_WRITE: contents replaced.
                    batch += 10;
                    h.d = [900 + next(9); 4];
                    h.epoch += 1;
                    h.synced = false;
                    h.memo.stated(batch, [entry(D, true, LAYOUT_UNDEFINED, DSW, FLAG_DISCARD)]);
                    layout = L::Dsw;
                }
                7 if layout == L::Dsw => {
                    // The depth-plane pass (inside twin_out in the host) writes D.
                    h.d[next(4) as usize] = 700 + next(100);
                    h.memo.forget();
                    h.synced = false;
                }
                _ => {}
            }
        }
        (h.d, h.t, h.skipped)
    }

    #[test]
    fn leaving_copies_out_never_changes_a_byte_in_valid_lists() {
        let (mut skipped_a, mut skipped_b) = (0, 0);
        for seed in 1..20_000u64 {
            let full = run(seed, 40, Mode::Off);
            let a = run(seed, 40, Mode::On);
            let b = run(seed, 40, Mode::Reads);
            assert_eq!((full.0, full.1), (a.0, a.1), "rule A, seed {seed}");
            assert_eq!((full.0, full.1), (b.0, b.1), "rule B, seed {seed}");
            skipped_a += a.2;
            skipped_b += b.2;
        }
        assert!(skipped_a > 100, "rule A leaves copies out ({skipped_a})");
        assert!(skipped_b > skipped_a + 1000, "rule B leaves more out ({skipped_b} vs {skipped_a})");
    }

    #[test]
    fn rule_b_would_be_wrong_if_the_title_wrote_the_twin_outside_uav() {
        // The one assumption, shown: twin_out, D -> DSR, a twin write while D is
        // not in UNORDERED_ACCESS (invalid), D -> UAV: rule B keeps the stale twin.
        let mut h = Host { d: [1; 4], t: [2; 4], synced: false, epoch: 0, memo: Memo::default(), skipped: 0 };
        h.memo.stated(10, [entry(D, false, COMMON, COMMON, 0)]);
        h.copy(Mode::Reads, false, 10, false);
        h.memo.stated(20, [entry(D, false, COMMON, DSR, 0)]);
        h.t[0] = 999; // invalid title write, noted (epoch raised)
        h.synced = false;
        h.epoch += 1;
        h.epoch += 1; // the batch back into UNORDERED_ACCESS says written
        h.memo.stated(30, [entry(D, true, DSR, COMMON, 0)]);
        h.copy(Mode::Reads, true, 30, false);
        // The epoch check catches it when the write was noted.
        assert_eq!(h.t[0], h.d[0], "noted write: recorded, twin refreshed");
        let mut h = Host { d: [1; 4], t: [2; 4], synced: false, epoch: 0, memo: Memo::default(), skipped: 0 };
        h.copy(Mode::Reads, false, 10, false);
        h.memo.stated(20, [entry(D, false, COMMON, DSR, 0)]);
        h.t[0] = 999; // invalid and not noted
        h.synced = false;
        h.epoch += 1; // the batch back into UNORDERED_ACCESS says written
        h.memo.stated(30, [entry(D, true, DSR, COMMON, 0)]);
        h.copy(Mode::Reads, true, 30, false);
        assert_eq!(h.skipped, 1);
        assert_ne!(h.t[0], h.d[0], "unnoted invalid write: rule B keeps the stale twin");
    }
}
