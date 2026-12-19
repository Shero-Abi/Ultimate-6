//! R8-16j: planning of the copy queue's batches ([`super::Host::copy_send_refs`]).
//!
//! Two parts:
//!
//! - [`sort_for_merge`] (always): the per-run sort that finds copies to join (same buffers,
//!   following on in destination and source) now sorts a contiguous array of precomputed keys
//!   instead of calling a key closure, which reads two `CopyRef`s and their COM pointers, at every
//!   comparison. A run already in key order is left as it is. The order is the old key order
//!   `(destination, source, destination offset)`; only ties are ordered by input position (the old
//!   unstable sort left them in any order, and within a run equal keys can only be empty copies).
//!   The same copies are joined and the same `CopyBufferRegion` calls are recorded.
//!
//! - [`layers`] (`LARP_U6_COPY_LAYERS=1`, or `count`; off by default): the runs, where the batch
//!   needs more than one, as *layers*. Today a run ends at the first copy that meets a byte of the
//!   current run, and every copy after it, related or not, goes to a later run: many overlaps in a
//!   batch (R8-17c: 900–3 460 per send of the fed heap) give many runs, each a global COPY barrier
//!   in the list. With layers each kept copy goes to the run `1 + the highest run of an earlier
//!   kept copy it meets` (0 if none). So two copies that meet keep their order (the later in a
//!   later run, behind the barrier); copies in one run are disjoint (two that met would be in
//!   different runs); a copy that meets nothing earlier joins run 0. The number of runs is the
//!   longest chain of overlapping copies, never more than today. No copy is cut, joined, added or
//!   dropped beyond today's rule (a copy all of whose bytes later copies write is left out), and
//!   every byte gets its last writer's bytes, as before. `count` keeps today's runs and counts what
//!   the layers would give.

use std::cell::RefCell;
use std::collections::BTreeMap;
use std::sync::atomic::{AtomicU64, Ordering::Relaxed};

thread_local! {
    static KEYS: RefCell<Vec<(usize, usize, u64, usize)>> = const { RefCell::new(Vec::new()) };
}

/// Keeps scratch vectors from holding on to the memory of one huge batch.
const KEEP_ITEMS: usize = 1 << 16;

/// Sorts `run` (indices) by `key(index)` = (destination, source, destination offset), ties by
/// index; a run already in that order is left untouched.
pub(super) fn sort_for_merge(run: &mut [usize], key: impl Fn(usize) -> (usize, usize, u64)) {
    if run.len() < 2 {
        return;
    }
    KEYS.with(|cell| {
        let mut keys = cell.borrow_mut();
        keys.clear();
        keys.extend(run.iter().map(|&i| {
            let (to, from, at) = key(i);
            (to, from, at, i)
        }));
        if !keys.is_sorted() {
            keys.sort_unstable();
            for (slot, k) in run.iter_mut().zip(keys.iter()) {
                *slot = k.3;
            }
        }
        if keys.capacity() > KEEP_ITEMS {
            keys.clear();
            keys.shrink_to(KEEP_ITEMS);
        }
    });
}

/// The switch `LARP_U6_COPY_LAYERS`.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub(super) enum Mode {
    Off,
    /// Today's runs are used; the layers are computed and counted.
    Count,
    On,
}

fn parse(value: Option<&str>) -> Mode {
    match value.map(|v| v.trim().to_ascii_lowercase()) {
        Some(v) if v == "count" => Mode::Count,
        Some(v) if matches!(v.as_str(), "0" | "off" | "false" | "no") => Mode::Off,
        _ => Mode::On,
    }
}

pub(super) fn mode() -> Mode {
    static MODE: std::sync::OnceLock<Mode> = std::sync::OnceLock::new();
    *MODE.get_or_init(|| {
        let mode = parse(std::env::var("LARP_U6_COPY_LAYERS").ok().as_deref());
        tracing::info!(
            ?mode,
            "copy queue: overlapping copies planned as layers (LARP_U6_COPY_LAYERS, default on, =0 disables)"
        );
        mode
    })
}

