//! R8-17i: an alias-pool texture cleared earlier in the same list and only
//! read since is not cleared again (`LARP_U6_ZERO_MEMO`).
//!
//! A render target the title discards straight into a layout its shaders
//! read or write is cleared ([`super::zero_textures`], to its clear colour
//! or zero): the console's discard leaves it reading that. The title
//! discards an alias-pool texture at each pass that takes it into use, so
//! one list can take one texture in several times. Where the list cleared
//! it before, took it from there only into layouts nothing writes in, and
//! now discards it again, it still holds what the clear wrote: the clear
//! again writes the same texels with the same value.
//!
//! Proof, per subresource range and inside one list (one recording,
//! `HostList::id`):
//! - the earlier clear covered every texel of the range: the texture's
//!   persistent views gave a clear of every mip and slice of it
//!   ([`cleared_whole`]); a fallback clear is never noted;
//! - its restore took the range to a read layout ([`super::pure_read_layout`]),
//!   and every title entry of the texture since ([`after_call`]; legacy
//!   transitions come through the same path, `title_transition`) went from
//!   a defined layout to a read layout without discard: in a read layout
//!   nothing writes a texture (D3D12), and an entry of any other kind
//!   forgets the texture's overlapping ranges;
//! - its memory is its own (a committed alias-pool member, not pooled): no
//!   other texture writes it ([`super::zero_own::owns_memory`]);
//! - the new discard's barrier is rewritten to leave the range's known
//!   layout instead of UNDEFINED, without the discard flag ([`rewrite`]),
//!   as the S3 path does before a clear: the contents are kept by the
//!   barrier, not left undefined. Its sync covers the layout's stages and
//!   the last barrier's SyncAfter; its after side is the title's.
//!
//! The memo is per list and bounded ([`LISTS_MOST`], [`PER_LIST_MOST`]):
//! an evicted list or range is only cleared again, as before. A list's
//! memo dies with its id (a reset gives the list a new one).
//!
//! `LARP_U6_ZERO_MEMO`: unset, `0` or `off` as before; `count` keeps the
//! memo and counts the clears it would leave out, clears as before; `1`,
//! `on` or `true` leaves them out. An INFO line every 10 s.

use super::*;
use std::collections::VecDeque;
use std::sync::atomic::{AtomicUsize, Ordering::Relaxed};
use std::sync::{Mutex, OnceLock};

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub(super) enum Mode {
    Off,
    Count,
    On,
}

pub(super) fn parse_mode(value: Option<&str>) -> Mode {
    match value.map(str::trim) {
        Some(v) if v.eq_ignore_ascii_case("count") => Mode::Count,
        Some(v) if v == "1" || v.eq_ignore_ascii_case("on") || v.eq_ignore_ascii_case("true") || v.eq_ignore_ascii_case("yes") => {
            Mode::On
        }
        _ => Mode::Off,
    }
}

pub(super) fn mode() -> Mode {
    static MODE: OnceLock<Mode> = OnceLock::new();
    *MODE.get_or_init(|| {
        let mode = parse_mode(std::env::var("LARP_U6_ZERO_MEMO").ok().as_deref());
        tracing::info!(
            ?mode,
            "alias pool: a texture cleared earlier in the same list and only read since is not cleared again \
             (LARP_U6_ZERO_MEMO, default off)"
        );
        mode
    })
}

/// Lists whose memos are kept at once; the oldest goes first.
pub(super) const LISTS_MOST: usize = 64;
/// Ranges kept for one list; past it nothing more is noted.
pub(super) const PER_LIST_MOST: usize = 512;

/// The ranges known to hold their clear, by list.
pub(super) struct Memo {
    lists: VecDeque<(u64, Vec<(usize, [u32; 6])>)>,
}

impl Memo {
    pub(super) const fn new() -> Memo {
        Memo { lists: VecDeque::new() }
    }

    fn of(&self, list: u64) -> Option<&Vec<(usize, [u32; 6])>> {
        self.lists.iter().find(|(id, _)| *id == list).map(|(_, v)| v)
    }

    /// Whether `list` knows range `sub` of `resource` to hold its clear:
    /// that very range noted.
    pub(super) fn known(&self, list: u64, resource: usize, sub: [u32; 6]) -> bool {
        self.of(list).is_some_and(|v| v.iter().any(|&(r, s)| r == resource && s == sub))
    }

    /// `list` forgets every range of `resource` that meets `sub`.
    pub(super) fn forget(&mut self, list: u64, resource: usize, sub: [u32; 6]) -> usize {
        let Some((_, v)) = self.lists.iter_mut().find(|(id, _)| *id == list) else { return 0 };
        let before = v.len();
        v.retain(|&(r, s)| !(r == resource && subresource_ranges_overlap(s, sub)));
        before - v.len()
    }

