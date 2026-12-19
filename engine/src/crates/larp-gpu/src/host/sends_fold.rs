//! R8-16i: the graphics queue's signal behind the layer's sends, folded into the submission's
//! own final signal (`LARP_U6_SENDS_FOLD=1`; off by default).
//!
//! A host submission that made sends to the graphics queue (texture events' and objects'
//! uploads, readback objects' bytes, card copies brought up to date, tile mappings: every
//! `sends_made`) signals the graphics fence right after preparing them ([`Host::sends_signal`]):
//! one more `ID3D12CommandQueue::Signal` (a kernel call, and a fence point on the queue) per such
//! submission, whose only reader is the compute queue's next submission (`sends_at`,
//! [`Host::compute_lists`]).
//!
//! On a late graphics submission the submission's final signal is behind every send too: the
//! sends executed directly are on the queue before it, and the sends batched into the
//! submission's first `ExecuteCommandLists` (`LARP_WDDM_BATCH`, on by default: `object_send`,
//! `texture_send`) are executed *after* the separate signal today, inside the submission's own
//! call, ahead of its final signal. So with the switch the separate signal is left out and
//! `sends_at` becomes the submission's final fence value. Every compute submission that waits for
//! `sends_at` still waits for all sends (now also the batched ones, which the separate signal
//! did not cover), and possibly for that graphics submission's lists as well (counted as
//! `compute_after_fold`: in R7 the title's async compute is off).
//!
//! Unchanged: compute submissions (their sends are signalled at once, as before, since the compute
//! lists wait for them in the same submission), submissions that are waited for (no signal, as
//! before), and the flag's swap point (a send made after it stays marked for a later submission).
//!
//! [`Host::sends_signal`]: super::Host::sends_signal
//! [`Host::compute_lists`]: super::Host::compute_lists

use std::sync::atomic::{AtomicBool, AtomicU64, Ordering::Relaxed};

/// What a submission does with its sends' signal.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub(super) enum Plan {
    /// No sends, or a submission that is waited for: nothing signalled (as before).
    Nothing,
    /// Signalled now, behind the sends (as before).
    Now,
    /// Left to the submission's own final signal on the graphics queue.
    AtFinal,
}

/// The plan for a submission to host queue `queue` that made sends (`made`), sent ahead or not
/// (`late`), with the switch `fold`.
pub(super) fn plan(fold: bool, made: bool, late: bool, queue: usize) -> Plan {
    if !made || !late {
        Plan::Nothing
    } else if fold && queue == crate::queues::GRAPHICS {
        Plan::AtFinal
    } else {
        Plan::Now
    }
}

fn parse(value: Option<&str>) -> bool {
    !value.is_some_and(|v| matches!(v.trim().to_ascii_lowercase().as_str(), "0" | "off" | "false" | "no"))
}

/// Whether the fold is on (`LARP_U6_SENDS_FOLD`, default on, `=0` disables; said once).
pub(super) fn enabled() -> bool {
    static ON: std::sync::OnceLock<bool> = std::sync::OnceLock::new();
    *ON.get_or_init(|| {
        let on = parse(std::env::var("LARP_U6_SENDS_FOLD").ok().as_deref());
        tracing::info!(
            on,
            "host: the graphics queue's signal behind the layer's sends is the submission's own final signal \
             (LARP_U6_SENDS_FOLD, default on, =0 disables)"
        );
        on
    })
}

/// `sends_at` as it is after a folded submission's final signal `fence`: never lowered.
pub(super) fn folded_value(sends_at: u64, fence: u64) -> u64 {
    sends_at.max(fence)
}

// Counters (opt-in only): signals left out, signals made at once while on, compute submissions
// whose wait for the sends came from a folded value.
static FOLDED: AtomicU64 = AtomicU64::new(0);
static NOW: AtomicU64 = AtomicU64::new(0);
static COMPUTE_AFTER_FOLD: AtomicU64 = AtomicU64::new(0);
static LAST_WAS_FOLD: AtomicBool = AtomicBool::new(false);

/// Counted for a submission while the switch is on: `plan` as it was carried out.
pub(super) fn counted(plan: Plan, queue: usize) {
    match plan {
        Plan::AtFinal => {
            FOLDED.fetch_add(1, Relaxed);
            LAST_WAS_FOLD.store(true, Relaxed);
        }
        Plan::Now => {
            NOW.fetch_add(1, Relaxed);
            LAST_WAS_FOLD.store(false, Relaxed);
        }
        Plan::Nothing => {}
    }
    if queue == crate::queues::COMPUTE && plan != Plan::Now && LAST_WAS_FOLD.swap(false, Relaxed) {
        COMPUTE_AFTER_FOLD.fetch_add(1, Relaxed);
    }
    report();
}

