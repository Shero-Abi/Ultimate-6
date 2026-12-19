//! Buffer objects written in place: a buffer object's copy in card memory
//! the CPU maps (`GPU_UPLOAD`, `Shadow::uploaded_copy`), and the object's
//! written bytes copied there in place at a write lock's close, where that is
//! as safe as the queued copy-queue upload it replaces. Ported from Fidelity
//! v1.2.0 / DropItLikeItsHot (`LARP_OBJECT_DIRECT`, Nipeno, PR #289), default
//! ON wherever the host has GPU upload heaps (`Host::upload_heaps`), with
//! opt-out via `LARP_OBJECT_DIRECT=0` / `off`.
//!
//! Each copy tracks two submission-number marks:
//! - `marks[0]` (`copy`): the newest submission whose `owned_sends` take took
//!   a queued upload of this copy, or [`PENDING`] while one waits in
//!   `OWNED_SENDS`. Until `copy <= finished`, a write in place could be
//!   overwritten by that older copy, so closes stay queued.
//! - `marks[1]` (`direct`): the first submission that can see the copy's newest
//!   write in place (`cut + 1` at the moment the write was decided). While
//!   `direct > finished && direct <= cut`, a submission in flight may read the
//!   copy, so closes stay queued instead.
//!
//! The decision is made under `OWNED_SENDS` (in order with queued uploads
//! around it); the bytes are written under the copy's own lock with
//! `OWNED_SENDS` let go, inside the close's call, before any title submission
//! that comes after the close. Without GPU upload heaps (e.g. non-ReBAR GPUs)
//! or when `LARP_OBJECT_DIRECT=0`, no copy has a [`Direct`] and nothing here
//! runs beyond one atomic `fetch_max` per submission cut.

use std::sync::atomic::{AtomicBool, AtomicU64, Ordering::{Acquire, Relaxed, Release}};
use std::sync::{Arc, Mutex};

use super::{OWNED_SENDS, Shadow};

/// A copy's mark while an upload of it waits for a take.
const PENDING: u64 = u64::MAX;

/// The newest host submission past its take of queued buffer-object uploads
/// (`owned_sends`): a write in place decided from here on is first seen by
/// the next submission.
static CUT: AtomicU64 = AtomicU64::new(0);

/// Called in `Host::submit` (under the submission lock) right after
/// `send_submission_buffers` has taken `shadow::owned_sends(number)`.
pub(super) fn cut(number: u64) {
    CUT.fetch_max(number, Release);
}

/// The newest host submission past its cut ([`cut`]).
pub(super) fn cut_now() -> u64 {
    CUT.load(Acquire)
}

/// Whether a write in place is safe for a copy whose marks are `copy` and
/// `direct`, with submissions up to `cut` cut and up to `finished` done.
pub(super) fn may_write(copy: u64, direct: u64, finished: u64, cut: u64) -> bool {
    let copy_landed = copy <= finished;
    let seen_in_flight = direct > finished && direct <= cut;
    copy_landed && !seen_in_flight
}

/// What a buffer object's copy in card memory the CPU maps has.
pub(super) struct Direct {
    /// Where the CPU maps the copy's buffer (`len` bytes at least).
    map: usize,
    /// The newest submission whose take took an upload of the copy
    /// ([`PENDING`] while one waits), and the first one that can see its
    /// newest write in place.
    marks: [AtomicU64; 2],
    /// Held while bytes are written in place (and by the diagnostics check),
    /// so two closes write in turn. Taken with `OWNED_SENDS` held, in that
    /// order only.
    lock: Mutex<()>,
}

/// Whether any copy was made in card memory the CPU maps (for the frame line).
static MADE: AtomicBool = AtomicBool::new(false);

impl Direct {
    pub(super) fn new(map: *mut u8) -> Direct {
        MADE.store(true, Relaxed);
        Direct {
            map: map as usize,
            marks: [AtomicU64::new(0), AtomicU64::new(0)],
            lock: Mutex::new(()),
        }
    }

    /// An upload of the copy was queued: pending until a take.
    fn queued(&self) {
        self.marks[0].store(PENDING, Relaxed);
    }

    /// Submission `number` took the queued uploads, the copy's among them.
    fn taken(&self, number: u64) {
        self.marks[0].store(number, Relaxed);
    }

    /// With submissions up to `finished` done and up to `cut` cut: whether a
    /// close may write the copy in place now; if so, the write is marked as
    /// first seen by the submission after `cut`. Under `OWNED_SENDS`.
    fn decide(&self, finished: u64, cut: u64) -> bool {
        if !may_write(self.marks[0].load(Relaxed), self.marks[1].load(Relaxed), finished, cut) {
            return false;
        }
        self.marks[1].fetch_max(cut + 1, Relaxed);
        true
    }
}

