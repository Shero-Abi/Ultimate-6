//! R8-16f: MVFG's generation on a compute queue of its own, beside the title's next frame
//! (`LARP_U6_MVFG_ASYNC=1`; off by default, and then nothing here runs or is made).
//!
//! # Why it can overlap (RTX 2080 Ti, R7 PS5 Pro settings)
//!
//! - Turing runs a `D3D12_COMMAND_LIST_TYPE_COMPUTE` queue's dispatches concurrently with the
//!   graphics queue's work (async compute); a second *direct* queue (the host's `COMPUTE`, the
//!   present queue) shares the graphics engine and is only interleaved. So the queue is made here,
//!   of the compute type, and nothing else submits to it.
//! - With the R7 settings the title's async compute is off (`async_compute_enabled=off`), so the
//!   compute engine is otherwise idle, and the graphics queue has ~2.5 ms of gaps per frame between
//!   lists (dev1 `report.json`, "between lists").
//! - On the graphics queue the generation stands between the title's frame N and frame N+1 (the
//!   evaluation list follows frame N's lists); here only the copy of the title's picture stays
//!   there and the passes run while frame N+1 is drawn.
//!
//! What it saves is not known before a run: the counters (`crate::dlssfg` boundary line) say
//! whether the generation was done by the next present and how the pacer's anchor waited.
//!
//! # Ownership (every change of queue is a fence wait; states legal on each queue)
//!
//! One evaluation becomes three lists ([`plan`]):
//! 1. `GRAPHICS` (our fence, value v1, after the usual wait on the present queue's last list):
//!    the title's picture copied into the kept picture; kept `COPY_DEST → NON_PIXEL_SHADER_RESOURCE`,
//!    the generated pictures `PICTURE_REST → UNORDERED_ACCESS`, the history picture (MVFG reuse)
//!    `PICTURE_REST → NON_PIXEL_SHADER_RESOURCE`. `PICTURE_REST` has `PIXEL_SHADER_RESOURCE`, which a
//!    compute list may not move from or to: every such move is on a direct queue.
//! 2. compute queue (waits for v1 on our fence; signals its own fence, value c): `mvfg::Context::generate`,
//!    which only moves between `UNORDERED_ACCESS`, `NON_PIXEL_SHADER_RESOURCE`, `COPY_SOURCE` and `COPY_DEST`.
//! 3. the present queue (waits for c; signals our fence, v3): the moves back to `PICTURE_REST`.
//!    Our fence's v3 therefore means the generation has run: every hold, list reuse, retirement,
//!    pacer anchor and drain that reads our fence covers the compute list. Every later list that
//!    signals our fence waits for v3 first (shows wait for the evaluation; the next evaluation on
//!    `GRAPHICS` waits for the present queue's last list), so our fence never goes back.
//!
//! If step 3 cannot be submitted on the present queue, `GRAPHICS` waits for c and records it
//! (correct, and only then serial). If the compute queue's signal fails after it ran, nothing
//! more is submitted (quarantine) and [`Async::drain`] waits for the queue with a fence of its own;
//! the opt-in is then off for the run ([`disable`]).

use std::sync::atomic::{AtomicBool, AtomicU64, Ordering::Relaxed};

use windows::Win32::Graphics::Direct3D12::{
    D3D12_COMMAND_LIST_TYPE_COMPUTE, D3D12_COMMAND_QUEUE_DESC, D3D12_FENCE_FLAG_NONE, D3D12_RESOURCE_STATE_COPY_DEST,
    D3D12_RESOURCE_STATE_NON_PIXEL_SHADER_RESOURCE, D3D12_RESOURCE_STATE_UNORDERED_ACCESS, D3D12_RESOURCE_STATES,
    ID3D12CommandAllocator, ID3D12CommandList, ID3D12CommandQueue, ID3D12Device, ID3D12Fence,
    ID3D12GraphicsCommandList,
};
use windows::core::Interface;
#[cfg(test)]
use windows::Win32::Graphics::Direct3D12::{D3D12_RESOURCE_STATE_COPY_SOURCE, D3D12_RESOURCE_STATE_PIXEL_SHADER_RESOURCE};