/// Every ten seconds (from [`counted`]): the counts, per frame.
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
    let (folded, now_signalled, compute) = (FOLDED.swap(0, Relaxed), NOW.swap(0, Relaxed), COMPUTE_AFTER_FOLD.swap(0, Relaxed));
    if next == 0 || frames == 0 {
        return;
    }
    let per = |v: u64| v as f64 / frames as f64;
    tracing::info!(
        frames,
        signals_left_out_per_frame = per(folded),
        signals_made_at_once_per_frame = per(now_signalled),
        compute_after_fold = compute,
        "host: sends' signals folded into the submissions' final signals, last ten seconds (R8-16i, LARP_U6_SENDS_FOLD=1)"
    );
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::queues::{COMPUTE, GRAPHICS};

    #[test]
    fn only_late_graphics_submissions_with_sends_fold_unless_disabled() {
        assert!(parse(None) && parse(Some("")) && parse(Some("1")) && parse(Some(" ON ")));
        assert!(!parse(Some("0")) && !parse(Some("off")) && !parse(Some("false")));
        assert_eq!(plan(true, true, true, GRAPHICS), Plan::AtFinal);
        assert_eq!(plan(false, true, true, GRAPHICS), Plan::Now, "off: as before");
        assert_eq!(plan(true, true, true, COMPUTE), Plan::Now, "a compute submission waits for its own sends");
        assert_eq!(plan(true, true, false, GRAPHICS), Plan::Nothing, "a waited-for submission signals nothing, as before");
        assert_eq!(plan(false, true, false, COMPUTE), Plan::Nothing);
        assert_eq!(plan(true, false, true, GRAPHICS), Plan::Nothing);
        assert_eq!(plan(false, false, true, COMPUTE), Plan::Nothing);
    }

    #[test]
    fn the_folded_value_never_goes_back() {
        assert_eq!(folded_value(0, 7), 7);
        assert_eq!(folded_value(9, 7), 9);
        assert_eq!(folded_value(7, 7), 7);
    }

    /// What the graphics queue holds for one late graphics submission with sends, in queue order.
    #[derive(Clone, Copy, PartialEq, Debug)]
    enum Op {
        /// A send executed at once (card copies, readback objects' bytes, tile mappings).
        Direct,
        /// A send batched into the submission's first `ExecuteCommandLists` (`LARP_WDDM_BATCH`).
        Batched,
        /// The title's lists.
        Lists,
        /// A signal of the graphics fence with this value.
        Signal(u64),
    }

    /// The queue for one submission as the code orders it: direct sends while preparing, the
    /// separate sends' signal (unless folded), then one call of the batched sends and the lists,
    /// then the final signal. Returns the queue and the `sends_at` value a compute submission
    /// would wait for.
    fn submission(fold: bool, direct: usize, batched: usize, mut fence: u64) -> (Vec<Op>, u64) {
        let mut queue = vec![Op::Direct; direct];
        let mut sends_at = 0;
        match plan(fold, direct + batched > 0, true, GRAPHICS) {
            Plan::Now => {
                fence += 1;
                queue.push(Op::Signal(fence));
                sends_at = fence;
            }
            Plan::AtFinal | Plan::Nothing => {}
        }
        queue.extend(std::iter::repeat(Op::Batched).take(batched));
        queue.push(Op::Lists);
        fence += 1;
        queue.push(Op::Signal(fence));
        if plan(fold, direct + batched > 0, true, GRAPHICS) == Plan::AtFinal {
            sends_at = folded_value(sends_at, fence);
        }
        (queue, sends_at)
    }

    /// Whether every send is on the queue ahead of the signal of `value` (what a queue `Wait` for
    /// `value` waits for).
    fn behind_every_send(queue: &[Op], value: u64) -> bool {
        let Some(at) = queue.iter().position(|op| *op == Op::Signal(value)) else { return false };
        !queue[at..].iter().any(|op| matches!(op, Op::Direct | Op::Batched))
    }

    #[test]
    fn a_folded_wait_is_behind_every_send_and_one_signal_fewer() {
        for (direct, batched) in [(1, 0), (0, 1), (2, 3), (1, 1)] {
            let (folded, at) = submission(true, direct, batched, 10);
            assert!(behind_every_send(&folded, at), "folded ({direct}, {batched}): {folded:?}");
            let (before, _) = submission(false, direct, batched, 10);
            let signals = |q: &[Op]| q.iter().filter(|op| matches!(op, Op::Signal(_))).count();
            assert_eq!(signals(&folded) + 1, signals(&before), "one signal fewer");
            assert_eq!(
                folded.iter().filter(|op| !matches!(op, Op::Signal(_))).collect::<Vec<_>>(),
                before.iter().filter(|op| !matches!(op, Op::Signal(_))).collect::<Vec<_>>(),
                "the work on the queue and its order are the same"
            );
        }
    }

    /// The separate signal stands ahead of the batched sends: a compute wait for it is not behind
    /// them (the gap the fold closes); with only direct sends it is.
    #[test]
    fn the_separate_signal_does_not_cover_batched_sends() {
        let (queue, at) = submission(false, 1, 2, 10);
        assert!(!behind_every_send(&queue, at), "{queue:?}");
        let (queue, at) = submission(false, 2, 0, 10);
        assert!(behind_every_send(&queue, at));
    }
}