    /// `list` notes range `sub` of `resource` as holding its clear.
    /// Whether it was noted (bounds).
    pub(super) fn note(&mut self, list: u64, resource: usize, sub: [u32; 6]) -> bool {
        if !self.lists.iter().any(|(id, _)| *id == list) {
            if self.lists.len() == LISTS_MOST {
                self.lists.pop_front();
            }
            self.lists.push_back((list, Vec::new()));
        }
        let Some((_, v)) = self.lists.iter_mut().find(|(id, _)| *id == list) else { return false };
        if v.iter().any(|&(r, s)| r == resource && s == sub) {
            return true;
        }
        if v.len() == PER_LIST_MOST {
            return false;
        }
        v.push((resource, sub));
        true
    }

    /// Ranges kept in all (tests, and the fast path's count).
    pub(super) fn len(&self) -> usize {
        self.lists.iter().map(|(_, v)| v.len()).sum()
    }
}

/// The barrier of a discard `t` (UNDEFINED -> its layout, with or without
/// the discard flag) rewritten to leave the range's known layout `prior`
/// (a read layout) and keep its contents; `None` where that cannot be
/// stated: no single known read layout, a split barrier, an entry not out
/// of UNDEFINED, or a result D3D12 would refuse.
pub(super) fn rewrite(t: &Texture, prior: PriorInList) -> Option<Texture> {
    let PriorInList::Uniform(layout, prior_sync_after) = prior else { return None };
    if !pure_read_layout(layout) || t.layout[0] != LAYOUT_UNDEFINED {
        return None;
    }
    if t.sync[0] == SYNC_SPLIT || t.sync[1] == SYNC_SPLIT || prior_sync_after & SYNC_SPLIT != 0 {
        return None;
    }
    let (layout_sync, access) = s3_prior_layout_sync_access(layout)?;
    let sync = if (t.sync[0] | prior_sync_after | layout_sync) & SYNC_ALL != 0 {
        SYNC_ALL
    } else {
        let mut scope = layout_sync | prior_sync_after | t.sync[0];
        if scope & SYNC_ALL_SHADING != 0 {
            scope &= !(SYNC_VERTEX_SHADING | SYNC_PIXEL_SHADING | SYNC_COMPUTE_SHADING);
        }
        scope
    };
    let e = Texture {
        sync: [sync, t.sync[1]],
        access: [access, t.access[1]],
        layout: [layout, t.layout[1]],
        flags: t.flags & !BARRIER_FLAG_DISCARD,
        ..*t
    };
    texture_legal(&e).then_some(e)
}

/// Whether the clear of range `sub` of `host_tex` covered every texel of it:
/// a persistent view of every plane-0 mip and slice it names, and the
/// range names some (`clear_range_cached`'s own path; its fallback is
/// never taken as whole).
pub(super) fn cleared_whole(host_tex: &crate::resource::HostTexture, sub: [u32; 6]) -> bool {
    let Some(cached) = host_tex.ensure_clear_rtvs() else { return false };
    let [mips, slices, _] = host_tex.shape();
    let (mip_range, slice_range) = clear_ranges(mips, slices, sub);
    !mip_range.is_empty()
        && !slice_range.is_empty()
        && mip_range.clone().all(|mip| slice_range.clone().all(|slice| cached.handle(mip, slice).is_some()))
}

/// What a title call leaves known, applied to `memo` for `list`: every
/// entry of `textures` not a picked clear (`cleared`, with the layout its
/// restore ends in) or a discard the memo kept (`kept`) forgets its
/// texture's overlapping ranges unless it goes from a defined layout to a
/// read layout without discard; a kept discard into a layout that is not
/// a read layout forgets its range too; then the picked clears whose
/// restore ends in a read layout, of textures with memory of their own
/// (`own(i)`), are noted. Returns (forgotten, noted).
pub(super) fn apply_call(
    memo: &mut Memo,
    list: u64,
    textures: &[Texture],
    cleared: &[(usize, u32)],
    kept: &[usize],
    own: impl Fn(usize) -> bool,
) -> (usize, usize) {
    let (mut forgotten, mut noted) = (0, 0);
    for (i, t) in textures.iter().enumerate() {
        if cleared.iter().any(|&(c, _)| c == i) {
            continue;
        }
        let reads = pure_read_layout(t.layout[1]);
        if kept.contains(&i) {
            if !reads {
                forgotten += memo.forget(list, t.resource as usize, t.sub);
            }
            continue;
        }
        if reads && t.flags & BARRIER_FLAG_DISCARD == 0 && t.layout[0] != LAYOUT_UNDEFINED {
            continue;
        }
        forgotten += memo.forget(list, t.resource as usize, t.sub);
    }
    for &(i, restored_to) in cleared {
        let t = &textures[i];
        // (The pick's own entry and the entries it stood for are superseded
        // by the clear and its restore.)
        memo.forget(list, t.resource as usize, t.sub);
        if pure_read_layout(restored_to) && own(i) && memo.note(list, t.resource as usize, t.sub) {
            noted += 1;
        }
    }
    (forgotten, noted)
}