fn parse(value: Option<&str>) -> bool {
    value.is_some_and(|v| matches!(v.trim().to_ascii_lowercase().as_str(), "1" | "on" | "true" | "yes"))
}

static DISABLED: AtomicBool = AtomicBool::new(false);

/// Whether the opt-in is on for this run (and not turned off by a failure, [`disable`]).
pub(super) fn enabled() -> bool {
    static ON: std::sync::OnceLock<bool> = std::sync::OnceLock::new();
    *ON.get_or_init(|| {
        let on = parse(std::env::var("LARP_U6_MVFG_ASYNC").ok().as_deref());
        if on {
            tracing::info!("MVFG frame generation: generation on a compute queue of its own (LARP_U6_MVFG_ASYNC=1)");
        }
        on
    }) && !DISABLED.load(Relaxed)
}

/// Turns the opt-in off for the rest of the run; the graphics queue's path runs from then on.
pub(super) fn disable(why: &str) {
    if !DISABLED.swap(true, Relaxed) {
        tracing::warn!("MVFG frame generation: the compute queue's path is off for this run ({why}); the graphics queue generates");
    }
}

/// Why an evaluation takes the graphics queue's path although the opt-in is on.
#[derive(Clone, Copy, PartialEq, Eq, Debug)]
pub(super) enum Stay {
    NotMvfg = 0,
    /// No present queue, or its fallback to `GRAPHICS`: step 3 would make `GRAPHICS` wait for the generation.
    NoPresentQueue = 1,
    /// Frame Warp prepares on the evaluation's list and reads its pictures there.
    Warp = 2,
    /// The feature is made in this evaluation (its making stays where it was).
    NewFeature = 3,
    /// A picture without the interface is bound to the evaluation (not MVFG's normal path).
    Hudless = 4,
    /// Nothing generated this frame (count 0).
    NoOutputs = 5,
    /// The compute queue could not be made.
    NoQueue = 6,
}
pub(super) const STAYS: usize = 7;

/// [`Stay`], if the evaluation stays on the graphics queue; `None`: the compute queue's path.
pub(super) fn stay(mvfg: bool, present_queue: bool, warp: bool, new_feature: bool, hudless: bool, each: u32) -> Option<Stay> {
    if !mvfg {
        Some(Stay::NotMvfg)
    } else if !present_queue {
        Some(Stay::NoPresentQueue)
    } else if warp {
        Some(Stay::Warp)
    } else if new_feature {
        Some(Stay::NewFeature)
    } else if hudless {
        Some(Stay::Hudless)
    } else if each == 0 {
        Some(Stay::NoOutputs)
    } else {
        None
    }
}

/// The queues of the three lists ([`plan`]).
#[derive(Clone, Copy, PartialEq, Eq, Debug)]
pub(super) enum Queue {
    Graphics,
    Present,
}

/// What a picture is to the evaluation.
#[derive(Clone, Copy, PartialEq, Eq, Debug)]
pub(super) enum Role {
    Kept,
    Generated,
    History,
}

/// One state move: on which queue, of what, from and to.
pub(super) type Move = (Queue, Role, D3D12_RESOURCE_STATES, D3D12_RESOURCE_STATES);

/// The state the evaluation's pictures rest in between lists (`crate::dlssfg::PICTURE_REST`).
const REST: D3D12_RESOURCE_STATES = super::PICTURE_REST;
const SRV: D3D12_RESOURCE_STATES = D3D12_RESOURCE_STATE_NON_PIXEL_SHADER_RESOURCE;
const UAV: D3D12_RESOURCE_STATES = D3D12_RESOURCE_STATE_UNORDERED_ACCESS;

