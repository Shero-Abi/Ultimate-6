//! `LARP_SUBMIT_AHEAD` (default on when safe, `=0` disables; auto-off under
//! `LARP_CARD_TIMES=1` or non-late submission): offloads the title's queue
//! submissions and subsequent queue `Signal`/`Wait` calls onto a dedicated
//! layer thread (`larp-submit-ahead`), preserving strict call order while
//! letting the title's `ExecuteCommandLists` return as soon as host-side
//! command lists are detached.
//!
//! Ported from LarpCity PR #5706 (`LARP_SUBMIT_AHEAD`, GPL-3.0-or-later) and
//! adapted to U6's queue (`Holding::can_submit_directly()`, `heapahead`,
//! `copyback/offload`, `ownedslab`).
//!
//! What runs where:
//! - On the title's thread, at `ExecuteCommandLists`: what touches the title's
//!   lists (`crate::heapahead::before`, `crate::list::detach`, `detach_parts`
//!   from the first list cut at a memory-value wait, and frame-generation's
//!   note of an upscaler dispatch). The title may reset its lists immediately
//!   once the call returns: the detached host sides (`crate::list::Detached`)
//!   are owned by the queued call.
//! - On `larp-submit-ahead`, in the order of the title's calls across all
//!   queues: submission preparation and host `ExecuteCommandLists`
//!   (`crate::queue::Ahead::run`), plus any queue `Signal` or `Wait` made while
//!   queued calls are still pending.
//!
//! Drain points ([`drain`]) where the title thread waits until every call
//! queued so far has executed: `PresentX`, final queue `Release`, blocking
//! `SetEventOnCompletion` with no event handle, and a null-queue
//! `ExecuteCommandLists`.
//!
//! Thread safety with `copyback/offload` and `ownedslab`:
//! - `copyback/offload` protects its D2H copy queue and 32 slots behind mutexes,
//!   and `HostList::defer_d2h_fence` is written on the submitting thread before
//!   `push_late` hands the flight to `relay_worker`.
//! - `ownedslab` uses mutex-protected global slab pools with no thread-local
//!   ownership assumptions.
//!
//! Disabled automatically when `LARP_GPU_TIMING` disables late submission or
//! when `LARP_CARD_TIMES=1` is active. Logs a periodic summary line alongside
//! the frame line ([`line`]).

use std::cell::Cell;
use std::collections::VecDeque;
use std::sync::atomic::{AtomicU64, Ordering::Relaxed, Ordering::SeqCst};
use std::sync::{Condvar, Mutex, OnceLock};
use std::time::Instant;

/// Maximum queued calls before the title thread waits for room (counted).
const MOST_QUEUED: usize = 64;

/// Pure policy resolver for `LARP_SUBMIT_AHEAD`:
/// - Default ON when unset/empty if `late && !card_times`.
/// - Explicit `0`/`off`/`false`/`no` disables.
/// - Always OFF when `!late` or `card_times` is active.
pub(crate) fn resolve_enabled(raw: Option<&str>, late: bool, card_times: bool) -> bool {
    if !late || card_times {
        return false;
    }
    crate::r11_flags::parse_default_on(raw)
}

/// Whether `LARP_SUBMIT_AHEAD` is active (default on when safe, `=0` disables;
/// auto-off under `LARP_CARD_TIMES=1` or non-late submission).
pub(crate) fn on() -> bool {
    static ON: OnceLock<bool> = OnceLock::new();
    *ON.get_or_init(|| {
        let raw = std::env::var("LARP_SUBMIT_AHEAD").ok();
        let requested = crate::r11_flags::parse_default_on(raw.as_deref());
        let late = crate::host::late();
        let card_times = crate::cardzones::times();
        let active = resolve_enabled(raw.as_deref(), late, card_times);
        if !requested {
            tracing::info!("submit ahead (LARP_SUBMIT_AHEAD=0): disabled by environment");
        } else if !late {
            tracing::info!("submit ahead (LARP_SUBMIT_AHEAD): auto-off (non-late submission / LARP_GPU_TIMING active)");
        } else if card_times {
            tracing::info!("submit ahead (LARP_SUBMIT_AHEAD): auto-off (LARP_CARD_TIMES=1 active)");
        } else {
            tracing::info!(
                "submit ahead (LARP_SUBMIT_AHEAD, default on, =0 disables): title queue calls run in order on \
                 larp-submit-ahead; ExecuteCommandLists returns once host lists are detached"
            );
        }
        active
    })
}