static MEMO: Mutex<Memo> = Mutex::new(Memo::new());
/// Ranges kept in [`MEMO`]: none, and a call without clears takes no lock.
static LIVE: AtomicUsize = AtomicUsize::new(0);

/// Whether `list` knows range `sub` of `resource` to hold its clear.
pub(super) fn known(list: u64, resource: usize, sub: [u32; 6]) -> bool {
    LIVE.load(Relaxed) != 0 && MEMO.lock().unwrap_or_else(|e| e.into_inner()).known(list, resource, sub)
}

/// [`apply_call`] on the process's memo, after a title call is recorded.
pub(super) fn after_call(list: u64, textures: &[Texture], cleared: &[(usize, u32)], kept: &[usize], own: impl Fn(usize) -> bool) {
    if cleared.is_empty() && LIVE.load(Relaxed) == 0 {
        return;
    }
    let mut memo = MEMO.lock().unwrap_or_else(|e| e.into_inner());
    let (forgotten, noted) = apply_call(&mut memo, list, textures, cleared, kept, own);
    LIVE.store(memo.len(), Relaxed);
    FORGOTTEN.fetch_add(forgotten as u64, Relaxed);
    NOTED.fetch_add(noted as u64, Relaxed);
}

static PICKS: AtomicU64 = AtomicU64::new(0);
static HITS: AtomicU64 = AtomicU64::new(0);
static NOT_STATED: AtomicU64 = AtomicU64::new(0);
static SHARED: AtomicU64 = AtomicU64::new(0);
static LEFT_OUT: AtomicU64 = AtomicU64::new(0);
static BYTES: AtomicU64 = AtomicU64::new(0);
static NOTED: AtomicU64 = AtomicU64::new(0);
static FORGOTTEN: AtomicU64 = AtomicU64::new(0);
static LAST_LINE_MS: AtomicU64 = AtomicU64::new(0);

/// What became of one picked clear the memo was asked about.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub(super) enum Asked {
    /// Not known to hold its clear.
    Unknown,
    /// Known, but its barrier cannot leave the known layout ([`rewrite`]).
    NotStated,
    /// Known, but its memory may be another texture's.
    Shared,
    /// Known and stated: left out (`On`) or would be (`Count`), with its
    /// bytes.
    Hit(u64),
}

/// Counts one picked clear, with whether it was left out.
pub(super) fn counted(asked: Asked, left_out: bool) {
    PICKS.fetch_add(1, Relaxed);
    match asked {
        Asked::Unknown => {}
        Asked::NotStated => {
            NOT_STATED.fetch_add(1, Relaxed);
        }
        Asked::Shared => {
            SHARED.fetch_add(1, Relaxed);
        }
        Asked::Hit(bytes) => {
            HITS.fetch_add(1, Relaxed);
            BYTES.fetch_add(bytes, Relaxed);
            if left_out {
                LEFT_OUT.fetch_add(1, Relaxed);
            }
        }
    }
    line();
}

fn line() {
    static START: OnceLock<std::time::Instant> = OnceLock::new();
    let now = START.get_or_init(std::time::Instant::now).elapsed().as_millis() as u64;
    let last = LAST_LINE_MS.load(Relaxed);
    if now < last + 10_000 || LAST_LINE_MS.compare_exchange(last, now, Relaxed, Relaxed).is_err() {
        return;
    }
    tracing::info!(
        mode = ?mode(),
        picked_clears = PICKS.swap(0, Relaxed),
        known_cleared = HITS.swap(0, Relaxed),
        known_bytes = BYTES.swap(0, Relaxed),
        left_out = LEFT_OUT.swap(0, Relaxed),
        known_not_stated = NOT_STATED.swap(0, Relaxed),
        known_shared_memory = SHARED.swap(0, Relaxed),
        ranges_noted = NOTED.swap(0, Relaxed),
        ranges_forgotten = FORGOTTEN.swap(0, Relaxed),
        "alias pool: clears in the last 10 s of textures the same list had cleared and only read since \
         (left out with LARP_U6_ZERO_MEMO=1)"
    );
}

