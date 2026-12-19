//! Dead bytes in one send of the fed heap's copies (`LARP_U6_FEED_DEAD`).
//!
//! A send (`super::send`, `super::take_for_send`) is every copy queued since
//! the last one, in the order queued: announcement order, the later the
//! newer bytes. All of them land on the copy queue ahead of the submission
//! that waits for them, and the card itself never writes a copy's
//! destination (`super::cards_own`). Where two copies of one send meet in the
//! card buffer, the later one's bytes are what stays. The earlier copy's
//! bytes there are dead: nothing that waits for the send can see them.
//!
//! [`plan`] removes exactly those dead bytes and nothing else:
//! * a copy whose every byte a later copy of the send writes is left out;
//! * a copy whose head or tail a later copy writes is cut to the one run of
//!   bytes that stay (its upload offset moved along);
//! * a copy that later copies cover in its middle only stays whole, so the
//!   count never grows (it is then the one kind of copy whose order still
//!   matters, as it does today);
//! * neighbours in send order that meet in the card buffer and in the same
//!   upload buffer become one copy.
//!
//! No gap is bridged and no byte is copied that was not announced; the
//! last writer of every byte is the same copy with the same upload bytes.
//! The tests run the plan against the queue on byte models, including in
//! shuffled order where the plan says its copies are apart.
//!
//! What it is for on the copy queue: the host already leaves out a copy
//! every byte of which later copies write, and begins a new run, behind a
//! global COPY barrier, at a copy that writes a byte an earlier copy of the
//! run writes (`crate::host` `copy_runs_core`). With the plan sent, no two
//! copies of a send meet but those left whole for their middle: the host's
//! clusters, their span maps and the barriers between runs fall away, and
//! fewer bytes cross the bus. Bridging the gaps between copies is no part
//! of it: the card writes the heap's buffer beyond the frame heaps too
//! (title copies into it, unordered views), unseen here, so no byte of a
//! gap is known (R8-17e).
//!
//! `LARP_U6_FEED_DEAD`: unset, `0` or `off` as before; `count` works the
//! plan out and counts it, sends as before; `1`, `on` or `true` sends the
//! plan. INFO line every 5 s.

use std::sync::OnceLock;
use std::sync::atomic::{AtomicU64, Ordering::Relaxed};

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub(crate) enum Mode {
    Off,
    Count,
    On,
}

pub(crate) fn parse_mode(value: Option<&str>) -> Mode {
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

pub(crate) fn mode() -> Mode {
    static MODE: OnceLock<Mode> = OnceLock::new();
    *MODE.get_or_init(|| {
        let mode = parse_mode(std::env::var("LARP_U6_FEED_DEAD").ok().as_deref());
        tracing::info!(?mode, "fed graphics heap: leave out bytes a later copy of the same send writes (LARP_U6_FEED_DEAD, default on, =0 disables)");
        mode
    })
}

/// A copy of a send: `len` bytes from `offset` of upload buffer `buffer`
/// (any identity) to `at` of the card buffer.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub(crate) struct Copy {
    pub(crate) at: u64,
    pub(crate) len: u64,
    pub(crate) buffer: usize,
    pub(crate) offset: u64,
}

/// What becomes of one copy, in send order.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub(crate) enum Fate {
    /// Sent as it is.
    Whole,
    /// Sent cut to `[at, at + len)`, its upload offset moved along.
    Cut { at: u64, len: u64 },
    /// Every byte is written later in the send: left out.
    Dead,
    /// Joined to the copy sent before it (meets it in both buffers): its
    /// sent bytes `[at, at + len)` follow that copy's. (Where the copy sent
    /// before it is not found where it should be, these bytes are sent as a
    /// copy of their own: [`apply`], `super::compact`.)
    Joined { at: u64, len: u64 },
}

/// The plan for one send: a fate per copy, and the counts.
#[derive(Clone, Debug, Default, PartialEq, Eq)]
pub(crate) struct Plan {
    pub(crate) fates: Vec<Fate>,
    pub(crate) dead: u64,
    pub(crate) cut: u64,
    pub(crate) joined: u64,
    /// Bytes no longer sent (dead and cut).
    pub(crate) bytes_saved: u64,
    /// Copies left whole although later copies write part of their middle.
    pub(crate) kept_middle: u64,
}

impl Plan {
    /// Whether every copy the plan sends lies apart from the others in the
    /// card buffer (then their order does not matter).
    #[cfg_attr(not(test), allow(dead_code))]
    pub(crate) fn apart(&self) -> bool {
        self.kept_middle == 0
    }
}

