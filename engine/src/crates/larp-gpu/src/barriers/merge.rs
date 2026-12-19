//! R8-16h: adjacent title barrier calls merged into one `Barrier` call, in their order
//! (`LARP_U6_BARRIER_MERGE=1`; off by default, and only where `LARP_DEEP_BARRIERS` is off).
//!
//! With `LARP_DEEP_BARRIERS=0` (R7) every title `Barrier` call is recorded at once as a call of
//! its own (`title_groups`: `flush` then `record`), so N title calls with no command between them
//! are N `Barrier` calls on the host list, each a synchronization point of the driver. The deep
//! path buffers them, but it also narrows sync scopes and merges globals across calls (their
//! order changes), which R7 does not run.
//!
//! Here the calls are buffered unchanged, entry for entry, and recorded as **one** `Barrier`
//! call whose groups are the calls' groups in their order (a global group, then a texture group,
//! per call), at the next point where anything is recorded on the list (every command of the
//! title's or the layer's flushes first: `flush`, `flush_for_dispatch`, `wait`,
//! `prepare_blas_batch`, `Close`). D3D12 queues barriers "in forward order (API-call order,
//! barrier-group-index, barrier-array-index)" (DirectX-Specs, `D3D12EnhancedBarriers.md`,
//! Barrier Ordering): the order of every barrier is the same as with the separate calls, and
//! no command lies between them in either form. Nothing is narrowed, deduplicated or moved.
//!
//! Not merged (recorded as before): calls that zero textures (their clears stand between their
//! barriers), calls with depth twins (copies around them), calls with a split barrier
//! (`SYNC_SPLIT`, kept exactly where the title put it), and any call while other buffered work
//! (deferred RT, copy or graphics barriers) is pending, which is recorded first.

use std::sync::atomic::{AtomicU64, Ordering::Relaxed};

use windows::Win32::Graphics::Direct3D12::{
    D3D12_BARRIER_GROUP, D3D12_BARRIER_GROUP_0, D3D12_BARRIER_TYPE_GLOBAL, D3D12_BARRIER_TYPE_TEXTURE,
    ID3D12GraphicsCommandList7,
};

use super::{Global, SYNC_SPLIT, Texture};

fn parse(value: Option<&str>) -> bool {
    !value.is_some_and(|v| matches!(v.trim().to_ascii_lowercase().as_str(), "0" | "off" | "false" | "no"))
}

/// Whether the merge is on (`LARP_U6_BARRIER_MERGE`, default on, `=0` disables; said once).
pub(crate) fn enabled() -> bool {
    static ON: std::sync::OnceLock<bool> = std::sync::OnceLock::new();
    *ON.get_or_init(|| {
        let on = parse(std::env::var("LARP_U6_BARRIER_MERGE").ok().as_deref());
        tracing::info!(
            on,
            deep_barriers = crate::perf_flags::deep_barriers(),
            "barriers: adjacent title barrier calls merged into one call in their order (LARP_U6_BARRIER_MERGE, default on, =0 disables; \
             only while LARP_DEEP_BARRIERS is off)"
        );
        on
    })
}

/// Whether a title call takes the merge: the switch on, the deep path off, no zeroing, no
/// twins, no split barrier.
pub(crate) fn takes(on: bool, deep: bool, has_zeros: bool, twins: bool, split: bool) -> bool {
    on && !deep && !has_zeros && !twins && !split
}

/// Whether any entry of a call is half of a split barrier.
pub(crate) fn has_split(globals: &[Global], textures: &[Texture]) -> bool {
    globals.iter().any(|g| g.sync.iter().any(|s| s & SYNC_SPLIT != 0))
        || textures.iter().any(|t| t.sync.iter().any(|s| s & SYNC_SPLIT != 0))
}

/// The buffered calls: their entries, each call's ranges in them.
#[derive(Default)]
pub(crate) struct Ordered {
    globals: Vec<Global>,
    textures: Vec<Texture>,
    /// Per call: (first global, globals, first texture, textures).
    calls: Vec<[u32; 4]>,
}

impl Ordered {
    pub(crate) fn is_empty(&self) -> bool {
        self.calls.is_empty()
    }