#[cfg(test)]
mod tests {
    use super::*;

    const T: usize = 0x1000;
    const U: usize = 0x2000;

    fn tex(resource: usize, sub: [u32; 6], layout: [u32; 2], flags: u32) -> Texture {
        let side = |l: u32| match s3_prior_layout_sync_access(l) {
            Some((sync, access)) if l != LAYOUT_UNDEFINED => (sync, access),
            _ => (SYNC_NONE, ACCESS_NO_ACCESS),
        };
        let (s0, a0) = side(layout[0]);
        let (s1, a1) = side(layout[1]);
        Texture { sync: [s0, s1], access: [a0, a1], layout, resource: resource as *mut core::ffi::c_void, sub, flags }
    }

    fn discard_into(resource: usize, sub: [u32; 6], layout: u32) -> Texture {
        tex(resource, sub, [LAYOUT_UNDEFINED, layout], BARRIER_FLAG_DISCARD)
    }

    const ONE: [u32; 6] = [3, 0, 0, 0, 0, 0];

    #[test]
    fn mode_is_off_unless_asked() {
        assert_eq!(parse_mode(None), Mode::Off);
        assert_eq!(parse_mode(Some("count")), Mode::Count);
        assert_eq!(parse_mode(Some("1")), Mode::On);
    }

    /// Noted per list and range; forgotten where a range meets; bounded.
    #[test]
    fn the_memo_is_per_list_and_range() {
        let mut m = Memo::new();
        assert!(m.note(1, T, WHOLE));
        assert!(m.known(1, T, WHOLE));
        assert!(!m.known(2, T, WHOLE), "another list knows nothing");
        assert!(!m.known(1, T, ONE), "another range is not that range");
        assert!(!m.known(1, U, WHOLE));
        assert!(m.note(1, T, ONE));
        assert_eq!(m.forget(1, T, [3, 0, 0, 0, 0, 0]), 2, "WHOLE meets every range");
        assert_eq!(m.len(), 0);
        for list in 0..(LISTS_MOST as u64 + 5) {
            m.note(list, T, WHOLE);
        }
        assert!(!m.known(0, T, WHOLE), "the oldest list went");
        assert!(m.known(LISTS_MOST as u64 + 4, T, WHOLE));
        let mut m = Memo::new();
        for r in 0..PER_LIST_MOST {
            assert!(m.note(9, r + 1, WHOLE));
        }
        assert!(!m.note(9, 0xdead, WHOLE), "past the bound nothing is noted");
    }

    /// A rewrite leaves the known read layout without discard, its after
    /// side the title's, legal; nothing else is rewritten.
    #[test]
    fn the_discard_keeps_contents_when_rewritten() {
        let t = discard_into(T, WHOLE, LAYOUT_GENERIC_READ);
        let e = rewrite(&t, PriorInList::Uniform(LAYOUT_GENERIC_READ, SYNC_PIXEL_SHADING)).expect("stated");
        assert_eq!(e.layout, [LAYOUT_GENERIC_READ, LAYOUT_GENERIC_READ]);
        assert_eq!(e.flags & BARRIER_FLAG_DISCARD, 0);
        assert_eq!((e.sync[1], e.access[1]), (t.sync[1], t.access[1]));
        assert!(texture_legal(&e));
        let into_uav = discard_into(T, WHOLE, LAYOUT_UNORDERED_ACCESS);
        let e = rewrite(&into_uav, PriorInList::Uniform(LAYOUT_SHADER_RESOURCE, SYNC_PIXEL_SHADING)).expect("stated");
        assert_eq!(e.layout, [LAYOUT_SHADER_RESOURCE, LAYOUT_UNORDERED_ACCESS]);
        assert!(texture_legal(&e));
        for prior in [
            PriorInList::Untouched,
            PriorInList::Ambiguous,
            PriorInList::Uniform(LAYOUT_UNORDERED_ACCESS, SYNC_COMPUTE_SHADING),
            PriorInList::Uniform(LAYOUT_RENDER_TARGET, SYNC_RENDER_TARGET),
            PriorInList::Uniform(LAYOUT_GENERIC_READ, SYNC_SPLIT),
        ] {
            assert!(rewrite(&t, prior).is_none(), "{prior:?}");
        }
        let mut split = t;
        split.sync[0] = SYNC_SPLIT;
        assert!(rewrite(&split, PriorInList::Uniform(LAYOUT_GENERIC_READ, SYNC_PIXEL_SHADING)).is_none());
        let defined = tex(T, WHOLE, [LAYOUT_GENERIC_READ, LAYOUT_GENERIC_READ], 0);
        assert!(rewrite(&defined, PriorInList::Uniform(LAYOUT_GENERIC_READ, SYNC_PIXEL_SHADING)).is_none());
    }

