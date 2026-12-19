//! R8-16e: what frame generation's present boundary (`crate::dlssfg`) waits on and copies,
//! counted in every build and said every ten seconds while frame generation runs.
//!
//! The boundary, per frame of the title at 2x (MVFG, `LARP_PRESENT_QUEUE` on):
//! - the evaluation list on `GRAPHICS` (`Presenting::run`): the queue first waits for the
//!   present queue's last list of ours (`present_read`), then copies the title's picture into
//!   ours (`kept`, a whole-picture copy), then generates;
//! - the generated picture's show on the present queue (it waits for the evaluation), a copy
//!   (or a draw where the picture is not the window's) into the back buffer, `Present`;
//! - the kept picture's show by the pacer half a step later, the same.
//!
//! What is counted says which of these waits really hold the card or the thread, so that no
//! change to them is argued from a model alone:
//! - [`EvalWait`]: at each evaluation, whether the `GRAPHICS` wait on the present queue was
//!   already passed (free), and if not, whether the present queue's last list reads what the
//!   evaluation writes or moves to another state ([`classify_eval_wait`]). Only a pending wait on
//!   a list that touches none of it would be a lever (a wait on an earlier list instead).
//! - the present queue's waits on the evaluation (inherent: a picture is shown once made);
//! - whole-picture copies and draws per frame of the title, the layer's panel drawn over each
//!   shown picture, and the time the present thread spends in `Present`.
//!
//! No behaviour depends on any of it.

use std::sync::atomic::{AtomicU64, Ordering::Relaxed};

/// What a list of ours on the present queue read of our pictures.
#[derive(Clone, Copy, PartialEq, Eq, Debug)]
pub(super) enum Read {
    /// A kept picture (its texture's address).
    Kept(usize),
    /// A generated picture (the generated ones are one set, shared by the kept pair).
    Generated,
}

/// The present queue's last list of ours: its fence value, what it read, and whether it also
/// read the title's planes over the picture (copies the evaluation writes) or ran Frame Warp
/// (which reads the kept picture and the input copies).
#[derive(Clone, Copy, PartialEq, Eq, Debug)]
pub(super) struct Shown {
    pub fence: u64,
    pub read: Read,
    pub layered: bool,
    pub warped: bool,
}

/// The evaluation's `GRAPHICS` wait on the present queue's last list ([`classify_eval_wait`]).
#[derive(Clone, Copy, PartialEq, Eq, Debug)]
pub(super) enum EvalWait {
    /// No wait recorded (no present queue, or nothing shown on it yet).
    None = 0,
    /// The list had run when the evaluation was submitted: the wait costs nothing.
    Passed = 1,
    /// Pending, and the list reads what the evaluation writes or moves (needed as it is).
    Needed = 2,
    /// Pending, and the last list reads none of it: an earlier list might (the wait would then
    /// be on that one), so this is the most a narrower wait could save, not a saving.
    NotByLast = 3,
}

/// Classifies the evaluation's wait: `has_pq` a present queue, `wait_read` the value waited
/// for, `completed` our fence's completed value at the submission, `last` the present queue's
/// last list as recorded, `writes` the kept picture the evaluation copies into, `moves` the
/// kept picture it reads as history (its state changes there: `PICTURE_REST` to `INPUT_REST`).
pub(super) fn classify_eval_wait(
    has_pq: bool,
    wait_read: u64,
    completed: u64,
    last: Option<Shown>,
    writes: usize,
    moves: Option<usize>,
) -> EvalWait {
    if !has_pq || wait_read == 0 {
        return EvalWait::None;
    }
    if completed != u64::MAX && completed >= wait_read {
        return EvalWait::Passed;
    }
    let Some(last) = last.filter(|l| l.fence == wait_read) else {
        // Not the list recorded (or the device is gone): taken as needed.
        return EvalWait::Needed;
    };
    let touched = last.layered
        || last.warped
        || match last.read {
            Read::Generated => true,
            Read::Kept(kept) => kept == writes || Some(kept) == moves,
        };
    if touched { EvalWait::Needed } else { EvalWait::NotByLast }
}