/// The runs of `[a, b)` no interval of `covered` (sorted, apart) holds:
/// how many, and the first (the tests' reference).
#[cfg(test)]
fn left(covered: &[(u64, u64)], a: u64, b: u64) -> (usize, (u64, u64)) {
    let (mut runs, mut first) = (0usize, (0, 0));
    let mut at = a;
    let start = covered.partition_point(|&(_, e)| e <= a);
    for &(s, e) in &covered[start..] {
        if s >= b {
            break;
        }
        if s > at {
            if runs == 0 {
                first = (at, s);
            }
            runs += 1;
        }
        at = at.max(e);
        if at >= b {
            break;
        }
    }
    if at < b {
        if runs == 0 {
            first = (at, b);
        }
        runs += 1;
    }
    (runs, first)
}

/// The bytes of `[a, b)` no interval of `covered` holds (tests).
#[cfg(test)]
fn uncovered(covered: &[(u64, u64)], a: u64, b: u64) -> Vec<(u64, u64)> {
    let mut out = Vec::new();
    let mut at = a;
    for &(s, e) in covered {
        if e <= at || s >= b {
            continue;
        }
        if s > at {
            out.push((at, s));
        }
        at = at.max(e);
    }
    if at < b {
        out.push((at, b));
    }
    out
}

/// Adds `[a, b)` to `covered` (sorted, apart, merged where they touch;
/// the tests' reference).
#[cfg(test)]
fn cover(covered: &mut Vec<(u64, u64)>, a: u64, b: u64) {
    let lo = covered.partition_point(|&(_, e)| e < a);
    let hi = covered.partition_point(|&(s, _)| s <= b);
    if lo == hi {
        covered.insert(lo, (a, b));
        return;
    }
    let s = covered[lo].0.min(a);
    let e = covered[hi - 1].1.max(b);
    covered.splice(lo..hi, [(s, e)]);
}

/// Clusters of at most this many copies are worked out copy by copy
/// against the later copies of the cluster ([`small`]); larger ones by the
/// sweep ([`sweep`]).
const SMALL_MOST: usize = 8;

/// Works out the plan for `copies` (send order).
///
/// The copies sorted by where they lie in the card buffer fall into
/// clusters of copies that meet; a copy alone in its cluster stays whole.
/// In a cluster, a copy's bytes that stay are where no later copy of the
/// cluster writes: none (dead), one run (whole or cut), or several (left
/// whole). Small clusters, nearly all of them in a send, are worked out
/// directly; larger ones by a sweep over the cluster's ends. Scratch memory
/// is the thread's, kept from send to send; a queue already sorted by
/// where its copies lie is not sorted again.
pub(crate) fn plan(copies: &[Copy]) -> Plan {
    plan_with(copies, SMALL_MOST)
}

/// [`plan`], clusters of at most `small_most` copies worked out by
/// [`small`] (the tests force either way).
fn plan_with(copies: &[Copy], small_most: usize) -> Plan {
    let n = copies.len();
    let mut p = Plan { fates: vec![Fate::Whole; n], ..Plan::default() };
    if n < 2 {
        return p;
    }
    // Copies by where they lie, packed as `where << 24 | index`; a send past
    // those bounds is sent as it is.
    const WHERE_MOST: u64 = 1 << 40;
    if n >= 1 << 24 || copies.iter().any(|c| c.at.saturating_add(c.len) >= WHERE_MOST) {
        return p;
    }
    SCRATCH.with_borrow_mut(|s| {
        s.order.clear();
        let mut sorted = true;
        for (i, c) in copies.iter().enumerate() {
            if c.len > 0 {
                let key = c.at << 24 | i as u64;
                sorted &= s.order.last().is_none_or(|&last| last < key);
                s.order.push(key);
            }
        }
        if !sorted {
            radix_sort(&mut s.order, &mut s.other);
        }
        let index = |key: u64| (key & 0xff_ffff) as usize;
        let mut start = 0;
        while start < s.order.len() {
            let c = copies[index(s.order[start])];
            let mut reach = c.at + c.len;
            let mut end = start + 1;
            while end < s.order.len() && copies[index(s.order[end])].at < reach {
                let c = copies[index(s.order[end])];
                reach = reach.max(c.at + c.len);
                end += 1;
            }
            if end - start > 1 {
                s.members.clear();
                s.members.extend(s.order[start..end].iter().map(|&key| index(key)));
                if s.members.len() <= small_most {
                    small(copies, &s.members, &mut p);
                } else {
                    sweep(&mut s.sweep, copies, &s.members, &mut p);
                }
            }
            start = end;
        }
    });
    // Neighbours in send order (of what is sent) that meet in both buffers.
    let mut prev: Option<(usize, Copy)> = None;
    for (i, &copy) in copies.iter().enumerate() {
        let Some(c) = sent(copy, p.fates[i]).filter(|c| c.len > 0) else { continue };
        if let Some((_, q)) = prev
            && q.buffer == c.buffer
            && q.at + q.len == c.at
            && q.offset + q.len == c.offset
        {
            p.fates[i] = Fate::Joined { at: c.at, len: c.len };
            p.joined += 1;
            prev = prev.map(|(j, q)| (j, Copy { len: q.len + c.len, ..q }));
            continue;
        }
        prev = Some((i, c));
    }
    p
}

