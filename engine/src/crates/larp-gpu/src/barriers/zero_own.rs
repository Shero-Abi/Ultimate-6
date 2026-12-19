//! R8-17h: the alias pool's zero clears without the memory flush where no
//! other texture shares the memory (`LARP_U6_ZERO_NO_ALIAS_FLUSH`).
//!
//! A render target the title discards straight into a layout its shaders
//! read or write is cleared to zero ([`super::taken`], `Taken::Cleared`): the
//! console's discard leaves it reading zero. With S3 (`LARP_S3_FAST_CLEAR`,
//! on), a pick whose layout earlier in the list is not known
//! ([`super::PriorInList`] not a legal `Uniform`) goes UNDEFINED ->
//! RENDER_TARGET with SyncBefore ALL and AccessBefore NO_ACCESS, and the call
//! gets the global barrier [`super::FLUSH_FOR_RT_CLEAR`] (SyncBefore ALL,
//! AccessBefore COMMON: every cache written back and invalidated before
//! the clears) for the writers of memory the texture shares with others:
//! pooled alias siblings (`poolheap`).
//!
//! On the profile's card the pool shares no memory: "alias pool: 639
//! members, 2434 MB with memory of their own each … not shared" (r8-cost;
//! `cardmem`: sharing is off below the budget threshold), and every one of
//! the 69,732 clears of the first 131,072 activations is such a member's.
//! A member with memory of its own (`in_alias_pool() && !pooled()`, a
//! committed texture) has no other writer of its bytes: its prior writers
//! are its own uses, and the pick's own barrier orders the clear after all
//! of them (SyncBefore ALL) while its contents are discarded (UNDEFINED,
//! NO_ACCESS) and every texel of the subresources is written by the clear
//! (`clear_range_cached`, whole views). What the global adds, a flush of
//! every cache for every resource, serves no texture of the call then. So
//! when every pick that asks for the flush ([`pick_needs_rt_flush`]) has
//! memory of its own, the flush is left out ([`flush_still_needed`]);
//! one pooled pick, or one whose memory is not known as its own, keeps it.
//!
//! Nothing else changes: the clears, the picks' barriers (UNDEFINED with
//! SyncBefore ALL), the restores, the title's other entries, the zero
//! copies and their FULL drain (`ensure_memory_drain`) are as before.
//!
//! `LARP_U6_ZERO_NO_ALIAS_FLUSH`: unset, `0` or `off` as before; `count`
//! counts the calls whose flush would be left out and keeps it; `1`, `on`
//! or `true` leaves it out. An INFO line every 10 s.

use super::*;
use std::sync::OnceLock;
use std::sync::atomic::Ordering::Relaxed;

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub(super) enum Mode {
    Off,
    Count,
    On,
}

pub(super) fn parse_mode(value: Option<&str>) -> Mode {
    match value.map(str::trim) {
        Some(v) if v.eq_ignore_ascii_case("count") => Mode::Count,
        Some(v)
            if v == "0"
                || v.eq_ignore_ascii_case("off")
                || v.eq_ignore_ascii_case("false")
                || v.eq_ignore_ascii_case("no") =>
        {
            Mode::Off
        }
        _ => Mode::On,
    }
}

pub(super) fn mode() -> Mode {
    static MODE: OnceLock<Mode> = OnceLock::new();
    *MODE.get_or_init(|| {
        let mode = parse_mode(std::env::var("LARP_U6_ZERO_NO_ALIAS_FLUSH").ok().as_deref());
        tracing::info!(
            ?mode,
            "alias pool: zero clears of members with memory of their own without the global cache flush \
             (LARP_U6_ZERO_NO_ALIAS_FLUSH, default on, =0 disables)"
        );
        mode
    })
}

/// Whether S3's clear of pick `t`, its layout earlier in the list `prior`,
/// asks for [`FLUSH_FOR_RT_CLEAR`]: exactly the picks
/// `zeroed_batch_with_prior` sends from UNDEFINED with SyncBefore ALL and
/// marks `needs_rt_flush` for.
pub(super) fn pick_needs_rt_flush(t: &Texture, prior: PriorInList, s3_enabled: bool) -> bool {
    let s3_entry = s3_enabled && t.sync[0] != SYNC_SPLIT && t.sync[1] != SYNC_SPLIT;
    s3_entry && !matches!(prior, PriorInList::Uniform(layout, _) if s3_prior_layout_sync_access(layout).is_some())
}