/// A call queued for `larp-submit-ahead`.
enum Work {
    /// A detached title submission.
    Lists(crate::queue::Ahead),
    /// A queue `Signal` or `Wait`.
    Call(Box<dyn FnOnce() + Send>),
}

/// Pending calls in FIFO order, plus monotonic pushed/done counters.
struct Line {
    queue: VecDeque<(Work, Instant)>,
    pushed: u64,
    done: u64,
}

static LINE: Mutex<Line> = Mutex::new(Line { queue: VecDeque::new(), pushed: 0, done: 0 });
/// Signalled when work is pushed to [`LINE`].
static GIVEN: Condvar = Condvar::new();
/// Signalled when the worker completes work (wakes drains and full-queue waiters).
static RAN: Condvar = Condvar::new();
/// Lock-free mirror of [`Line::pushed`] and [`Line::done`] for [`busy`] (updated under [`LINE`]).
static PUSHED: AtomicU64 = AtomicU64::new(0);
static DONE: AtomicU64 = AtomicU64::new(0);

thread_local! {
    /// True on the `larp-submit-ahead` worker thread.
    static WORKER: Cell<bool> = const { Cell::new(false) };
}

fn lock() -> std::sync::MutexGuard<'static, Line> {
    LINE.lock().unwrap_or_else(|e| e.into_inner())
}

/// Whether any queued calls have not yet finished running. False when off.
pub(crate) fn busy() -> bool {
    on() && PUSHED.load(SeqCst) != DONE.load(SeqCst)
}

/// Whether this is the `larp-submit-ahead` worker thread (whose FIFO
/// predecessors have all run): `crate::slotfree::may_stamp`.
pub(crate) fn on_worker() -> bool {
    WORKER.get()
}

/// Reason the title thread drained the worker ([`drain`]).
#[derive(Clone, Copy)]
pub(crate) enum Drain {
    Present = 0,
    Fence = 1,
    Release = 2,
    Other = 3,
}

// Per-interval telemetry counters.
const CALLS: usize = 0;
const LISTS: usize = 1;
const OTHER: usize = 2;
const TAKE_US: usize = 3;
const RUN_US: usize = 4;
const DELAY_US: usize = 5;
const DELAY_MOST_US: usize = 6;
const QUEUED_MOST: usize = 7;
const FULL: usize = 8;
const FULL_US: usize = 9;
const RUNS: usize = 10;
/// Drains that waited, and their microseconds, by [`Drain`] (2 slots each).
const DRAINS: usize = 11;
/// Runs begun more than [`LATE_US`] after enqueue.
const LATE: usize = DRAINS + 8;
const N: usize = LATE + 1;

/// Threshold (8 ms, half a 60 FPS frame) past which a queued run is counted late ([`LATE`]).
const LATE_US: u64 = 8_000;

static STATS: [AtomicU64; N] = [const { AtomicU64::new(0) }; N];

fn add(i: usize, n: u64) {
    STATS[i].fetch_add(n, Relaxed);
}

/// Spawns `larp-submit-ahead` once; returns false if spawning failed (calls run inline).
fn started() -> bool {
    static STARTED: OnceLock<bool> = OnceLock::new();
    *STARTED.get_or_init(|| match std::thread::Builder::new().name("larp-submit-ahead".into()).spawn(worker) {
        Ok(_) => true,
        Err(e) => {
            tracing::warn!(error = %e, "submit ahead (LARP_SUBMIT_AHEAD): failed to spawn worker thread; running inline");
            false
        }
    })
}