/// A thread's scratch memory for [`plan`].
#[derive(Default)]
struct Scratch {
    /// The copies by where they lie (`where << 24 | index`), and the radix
    /// sort's other half.
    order: Vec<u64>,
    other: Vec<u64>,
    /// The indices of one cluster's copies, by where they lie.
    members: Vec<usize>,
    sweep: Sweep,
}

thread_local! {
    static SCRATCH: std::cell::RefCell<Scratch> = std::cell::RefCell::new(Scratch::default());
}

/// Copy `i`'s fate from the runs of its bytes that stay: how many, and the
/// first.
fn settle(p: &mut Plan, i: usize, c: Copy, runs: u32, first: (u64, u64)) {
    match (runs, first) {
        (0, _) => {
            p.fates[i] = Fate::Dead;
            p.dead += 1;
            p.bytes_saved += c.len;
        }
        (1, (a, b)) if (a, b) != (c.at, c.at + c.len) => {
            p.fates[i] = Fate::Cut { at: a, len: b - a };
            p.cut += 1;
            p.bytes_saved += c.len - (b - a);
        }
        (1, _) => {}
        _ => p.kept_middle += 1,
    }
}

/// The runs of `[a, b)` that none of `intervals` (sorted by their start,
/// any of them meeting) holds: how many, and the first.
fn runs_left(intervals: impl Iterator<Item = (u64, u64)>, a: u64, b: u64) -> (u32, (u64, u64)) {
    let (mut runs, mut first) = (0u32, (0, 0));
    let mut at = a;
    for (s, e) in intervals {
        if s >= b {
            break;
        }
        if s > at {
            if runs == 0 {
                first = (at, s);
            }
            runs += 1;
        }
        at = at.max(e);
        if at >= b {
            break;
        }
    }
    if at < b {
        if runs == 0 {
            first = (at, b);
        }
        runs += 1;
    }
    (runs, first)
}

/// A small cluster (`members`, by where they lie): each copy against the
/// cluster's copies queued after it. At most `members.len()` squared steps,
/// no memory of its own.
fn small(copies: &[Copy], members: &[usize], p: &mut Plan) {
    for &i in members {
        let c = copies[i];
        let later = members.iter().filter(|&&j| j > i).map(|&j| (copies[j].at, copies[j].at + copies[j].len));
        let (runs, first) = runs_left(later, c.at, c.at + c.len);
        settle(p, i, c, runs, first);
    }
}

/// The sweep's memory, kept from cluster to cluster; indexed by a copy's
/// place in its cluster.
#[derive(Default)]
struct Sweep {
    ends: Vec<(u64, bool, u32)>,
    /// The copies over the bytes being swept: `index << 32 | place`, the
    /// one queued last on top.
    live: std::collections::BinaryHeap<u64>,
    gone: Vec<bool>,
    last_end: Vec<u64>,
    runs: Vec<u32>,
    first: Vec<(u64, u64)>,
}

/// A larger cluster (`members`, by where they lie): over the cluster's ends
/// sorted by where they lie, between two neighbouring ends the bytes' last
/// writer is the copy queued last among those over them. O(k log k).
fn sweep(s: &mut Sweep, copies: &[Copy], members: &[usize], p: &mut Plan) {
    let k = members.len();
    s.ends.clear();
    for (place, &i) in members.iter().enumerate() {
        let c = copies[i];
        s.ends.push((c.at, true, place as u32));
        s.ends.push((c.at + c.len, false, place as u32));
    }
    // At one place ends go before starts.
    s.ends.sort_unstable_by_key(|&(at, starts, _)| (at, starts));
    s.live.clear();
    s.gone.clear();
    s.gone.resize(k, false);
    s.last_end.clear();
    s.last_end.resize(k, u64::MAX);
    s.runs.clear();
    s.runs.resize(k, 0);
    s.first.clear();
    s.first.resize(k, (0, 0));
    let mut e = 0;
    while e < s.ends.len() {
        let at = s.ends[e].0;
        while e < s.ends.len() && s.ends[e].0 == at {
            let (_, starts, place) = s.ends[e];
            if starts {
                s.live.push((members[place as usize] as u64) << 32 | u64::from(place));
            } else {
                s.gone[place as usize] = true;
            }
            e += 1;
        }
        while s.live.peek().is_some_and(|&top| s.gone[(top & 0xffff_ffff) as usize]) {
            s.live.pop();
        }
        let (Some(&top), Some(&(next, _, _))) = (s.live.peek(), s.ends.get(e)) else { continue };
        let t = (top & 0xffff_ffff) as usize;
        if s.last_end[t] == at {
            if s.runs[t] == 1 {
                s.first[t].1 = next;
            }
        } else {
            s.runs[t] += 1;
            if s.runs[t] == 1 {
                s.first[t] = (at, next);
            }
        }
        s.last_end[t] = next;
    }
    for (place, &i) in members.iter().enumerate() {
        settle(p, i, copies[i], s.runs[place], s.first[place]);
    }
}