    pub(crate) fn clear(&mut self) {
        self.globals.clear();
        self.textures.clear();
        self.calls.clear();
    }

    /// Buffers one call's entries, as legal entries (as `record` makes them).
    pub(crate) fn push(&mut self, globals: &[Global], textures: &[Texture]) {
        let range = [self.globals.len() as u32, globals.len() as u32, self.textures.len() as u32, textures.len() as u32];
        self.globals.extend(globals.iter().map(|&g| if super::global_legal(&g) { g } else { super::sanitize_global(g) }));
        self.textures
            .extend(textures.iter().map(|&t| if super::texture_legal(&t) { t } else { super::sanitize_texture(t) }));
        self.calls.push(range);
    }

    /// The groups of one `Barrier` call: per buffered call, in order, a global group (if it has
    /// globals) and a texture group (if it has textures), as (is texture, first, count).
    pub(crate) fn plan(&self) -> Vec<(bool, u32, u32)> {
        plan_groups(&self.calls)
    }

    /// Records the buffered calls as one `Barrier` call on `list7`, then forgets them.
    pub(crate) fn record(&mut self, list7: &ID3D12GraphicsCommandList7) {
        if self.calls.is_empty() {
            return;
        }
        let groups: Vec<D3D12_BARRIER_GROUP> = self
            .plan()
            .into_iter()
            .map(|(texture, first, count)| {
                if texture {
                    D3D12_BARRIER_GROUP {
                        Type: D3D12_BARRIER_TYPE_TEXTURE,
                        NumBarriers: count,
                        Anonymous: D3D12_BARRIER_GROUP_0 {
                            pTextureBarriers: self.textures[first as usize..].as_ptr().cast(),
                        },
                    }
                } else {
                    D3D12_BARRIER_GROUP {
                        Type: D3D12_BARRIER_TYPE_GLOBAL,
                        NumBarriers: count,
                        Anonymous: D3D12_BARRIER_GROUP_0 { pGlobalBarriers: self.globals[first as usize..].as_ptr().cast() },
                    }
                }
            })
            .collect();
        if !groups.is_empty() {
            RECORDED.fetch_add(1, Relaxed);
            CALLS_IN.fetch_add(self.calls.len() as u64, Relaxed);
            // SAFETY: an open list; `Global`/`Texture` have the D3D12 barrier layouts; the entries
            // live in `self` through the call; the textures they name are held by the list
            // (`HostList::stated`), as for every buffered title entry.
            unsafe { list7.Barrier(&groups) };
        }
        self.clear();
    }
}

/// [`Ordered::plan`] for calls' ranges.
fn plan_groups(calls: &[[u32; 4]]) -> Vec<(bool, u32, u32)> {
    let mut groups = Vec::with_capacity(calls.len() * 2);
    for &[g_first, g_len, t_first, t_len] in calls {
        if g_len != 0 {
            groups.push((false, g_first, g_len));
        }
        if t_len != 0 {
            groups.push((true, t_first, t_len));
        }
    }
    groups
}

// Counters (opt-in only): title calls buffered, merged `Barrier` calls recorded, the title
// calls in them. Saved calls = CALLS_IN - RECORDED.
static BUFFERED: AtomicU64 = AtomicU64::new(0);
static RECORDED: AtomicU64 = AtomicU64::new(0);
static CALLS_IN: AtomicU64 = AtomicU64::new(0);
/// Title calls the merge did not take while on: [zeros, twins, split, other work pending first].
static NOT_TAKEN: [AtomicU64; 4] = [const { AtomicU64::new(0) }; 4];

pub(crate) fn buffered() {
    BUFFERED.fetch_add(1, Relaxed);
    report();
}

/// A title call the merge did not take (the switch on): `why` 0 zeros, 1 twins, 2 split,
/// 3 other buffered work recorded first (the call itself is buffered after it).
pub(crate) fn not_taken(why: usize) {
    if let Some(slot) = NOT_TAKEN.get(why) {
        slot.fetch_add(1, Relaxed);
    }
}