/// Disjoint segments `[start, end)` of one buffer with the highest layer of a kept copy over
/// them so far.
#[derive(Default)]
struct Skyline(BTreeMap<u64, (u64, u32)>);

impl Skyline {
    /// The highest layer over any byte of `[a, b)`, if a segment meets it.
    fn highest(&self, a: u64, b: u64) -> Option<u32> {
        let mut top: Option<u32> = None;
        if let Some((_, &(end, level))) = self.0.range(..a).next_back()
            && end > a
        {
            top = Some(level);
        }
        for (_, &(_, level)) in self.0.range(a..b) {
            top = Some(top.map_or(level, |t| t.max(level)));
        }
        top
    }

    /// `[a, b)` at `level` (above every layer under it), the parts of other segments outside it
    /// kept.
    fn paint(&mut self, a: u64, b: u64, level: u32, scratch: &mut Vec<u64>) {
        if let Some((&s, &(e, l))) = self.0.range(..a).next_back()
            && e > a
        {
            self.0.insert(s, (a, l));
            if e > b {
                self.0.insert(b, (e, l));
            }
        }
        scratch.clear();
        scratch.extend(self.0.range(a..b).map(|(&s, _)| s));
        for &s in scratch.iter() {
            if let Some((e, l)) = self.0.remove(&s)
                && e > b
            {
                self.0.insert(b, (e, l));
            }
        }
        self.0.insert(a, (b, level));
    }
}

/// Disjoint, merged ranges (as the planner's `Spans`): whether later copies cover a copy.
#[derive(Default)]
struct Covered(BTreeMap<u64, u64>);

impl Covered {
    fn covers(&self, a: u64, b: u64) -> bool {
        self.0.range(..=a).next_back().is_some_and(|(_, &end)| end >= b)
    }

    fn add(&mut self, mut a: u64, mut b: u64, scratch: &mut Vec<u64>) {
        if let Some((&s, &e)) = self.0.range(..=a).next_back()
            && e >= a
        {
            a = s;
            b = b.max(e);
        }
        scratch.clear();
        scratch.extend(self.0.range(a..=b).map(|(&s, _)| s));
        for &s in scratch.iter() {
            if let Some(e) = self.0.remove(&s) {
                b = b.max(e);
            }
        }
        self.0.insert(a, b);
    }
}

/// The batch's runs as layers (see the module): `n` copies, `get(i)` = (destination buffer,
/// offset, bytes), in the order they were taken. `None` where a copy is empty (left to today's
/// planner, whose rules for empty copies stay as they are). Every kept copy appears once, runs
/// in order, each run in input order.
pub(super) fn layers(n: usize, get: impl Fn(usize) -> (usize, u64, u64)) -> Option<Vec<Vec<usize>>> {
    if n == 0 {
        return Some(Vec::new());
    }
    let mut items: Vec<(usize, u64, u64, u32)> = Vec::with_capacity(n);
    for i in 0..n {
        let (to, at, len) = get(i);
        if len == 0 {
            return None;
        }
        items.push((to, at, at.saturating_add(len), i as u32));
    }
    // Already ordered batches keep their arrival order at equal offsets.
    if !items.is_sorted_by_key(|&(to, at, _, _)| (to, at)) {
        items.sort_unstable_by_key(|&(to, at, _, i)| (to, at, i));
    }
    // Adjacent disjoint ranges prove the entire sorted batch is independent.
    // Avoid allocating a skyline, levels and a growing output for the common case.
    if items.windows(2).all(|p| p[0].0 != p[1].0 || p[0].2 <= p[1].1) {
        return Some(vec![(0..n).collect()]);
    }
    // u32::MAX = dropped (later copies write all its bytes).
    let mut level = vec![0u32; n];
    let (mut covered, mut sky, mut scratch) = (Covered::default(), Skyline::default(), Vec::new());
    let mut start = 0;
    while start < n {
        let (to, _, mut max_end, _) = items[start];
        let mut end = start + 1;
        while end < n && items[end].0 == to && items[end].1 < max_end {
            max_end = max_end.max(items[end].2);
            end += 1;
        }
        if end - start > 1 {
            let cluster = &mut items[start..end];
            // Later first: a copy all of whose bytes later ones write is left out.
            cluster.sort_unstable_by(|a, b| b.3.cmp(&a.3));
            covered.0.clear();
            for &(_, at, end_at, i) in cluster.iter() {
                if covered.covers(at, end_at) {
                    level[i as usize] = u32::MAX;
                } else {
                    covered.add(at, end_at, &mut scratch);
                }
            }
            // Earlier first: each kept copy one layer above the earlier kept ones it meets.
            sky.0.clear();
            for &(_, at, end_at, i) in cluster.iter().rev() {
                if level[i as usize] == u32::MAX {
                    continue;
                }
                let l = sky.highest(at, end_at).map_or(0, |t| t + 1);
                level[i as usize] = l;
                sky.paint(at, end_at, l, &mut scratch);
            }
        }
        start = end;
    }
    let top = level.iter().copied().filter(|&l| l != u32::MAX).max();
    let Some(top) = top else { return Some(Vec::new()) };
    let mut runs: Vec<Vec<usize>> = vec![Vec::new(); top as usize + 1];
    for (i, &l) in level.iter().enumerate() {
        if l != u32::MAX {
            runs[l as usize].push(i);
        }
    }
    Some(runs)
}