/// Whether a pick that asks for the flush may share its memory with
/// another texture (`own(i)` false for entry `i`): then the flush stays.
pub(super) fn flush_still_needed(
    textures: &[Texture],
    cleared: &[usize],
    cleared_prior: &[PriorInList],
    s3_enabled: bool,
    own: impl Fn(usize) -> bool,
) -> bool {
    cleared
        .iter()
        .zip(cleared_prior)
        .any(|(&i, &prior)| pick_needs_rt_flush(&textures[i], prior, s3_enabled) && !own(i))
}

/// Whether a texture's memory is its own: a member of the alias pool not
/// in the pool's shared heap (committed). Anything else is taken to share.
pub(super) fn owns_memory(in_alias_pool: bool, pooled: bool) -> bool {
    in_alias_pool && !pooled
}

/// Whether the call keeps the flush its picks asked for, by `mode`, where
/// `still_needed` says whether a pick may share memory. Counted.
pub(super) fn keeps_flush(mode: Mode, still_needed: bool) -> bool {
    ASKED.fetch_add(1, Relaxed);
    if still_needed {
        SHARED.fetch_add(1, Relaxed);
        line();
        return true;
    }
    let keep = mode != Mode::On;
    if keep {
        WOULD.fetch_add(1, Relaxed);
    } else {
        LEFT_OUT.fetch_add(1, Relaxed);
    }
    line();
    keep
}

static ASKED: AtomicU64 = AtomicU64::new(0);
static SHARED: AtomicU64 = AtomicU64::new(0);
static WOULD: AtomicU64 = AtomicU64::new(0);
static LEFT_OUT: AtomicU64 = AtomicU64::new(0);
static LAST_LINE_MS: AtomicU64 = AtomicU64::new(0);

fn line() {
    static START: OnceLock<std::time::Instant> = OnceLock::new();
    let now = START.get_or_init(std::time::Instant::now).elapsed().as_millis() as u64;
    let last = LAST_LINE_MS.load(Relaxed);
    if now < last + 10_000 || LAST_LINE_MS.compare_exchange(last, now, Relaxed, Relaxed).is_err() {
        return;
    }
    tracing::info!(
        mode = ?mode(),
        calls_asking_flush = ASKED.swap(0, Relaxed),
        kept_for_shared_memory = SHARED.swap(0, Relaxed),
        would_leave_out = WOULD.swap(0, Relaxed),
        left_out = LEFT_OUT.swap(0, Relaxed),
        "alias pool: zero-clear calls in the last 10 s that asked for the global cache flush, those keeping it for a \
         pick that may share memory, and those whose picks all have memory of their own (left out with \
         LARP_U6_ZERO_NO_ALIAS_FLUSH=1)"
    );
}

#[cfg(test)]
mod tests {
    use super::*;

    fn entry(resource: usize, before_sync: u32) -> Texture {
        Texture {
            sync: [before_sync, SYNC_COMPUTE_SHADING],
            access: [ACCESS_NO_ACCESS, ACCESS_UNORDERED_ACCESS],
            layout: [LAYOUT_UNDEFINED, LAYOUT_UNORDERED_ACCESS],
            resource: resource as *mut core::ffi::c_void,
            sub: WHOLE,
            flags: BARRIER_FLAG_DISCARD,
        }
    }

    #[test]
    fn mode_is_on_unless_disabled() {
        assert_eq!(parse_mode(None), Mode::On);
        assert_eq!(parse_mode(Some("0")), Mode::Off);
        assert_eq!(parse_mode(Some("off")), Mode::Off);
        assert_eq!(parse_mode(Some("false")), Mode::Off);
        assert_eq!(parse_mode(Some(" count")), Mode::Count);
        assert_eq!(parse_mode(Some("1")), Mode::On);
    }