// Since the last line.
static EVAL_WAITS: [AtomicU64; 4] = [const { AtomicU64::new(0) }; 4];
static TITLE_FRAMES: AtomicU64 = AtomicU64::new(0);
/// The present queue's waits on the evaluation: `[passed at submission, pending]`.
static PQ_WAITS: [AtomicU64; 2] = [const { AtomicU64::new(0) }; 2];
/// Whole pictures copied into ours at the evaluation (the kept picture and planes over it).
static EVAL_COPIES: AtomicU64 = AtomicU64::new(0);
/// Shows: `[copied, drawn (stretched), with planes drawn over, with the panel drawn over]`.
static SHOWS: [AtomicU64; 4] = [const { AtomicU64::new(0) }; 4];
const SHOW_COPY: usize = 0;
const SHOW_DRAW: usize = 1;
const SHOW_LAYERS: usize = 2;
const SHOW_PANEL: usize = 3;
/// The present thread's (or the pacer's) time in `Present`: `[count, microseconds, most]`.
static PRESENT_US: [AtomicU64; 3] = [const { AtomicU64::new(0) }; 3];
/// The kept picture shown at the next title present (late) and generated ones let go there.
static CAUGHT_UP: [AtomicU64; 2] = [const { AtomicU64::new(0) }; 2];

/// R8-16f: whether anything here counts or says anything: diagnostics builds, or MVFG's
/// compute-queue opt-in (`LARP_U6_MVFG_ASYNC=1`), whose effect it measures. Otherwise every hook
/// returns at once (no default overhead).
pub(super) fn active() -> bool {
    cfg!(feature = "diagnostics") || super::async_mvfg::enabled()
}

pub(super) fn eval_wait(wait: EvalWait) {
    if !active() {
        return;
    }
    EVAL_WAITS[wait as usize].fetch_add(1, Relaxed);
}

pub(super) fn title_frame() {
    if !active() {
        return;
    }
    TITLE_FRAMES.fetch_add(1, Relaxed);
}

/// A present queue list of ours submitted with a wait for `wait_eval`, our fence at `completed`.
pub(super) fn pq_wait(wait_eval: u64, completed: u64) {
    if wait_eval == 0 || !active() {
        return;
    }
    let pending = completed == u64::MAX || completed < wait_eval;
    PQ_WAITS[usize::from(pending)].fetch_add(1, Relaxed);
}

pub(super) fn eval_copies(n: u64) {
    if !active() {
        return;
    }
    EVAL_COPIES.fetch_add(n, Relaxed);
}

/// A show recorded: copied or drawn, with planes, with the panel.
pub(super) fn shown(copied: bool, layered: bool, panel: bool) {
    if !active() {
        return;
    }
    SHOWS[if copied { SHOW_COPY } else { SHOW_DRAW }].fetch_add(1, Relaxed);
    if layered {
        SHOWS[SHOW_LAYERS].fetch_add(1, Relaxed);
    }
    if panel {
        SHOWS[SHOW_PANEL].fetch_add(1, Relaxed);
    }
}

/// The time since `began` ([`active`] only: the caller takes it as `active().then(Instant::now)`).
pub(super) fn present_took(began: Option<std::time::Instant>) {
    let Some(began) = began else { return };
    let micros = began.elapsed().as_micros() as u64;
    PRESENT_US[0].fetch_add(1, Relaxed);
    PRESENT_US[1].fetch_add(micros, Relaxed);
    PRESENT_US[2].fetch_max(micros, Relaxed);
}

pub(super) fn caught_up(late_kept: bool, let_go: u64) {
    if !active() {
        return;
    }
    CAUGHT_UP[0].fetch_add(u64::from(late_kept), Relaxed);
    CAUGHT_UP[1].fetch_add(let_go, Relaxed);
}

/// One line's numbers, per frame of the title where a rate.
#[derive(Debug, PartialEq)]
pub(super) struct Line {
    pub frames: u64,
    pub eval_waits: [u64; 4],
    pub pq_waits: [u64; 2],
    pub eval_copies_per_frame: f64,
    pub shows_per_frame: [f64; 4],
    pub present_mean_us: f64,
    pub present_most_us: u64,
    pub caught_up: [u64; 2],
}

/// The counters as a line, taken (zeroed). `None` with no title frame since the last.
pub(super) fn take_line() -> Option<Line> {
    let take = |v: &AtomicU64| v.swap(0, Relaxed);
    let frames = take(&TITLE_FRAMES);
    let eval_waits = EVAL_WAITS.each_ref().map(take);
    let pq_waits = PQ_WAITS.each_ref().map(take);
    let eval_copies = take(&EVAL_COPIES);
    let shows = SHOWS.each_ref().map(take);
    let present = PRESENT_US.each_ref().map(take);
    let caught_up = CAUGHT_UP.each_ref().map(take);
    line_of(frames, eval_waits, pq_waits, eval_copies, shows, present, caught_up)
}