// Counters (opt-in only): batches, copies, runs as used, runs the layers give (count mode: what
// they would give), batches left to today's planner (an empty copy).
static BATCHES: AtomicU64 = AtomicU64::new(0);
static COPIES: AtomicU64 = AtomicU64::new(0);
static RUNS_USED: AtomicU64 = AtomicU64::new(0);
static RUNS_LAYERED: AtomicU64 = AtomicU64::new(0);
static LEFT: AtomicU64 = AtomicU64::new(0);
static PLAN_NS: AtomicU64 = AtomicU64::new(0);

/// One batch planned: `copies` in it, `used` runs sent, `layered` runs the layers gave (`None`:
/// left to today's planner), `ns` spent planning.
pub(super) fn counted(copies: usize, used: usize, layered: Option<usize>, ns: u64) {
    BATCHES.fetch_add(1, Relaxed);
    COPIES.fetch_add(copies as u64, Relaxed);
    RUNS_USED.fetch_add(used as u64, Relaxed);
    match layered {
        Some(l) => RUNS_LAYERED.fetch_add(l as u64, Relaxed),
        None => LEFT.fetch_add(1, Relaxed),
    };
    PLAN_NS.fetch_add(ns, Relaxed);
    report();
}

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
    let (batches, copies, used, layered, left, ns) =
        (take(&BATCHES), take(&COPIES), take(&RUNS_USED), take(&RUNS_LAYERED), take(&LEFT), take(&PLAN_NS));
    if next == 0 || frames == 0 {
        return;
    }
    let per = |v: u64| v as f64 / frames as f64;
    tracing::info!(
        frames,
        mode = ?mode(),
        batches_per_frame = per(batches),
        copies_per_frame = per(copies),
        runs_used_per_frame = per(used),
        runs_layered_per_frame = per(layered),
        // In On mode both counts describe the selected planner. There is
        // no measurement of the alternative, so do not report a false zero.
        barriers_saved_per_frame = (mode() == Mode::Count).then(|| per(used.saturating_sub(layered))),
        left_to_todays_planner = left,
        plan_ms_per_frame = per(ns) / 1e6,
        "copy queue: runs of the batches, last ten seconds (R8-16j, LARP_U6_COPY_LAYERS)"
    );
}

#[cfg(test)]
mod tests {
    use super::*;