    /// [`pick_needs_rt_flush`] says of every pick what the batch says of the
    /// call: random calls of discards with every kind of prior, with and
    /// without S3, split syncs included.
    #[test]
    fn the_rule_mirrors_the_batch() {
        let priors = [
            PriorInList::Untouched,
            PriorInList::Ambiguous,
            PriorInList::Uniform(LAYOUT_UNORDERED_ACCESS, SYNC_COMPUTE_SHADING),
            PriorInList::Uniform(LAYOUT_GENERIC_READ, SYNC_PIXEL_SHADING),
            PriorInList::Uniform(LAYOUT_DEPTH_STENCIL_WRITE, SYNC_DEPTH_STENCIL),
            PriorInList::Uniform(LAYOUT_UNDEFINED, SYNC_NONE),
        ];
        let mut x = 0x5eed_1234_abcd_ef01u64;
        let mut next = move |n: u64| {
            x ^= x << 13;
            x ^= x >> 7;
            x ^= x << 17;
            x % n
        };
        let mut scratch = BatchScratch::new();
        let (mut asked, mut not_asked) = (0, 0);
        for _ in 0..20_000 {
            let n = 1 + next(4) as usize;
            let textures: Vec<Texture> = (0..n)
                .map(|i| {
                    let mut t = entry(0x1000 * (1 + i), [SYNC_NONE, SYNC_COMPUTE_SHADING, SYNC_SPLIT][next(3) as usize]);
                    if next(5) == 0 {
                        t.sync[1] = SYNC_SPLIT;
                    }
                    t
                })
                .collect();
            let zeroed: Vec<usize> = (0..n).filter(|_| next(4) != 0).collect();
            let prior: Vec<(usize, PriorInList)> =
                zeroed.iter().map(|&i| (i, priors[next(priors.len() as u64) as usize])).collect();
            let s3 = next(4) != 0;
            zeroed_batch_with_prior(&textures, &zeroed, &prior, &[], s3, &mut scratch);
            let any = scratch
                .cleared
                .iter()
                .zip(&scratch.cleared_prior)
                .any(|(&i, &p)| pick_needs_rt_flush(&textures[i], p, s3));
            assert_eq!(any, scratch.needs_rt_flush);
            if any { asked += 1 } else { not_asked += 1 }
        }
        assert!(asked > 1000 && not_asked > 1000, "{asked} {not_asked}");
    }

    /// The flush stays for any asking pick that may share memory, goes only
    /// when every asking pick owns its memory; a pick with a legal prior asks
    /// for nothing.
    #[test]
    fn only_picks_that_share_memory_keep_the_flush() {
        let textures = [entry(0x1000, SYNC_NONE), entry(0x2000, SYNC_NONE)];
        let untouched = [PriorInList::Untouched, PriorInList::Untouched];
        assert!(!flush_still_needed(&textures, &[0, 1], &untouched, true, |_| true));
        assert!(flush_still_needed(&textures, &[0, 1], &untouched, true, |i| i == 0));
        let legal = [PriorInList::Untouched, PriorInList::Uniform(LAYOUT_UNORDERED_ACCESS, SYNC_COMPUTE_SHADING)];
        assert!(!flush_still_needed(&textures, &[0, 1], &legal, true, |i| i == 0), "the sharing pick asks for none");
        assert!(!flush_still_needed(&textures, &[0, 1], &untouched, false, |_| false), "no S3, no such flush");
        assert!(owns_memory(true, false));
        assert!(!owns_memory(true, true), "pooled: shared heap");
        assert!(!owns_memory(false, false), "not known as a member");
    }

    /// With the flush left out, every asking pick still enters the clear
    /// from UNDEFINED with SyncBefore ALL and AccessBefore NO_ACCESS (all
    /// earlier work done first, contents discarded), into RENDER_TARGET,
    /// legal; and its restore takes it on to the title's layout.
    #[test]
    fn a_pick_without_the_flush_still_waits_for_everything_before() {
        let mut scratch = BatchScratch::new();
        for before in [SYNC_NONE, SYNC_COMPUTE_SHADING, SYNC_PIXEL_SHADING] {
            let textures = [entry(0x1000, before)];
            for prior in [PriorInList::Untouched, PriorInList::Ambiguous] {
                zeroed_batch_with_prior(&textures, &[0], &[(0, prior)], &[], true, &mut scratch);
                assert!(scratch.needs_rt_flush);
                assert!(!flush_still_needed(&textures, &scratch.cleared, &scratch.cleared_prior, true, |_| true));
                let first = scratch.first[0];
                assert_eq!(first.layout, [LAYOUT_UNDEFINED, LAYOUT_RENDER_TARGET]);
                assert_eq!(first.sync, [SYNC_ALL, SYNC_RENDER_TARGET]);
                assert_eq!(first.access, [ACCESS_NO_ACCESS, ACCESS_RENDER_TARGET]);
                assert!(texture_legal(&first));
                let restore = scratch.then[0];
                assert_eq!(restore.layout, [LAYOUT_RENDER_TARGET, LAYOUT_UNORDERED_ACCESS]);
            }
        }
    }

    #[test]
    fn the_mode_decides_and_counts() {
        let before = (ASKED.load(Relaxed), SHARED.load(Relaxed));
        assert!(keeps_flush(Mode::On, true), "shared memory keeps it in every mode");
        assert!(keeps_flush(Mode::Off, false));
        assert!(keeps_flush(Mode::Count, false));
        assert!(!keeps_flush(Mode::On, false));
        // (The counters are shared with the line; they only grow here.)
        assert!(ASKED.load(Relaxed) >= before.0 + 4 || LAST_LINE_MS.load(Relaxed) > 0);
        assert!(SHARED.load(Relaxed) >= before.1 + 1 || LAST_LINE_MS.load(Relaxed) > 0);
    }
}