/// The moves of one evaluation on the compute queue's path, in order (the kept picture's
/// `REST → COPY_DEST` and copy stay as on the graphics queue's path, before these).
pub(super) fn plan(history: bool) -> impl Iterator<Item = Move> {
    [
        (Queue::Graphics, Role::Kept, D3D12_RESOURCE_STATE_COPY_DEST, SRV),
        (Queue::Graphics, Role::Generated, REST, UAV),
        (Queue::Graphics, Role::History, REST, SRV),
        (Queue::Present, Role::Generated, UAV, REST),
        (Queue::Present, Role::Kept, SRV, REST),
        (Queue::Present, Role::History, SRV, REST),
    ].into_iter().filter(move |step| history || step.1 != Role::History)
}

/// Whether a compute list may move a resource from or to `state` (D3D12: no graphics-stage states).
#[cfg(test)]
pub(super) fn compute_may(state: D3D12_RESOURCE_STATES) -> bool {
    const ALLOWED: i32 = D3D12_RESOURCE_STATE_UNORDERED_ACCESS.0
        | D3D12_RESOURCE_STATE_NON_PIXEL_SHADER_RESOURCE.0
        | D3D12_RESOURCE_STATE_COPY_SOURCE.0
        | D3D12_RESOURCE_STATE_COPY_DEST.0;
    state.0 & !ALLOWED == 0
}

// Counters (read by the boundary line, only with the opt-in or diagnostics).
pub(super) static RUNS: AtomicU64 = AtomicU64::new(0);
pub(super) static STAYED: [AtomicU64; STAYS] = [const { AtomicU64::new(0) }; STAYS];
/// Step 3 recorded on `GRAPHICS` (the present queue's submission failed).
pub(super) static FIXUP_ON_GRAPHICS: AtomicU64 = AtomicU64::new(0);
/// At the next evaluation: `[generation had run, still running]`.
pub(super) static DONE_BY_NEXT: [AtomicU64; 2] = [const { AtomicU64::new(0) }; 2];

pub(super) fn stayed(why: Stay) {
    STAYED[why as usize].fetch_add(1, Relaxed);
}

struct OwnList {
    allocator: ID3D12CommandAllocator,
    list: ID3D12GraphicsCommandList,
    sent: u64,
}

/// What [`Async::run`] did.
#[derive(Clone, Copy, PartialEq, Eq, Debug)]
pub(super) enum Ran {
    /// Run, its fence value.
    Submitted(u64),
    /// Nothing submitted (nothing ran).
    NotSubmitted,
    /// Run, but the signal behind it failed: untracked until [`Async::drain`].
    SignalFailed,
}

/// The compute queue, its fence and its lists.
pub(super) struct Async {
    queue: ID3D12CommandQueue,
    fence: ID3D12Fence,
    sent: u64,
    lists: Vec<OwnList>,
    quarantined: Vec<OwnList>,
    drain_fence: ID3D12Fence,
    drain_sent: u64,
}

// SAFETY: free-threaded D3D12 objects, used under `crate::dlssfg`'s presenting lock.
unsafe impl Send for Async {}

impl Async {
    pub(super) fn new(device: &ID3D12Device) -> Option<Async> {
        // SAFETY: plain object creation.
        unsafe {
            let queue: ID3D12CommandQueue = device
                .CreateCommandQueue(&D3D12_COMMAND_QUEUE_DESC { Type: D3D12_COMMAND_LIST_TYPE_COMPUTE, ..Default::default() })
                .ok()?;
            let fence = device.CreateFence::<ID3D12Fence>(0, D3D12_FENCE_FLAG_NONE).ok()?;
            let drain_fence = device.CreateFence::<ID3D12Fence>(0, D3D12_FENCE_FLAG_NONE).ok()?;
            crate::host::name(&queue, || "MVFG compute queue (LARP_U6_MVFG_ASYNC)".to_owned());
            Some(Async { queue, fence, sent: 0, lists: Vec::new(), quarantined: Vec::new(), drain_fence, drain_sent: 0 })
        }
    }