    /// A small generator (no crate dependency).
    struct Rng(u64);
    impl Rng {
        fn next(&mut self) -> u64 {
            self.0 ^= self.0 << 13;
            self.0 ^= self.0 >> 7;
            self.0 ^= self.0 << 17;
            self.0
        }
        fn below(&mut self, n: u64) -> u64 {
            self.next() % n
        }
    }

    /// Each byte of each buffer after the copies in input order: the index of its last writer.
    fn in_order(copies: &[(usize, u64, u64)], size: usize) -> Vec<Vec<Option<usize>>> {
        let mut bufs = vec![vec![None; size]; 3];
        for (i, &(to, at, len)) in copies.iter().enumerate() {
            for b in at..at + len {
                bufs[to][b as usize] = Some(i);
            }
        }
        bufs
    }

    /// The same after runs in order, each run's copies in reverse (any order inside a run must
    /// give the same bytes).
    fn by_runs(copies: &[(usize, u64, u64)], runs: &[Vec<usize>], size: usize) -> Vec<Vec<Option<usize>>> {
        let mut bufs = vec![vec![None; size]; 3];
        for run in runs {
            for &i in run.iter().rev() {
                let (to, at, len) = copies[i];
                for b in at..at + len {
                    bufs[to][b as usize] = Some(i);
                }
            }
        }
        bufs
    }

    fn disjoint_in_runs(copies: &[(usize, u64, u64)], runs: &[Vec<usize>]) -> bool {
        runs.iter().all(|run| {
            run.iter().enumerate().all(|(k, &i)| {
                run[k + 1..].iter().all(|&j| {
                    let (a, b) = (copies[i], copies[j]);
                    a.0 != b.0 || a.1 + a.2 <= b.1 || b.1 + b.2 <= a.1
                })
            })
        })
    }

    #[test]
    fn disjoint_ranges_preserve_original_order_across_buffers() {
        let batch = [(2, 8, 8), (1, 0, 8), (2, 0, 8), (1, 8, 4)];
        assert_eq!(layers(batch.len(), |i| batch[i]), Some(vec![vec![0, 1, 2, 3]]));
        assert_eq!(layers(2, |i| (1, 0, 4 + i as u64)), Some(vec![vec![1]]));
    }

    #[test]
    fn layers_give_every_byte_its_last_writer_with_disjoint_runs_and_no_more_runs_than_today() {
        let mut rng = Rng(0x9E37_79B9_7F4A_7C15);
        const SIZE: usize = 256;
        for case in 0..400 {
            let n = 1 + rng.below(if case % 4 == 0 { 120 } else { 24 }) as usize;
            let copies: Vec<(usize, u64, u64)> = (0..n)
                .map(|_| {
                    let at = rng.below(SIZE as u64 - 1);
                    let len = 1 + rng.below((SIZE as u64 - at).min(48));
                    (rng.below(3) as usize, at, len)
                })
                .collect();
            let runs = layers(n, |i| copies[i]).expect("no empty copy");
            assert_eq!(by_runs(&copies, &runs, SIZE), in_order(&copies, SIZE), "case {case}: {copies:?} -> {runs:?}");
            assert!(disjoint_in_runs(&copies, &runs), "case {case}");
            assert!(runs.iter().all(|r| !r.is_empty() && r.windows(2).all(|w| w[0] < w[1])), "case {case}");
            let today = super::super::copy_runs_core(n, |i| copies[i]);
            assert!(runs.len() <= today.len(), "case {case}: {} layers, {} runs today", runs.len(), today.len());
            // The same copies are kept as today: none added, none dropped beyond today's rule.
            let mut kept: Vec<usize> = runs.iter().flatten().copied().collect();
            let mut kept_today: Vec<usize> = today.iter().flatten().copied().collect();
            kept.sort_unstable();
            kept_today.sort_unstable();
            assert_eq!(kept, kept_today, "case {case}");
        }
    }