/// Every ten seconds (from [`buffered`]): the counts, per frame.
fn report() {
    static START: std::sync::OnceLock<std::time::Instant> = std::sync::OnceLock::new();
    static NEXT_MS: AtomicU64 = AtomicU64::new(0);
    static LAST_FRAME: AtomicU64 = AtomicU64::new(0);
    let now = START.get_or_init(std::time::Instant::now).elapsed().as_millis() as u64;
    let next = NEXT_MS.load(Relaxed);
    if (next != 0 && now < next) || NEXT_MS.compare_exchange(next, now + 10_000, Relaxed, Relaxed).is_err() {
        return;
    }
    let frame = crate::frame::current();
    let frames = frame.saturating_sub(LAST_FRAME.swap(frame, Relaxed));
    let take = |v: &AtomicU64| v.swap(0, Relaxed);
    let (buffered, recorded, calls_in) = (take(&BUFFERED), take(&RECORDED), take(&CALLS_IN));
    let not_taken = NOT_TAKEN.each_ref().map(take);
    if next == 0 || frames == 0 {
        return;
    }
    let per = |v: u64| v as f64 / frames as f64;
    tracing::info!(
        frames,
        buffered_per_frame = per(buffered),
        merged_calls_per_frame = per(recorded),
        barrier_calls_saved_per_frame = per(calls_in.saturating_sub(recorded)),
        not_taken_zeros = not_taken[0],
        not_taken_twins = not_taken[1],
        not_taken_split = not_taken[2],
        other_work_first = not_taken[3],
        "barriers: adjacent title calls merged, last ten seconds (R8-16h, LARP_U6_BARRIER_MERGE=1)"
    );
}

#[cfg(test)]
mod tests {
    use super::*;

    fn global(before: u32, after: u32) -> Global {
        Global { sync: [before, after], access: [0, 0] }
    }

    #[test]
    fn the_merge_is_on_unless_disabled_and_never_with_the_deep_path_or_special_calls() {
        assert!(parse(None) && parse(Some("1")) && parse(Some(" On ")));
        assert!(!parse(Some("0")) && !parse(Some("off")) && !parse(Some("false")));
        assert!(takes(true, false, false, false, false));
        assert!(!takes(false, false, false, false, false), "disabled by =0");
        assert!(!takes(true, true, false, false, false), "the deep path buffers by itself");
        assert!(!takes(true, false, true, false, false), "zeroing calls stay as they are");
        assert!(!takes(true, false, false, true, false), "twin copies stand around the call");
        assert!(!takes(true, false, false, false, true), "split barriers stay where they are");
        assert!(has_split(&[global(0x80, SYNC_SPLIT)], &[]));
        assert!(!has_split(&[global(0x80, 0x80)], &[]));
    }

    /// The merged call's groups are the separate calls' groups in their order: nothing is
    /// reordered, joined or dropped (so the D3D12 queue order is the same).
    #[test]
    fn the_plan_keeps_every_call_and_its_groups_in_order() {
        let mut o = Ordered::default();
        assert!(o.is_empty() && o.plan().is_empty());
        o.push(&[global(0x80, 0x10), global(0x200, 0x80)], &[]);
        o.push(&[], &[]);
        o.push(&[global(0x1, 0x1)], &[]);
        assert_eq!(o.plan(), vec![(false, 0, 2), (false, 2, 1)]);
        // Globals of a later call stay behind the earlier call's entries, not merged into its group.
        assert_eq!(plan_groups(&[[0, 1, 0, 2], [1, 1, 2, 0], [2, 0, 2, 1]]), vec![
            (false, 0, 1),
            (true, 0, 2),
            (false, 1, 1),
            (true, 2, 1),
        ]);
        // Entries are kept one for one (no deduplication: the same global twice stays twice).
        let mut d = Ordered::default();
        d.push(&[global(0x80, 0x80)], &[]);
        d.push(&[global(0x80, 0x80)], &[]);
        assert_eq!(d.plan(), vec![(false, 0, 1), (false, 1, 1)]);
        assert_eq!(d.globals.len(), 2);
        d.clear();
        assert!(d.is_empty() && d.globals.is_empty());
    }
}