    pub(super) fn fence(&self) -> &ID3D12Fence {
        &self.fence
    }

    /// The value signalled behind the last list submitted (0: none).
    pub(super) fn sent(&self) -> u64 {
        self.sent
    }

    pub(super) fn completed(&self) -> u64 {
        // SAFETY: our fence.
        unsafe { self.fence.GetCompletedValue() }
    }

    /// Records with `record` into an idle list of ours, waits on this queue for `wait` (a fence
    /// and value), runs it and signals our fence behind it.
    pub(super) fn run(
        &mut self,
        device: &ID3D12Device,
        wait: (&ID3D12Fence, u64),
        record: impl FnOnce(&ID3D12GraphicsCommandList) -> bool,
    ) -> Ran {
        let finished = self.completed();
        if finished == u64::MAX {
            return Ran::NotSubmitted;
        }
        let index = match self.lists.iter().position(|l| l.sent <= finished) {
            Some(i) => i,
            None => {
                // SAFETY: plain object creation; the list is closed before use.
                let made = unsafe {
                    (|| -> windows::core::Result<OwnList> {
                        let allocator: ID3D12CommandAllocator = device.CreateCommandAllocator(D3D12_COMMAND_LIST_TYPE_COMPUTE)?;
                        let list: ID3D12GraphicsCommandList =
                            device.CreateCommandList(0, D3D12_COMMAND_LIST_TYPE_COMPUTE, &allocator, None)?;
                        list.Close()?;
                        Ok(OwnList { allocator, list, sent: 0 })
                    })()
                };
                match made {
                    Ok(list) => {
                        self.lists.push(list);
                        self.lists.len() - 1
                    }
                    Err(_) => return Ran::NotSubmitted,
                }
            }
        };
        let next = self.sent + 1;
        // SAFETY: the list's last run has finished (`sent <= finished`); it is closed before it runs;
        // the cast happens before the submission so a failure leaves nothing submitted.
        let prepared = unsafe {
            let own = &mut self.lists[index];
            (|| -> windows::core::Result<Option<ID3D12CommandList>> {
                own.allocator.Reset()?;
                own.list.Reset(&own.allocator, None)?;
                let submit = record(&own.list);
                own.list.Close()?;
                if !submit {
                    return Ok(None);
                }
                let cmd: ID3D12CommandList = own.list.cast()?;
                self.queue.Wait(wait.0, wait.1)?;
                Ok(Some(cmd))
            })()
        };
        let Ok(Some(cmd)) = prepared else { return Ran::NotSubmitted };
        // SAFETY: a closed list of the queue's type; its resources are held by the caller until our
        // fence (and the caller's, behind it) passes.
        let signalled = unsafe {
            if crate::residency::execute(&self.queue, &[Some(cmd)]).is_err() {
                return Ran::NotSubmitted;
            }
            self.queue.Signal(&self.fence, next)
        };
        match signalled {
            Ok(()) => {
                self.sent = next;
                self.lists[index].sent = next;
                RUNS.fetch_add(1, Relaxed);
                Ran::Submitted(next)
            }
            Err(_) => {
                let bad = self.lists.swap_remove(index);
                self.quarantined.push(bad);
                Ran::SignalFailed
            }
        }
    }