/// Enqueues `work` in FIFO order behind previously queued calls.
fn push(work: Work) {
    if !started() {
        run(work);
        return;
    }
    let mut line = lock();
    if line.queue.len() >= MOST_QUEUED {
        let began = Instant::now();
        while line.queue.len() >= MOST_QUEUED {
            line = RAN.wait(line).unwrap_or_else(|e| e.into_inner());
        }
        add(FULL, 1);
        add(FULL_US, began.elapsed().as_micros() as u64);
    }
    line.queue.push_back((work, Instant::now()));
    line.pushed += 1;
    PUSHED.store(line.pushed, SeqCst);
    STATS[QUEUED_MOST].fetch_max(line.queue.len() as u64, Relaxed);
    drop(line);
    GIVEN.notify_one();
}

/// Enqueues a detached title submission (taken starting at `began`).
pub(crate) fn push_lists(ahead: crate::queue::Ahead, began: Instant) {
    add(CALLS, 1);
    add(LISTS, ahead.lists() as u64);
    push(Work::Lists(ahead));
    add(TAKE_US, began.elapsed().as_micros() as u64);
}

/// Enqueues a queue `Signal` or `Wait` behind pending calls ([`busy`]).
pub(crate) fn push_call(call: impl FnOnce() + Send + 'static) {
    add(OTHER, 1);
    push(Work::Call(Box::new(call)));
}

/// Waits until every call enqueued before this point has run.
/// No-op on the worker thread itself or when the switch is off.
pub(crate) fn drain(why: Drain) {
    if !busy() || WORKER.get() {
        return;
    }
    wait_all(why);
}

fn wait_all(why: Drain) {
    let began = Instant::now();
    let mut line = lock();
    let target = line.pushed;
    if line.done >= target {
        return;
    }
    while line.done < target {
        line = RAN.wait(line).unwrap_or_else(|e| e.into_inner());
    }
    drop(line);
    add(DRAINS + 2 * why as usize, 1);
    add(DRAINS + 2 * why as usize + 1, began.elapsed().as_micros() as u64);
}

fn run(work: Work) {
    match work {
        Work::Lists(ahead) => ahead.run(),
        Work::Call(call) => call(),
    }
}

/// Worker loop for `larp-submit-ahead`: executes queued calls in strict FIFO order.
fn worker() {
    WORKER.set(true);
    crate::host::frame_thread();
    // Match the title's submit thread priority so queued submissions are not delayed behind bulk workers.
    // SAFETY: GetCurrentThread returns a valid pseudo-handle for this thread.
    unsafe {
        use windows::Win32::System::Threading::*;
        let _ = SetThreadPriority(GetCurrentThread(), THREAD_PRIORITY_HIGHEST);
    }
    loop {
        let (work, at) = {
            let mut line = lock();
            while line.queue.is_empty() {
                line = GIVEN.wait(line).unwrap_or_else(|e| e.into_inner());
            }
            let Some((work, at)) = line.queue.pop_front() else { continue };
            (work, at)
        };
        let delay = at.elapsed().as_micros() as u64;
        add(RUNS, 1);
        add(DELAY_US, delay);
        STATS[DELAY_MOST_US].fetch_max(delay, Relaxed);
        if delay > LATE_US {
            add(LATE, 1);
        }
        let began = Instant::now();
        if std::panic::catch_unwind(std::panic::AssertUnwindSafe(|| run(work))).is_err() {
            // Mirror the title-thread FFI boundary where unwinding is impossible.
            tracing::error!("submit ahead (LARP_SUBMIT_AHEAD): a queued title call panicked on larp-submit-ahead; aborting");
            std::process::abort();
        }
        add(RUN_US, began.elapsed().as_micros() as u64);
        {
            let mut line = lock();
            line.done += 1;
            DONE.store(line.done, SeqCst);
        }
        RAN.notify_all();
    }
}