    /// The pattern of the fed heap: pages sent up, each written again in part a little later
    /// (page k, then part of page k - 1). Today a run ends at each part that meets the current run
    /// and takes every later copy with it (about one run per two pages); the layers need two.
    #[test]
    fn pages_written_again_later_need_two_runs_not_one_per_repeat() {
        const PAGES: u64 = 32;
        let mut copies: Vec<(usize, u64, u64)> = Vec::new();
        for p in 0..PAGES {
            copies.push((0, p * 64, 64));
            if p > 0 {
                copies.push((0, (p - 1) * 64 + 8, 32));
            }
        }
        let n = copies.len();
        let runs = layers(n, |i| copies[i]).unwrap();
        let today = super::super::copy_runs_core(n, |i| copies[i]);
        assert_eq!(runs.len(), 2, "{runs:?}");
        assert!(today.len() >= (PAGES / 2) as usize, "today {} runs", today.len());
        let size = (PAGES * 64) as usize;
        assert_eq!(by_runs(&copies, &runs, size), in_order(&copies, size));
    }

    #[test]
    fn empty_copies_are_left_to_todays_planner_and_covered_copies_are_dropped() {
        assert!(layers(2, |i| [(0, 0, 4), (0, 2, 0)][i]).is_none());
        assert_eq!(layers(0, |_| (0, 0, 1)), Some(Vec::new()));
        // The first is covered by the second: left out, as today.
        assert_eq!(layers(2, |i| [(0, 4, 4), (0, 0, 16)][i]), Some(vec![vec![1]]));
        // Partial overlap: two layers, in order.
        assert_eq!(layers(2, |i| [(0, 0, 8), (0, 4, 8)][i]), Some(vec![vec![0], vec![1]]));
        // Disjoint and touching copies share run 0.
        assert_eq!(layers(3, |i| [(0, 0, 8), (0, 8, 8), (1, 0, 8)][i]), Some(vec![vec![0, 1, 2]]));
    }

    #[test]
    fn the_switch_is_on_unless_disabled() {
        assert_eq!(parse(None), Mode::On);
        assert_eq!(parse(Some("0")), Mode::Off);
        assert_eq!(parse(Some("off")), Mode::Off);
        assert_eq!(parse(Some(" count ")), Mode::Count);
        assert_eq!(parse(Some("1")), Mode::On);
    }

    #[test]
    fn the_merge_sort_orders_by_the_old_key_and_leaves_sorted_runs_alone() {
        let keys = [(2usize, 1usize, 0u64), (1, 9, 64), (1, 3, 128), (1, 3, 0), (2, 1, 32)];
        let mut run = vec![0, 1, 2, 3, 4];
        sort_for_merge(&mut run, |i| keys[i]);
        assert_eq!(run, vec![3, 2, 1, 0, 4]);
        let mut reference: Vec<usize> = (0..5).collect();
        reference.sort_by_key(|&i| keys[i]);
        assert_eq!(run, reference);
        // Already in order (a subset, out of index order): untouched.
        let mut sorted = vec![3, 2, 1];
        sort_for_merge(&mut sorted, |i| keys[i]);
        assert_eq!(sorted, vec![3, 2, 1]);
        let mut one = vec![4];
        sort_for_merge(&mut one, |i| keys[i]);
        assert_eq!(one, vec![4]);
    }

    #[test]
    fn the_skyline_keeps_the_parts_outside_a_paint() {
        let mut s = Skyline::default();
        let mut scratch = Vec::new();
        s.paint(0, 100, 0, &mut scratch);
        s.paint(40, 60, 1, &mut scratch);
        assert_eq!(s.highest(0, 40), Some(0));
        assert_eq!(s.highest(39, 41), Some(1));
        assert_eq!(s.highest(60, 100), Some(0));
        assert_eq!(s.highest(100, 120), None);
        s.paint(50, 120, 2, &mut scratch);
        assert_eq!(s.0.iter().map(|(&a, &(b, l))| (a, b, l)).collect::<Vec<_>>(), vec![
            (0, 40, 0),
            (40, 50, 1),
            (50, 120, 2)
        ]);
    }
}