/// Sorts `keys` (LSD radix, 8 bits a pass; passes whose byte is the same in
/// every key are skipped), `other` the second half.
fn radix_sort(keys: &mut Vec<u64>, other: &mut Vec<u64>) {
    if keys.len() < 64 {
        keys.sort_unstable();
        return;
    }
    let (mut or, mut and) = (0u64, u64::MAX);
    for &k in keys.iter() {
        or |= k;
        and &= k;
    }
    other.clear();
    other.resize(keys.len(), 0);
    for pass in 0..8 {
        let shift = pass * 8;
        if (or ^ and) >> shift & 0xff == 0 {
            continue;
        }
        let mut count = [0usize; 257];
        for &k in keys.iter() {
            count[(k >> shift & 0xff) as usize + 1] += 1;
        }
        for i in 1..257 {
            count[i] += count[i - 1];
        }
        for &k in keys.iter() {
            let d = (k >> shift & 0xff) as usize;
            other[count[d]] = k;
            count[d] += 1;
        }
        std::mem::swap(keys, other);
    }
}

/// What a copy sends under `fate` (none: left out or joined).
pub(crate) fn sent(c: Copy, fate: Fate) -> Option<Copy> {
    match fate {
        Fate::Whole => Some(c),
        Fate::Cut { at, len } => Some(Copy { at, len, offset: c.offset + (at - c.at), ..c }),
        Fate::Dead | Fate::Joined { .. } => None,
    }
}

/// The copies the plan sends, in send order (joins applied): what
/// `super::compact` does to the queue, on plain copies (the tests' model,
/// and [`verify`]'s count).
pub(crate) fn apply(copies: &[Copy], plan: &Plan) -> Vec<(usize, Copy)> {
    let mut out: Vec<(usize, Copy)> = Vec::with_capacity(copies.len());
    for (i, (&c, &f)) in copies.iter().zip(&plan.fates).enumerate() {
        match f {
            Fate::Joined { at, len } => match out.last_mut() {
                Some(last) if last.1.at + last.1.len == at && last.1.buffer == c.buffer && last.1.offset + last.1.len == c.offset + (at - c.at) => {
                    last.1.len += len;
                }
                _ => out.push((i, Copy { at, len, offset: c.offset + (at - c.at), ..c })),
            },
            f => {
                // (A copy of no bytes is a no-op: not sent.)
                if let Some(s) = sent(c, f).filter(|s| s.len > 0) {
                    out.push((i, s));
                }
            }
        }
    }
    out
}

/// Whether `plan` is one of `copies`: a fate for each, cuts inside their
/// copies, joins of bytes inside their copies that follow the copy sent
/// before them in both buffers, and the bytes sent plus those saved the
/// bytes queued. `super::compact` sends the queue as it is otherwise.
pub(crate) fn verify(copies: &[Copy], plan: &Plan) -> bool {
    if plan.fates.len() != copies.len() {
        return false;
    }
    let inside = |c: &Copy, at: u64, len: u64| len > 0 && at >= c.at && at + len <= c.at + c.len;
    let mut last: Option<Copy> = None;
    for (c, &f) in copies.iter().zip(&plan.fates) {
        match f {
            Fate::Whole if c.len == 0 => {}
            Fate::Whole => last = Some(*c),
            Fate::Cut { at, len } => {
                if !inside(c, at, len) {
                    return false;
                }
                last = sent(*c, f);
            }
            Fate::Joined { at, len } => {
                let Some(l) = last.as_mut() else { return false };
                if !inside(c, at, len)
                    || l.buffer != c.buffer
                    || l.at + l.len != at
                    || l.offset + l.len != c.offset + (at - c.at)
                {
                    return false;
                }
                l.len += len;
            }
            Fate::Dead => {}
        }
    }
    let queued: u64 = copies.iter().map(|c| c.len).sum();
    let sent: u64 = apply(copies, plan).iter().map(|(_, c)| c.len).sum();
    sent + plan.bytes_saved == queued
}

static REFUSED_PLANS: AtomicU64 = AtomicU64::new(0);

/// A plan [`verify`] refused (never expected): counted, said once.
pub(crate) fn refused() {
    if REFUSED_PLANS.fetch_add(1, Relaxed) == 0 {
        tracing::warn!("fed graphics heap: a send's plan did not check out; that send went as queued (said once)");
    }
}