/// Since the last line: closes written in place (count, bytes), and queued
/// instead because the marks did not allow it (count, bytes).
static COUNTS: [AtomicU64; 4] = [const { AtomicU64::new(0) }; 4];

/// An upload of `shadow` was queued (under `OWNED_SENDS`): pending until a
/// take.
pub(super) fn queued(shadow: &Shadow) {
    if let Some(d) = &shadow.object_direct {
        d.queued();
    }
}

/// Submission `number` took the queued uploads, `shadow`'s among them
/// (under `OWNED_SENDS`; a take empties the list).
pub(super) fn taken(shadow: &Shadow, number: u64) {
    if let Some(d) = &shadow.object_direct {
        d.taken(number);
    }
}

/// The close of a write lock on the buffer object whose copy `shadow` is in
/// card memory the CPU maps. If no queued upload of the copy is still to run
/// and no submission in flight is the first to see its newest write in place
/// ([`Direct::decide`]), the write's mark is set under `OWNED_SENDS`, the
/// copy's own lock taken, `OWNED_SENDS` let go and title memory's bytes
/// written into the copy: true. False (nothing done): the caller queues the
/// upload as before.
pub(super) fn written(shadow: &Arc<Shadow>) -> bool {
    let (Some(d), Some(object)) = (&shadow.object_direct, &shadow.uploaded) else {
        return false;
    };
    let len = shadow.len as usize;
    let sends = OWNED_SENDS.lock().unwrap_or_else(|e| e.into_inner());
    if !d.decide(crate::host::finished(), cut_now()) {
        drop(sends);
        COUNTS[2].fetch_add(1, Relaxed);
        COUNTS[3].fetch_add(len as u64, Relaxed);
        return false;
    }
    #[cfg(feature = "diagnostics")]
    check::written(shadow);
    let writing = d.lock.lock().unwrap_or_else(|e| e.into_inner());
    drop(sends);
    // SAFETY: the copy is mapped whole at `map`, `len` bytes at least;
    // written only under `lock`.
    let into = unsafe { std::slice::from_raw_parts_mut(d.map as *mut u8, len) };
    // Diagnostics builds' check hashes what goes up: read beside, not from
    // the copy (write-combined).
    #[cfg(feature = "diagnostics")]
    {
        let mut beside = vec![0u8; len];
        if !crate::host::read_title(shadow.start as *const u8, &mut beside) {
            beside.fill(0);
        }
        into.copy_from_slice(&beside);
        crate::bufobj::sent(object, crate::bufobj::Sent::Close, &beside);
    }
    #[cfg(not(feature = "diagnostics"))]
    {
        if !crate::host::read_title(shadow.start as *const u8, into) {
            into.fill(0);
        }
        crate::bufobj::sent(object, crate::bufobj::Sent::Close, into);
    }
    // (Drains the write-combining buffers before the lock goes.)
    std::sync::atomic::fence(std::sync::atomic::Ordering::SeqCst);
    drop(writing);
    COUNTS[0].fetch_add(1, Relaxed);
    COUNTS[1].fetch_add(len as u64, Relaxed);
    true
}

/// Partial dirty-4k-span variant of [`written`] for `LARP_BUFOBJ_DIRTY_UPLOAD`:
/// writes only the modified byte spans `spans` (`(offset, end)` relative to
/// `shadow.start`) directly into the mapped `GPU_UPLOAD` copy when the marks
/// allow it, avoiding both staging buffers and redundant copies of clean pages.
#[cfg(not(feature = "diagnostics"))]
pub(super) fn written_spans(shadow: &Arc<Shadow>, spans: &[(usize, usize)], total_len: u64) -> bool {
    let (Some(d), Some(object)) = (&shadow.object_direct, &shadow.uploaded) else {
        return false;
    };
    let len = shadow.len as usize;
    if spans.iter().any(|&(a, b)| a > b || b > len) || (total_len as usize) > len {
        return false;
    }
    let sends = OWNED_SENDS.lock().unwrap_or_else(|e| e.into_inner());
    if !d.decide(crate::host::finished(), cut_now()) {
        drop(sends);
        COUNTS[2].fetch_add(1, Relaxed);
        COUNTS[3].fetch_add(total_len, Relaxed);
        return false;
    }
    let writing = d.lock.lock().unwrap_or_else(|e| e.into_inner());
    drop(sends);
    // SAFETY: the copy is mapped whole at `map`, `len` bytes at least;
    // every span was bounds-checked against `len` above and written only under `lock`.
    let into = unsafe { std::slice::from_raw_parts_mut(d.map as *mut u8, len) };
    copy_spans_in_place(shadow.start as usize, into, spans, crate::host::read_title);
    // In non-diagnostics builds `bufobj::sent` counts `bytes.len()` without reading `bytes`.
    crate::bufobj::sent(object, crate::bufobj::Sent::Close, &into[..total_len as usize]);
    // (Drains the write-combining buffers before the lock goes.)
    std::sync::atomic::fence(std::sync::atomic::Ordering::SeqCst);
    drop(writing);
    COUNTS[0].fetch_add(1, Relaxed);
    COUNTS[1].fetch_add(total_len, Relaxed);
    true
}