    /// One list, modelled: per range of one texture, what it holds ("clear"
    /// or not) as the list's calls go. The memo never says "known" where the
    /// model says the range may not hold its clear; with reads only between
    /// two discards, it says "known".
    #[test]
    fn the_memo_never_knows_what_may_have_been_written() {
        let subs = [WHOLE, [0, 0, 0, 0, 0, 0], [1, 0, 0, 0, 0, 0]];
        let reads = [LAYOUT_GENERIC_READ, LAYOUT_SHADER_RESOURCE, LAYOUT_COPY_SOURCE];
        let writes = [LAYOUT_RENDER_TARGET, LAYOUT_UNORDERED_ACCESS, LAYOUT_COPY_DEST, LAYOUT_COMMON];
        let mut x = 0x1357_9bdf_2468_ace0u64;
        let mut next = move |n: u64| {
            x ^= x << 13;
            x ^= x >> 7;
            x ^= x << 17;
            x % n
        };
        let (mut hits, mut steps) = (0, 0);
        for round in 0..5_000u64 {
            let mut memo = Memo::new();
            // Model: per plane-0 subresource 0 and 1, whether it holds the clear.
            let mut holds = [false; 2];
            let covers = |sub: [u32; 6]| -> [bool; 2] {
                if sub == WHOLE { [true, true] } else { [sub[0] == 0, sub[0] == 1] }
            };
            let own = next(5) != 0;
            for _ in 0..30 {
                steps += 1;
                let sub = subs[next(3) as usize];
                let c = covers(sub);
                let known = memo.known(round, T, sub);
                if known {
                    assert!(own && (0..2).all(|k| !c[k] || holds[k]), "known but may not hold its clear");
                }
                match next(6) {
                    // A picked clear restored to a read or a write layout.
                    0 | 1 => {
                        let to = if next(2) == 0 { reads[next(3) as usize] } else { writes[next(4) as usize] };
                        let textures = [discard_into(T, sub, to)];
                        if known && pure_read_layout(to) {
                            hits += 1;
                        }
                        apply_call(&mut memo, round, &textures, &[(0, to)], &[], |_| own);
                        for k in 0..2 {
                            if c[k] {
                                holds[k] = pure_read_layout(to);
                            }
                        }
                    }
                    // A read entry from a defined layout.
                    2 | 3 => {
                        let from = reads[next(3) as usize];
                        let textures = [tex(T, sub, [from, reads[next(3) as usize]], 0)];
                        apply_call(&mut memo, round, &textures, &[], &[], |_| own);
                    }
                    // Anything else of the texture: a write layout, a discard not picked, or another texture.
                    4 => {
                        let textures = [if next(2) == 0 {
                            tex(T, sub, [reads[0], writes[next(4) as usize]], 0)
                        } else {
                            discard_into(T, sub, reads[next(3) as usize])
                        }];
                        apply_call(&mut memo, round, &textures, &[], &[], |_| own);
                        for k in 0..2 {
                            if c[k] {
                                holds[k] = false;
                            }
                        }
                    }
                    _ => {
                        let textures = [tex(U, WHOLE, [LAYOUT_GENERIC_READ, LAYOUT_RENDER_TARGET], 0)];
                        apply_call(&mut memo, round, &textures, &[], &[], |_| own);
                    }
                }
            }
        }
        assert!(hits > 100 && steps > 100_000, "{hits} {steps}");
    }

    /// A discard the memo kept stays known when it is into a read layout,
    /// and is forgotten when it is into a write layout.
    #[test]
    fn a_kept_discard_into_a_write_layout_is_forgotten() {
        let mut m = Memo::new();
        m.note(5, T, WHOLE);
        apply_call(&mut m, 5, &[discard_into(T, WHOLE, LAYOUT_GENERIC_READ)], &[], &[0], |_| true);
        assert!(m.known(5, T, WHOLE));
        apply_call(&mut m, 5, &[discard_into(T, WHOLE, LAYOUT_UNORDERED_ACCESS)], &[], &[0], |_| true);
        assert!(!m.known(5, T, WHOLE));
        // A clear of a texture whose memory is not its own is never noted.
        apply_call(&mut m, 5, &[discard_into(T, WHOLE, LAYOUT_GENERIC_READ)], &[(0, LAYOUT_GENERIC_READ)], &[], |_| false);
        assert!(!m.known(5, T, WHOLE));
    }
}