    /// Waits (up to two seconds) until everything submitted here has run, through a fence only
    /// this queue signals now (so an untracked list after a failed signal is covered too).
    pub(super) fn drain(&mut self) -> crate::present_queue::DrainOutcome {
        use crate::present_queue::classify_drain;
        let target = self.drain_sent + 1;
        // SAFETY: our queue and fence.
        let signalled = unsafe { self.queue.Signal(&self.drain_fence, target) }.is_ok();
        if !signalled {
            // SAFETY: our fence.
            return classify_drain(false, unsafe { self.drain_fence.GetCompletedValue() }, target);
        }
        self.drain_sent = target;
        let until = std::time::Instant::now() + std::time::Duration::from_secs(2);
        // SAFETY: our fence.
        let mut done = unsafe { self.drain_fence.GetCompletedValue() };
        while done != u64::MAX && done < target && std::time::Instant::now() < until {
            std::thread::sleep(std::time::Duration::from_micros(200));
            // SAFETY: our fence.
            done = unsafe { self.drain_fence.GetCompletedValue() };
        }
        let outcome = classify_drain(true, done, target);
        if outcome == crate::present_queue::DrainOutcome::Drained {
            self.quarantined.clear();
        }
        outcome
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn the_opt_in_is_explicit() {
        assert!(!parse(None) && !parse(Some("")) && !parse(Some("0")) && !parse(Some("off")));
        assert!(parse(Some("1")) && parse(Some(" On ")) && parse(Some("yes")));
    }

    #[test]
    fn only_normal_mvfg_with_a_present_queue_goes_to_the_compute_queue() {
        assert_eq!(stay(true, true, false, false, false, 1), None);
        assert_eq!(stay(true, true, false, false, false, 5), None, ">2x");
        assert_eq!(stay(false, true, false, false, false, 1), Some(Stay::NotMvfg));
        assert_eq!(stay(true, false, false, false, false, 1), Some(Stay::NoPresentQueue));
        assert_eq!(stay(true, true, true, false, false, 1), Some(Stay::Warp));
        assert_eq!(stay(true, true, false, true, false, 1), Some(Stay::NewFeature));
        assert_eq!(stay(true, true, false, false, true, 1), Some(Stay::Hudless));
        assert_eq!(stay(true, true, false, false, false, 0), Some(Stay::NoOutputs));
        assert_eq!(STAYED.len(), Stay::NoQueue as usize + 1);
    }

    /// Every picture ends where it began, every move on the compute queue is one a compute list
    /// may make (there are none: the generation's own moves are checked below), and each role's
    /// moves chain (each starts where the one before ended).
    #[test]
    fn the_plan_returns_every_picture_to_rest_and_keeps_graphics_states_off_the_compute_queue() {
        const COPY_DEST: D3D12_RESOURCE_STATES = D3D12_RESOURCE_STATE_COPY_DEST;
        for history in [false, true] {
            let moves: Vec<_> = plan(history).collect();
            for role in [Role::Kept, Role::Generated, Role::History] {
                let of: Vec<_> = moves.iter().filter(|m| m.1 == role).collect();
                if role == Role::History && !history {
                    assert!(of.is_empty());
                    continue;
                }
                // Kept starts after its copy (COPY_DEST), the others at rest.
                let start = if role == Role::Kept { COPY_DEST } else { REST };
                assert_eq!(of.first().unwrap().2, start, "{role:?}");
                assert_eq!(of.last().unwrap().3, REST, "{role:?}");
                for pair in of.windows(2) {
                    assert_eq!(pair[0].3, pair[1].2, "{role:?}");
                }
                // Between the graphics part and the present queue's part the picture is in a
                // state the compute queue may use as the generation needs it.
                let between = of.iter().find(|m| m.0 == Queue::Graphics).unwrap().3;
                assert!(compute_may(between), "{role:?}");
            }
            for m in &moves {
                // Moves from or to the rest state (pixel-shader read) are on direct queues only.
                if m.2 == REST || m.3 == REST {
                    assert!(!compute_may(REST));
                    assert!(matches!(m.0, Queue::Graphics | Queue::Present));
                }
            }
        }
        // The generation's own moves (`mvfg::Context::generate`) are all compute-legal.
        for s in [UAV, SRV, D3D12_RESOURCE_STATE_COPY_SOURCE, COPY_DEST] {
            assert!(compute_may(s));
        }
        assert!(!compute_may(D3D12_RESOURCE_STATE_PIXEL_SHADER_RESOURCE));
    }
}