static SENDS: AtomicU64 = AtomicU64::new(0);
static COPIES: AtomicU64 = AtomicU64::new(0);
static BYTES: AtomicU64 = AtomicU64::new(0);
static DEAD: AtomicU64 = AtomicU64::new(0);
static CUT: AtomicU64 = AtomicU64::new(0);
static JOINED: AtomicU64 = AtomicU64::new(0);
static SAVED: AtomicU64 = AtomicU64::new(0);
static MIDDLE: AtomicU64 = AtomicU64::new(0);
static MICROS: AtomicU64 = AtomicU64::new(0);
static LAST_LINE_MS: AtomicU64 = AtomicU64::new(0);

/// Counts one send's plan (`micros`: the time it took to work out).
pub(crate) fn counted(copies: &[Copy], plan: &Plan, micros: u64) {
    SENDS.fetch_add(1, Relaxed);
    COPIES.fetch_add(copies.len() as u64, Relaxed);
    BYTES.fetch_add(copies.iter().map(|c| c.len).sum(), Relaxed);
    DEAD.fetch_add(plan.dead, Relaxed);
    CUT.fetch_add(plan.cut, Relaxed);
    JOINED.fetch_add(plan.joined, Relaxed);
    SAVED.fetch_add(plan.bytes_saved, Relaxed);
    MIDDLE.fetch_add(plan.kept_middle, Relaxed);
    MICROS.fetch_add(micros, Relaxed);
    static START: OnceLock<std::time::Instant> = OnceLock::new();
    let now = START.get_or_init(std::time::Instant::now).elapsed().as_millis() as u64;
    let last = LAST_LINE_MS.load(Relaxed);
    if now < last + 5000 || LAST_LINE_MS.compare_exchange(last, now, Relaxed, Relaxed).is_err() {
        return;
    }
    tracing::info!(
        mode = ?mode(),
        sends = SENDS.swap(0, Relaxed),
        copies = COPIES.swap(0, Relaxed),
        bytes = BYTES.swap(0, Relaxed),
        dead_copies = DEAD.swap(0, Relaxed),
        cut_copies = CUT.swap(0, Relaxed),
        joined_copies = JOINED.swap(0, Relaxed),
        bytes_saved = SAVED.swap(0, Relaxed),
        kept_whole_middle = MIDDLE.swap(0, Relaxed),
        plan_micros = MICROS.swap(0, Relaxed),
        "fed graphics heap: copies of the sends in the last 5 s and what a later copy of the same send writes \
         (left out with LARP_U6_FEED_DEAD=1)"
    );
}

#[cfg(test)]
mod tests {
    use super::*;

    fn c(at: u64, len: u64, buffer: usize, offset: u64) -> Copy {
        Copy { at, len, buffer, offset }
    }

    /// The card buffer after the copies in the order given; upload byte at
    /// (buffer, offset) is a value no other upload byte has.
    fn run(copies: impl IntoIterator<Item = Copy>, size: usize) -> Vec<u32> {
        let mut card = vec![u32::MAX; size];
        for c in copies {
            for k in 0..c.len {
                card[(c.at + k) as usize] = (c.buffer as u32) << 20 | (c.offset + k) as u32;
            }
        }
        card
    }

    #[test]
    fn mode_is_on_unless_disabled() {
        assert_eq!(parse_mode(None), Mode::On);
        assert_eq!(parse_mode(Some("0")), Mode::Off);
        assert_eq!(parse_mode(Some("off")), Mode::Off);
        assert_eq!(parse_mode(Some("1")), Mode::On);
        assert_eq!(parse_mode(Some(" count ")), Mode::Count);
    }

    #[test]
    fn a_page_sent_whole_then_again_leaves_only_the_last() {
        // The retired transient page sent whole at an enqueue, sent again by
        // its release; kicks that grow a prefix.
        let q = [c(0x1000, 0x1000, 1, 0), c(0x1000, 0x400, 1, 0x1000), c(0x1000, 0x800, 2, 0), c(0x1000, 0x1000, 3, 0)];
        let p = plan(&q);
        assert_eq!(p.fates, vec![Fate::Dead, Fate::Dead, Fate::Dead, Fate::Whole]);
        assert_eq!((p.dead, p.bytes_saved), (3, 0x1000 + 0x400 + 0x800));
        assert_eq!(apply(&q, &p), vec![(3, q[3])]);
    }