#[cfg(any(not(feature = "diagnostics"), test))]
fn copy_spans_in_place(
    start: usize,
    into: &mut [u8],
    spans: &[(usize, usize)],
    mut read_title: impl FnMut(*const u8, &mut [u8]) -> bool,
) {
    for &(a, b) in spans {
        let dst = &mut into[a..b];
        if !read_title((start + a) as *const u8, dst) {
            dst.fill(0);
        }
    }
}

/// Diagnostics: buffer objects' copies written in place against title
/// memory. An object with no write lock open, still in its class (no GPU
/// writes), and no queued upload of its copy still to run has a copy equal
/// to title memory, unless the title wrote it without a lock
/// (`crate::bufobj`'s check counts those). Up to [`check::EACH`] copies a
/// submission, in turn, under each copy's lock.
#[cfg(feature = "diagnostics")]
pub(crate) mod check {
    use std::sync::atomic::{AtomicU64, Ordering::Relaxed};
    use std::sync::{Arc, Mutex, Weak};

    use super::Shadow;

    /// Copies compared a submission at most.
    pub(crate) const EACH: usize = 16;

    /// The copies written in place so far, by address.
    static COPIES: Mutex<Vec<(usize, Weak<Shadow>)>> = Mutex::new(Vec::new());
    static NEXT: AtomicU64 = AtomicU64::new(0);
    /// Since the last line: compared, passed over (lock open, left, upload
    /// pending), differing copies, differing bytes.
    static COUNTS: [AtomicU64; 4] = [const { AtomicU64::new(0) }; 4];

    /// `shadow` was written in place: compared from now on.
    pub(super) fn written(shadow: &Arc<Shadow>) {
        let at = Arc::as_ptr(shadow) as usize;
        let mut copies = COPIES.lock().unwrap_or_else(|e| e.into_inner());
        if !copies.iter().any(|(a, w)| *a == at && w.strong_count() > 0) {
            copies.retain(|(_, w)| w.strong_count() > 0);
            copies.push((at, Arc::downgrade(shadow)));
        }
    }

    /// At a submission: the next copies compared.
    pub(crate) fn sweep() {
        let picked: Vec<Arc<Shadow>> = {
            let copies = COPIES.lock().unwrap_or_else(|e| e.into_inner());
            if copies.is_empty() {
                return;
            }
            let from = NEXT.fetch_add(EACH as u64, Relaxed) as usize;
            (0..EACH.min(copies.len()))
                .filter_map(|k| copies[(from + k) % copies.len()].1.upgrade())
                .collect()
        };
        let finished = crate::host::finished();
        for copy in picked {
            let (Some(object), Some(d)) = (&copy.uploaded, &copy.object_direct) else {
                continue;
            };
            let pending = d.marks[0].load(Relaxed) > finished;
            if object.lock_open() || !object.in_class() || pending {
                COUNTS[1].fetch_add(1, Relaxed);
                continue;
            }
            let len = copy.len as usize;
            let _writing = d.lock.lock().unwrap_or_else(|e| e.into_inner());
            let mut card = vec![0u8; len];
            // SAFETY: the copy is mapped whole at `map`; read only, under
            // its lock (no write in place meanwhile).
            unsafe { std::ptr::copy_nonoverlapping(d.map as *const u8, card.as_mut_ptr(), len) };
            let mut title = vec![0u8; len];
            if !crate::host::read_title(copy.start as *const u8, &mut title) {
                COUNTS[1].fetch_add(1, Relaxed);
                continue;
            }
            COUNTS[0].fetch_add(1, Relaxed);
            let differ = card.iter().zip(&title).filter(|(a, b)| a != b).count() as u64;
            if differ > 0 {
                COUNTS[2].fetch_add(1, Relaxed);
                COUNTS[3].fetch_add(differ, Relaxed);
            }
        }
    }