fn line_of(
    frames: u64,
    eval_waits: [u64; 4],
    pq_waits: [u64; 2],
    eval_copies: u64,
    shows: [u64; 4],
    present: [u64; 3],
    caught_up: [u64; 2],
) -> Option<Line> {
    if frames == 0 {
        return None;
    }
    let per = |v: u64| v as f64 / frames as f64;
    Some(Line {
        frames,
        eval_waits,
        pq_waits,
        eval_copies_per_frame: per(eval_copies),
        shows_per_frame: shows.map(per),
        present_mean_us: if present[0] == 0 { 0.0 } else { present[1] as f64 / present[0] as f64 },
        present_most_us: present[2],
        caught_up,
    })
}

/// Every ten seconds (called at the title's presents while frame generation runs): the line.
pub(super) fn maybe_report() {
    if !active() {
        return;
    }
    static START: std::sync::OnceLock<std::time::Instant> = std::sync::OnceLock::new();
    static NEXT_MS: AtomicU64 = AtomicU64::new(0);
    let now = START.get_or_init(std::time::Instant::now).elapsed().as_millis() as u64;
    let next = NEXT_MS.load(Relaxed);
    if (next != 0 && now < next) || NEXT_MS.compare_exchange(next, now + 10_000, Relaxed, Relaxed).is_err() {
        return;
    }
    let line = take_line();
    if next == 0 {
        // Armed: the first window starts now.
        return;
    }
    let Some(l) = line else { return };
    tracing::info!(
        frames = l.frames,
        eval_wait_passed = l.eval_waits[EvalWait::Passed as usize],
        eval_wait_needed = l.eval_waits[EvalWait::Needed as usize],
        eval_wait_not_by_last = l.eval_waits[EvalWait::NotByLast as usize],
        eval_wait_none = l.eval_waits[EvalWait::None as usize],
        pq_wait_passed = l.pq_waits[0],
        pq_wait_pending = l.pq_waits[1],
        eval_copies_per_frame = l.eval_copies_per_frame,
        show_copies_per_frame = l.shows_per_frame[SHOW_COPY],
        show_draws_per_frame = l.shows_per_frame[SHOW_DRAW],
        show_layers_per_frame = l.shows_per_frame[SHOW_LAYERS],
        show_panel_per_frame = l.shows_per_frame[SHOW_PANEL],
        present_mean_us = l.present_mean_us,
        present_most_us = l.present_most_us,
        late_kept = l.caught_up[0],
        generated_let_go = l.caught_up[1],
        "frame generation boundary, last ten seconds (R8-16e: eval_wait_* = the GRAPHICS wait on the present \
         queue at each evaluation: passed costs nothing, needed reads what the evaluation writes, not_by_last \
         the most a narrower wait could touch; pq_wait_pending = shows that wait for their picture to be made)"
    );
    if super::async_mvfg::enabled() {
        use super::async_mvfg as a;
        let take = |v: &AtomicU64| v.swap(0, Relaxed);
        let stayed = a::STAYED.each_ref().map(take);
        let done = a::DONE_BY_NEXT.each_ref().map(take);
        tracing::info!(
            frames = l.frames,
            compute_runs = take(&a::RUNS),
            done_by_next_present = done[0],
            still_running_at_next_present = done[1],
            fixups_on_graphics = take(&a::FIXUP_ON_GRAPHICS),
            stayed_not_mvfg = stayed[a::Stay::NotMvfg as usize],
            stayed_no_present_queue = stayed[a::Stay::NoPresentQueue as usize],
            stayed_warp = stayed[a::Stay::Warp as usize],
            stayed_new_feature = stayed[a::Stay::NewFeature as usize],
            stayed_hudless = stayed[a::Stay::Hudless as usize],
            stayed_no_outputs = stayed[a::Stay::NoOutputs as usize],
            stayed_no_queue = stayed[a::Stay::NoQueue as usize],
            "MVFG on its compute queue, last ten seconds (R8-16f, LARP_U6_MVFG_ASYNC=1)"
        );
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    const A: usize = 0xA000;
    const B: usize = 0xB000;

    fn shown(fence: u64, read: Read) -> Option<Shown> {
        Some(Shown { fence, read, layered: false, warped: false })
    }

    #[test]
    fn the_evaluations_wait_is_classified_by_what_the_last_show_read() {
        // No present queue or nothing shown on it: no wait.
        assert_eq!(classify_eval_wait(false, 9, 0, shown(9, Read::Generated), A, None), EvalWait::None);
        assert_eq!(classify_eval_wait(true, 0, 0, None, A, None), EvalWait::None);
        // Already run at the submission: free, whatever it read.
        assert_eq!(classify_eval_wait(true, 9, 9, shown(9, Read::Kept(A)), A, None), EvalWait::Passed);
        assert_eq!(classify_eval_wait(true, 9, 12, shown(9, Read::Generated), A, None), EvalWait::Passed);
        // Device gone: never "passed".
        assert_eq!(classify_eval_wait(true, 9, u64::MAX, shown(9, Read::Kept(B)), A, None), EvalWait::NotByLast);
        // Pending on a generated picture: the evaluation writes the generated ones.
        assert_eq!(classify_eval_wait(true, 9, 8, shown(9, Read::Generated), A, None), EvalWait::Needed);
        // Pending on the kept picture the evaluation copies into, or reads as history (R7: MVFG
        // reuse reads the last kept picture, which the pacer's last show read).
        assert_eq!(classify_eval_wait(true, 9, 8, shown(9, Read::Kept(A)), A, Some(B)), EvalWait::Needed);
        assert_eq!(classify_eval_wait(true, 9, 8, shown(9, Read::Kept(B)), A, Some(B)), EvalWait::Needed);
        // Pending on another kept picture with neither written nor moved: the only case a
        // narrower wait could matter.
        assert_eq!(classify_eval_wait(true, 9, 8, shown(9, Read::Kept(B)), A, None), EvalWait::NotByLast);
        // Planes over it, or Frame Warp: needed.
        let layered = Some(Shown { fence: 9, read: Read::Kept(B), layered: true, warped: false });
        let warped = Some(Shown { fence: 9, read: Read::Kept(B), layered: false, warped: true });
        assert_eq!(classify_eval_wait(true, 9, 8, layered, A, None), EvalWait::Needed);
        assert_eq!(classify_eval_wait(true, 9, 8, warped, A, None), EvalWait::Needed);
        // The recorded list is not the one waited for: taken as needed.
        assert_eq!(classify_eval_wait(true, 9, 8, shown(7, Read::Kept(B)), A, None), EvalWait::Needed);
        assert_eq!(classify_eval_wait(true, 9, 8, None, A, None), EvalWait::Needed);
    }

    #[test]
    fn a_line_is_per_frame_of_the_title_and_none_without_frames() {
        assert_eq!(line_of(0, [1; 4], [1; 2], 1, [1; 4], [1, 2, 3], [1; 2]), None);
        let l = line_of(100, [0, 90, 10, 0], [5, 95], 100, [200, 0, 0, 200], [200, 40_000, 900], [1, 2]).unwrap();
        assert_eq!(l.eval_copies_per_frame, 1.0);
        assert_eq!(l.shows_per_frame, [2.0, 0.0, 0.0, 2.0]);
        assert_eq!(l.present_mean_us, 200.0);
        assert_eq!(l.present_most_us, 900);
        assert_eq!(l.eval_waits[EvalWait::Needed as usize], 10);
        let none = line_of(1, [0; 4], [0; 2], 0, [0; 4], [0, 0, 0], [0; 2]).unwrap();
        assert_eq!(none.present_mean_us, 0.0);
    }

    #[test]
    fn counters_add_up_and_pending_waits_are_told_apart() {
        // (Counters are process-wide; only increases are asserted.)
        let before = PQ_WAITS.each_ref().map(|v| v.load(Relaxed));
        pq_wait(0, 0);
        pq_wait(5, 4);
        pq_wait(5, 5);
        pq_wait(5, u64::MAX);
        let after = PQ_WAITS.each_ref().map(|v| v.load(Relaxed));
        if !active() {
            // Off (no diagnostics, no opt-in): nothing is counted.
            assert_eq!(after, before);
            return;
        }
        if after[0] >= before[0] && after[1] >= before[1] {
            assert!(after[0] > before[0]);
            assert!(after[1] >= before[1] + 2);
        }
    }
}