    #[test]
    fn heads_and_tails_are_cut_middles_stay_whole() {
        let q = [c(100, 100, 1, 0), c(150, 100, 2, 0), c(400, 100, 3, 0), c(420, 10, 4, 0), c(0, 50, 5, 0), c(40, 20, 6, 0)];
        let p = plan(&q);
        assert_eq!(p.fates[0], Fate::Cut { at: 100, len: 50 }, "tail written by copy 1");
        assert_eq!(p.fates[1], Fate::Whole);
        assert_eq!(p.fates[2], Fate::Whole, "a middle written later: stays whole");
        assert_eq!(p.kept_middle, 1);
        assert!(!p.apart());
        assert_eq!(p.fates[4], Fate::Cut { at: 0, len: 40 });
        assert_eq!(sent(q[0], p.fates[0]), Some(c(100, 50, 1, 0)));
        assert_eq!(sent(q[4], p.fates[4]), Some(c(0, 40, 5, 0)));
        // A head cut moves the upload offset along.
        let q = [c(10, 20, 7, 100), c(0, 15, 8, 0)];
        assert_eq!(sent(q[0], plan(&q).fates[0]), Some(c(15, 15, 7, 105)));
    }

    #[test]
    fn neighbours_join_only_when_both_buffers_meet() {
        let q = [c(0, 16, 1, 0), c(16, 16, 1, 16), c(32, 16, 1, 40), c(48, 16, 2, 56), c(100, 4, 1, 64), c(104, 4, 1, 68)];
        let p = plan(&q);
        assert_eq!(
            p.fates,
            vec![
                Fate::Whole,
                Fate::Joined { at: 16, len: 16 },
                Fate::Whole,
                Fate::Whole,
                Fate::Whole,
                Fate::Joined { at: 104, len: 4 }
            ]
        );
        assert_eq!(apply(&q, &p), vec![(0, c(0, 32, 1, 0)), (2, q[2]), (3, q[3]), (4, c(100, 8, 1, 64))]);
        // Gaps are never bridged.
        let q = [c(0, 16, 1, 0), c(17, 16, 1, 17)];
        assert_eq!(plan(&q).fates, vec![Fate::Whole, Fate::Whole]);
    }

    #[test]
    fn a_cut_copy_can_join_and_nothing_meets_nothing() {
        // Copy 0 cut to [0, 8) then copy 1 [8, 16) at the next upload bytes joins it.
        // A cut copy joins too: copy 1 cut to [8, 12) by copy 2 follows copy 0.
        let r = [c(0, 8, 1, 0), c(8, 8, 1, 8), c(12, 8, 2, 0)];
        let pr = plan(&r);
        assert_eq!(pr.fates, vec![Fate::Whole, Fate::Joined { at: 8, len: 4 }, Fate::Whole]);
        assert_eq!(apply(&r, &pr), vec![(0, c(0, 12, 1, 0)), (2, r[2])]);
        let q = [c(0, 12, 1, 0), c(8, 8, 1, 8)];
        let p = plan(&q);
        assert_eq!(p.fates, vec![Fate::Cut { at: 0, len: 8 }, Fate::Joined { at: 8, len: 8 }]);
        assert_eq!(apply(&q, &p), vec![(0, c(0, 16, 1, 0))]);
        assert_eq!(plan(&[]).fates, vec![]);
        assert_eq!(plan(&[c(5, 0, 1, 0), c(5, 0, 1, 0)]).fates, vec![Fate::Whole, Fate::Whole]);
        // A copy of no bytes between two that meet: not sent, the join still right.
        let z = [c(0, 8, 1, 0), c(3, 0, 9, 0), c(8, 8, 1, 8)];
        assert_eq!(apply(&z, &plan(&z)), vec![(0, c(0, 16, 1, 0))]);
    }

    /// Random sends shaped like the log's: mostly small copies with small
    /// gaps, overlaps, repeats, prefixes, contiguous upload pieces. The plan
    /// sent in order gives the card buffer of the queue; sent in any order
    /// where it says apart, too; never more copies or bytes.
    #[test]
    fn the_plan_gives_the_same_card_buffer_as_the_queue() {
        let mut x = 0x2545_f491_4f6c_dd1du64;
        let mut next = move |n: u64| {
            x ^= x << 13;
            x ^= x >> 7;
            x ^= x << 17;
            x % n
        };
        let (mut dead, mut cut, mut joined, mut apart, mut shuffled) = (0, 0, 0, 0, 0);
        for _ in 0..20_000 {
            let n = 1 + next(40) as usize;
            let size = 4096u64;
            let mut q = Vec::with_capacity(n);
            let mut cursor = (0usize, 0u64);
            for _ in 0..n {
                let most = if next(8) == 0 { 600 } else { 64 };
                let len = 1 + next(most);
                let at = match next(5) {
                    0 if !q.is_empty() => {
                        let p: Copy = q[next(q.len() as u64) as usize];
                        p.at + next(p.len)
                    }
                    1 if !q.is_empty() => {
                        let p: Copy = q[q.len() - 1];
                        p.at + p.len + next(3)
                    }
                    _ => next(size - 600),
                }
                .min(size - len);
                // Upload pieces: often the next bytes of the same buffer.
                if next(3) == 0 {
                    cursor = (cursor.0 + 1, 0);
                }
                q.push(c(at, len, cursor.0, cursor.1));
                cursor.1 += len + if next(4) == 0 { 16 } else { 0 };
            }
            let want = run(q.iter().copied(), size as usize);
            let p = plan(&q);
            assert!(verify(&q, &p), "{q:?}");
            let sent: Vec<Copy> = apply(&q, &p).into_iter().map(|(_, c)| c).collect();
            assert_eq!(run(sent.iter().copied(), size as usize), want);
            assert!(sent.len() <= q.len());
            assert!(sent.iter().map(|c| c.len).sum::<u64>() + p.bytes_saved == q.iter().map(|c| c.len).sum::<u64>());
            if p.apart() {
                apart += 1;
                let mut s = sent.clone();
                for i in (1..s.len()).rev() {
                    s.swap(i, next(i as u64 + 1) as usize);
                }
                assert_eq!(run(s.iter().copied(), size as usize), want, "apart copies in any order");
                shuffled += 1;
            }
            dead += p.dead;
            cut += p.cut;
            joined += p.joined;
        }
        assert!(dead > 1000 && cut > 1000 && joined > 100, "{dead} {cut} {joined}");
        assert!(apart > 1000 && shuffled == apart);
    }