    /// The line, since the last one.
    pub(super) fn line() {
        let [compared, passed, copies, bytes] = std::array::from_fn(|i| COUNTS[i].swap(0, Relaxed));
        if compared + passed > 0 {
            tracing::debug!(
                "buffer objects' copies written in place against title memory: {compared} compared, {passed} passed over \
                 (a lock open, left the class or an upload pending), {copies} differing ({bytes} bytes, expected 0)"
            );
        }
    }
}

/// The frame line's part for buffer objects written in place, when any copy
/// is in card memory the CPU maps.
pub(super) fn line(frames: f64) {
    if !MADE.load(Relaxed) {
        return;
    }
    #[cfg(feature = "diagnostics")]
    check::line();
    let c: [u64; 4] = std::array::from_fn(|i| COUNTS[i].swap(0, Relaxed));
    let all = c[0] + c[2];
    tracing::debug!(
        "buffer objects written in place at their closes per frame: {:.1} ({:.2} MB); queued instead, an upload pending \
         or a submission in flight saw it {:.1} ({:.2} MB); {:.1} % in place",
        c[0] as f64 / frames,
        c[1] as f64 / 1e6 / frames,
        c[2] as f64 / frames,
        c[3] as f64 / 1e6 / frames,
        if all == 0 { 0.0 } else { 100.0 * c[0] as f64 / all as f64 },
    );
}

#[cfg(test)]
mod tests {
    use super::{Direct, PENDING, copy_spans_in_place, cut, cut_now, may_write};

    /// A copy's closes through its uploads and the submissions that see
    /// them: queued while an upload of it has not run, or while the first
    /// submission to see its newest write in place runs; in place otherwise.
    #[test]
    fn a_close_is_queued_while_an_upload_or_a_viewer_is_in_flight() {
        let d = Direct::new(std::ptr::null_mut());
        // Its first upload queued: closes are queued too until it has run.
        d.queued();
        assert!(!d.decide(100, 100));
        d.taken(101);
        assert!(!d.decide(100, 101));
        // 101 finished: written in place, first seen by 102.
        assert!(d.decide(101, 101));
        // Another close before 102 is cut: in place too (102 sees both).
        assert!(d.decide(101, 101));
        // 102 cut and running: queued.
        assert!(!d.decide(101, 102));
        d.queued();
        d.taken(103);
        // 102 finished, but the upload 103 took has not run.
        assert!(!d.decide(102, 103));
        assert!(d.decide(103, 103));
        // That write is first seen by 104.
        assert!(!d.decide(103, 104));
    }

    #[test]
    fn may_write_truth_table_and_monotonic_cut() {
        // Pending copy always blocks in-place writes.
        assert!(!may_write(PENDING, 0, 500, 500));
        // Unfinished copy blocks in-place writes.
        assert!(!may_write(10, 0, 9, 10));
        // Finished copy with no in-flight viewer allows in-place writes.
        assert!(may_write(10, 0, 10, 10));
        assert!(may_write(10, 10, 10, 10));
        // Viewer strictly after finished and <= cut blocks in-place writes.
        assert!(!may_write(10, 11, 10, 11));
        assert!(!may_write(10, 11, 10, 12));
        // Viewer not yet cut (> cut) allows coalescing another close before cut.
        assert!(may_write(10, 12, 10, 11));
        // Once viewer finishes, in-place writes resume.
        assert!(may_write(10, 11, 11, 12));

        let before = cut_now();
        cut(before + 5);
        assert_eq!(cut_now(), before + 5);
        // Smaller values never move cut backwards.
        cut(before + 2);
        assert_eq!(cut_now(), before + 5);
    }

    #[test]
    fn copy_spans_in_place_updates_only_dirty_ranges_and_zeroes_unreadable_spans() {
        let mut title = vec![0xAAu8; 64];
        for (i, b) in title[8..16].iter_mut().enumerate() {
            *b = 0x10 + i as u8;
        }
        for (i, b) in title[40..52].iter_mut().enumerate() {
            *b = 0x80 + i as u8;
        }
        let mut mapped = vec![0x55u8; 64];
        let base = title.as_ptr() as usize;
        copy_spans_in_place(base, &mut mapped, &[(8, 16), (40, 52)], |src, dst| {
            let off = src as usize - base;
            if off == 40 {
                // Simulate unreadable page on second span -> zeroed.
                false
            } else {
                dst.copy_from_slice(&title[off..off + dst.len()]);
                true
            }
        });
        assert!(mapped[..8].iter().all(|&b| b == 0x55));
        assert_eq!(&mapped[8..16], &title[8..16]);
        assert!(mapped[16..40].iter().all(|&b| b == 0x55));
        assert!(mapped[40..52].iter().all(|&b| b == 0x00));
        assert!(mapped[52..].iter().all(|&b| b == 0x55));
    }
}