/// Logs per-frame `LARP_SUBMIT_AHEAD` telemetry alongside the periodic frame line.
pub(crate) fn line(frames: f64) {
    if !on() || frames <= 0.0 {
        return;
    }
    let s: [u64; N] = std::array::from_fn(|i| STATS[i].swap(0, Relaxed));
    let per = |v: u64| v as f64 / frames;
    let ms = |us: u64| us as f64 / 1e3 / frames;
    let runs = s[RUNS].max(1);
    let drain = |d: Drain| (per(s[DRAINS + 2 * d as usize]), ms(s[DRAINS + 2 * d as usize + 1]));
    let (present, fence, release, other) =
        (drain(Drain::Present), drain(Drain::Fence), drain(Drain::Release), drain(Drain::Other));
    tracing::info!(
        "submit ahead (LARP_SUBMIT_AHEAD), a frame over {frames:.0} frames: {:.1} title submissions ({:.1} lists) \
         and {:.1} signals and waits behind them; on the title's threads {:.3} ms taking the lists, {:.3} ms waiting \
         at present ({:.1}), {:.3} at a fence ({:.1}), {:.3} at queue release ({:.1}), {:.3} elsewhere ({:.1}), \
         {:.3} for room in a full line ({:.1}); on larp-submit-ahead {:.3} ms running them, begun {:.3} ms after \
         enqueue on average and {:.3} at most, {} runs over 8 ms late; at most {} calls waiting",
        per(s[CALLS]),
        per(s[LISTS]),
        per(s[OTHER]),
        ms(s[TAKE_US]),
        present.1,
        present.0,
        fence.1,
        fence.0,
        release.1,
        release.0,
        other.1,
        other.0,
        ms(s[FULL_US]),
        per(s[FULL]),
        ms(s[RUN_US]),
        s[DELAY_US] as f64 / 1e3 / runs as f64,
        s[DELAY_MOST_US] as f64 / 1e3,
        s[LATE],
        s[QUEUED_MOST],
    );
}

#[cfg(test)]
mod tests {
    use super::{Drain, Work, push, resolve_enabled, wait_all};
    use std::sync::{Arc, Mutex};

    #[test]
    fn submitahead_default_on_when_safe_and_auto_off_for_card_times_or_sync() {
        assert!(resolve_enabled(None, true, false));
        assert!(resolve_enabled(Some(""), true, false));
        assert!(resolve_enabled(Some("1"), true, false));
        assert!(resolve_enabled(Some("on"), true, false));
        assert!(!resolve_enabled(Some("0"), true, false));
        assert!(!resolve_enabled(Some("off"), true, false));
        assert!(!resolve_enabled(Some("false"), true, false));
        assert!(!resolve_enabled(None, false, false));
        assert!(!resolve_enabled(Some("1"), false, false));
        assert!(!resolve_enabled(None, true, true));
        assert!(!resolve_enabled(Some("1"), true, true));
    }

    /// Calls run in strict FIFO order even past a full line, and `wait_all` waits for completion.
    #[test]
    fn submitahead_calls_run_in_order_and_a_drain_waits_for_them() {
        let seen = Arc::new(Mutex::new(Vec::new()));
        for i in 0..200u32 {
            let seen = Arc::clone(&seen);
            push(Work::Call(Box::new(move || {
                if i % 50 == 0 {
                    std::thread::sleep(std::time::Duration::from_millis(2));
                }
                seen.lock().unwrap().push(i);
            })));
        }
        wait_all(Drain::Other);
        assert_eq!(*seen.lock().unwrap(), (0..200).collect::<Vec<_>>());
    }

    /// `on_worker` is true only on the `larp-submit-ahead` thread.
    #[test]
    fn on_worker_is_true_only_on_the_worker_thread() {
        assert!(!super::on_worker());
        let seen = Arc::new(Mutex::new(None));
        let inner = Arc::clone(&seen);
        push(Work::Call(Box::new(move || {
            *inner.lock().unwrap() = Some(super::on_worker());
        })));
        wait_all(Drain::Other);
        assert_eq!(*seen.lock().unwrap(), Some(true));
        assert!(!std::thread::spawn(super::on_worker).join().unwrap());
    }
}