    /// The fates by the plain rule, copy by copy from the last back, against
    /// the union of what later copies write (the reference for the sweep).
    fn reference(copies: &[Copy]) -> Vec<Fate> {
        let mut fates = vec![Fate::Whole; copies.len()];
        let mut covered = Vec::new();
        for i in (0..copies.len()).rev() {
            let c = copies[i];
            if c.len == 0 {
                continue;
            }
            fates[i] = match left(&covered, c.at, c.at + c.len) {
                (0, _) => Fate::Dead,
                (1, (a, b)) if (a, b) != (c.at, c.at + c.len) => Fate::Cut { at: a, len: b - a },
                _ => Fate::Whole,
            };
            cover(&mut covered, c.at, c.at + c.len);
        }
        fates
    }

    #[test]
    fn the_sweep_matches_the_reference() {
        let mut x = 0x1234_5678_9abc_def1u64;
        let mut next = move |n: u64| {
            x ^= x << 13;
            x ^= x >> 7;
            x ^= x << 17;
            x % n
        };
        for _ in 0..20_000 {
            let n = next(30) as usize;
            let q: Vec<Copy> = (0..n).map(|i| c(next(300), next(80), i, 0)).collect();
            // Distinct buffers: no joins, the fates are the sweep's alone.
            assert_eq!(plan(&q).fates, reference(&q), "{q:?}");
        }
    }

    /// Small clusters worked out directly and by the sweep give the same
    /// fates as the reference, with clusters of every size; and a plan
    /// after a larger one on the same thread (scratch kept) is the same as
    /// a plan on its own.
    #[test]
    fn both_ways_match_the_reference() {
        let mut x = 0x0bad_5eed_1234_5678u64;
        let mut next = move |n: u64| {
            x ^= x << 13;
            x ^= x >> 7;
            x ^= x << 17;
            x % n
        };
        let (mut small_clusters, mut large_clusters) = (0, 0);
        for round in 0..20_000 {
            let n = next(40) as usize;
            let width = 40 + next(600);
            let q: Vec<Copy> = (0..n).map(|i| c(next(width), next(60), i, 0)).collect();
            let want = reference(&q);
            assert_eq!(plan_with(&q, usize::MAX).fates, want, "all small: {q:?}");
            assert_eq!(plan_with(&q, 0).fates, want, "all swept: {q:?}");
            assert_eq!(plan(&q).fates, want, "mixed: {q:?}");
            if round % 7 == 0 {
                let big: Vec<Copy> = (0..500).map(|i| c(next(4000), next(200), i, 0)).collect();
                assert_eq!(plan(&big).fates, reference(&big), "a larger, unsorted plan (radix sort)");
                assert_eq!(plan(&q).fates, want, "after a larger plan: {q:?}");
            }
            // The cluster sizes this round saw.
            let mut sorted: Vec<Copy> = q.iter().copied().filter(|c| c.len > 0).collect();
            sorted.sort_by_key(|c| c.at);
            let (mut size, mut reach) = (0usize, 0u64);
            for c in &sorted {
                if size > 0 && c.at < reach {
                    size += 1;
                } else {
                    small_clusters += usize::from((2..=SMALL_MOST).contains(&size));
                    large_clusters += usize::from(size > SMALL_MOST);
                    size = 1;
                    reach = 0;
                }
                reach = reach.max(c.at + c.len);
            }
            small_clusters += usize::from((2..=SMALL_MOST).contains(&size));
            large_clusters += usize::from(size > SMALL_MOST);
        }
        assert!(small_clusters > 2_000 && large_clusters > 500, "{small_clusters} {large_clusters}");
    }

    /// A queue already in order of where its copies lie (no sort) and the
    /// same copies queued in another order agree with the reference, ties
    /// at one place included.
    #[test]
    fn sorted_queues_need_no_sort() {
        let q = [c(0, 8, 1, 0), c(0, 4, 2, 0), c(4, 8, 3, 0), c(20, 4, 4, 0), c(20, 4, 5, 0), c(30, 2, 6, 0)];
        assert_eq!(plan(&q).fates, reference(&q));
        let (w, d) = (Fate::Whole, Fate::Dead);
        assert_eq!(plan(&q).fates, vec![d, w, w, d, w, w]);
        let mut r = q;
        r.reverse();
        assert_eq!(plan(&r).fates, reference(&r));
    }

    /// R8-17k: a join never reaches across a copy sent between (that copy
    /// becomes the one before); dead copies between do not stop it, and the
    /// card buffer is the queue's.
    #[test]
    fn joins_reach_only_the_copy_sent_just_before() {
        // A [0,8) buf1; M [20,24) buf2 sent between; C [8,16) buf1 next to A in both buffers.
        let q = [c(0, 8, 1, 0), c(20, 4, 2, 0), c(8, 8, 1, 8)];
        let p = plan(&q);
        assert_eq!(p.fates, vec![Fate::Whole, Fate::Whole, Fate::Whole], "M stands between");
        // D [8,16) buf2 dead under C: C joins A, D goes.
        let q = [c(0, 8, 1, 0), c(8, 8, 2, 0), c(8, 8, 1, 8)];
        let p = plan(&q);
        assert_eq!(p.fates, vec![Fate::Whole, Fate::Dead, Fate::Joined { at: 8, len: 8 }]);
        assert!(verify(&q, &p));
        assert_eq!(run(apply(&q, &p).into_iter().map(|(_, c)| c), 32), run(q.iter().copied(), 32));
    }

    /// R8-17k: a plan that does not belong to its copies is refused by
    /// [`verify`] (compact then sends the queue as it is), and a join whose
    /// copy before is missing is sent as a copy of its own, not lost.
    #[test]
    fn a_wrong_plan_is_refused_and_a_lone_join_is_not_lost() {
        let q = [c(0, 8, 1, 0), c(8, 8, 1, 8)];
        let good = plan(&q);
        assert!(verify(&q, &good));
        let mut short = good.clone();
        short.fates.pop();
        assert!(!verify(&q, &short), "a fate per copy");
        let mut lone = good.clone();
        lone.fates[0] = Fate::Dead;
        lone.bytes_saved += 8;
        assert!(!verify(&q, &lone), "a join with nothing sent before it");
        let sent: Vec<Copy> = apply(&q, &lone).into_iter().map(|(_, c)| c).collect();
        assert_eq!(sent, vec![c(8, 8, 1, 8)], "the join's bytes still go");
        let mut far = good.clone();
        far.fates[1] = Fate::Joined { at: 9, len: 7 };
        assert!(!verify(&q, &far), "a join that does not follow");
        let mut outside = good.clone();
        outside.fates[0] = Fate::Cut { at: 4, len: 8 };
        assert!(!verify(&q, &outside), "a cut outside its copy");
        let mut count = good;
        count.bytes_saved += 1;
        assert!(!verify(&q, &count), "bytes sent and saved are the bytes queued");
    }

    #[test]
    fn radix_sort_sorts() {
        let mut x = 7u64;
        for len in [0usize, 1, 63, 64, 65, 1000, 5000] {
            let mut v: Vec<u64> = (0..len)
                .map(|_| {
                    x ^= x << 13;
                    x ^= x >> 7;
                    x ^= x << 17;
                    x >> (x % 40)
                })
                .collect();
            let mut want = v.clone();
            want.sort_unstable();
            let mut other = Vec::new();
            radix_sort(&mut v, &mut other);
            assert_eq!(v, want);
        }
    }

    #[test]
    fn interval_helpers() {
        let mut v = Vec::new();
        cover(&mut v, 10, 20);
        cover(&mut v, 30, 40);
        cover(&mut v, 20, 30);
        assert_eq!(v, vec![(10, 40)]);
        cover(&mut v, 50, 60);
        cover(&mut v, 0, 5);
        assert_eq!(v, vec![(0, 5), (10, 40), (50, 60)]);
        assert_eq!(uncovered(&v, 0, 70), vec![(5, 10), (40, 50), (60, 70)]);
        assert_eq!(uncovered(&v, 12, 38), vec![]);
        assert_eq!(uncovered(&v, 38, 52), vec![(40, 50)]);
        assert_eq!(left(&v, 0, 70), (3, (5, 10)));
        assert_eq!(left(&v, 12, 38).0, 0);
        assert_eq!(left(&v, 38, 52), (1, (40, 50)));
        assert_eq!(left(&[], 3, 9), (1, (3, 9)));
    }
}
