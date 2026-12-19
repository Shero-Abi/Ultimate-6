//! R8-16k: the fed heap's copies of a copy batch as one compute scatter
//! (`LARP_U6_COPY_SCATTER=1`; off by default; `LARP_U6_COPY_SCATTER_MIN`, default 256 copies).
//!
//! Today every fed-heap copy is one `CopyBufferRegion` on the copy queue: 5 300–9 000 a frame,
//! ≈ 0,45 µs of CPU each with the driver (R8-16j). Here the fed-heap part of a batch goes as a
//! table (three dwords per entry: source dword, destination dword, dwords) and a few dispatches of
//! [`SHADER`] on a compute queue of its own: one dispatch per (layer, upload buffer).
//!
//! Exactness:
//! - Only batches whose fed-heap copies all have offsets and lengths that are multiples of 4, are
//!   not empty, go to one destination (the fed heap buffer, made with unordered access) and lie
//!   inside their buffers. Anything else goes to the copy queue as before (counted by reason).
//! - Overlaps: the copies are planned as layers ([`super::copy_plan::layers`]): the same copies as
//!   today are kept (one all of whose bytes later ones write is left out), two copies that meet are
//!   in different layers in their order, the copies of one layer are disjoint. One dispatch writes
//!   disjoint dwords; a UAV barrier *on the fed heap buffer only* separates the layers. Every byte
//!   gets its last writer's bytes; no byte outside the copies is written (no gap is filled, no
//!   read-modify-write).
//!
//! Synchronisation, no gap and no extra wait on a host queue:
//! - The scatter queue signals its own fence behind each batch. Before the copy queue's fence is
//!   signalled ([`super::Host::signal_copies`], which every host submission's wait for the copy
//!   queue goes through), the copy queue waits for the scatter fence ([`before_copy_signal`]): a
//!   host queue's wait for the copy queue covers the scatters as it covers the copies, and the
//!   host queues wait for nothing new. The submission whose preparation sent the batch waits so;
//!   it lands only after the scatter ran, so the upload pieces retired with it and the table and
//!   lists (recycled by the scatter fence) live long enough.
//! - The fed heap's bytes stay in order across engines: fed-heap copies sent on the copy queue
//!   after a scatter go behind it (copy queue waits for the scatter fence, [`heap_via_copy`]); a
//!   scatter after fed-heap copies on the copy queue goes behind them (the copy fence signalled,
//!   the scatter queue waits for it). Only at such a switch; counted.
//! - Writes of the card to the fed heap race the copy queue today exactly as they race the scatter
//!   queue (R8-17e); nothing changes there. Buffers are used from the common state on every queue
//!   (implicit promotion to unordered access, decay at the end of the call), as the copy queue uses
//!   it for copies.
//! - No CPU read-back, no CPU wait: fences are only queried; a full table ring or list pool sends
//!   the batch to the copy queue.

use std::collections::VecDeque;
use std::sync::atomic::{AtomicU64, Ordering::Relaxed};
use std::sync::{Mutex, OnceLock};

use windows::Win32::Graphics::Direct3D12::*;
use windows::core::Interface;

use super::{CopyClass, CopyRef, Host};

/// The shader (structured buffers of dwords, root descriptors; FXC `cs_5_1`).
pub(super) const SHADER: &str = include_str!("scatter.hlsl");

/// An entry's most dwords: a long copy is cut into entries of this size, one group each.
pub(super) const ENTRY_DWORDS: u32 = 1024;
/// The groups of one dispatch on X (the rest on Y).
const GROUPS_X: u32 = 65535;
/// The table ring: upload memory for the entries of the batches in flight.
const RING_BYTES: u64 = 4 << 20;
/// Allocation granularity in the ring (root descriptor addresses stay aligned).
const RING_ALIGN: u64 = 256;
/// Most command lists (with their allocators) of the scatter queue.
const MOST_LISTS: usize = 16;

fn parse_on(value: Option<&str>) -> bool {
    value.is_some_and(|v| matches!(v.trim().to_ascii_lowercase().as_str(), "1" | "on" | "true" | "yes"))
}

fn parse_min(value: Option<&str>) -> usize {
    value.and_then(|v| v.trim().parse().ok()).unwrap_or(256)
}

/// Whether the scatter is on (`LARP_U6_COPY_SCATTER=1`; not with `LARP_PRECISE_COPY_WAIT`, whose
/// per-copy waits are not kept for scattered copies).
pub(super) fn enabled() -> bool {
    static ON: OnceLock<bool> = OnceLock::new();
    *ON.get_or_init(|| {
        let asked = parse_on(std::env::var("LARP_U6_COPY_SCATTER").ok().as_deref());
        let on = asked && !crate::perf_flags::precise_copy_wait();
        if asked {
            tracing::info!(
                on,
                min = min_copies(),
                "copy queue: the fed heap's copies of a batch as a compute scatter (LARP_U6_COPY_SCATTER=1; off with \
                 LARP_PRECISE_COPY_WAIT)"
            );
        }
        on
    })
}

/// The fewest fed-heap copies a batch scatters (`LARP_U6_COPY_SCATTER_MIN`, default 256).
fn min_copies() -> usize {
    static MIN: OnceLock<usize> = OnceLock::new();
    *MIN.get_or_init(|| parse_min(std::env::var("LARP_U6_COPY_SCATTER_MIN").ok().as_deref()))
}

/// Why a batch's fed-heap copies went to the copy queue.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub(super) enum Why {
    Few = 0,
    Unaligned = 1,
    Empty = 2,
    Destinations = 3,
    Range = 4,
    NotUnordered = 5,
    Ring = 6,
    Lists = 7,
    Setup = 8,
    Recording = 9,
}
const WHYS: usize = 10;

/// One fed-heap copy as the plan sees it: destination and source (raw pointers), offsets, bytes.
#[derive(Clone, Copy, Debug)]
pub(super) struct Piece {
    pub(super) to: usize,
    pub(super) from: usize,
    pub(super) at: u64,
    pub(super) offset: u64,
    pub(super) len: u64,
}

/// A dispatch: the entries `[first, first + count)` of the table, read from the upload buffer of
/// piece `rep`, in layer `layer`.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub(super) struct Group {
    pub(super) layer: u32,
    pub(super) rep: usize,
    pub(super) first: u32,
    pub(super) count: u32,
}

#[derive(Debug, Default)]
pub(super) struct Plan {
    pub(super) entries: Vec<[u32; 3]>,
    pub(super) groups: Vec<Group>,
    pub(super) layers: u32,
}

/// The plan of a batch's fed-heap pieces, or why they cannot be scattered.
pub(super) fn plan(pieces: &[Piece]) -> Result<Plan, Why> {
    let Some(first) = pieces.first() else { return Ok(Plan::default()) };
    for p in pieces {
        if p.len == 0 {
            return Err(Why::Empty);
        }
        if (p.at | p.offset | p.len) & 3 != 0 {
            return Err(Why::Unaligned);
        }
        if p.to != first.to {
            return Err(Why::Destinations);
        }
        let dwords = |bytes: u64| bytes / 4 <= u64::from(u32::MAX);
        if !dwords(p.at.saturating_add(p.len)) || !dwords(p.offset.saturating_add(p.len)) {
            return Err(Why::Range);
        }
    }
    let runs = super::copy_plan::layers(pieces.len(), |i| (pieces[i].to, pieces[i].at, pieces[i].len)).ok_or(Why::Empty)?;
    let mut order: Vec<(u32, usize, usize)> = Vec::with_capacity(pieces.len());
    for (layer, run) in runs.iter().enumerate() {
        order.extend(run.iter().map(|&i| (layer as u32, pieces[i].from, i)));
    }
    order.sort_unstable();
    let mut out = Plan { layers: runs.len() as u32, ..Plan::default() };
    out.entries.reserve(order.len() + order.len() / 2);
    for &(layer, from, i) in &order {
        let p = pieces[i];
        let start = out.entries.len() as u32;
        let (src, dst, mut left) = ((p.offset / 4) as u32, (p.at / 4) as u32, (p.len / 4) as u32);
        let mut k = 0u32;
        while left > 0 {
            let n = left.min(ENTRY_DWORDS);
            out.entries.push([src + k, dst + k, n]);
            k += n;
            left -= n;
        }
        let added = out.entries.len() as u32 - start;
        match out.groups.last_mut() {
            Some(g) if g.layer == layer && pieces[g.rep].from == from => g.count += added,
            _ => out.groups.push(Group { layer, rep: i, first: start, count: added }),
        }
    }
    Ok(out)
}

/// A dispatch's groups on X and Y for `count` entries.
pub(super) fn dispatch_size(count: u32) -> (u32, u32) {
    (count.min(GROUPS_X), count.div_ceil(GROUPS_X))
}

/// Upload memory for tables, reused once the scatter fence passes a batch's value.
#[derive(Debug)]
pub(super) struct Ring {
    size: u64,
    head: u64,
    /// (fence value, start, end) of the batches in flight, oldest first.
    live: VecDeque<(u64, u64, u64)>,
}

impl Ring {
    pub(super) fn new(size: u64) -> Self {
        Self { size, head: 0, live: VecDeque::new() }
    }

    /// Lets go of the batches the fence has passed (`completed`).
    pub(super) fn reclaim(&mut self, completed: u64) {
        while self.live.front().is_some_and(|&(v, ..)| v <= completed) {
            self.live.pop_front();
        }
    }

    /// Where `len` bytes fit (not yet taken: [`Ring::commit`]), or `None` (full).
    pub(super) fn alloc(&mut self, len: u64) -> Option<u64> {
        let len = len.max(1).next_multiple_of(RING_ALIGN);
        let Some(&(_, tail, _)) = self.live.front() else {
            self.head = 0;
            return (len <= self.size).then_some(0);
        };
        if self.head >= tail {
            // In use: [tail, head). Free: [head, size) and [0, tail).
            if self.head + len <= self.size {
                return Some(self.head);
            }
            // Strictly below the tail, so that head == tail never means both full and empty.
            (len < tail).then_some(0)
        } else {
            // In use: [tail, size) and [0, head). Free: [head, tail).
            (self.head + len < tail).then_some(self.head)
        }
    }

    /// `len` bytes at `start` (from [`Ring::alloc`]) are the batch of fence value `value`.
    pub(super) fn commit(&mut self, value: u64, start: u64, len: u64) {
        let end = start + len.max(1).next_multiple_of(RING_ALIGN);
        self.head = end;
        self.live.push_back((value, start, end));
    }
}

/// The order of the fed heap's bytes across the copy queue and the scatter queue.
#[derive(Debug, Default)]
pub(super) struct Order {
    /// The scatter fence value behind the last scatter.
    scattered: u64,
    /// The highest scatter value the copy queue was told to wait for.
    copy_waited: u64,
    /// Fed-heap copies went on the copy queue since the scatter queue last waited for it.
    heap_on_copy: bool,
}

impl Order {
    /// Before the copy queue takes fed-heap copies or signals its fence: the scatter value it
    /// must wait for first, if any (then counted as waited).
    pub(super) fn copy_needs(&mut self) -> Option<u64> {
        (self.scattered > self.copy_waited).then(|| {
            self.copy_waited = self.scattered;
            self.scattered
        })
    }

    pub(super) fn heap_sent_on_copy(&mut self) {
        self.heap_on_copy = true;
    }

    /// Before a scatter: whether the scatter queue must wait for the copy queue.
    pub(super) fn scatter_needs_copy(&mut self) -> bool {
        std::mem::take(&mut self.heap_on_copy)
    }

    pub(super) fn scattered(&mut self, value: u64) {
        self.scattered = self.scattered.max(value);
    }
}

static ORDER: Mutex<Order> = Mutex::new(Order { scattered: 0, copy_waited: 0, heap_on_copy: false });
/// The scatter fence, once the scatter's objects were made.
static FENCE: OnceLock<ID3D12Fence> = OnceLock::new();

struct Slot {
    allocator: ID3D12CommandAllocator,
    list: ID3D12GraphicsCommandList,
    value: u64,
}

struct State {
    queue: ID3D12CommandQueue,
    fence: ID3D12Fence,
    value: u64,
    root: ID3D12RootSignature,
    pso: ID3D12PipelineState,
    ring_buffer: ID3D12Resource,
    ring_data: *mut u8,
    ring: Ring,
    slots: Vec<Slot>,
}

// SAFETY: D3D12 objects are free-threaded; the ring's mapping is written only under `STATE`.
unsafe impl Send for State {}

static STATE: Mutex<Option<Result<State, ()>>> = Mutex::new(None);

fn make(host: &Host) -> windows::core::Result<State> {
    use windows::Win32::Graphics::Direct3D::Fxc::D3DCompile;
    use windows::Win32::Graphics::Direct3D::ID3DBlob;
    let mut code: Option<ID3DBlob> = None;
    let mut errors: Option<ID3DBlob> = None;
    // SAFETY: the source and names live through the call; the out pointers are ours.
    let compiled = unsafe {
        D3DCompile(
            SHADER.as_ptr().cast(),
            SHADER.len(),
            windows::core::s!("fed heap scatter"),
            None,
            None,
            windows::core::s!("main"),
            windows::core::s!("cs_5_1"),
            0,
            0,
            &mut code,
            Some(&mut errors),
        )
    };
    if let Err(e) = compiled {
        if let Some(errors) = errors {
            // SAFETY: the blob's own bytes.
            let text = unsafe { std::slice::from_raw_parts(errors.GetBufferPointer().cast::<u8>(), errors.GetBufferSize()) };
            tracing::warn!("copy scatter: its shader did not compile: {}", String::from_utf8_lossy(text));
        }
        return Err(e);
    }
    let code = code.ok_or_else(windows::core::Error::empty)?;
    let root = super::root_signature_from_params(
        &host.device,
        &[
            super::root_param_constants(0, 2),
            super::root_param_descriptor(D3D12_ROOT_PARAMETER_TYPE_SRV, 0),
            super::root_param_descriptor(D3D12_ROOT_PARAMETER_TYPE_SRV, 1),
            super::root_param_descriptor(D3D12_ROOT_PARAMETER_TYPE_UAV, 0),
        ],
    )?;
    let (ring_buffer, ring_data) =
        host.upload_buffer(crate::hostmem::Pool::Upload, RING_BYTES).ok_or_else(windows::core::Error::empty)?;
    super::name(&ring_buffer, || "fed heap scatter tables".into());
    // SAFETY: the blob's own bytes; plain creations.
    unsafe {
        let bytes = std::slice::from_raw_parts(code.GetBufferPointer().cast::<u8>(), code.GetBufferSize());
        let pso: ID3D12PipelineState = host.device.CreateComputePipelineState(&D3D12_COMPUTE_PIPELINE_STATE_DESC {
            pRootSignature: std::mem::transmute_copy(&root),
            CS: D3D12_SHADER_BYTECODE { pShaderBytecode: bytes.as_ptr().cast(), BytecodeLength: bytes.len() },
            ..Default::default()
        })?;
        let queue: ID3D12CommandQueue = host.device.CreateCommandQueue(&D3D12_COMMAND_QUEUE_DESC {
            Type: D3D12_COMMAND_LIST_TYPE_COMPUTE,
            ..Default::default()
        })?;
        let fence: ID3D12Fence = host.device.CreateFence(0, D3D12_FENCE_FLAG_NONE)?;
        let _ = FENCE.set(fence.clone());
        Ok(State {
            queue,
            fence,
            value: 0,
            root,
            pso,
            ring_buffer,
            ring_data,
            ring: Ring::new(RING_BYTES),
            slots: Vec::new(),
        })
    }
}

impl State {
    /// A list open on an allocator whose last batch the fence has passed (or a new one).
    fn slot(&mut self, device: &ID3D12Device, completed: u64) -> Option<usize> {
        if let Some(i) = self.slots.iter().position(|s| s.value <= completed) {
            let s = &self.slots[i];
            // SAFETY: the allocator's last list ran (the fence passed it); the list is closed.
            let opened = unsafe { s.allocator.Reset().and_then(|()| s.list.Reset(&s.allocator, &self.pso)) };
            return opened.is_ok().then_some(i);
        }
        if self.slots.len() >= MOST_LISTS {
            return None;
        }
        // SAFETY: plain creations; the list is made open.
        let made = unsafe {
            device.CreateCommandAllocator::<ID3D12CommandAllocator>(D3D12_COMMAND_LIST_TYPE_COMPUTE).and_then(|allocator| {
                device
                    .CreateCommandList::<_, _, ID3D12GraphicsCommandList>(0, D3D12_COMMAND_LIST_TYPE_COMPUTE, &allocator, &self.pso)
                    .map(|list| (allocator, list))
            })
        };
        let (allocator, list) = made.ok()?;
        self.slots.push(Slot { allocator, list, value: 0 });
        Some(self.slots.len() - 1)
    }

    /// The bytes of destination `to` if it was made with unordered access. Asked every batch (one
    /// query): a buffer let go of and another made at the same address must not pass on its say.
    fn unordered(&self, to: &ID3D12Resource) -> Option<u64> {
        // SAFETY: a plain query.
        let desc = unsafe { to.GetDesc() };
        desc.Flags.contains(D3D12_RESOURCE_FLAG_ALLOW_UNORDERED_ACCESS).then_some(desc.Width)
    }
}

/// What [`send`] did with a batch.
pub(super) enum Taken<'a> {
    /// No fed-heap copy in the batch.
    NoHeap,
    /// The fed-heap copies were scattered; these others are left for the copy queue.
    Rest(Vec<CopyRef<'a>>),
    /// Every copy was scattered.
    All,
    /// The fed-heap copies go to the copy queue (reason counted).
    Copy,
}

/// The fed-heap copies of batch `copies` (sent ahead of submission `number`) as a scatter, if
/// they qualify.
pub(super) fn send<'a>(host: &Host, number: u64, copies: &[CopyRef<'a>]) -> Taken<'a> {
    send_with(host, number, copies, min_copies())
}

/// [send] with the threshold min (the hardware test asks for 0).
pub(super) fn send_with<'a>(host: &Host, number: u64, copies: &[CopyRef<'a>], min: usize) -> Taken<'a> {
    let _ = number;
    let started = std::time::Instant::now();
    let heap: Vec<usize> = (0..copies.len()).filter(|&i| matches!(copies[i].class, CopyClass::Heap)).collect();
    if heap.is_empty() {
        return Taken::NoHeap;
    }
    if heap.len() < min {
        return refused(Why::Few);
    }
    let pieces: Vec<Piece> = heap
        .iter()
        .map(|&i| {
            let c = &copies[i];
            Piece { to: c.to.as_raw() as usize, from: c.from.as_raw() as usize, at: c.at, offset: c.offset, len: c.len }
        })
        .collect();
    let plan = match plan(&pieces) {
        Ok(plan) => plan,
        Err(why) => return refused(why),
    };
    // Every caller holds the submission lock (as for the copy queue); a second thread here would
    // break the fed heap's order between the engines (ORDER), so it is counted where seen.
    let mut guard = match STATE.try_lock() {
        Ok(guard) => guard,
        Err(std::sync::TryLockError::Poisoned(e)) => e.into_inner(),
        Err(std::sync::TryLockError::WouldBlock) => {
            CONTENDED.fetch_add(1, Relaxed);
            STATE.lock().unwrap_or_else(|e| e.into_inner())
        }
    };
    let state = match guard.get_or_insert_with(|| {
        make(host).map_err(|e| tracing::warn!(error = %e, "copy scatter: not made, the fed heap's copies stay on the copy queue"))
    }) {
        Ok(state) => state,
        Err(()) => return refused(Why::Setup),
    };
    let dst = copies[heap[0]].to;
    let Some(dst_bytes) = state.unordered(dst) else { return refused(Why::NotUnordered) };
    if pieces.iter().any(|p| p.at + p.len > dst_bytes) {
        return refused(Why::Range);
    }
    // Root descriptors are not bounds-checked: every read must lie inside its upload buffer.
    let mut widths: Vec<(usize, u64)> = Vec::new();
    for (k, p) in pieces.iter().enumerate() {
        let width = match widths.iter().find(|(from, _)| *from == p.from) {
            Some(&(_, width)) => width,
            None => {
                // SAFETY: a plain query.
                let width = unsafe { copies[heap[k]].from.GetDesc() }.Width;
                widths.push((p.from, width));
                width
            }
        };
        if p.offset + p.len > width {
            return refused(Why::Range);
        }
    }
    // SAFETY: a plain query.
    let completed = unsafe { state.fence.GetCompletedValue() };
    state.ring.reclaim(completed);
    let table_bytes = (plan.entries.len() * 12) as u64;
    let Some(at) = state.ring.alloc(table_bytes) else { return refused(Why::Ring) };
    let Some(slot) = state.slot(&host.device, completed) else { return refused(Why::Lists) };
    // SAFETY: `at..at + table_bytes` lies in the mapped ring and no batch in flight uses it.
    unsafe {
        std::ptr::copy_nonoverlapping(plan.entries.as_ptr().cast::<u8>(), state.ring_data.add(at as usize), table_bytes as usize);
    }
    let list = state.slots[slot].list.clone();
    // SAFETY: an open list of ours; live buffers (the fed heap buffer, the upload buffers retired
    // with submission `number`, which waits for the copy queue and so for this scatter; the ring);
    // root descriptors at their buffers' starts; every entry's dwords lie inside them (checked).
    let recorded = unsafe {
        (|| -> windows::core::Result<()> {
            list.SetComputeRootSignature(&state.root);
            list.SetPipelineState(&state.pso);
            list.SetComputeRootShaderResourceView(2, state.ring_buffer.GetGPUVirtualAddress() + at);
            list.SetComputeRootUnorderedAccessView(3, dst.GetGPUVirtualAddress());
            let mut layer = 0;
            for g in &plan.groups {
                if g.layer != layer {
                    layer = g.layer;
                    // The next layer's writes behind this one's, on the fed heap buffer only.
                    list.ResourceBarrier(&[D3D12_RESOURCE_BARRIER {
                        Type: D3D12_RESOURCE_BARRIER_TYPE_UAV,
                        Flags: D3D12_RESOURCE_BARRIER_FLAG_NONE,
                        Anonymous: D3D12_RESOURCE_BARRIER_0 {
                            UAV: std::mem::ManuallyDrop::new(D3D12_RESOURCE_UAV_BARRIER {
                                pResource: std::mem::transmute_copy(dst),
                            }),
                        },
                    }]);
                }
                let constants = [g.first, g.count];
                list.SetComputeRoot32BitConstants(0, 2, constants.as_ptr().cast(), 0);
                list.SetComputeRootShaderResourceView(1, copies[heap[g.rep]].from.GetGPUVirtualAddress());
                let (x, y) = dispatch_size(g.count);
                list.Dispatch(x, y, 1);
            }
            list.Close()
        })()
    };
    // Nothing of a list that is not sent reaches the card: the slot keeps its old value and is
    // reset before it is recorded again, the ring's bytes stay free (not committed).
    let cmd: Option<ID3D12CommandList> = recorded.ok().and_then(|()| list.cast().ok());
    let Some(cmd) = cmd else {
        // SAFETY: closing a list of ours that may be open.
        let _ = unsafe { list.Close() };
        return refused(Why::Recording);
    };
    // Behind fed-heap copies the copy queue took since the scatter queue last waited for it.
    let needs_copy = ORDER.lock().unwrap_or_else(|e| e.into_inner()).scatter_needs_copy();
    if needs_copy {
        let _ = host.signal_copies();
        let value = host.copy_sent.load(std::sync::atomic::Ordering::Acquire);
        // SAFETY: a plain query; our queue and the copy fence at a value signalled on the copy queue.
        if unsafe { host.copy_fence.GetCompletedValue() } < value {
            if let Err(e) = unsafe { state.queue.Wait(&host.copy_fence, value) } {
                super::fail(format_args!("the scatter queue could not be told to wait for the copy queue ({e})"));
            }
        }
        SWITCHES[0].fetch_add(1, Relaxed);
    }
    state.value += 1;
    let value = state.value;
    crate::submitzones::host(|| {
        // SAFETY: a closed list of the queue's type; our queue and fence.
        unsafe { super::execute_lists(&state.queue, &[Some(cmd.clone())]) };
        if let Err(e) = unsafe { state.queue.Signal(&state.fence, value) } {
            super::fail(format_args!("the scatter queue's fence could not be signalled ({e})"));
        }
    });
    state.ring.commit(value, at, table_bytes);
    state.slots[slot].value = value;
    ORDER.lock().unwrap_or_else(|e| e.into_inner()).scattered(value);
    // The next host submission's wait for the copy queue covers this (`before_copy_signal`).
    super::COPIES_UNSIGNALLED.store(true, Relaxed);
    drop(guard);
    COUNTS[0].fetch_add(1, Relaxed);
    COUNTS[1].fetch_add(heap.len() as u64, Relaxed);
    COUNTS[2].fetch_add(plan.groups.len() as u64, Relaxed);
    COUNTS[3].fetch_add(u64::from(plan.layers.saturating_sub(1)), Relaxed);
    COUNTS[4].fetch_add(pieces.iter().map(|p| p.len).sum::<u64>(), Relaxed);
    COUNTS[5].fetch_add(started.elapsed().as_nanos() as u64, Relaxed);
    report();
    if heap.len() == copies.len() {
        return Taken::All;
    }
    let rest = (0..copies.len())
        .filter(|&i| !matches!(copies[i].class, CopyClass::Heap))
        .map(|i| {
            let c = &copies[i];
            CopyRef { class: c.class, to: c.to, from: c.from, offset: c.offset, at: c.at, len: c.len, shadow: c.shadow }
        })
        .collect();
    Taken::Rest(rest)
}

fn refused<'a>(why: Why) -> Taken<'a> {
    REFUSED[why as usize].fetch_add(1, Relaxed);
    report();
    Taken::Copy
}

/// Fed-heap copies are about to go on the copy queue: behind every scatter so far, and the next
/// scatter behind them.
pub(super) fn heap_via_copy(host: &Host) {
    let mut order = ORDER.lock().unwrap_or_else(|e| e.into_inner());
    if let Some(value) = order.copy_needs() {
        copy_queue_waits(host, value);
        SWITCHES[1].fetch_add(1, Relaxed);
    }
    order.heap_sent_on_copy();
}

/// Before the copy queue's fence is signalled: the copy queue goes behind every scatter so far, so
/// that a host queue's wait for the copy fence covers them.
pub(super) fn before_copy_signal(host: &Host) {
    if FENCE.get().is_none() {
        return;
    }
    let needs = ORDER.lock().unwrap_or_else(|e| e.into_inner()).copy_needs();
    if let Some(value) = needs {
        copy_queue_waits(host, value);
        SWITCHES[2].fetch_add(1, Relaxed);
    }
}

fn copy_queue_waits(host: &Host, value: u64) {
    let Some(fence) = FENCE.get() else { return };
    // SAFETY: a plain query; the copy queue and the scatter fence at a value signalled on the
    // scatter queue.
    if unsafe { fence.GetCompletedValue() } >= value {
        return;
    }
    if let Err(e) = unsafe { host.copy_queue.Wait(fence, value) } {
        super::fail(format_args!("the copy queue could not be told to wait for the scatter queue ({e})"));
    }
}

// Counters (opt-in only): [batches, copies, dispatches, layer barriers, bytes, CPU ns]; refusals by
// reason; [scatter behind copy, copy behind scatter for fed-heap copies, copy fence behind scatter].
static COUNTS: [AtomicU64; 6] = [const { AtomicU64::new(0) }; 6];
static REFUSED: [AtomicU64; WHYS] = [const { AtomicU64::new(0) }; WHYS];
static SWITCHES: [AtomicU64; 3] = [const { AtomicU64::new(0) }; 3];
/// Batches that found another thread scattering (callers are expected to hold the submission lock).
static CONTENDED: AtomicU64 = AtomicU64::new(0);

fn report() {
    static START: OnceLock<std::time::Instant> = OnceLock::new();
    static NEXT_MS: AtomicU64 = AtomicU64::new(0);
    static LAST_FRAME: AtomicU64 = AtomicU64::new(0);
    let now = START.get_or_init(std::time::Instant::now).elapsed().as_millis() as u64;
    let next = NEXT_MS.load(Relaxed);
    if (next != 0 && now < next) || NEXT_MS.compare_exchange(next, now + 10_000, Relaxed, Relaxed).is_err() {
        return;
    }
    let frame = crate::frame::current();
    let frames = frame.saturating_sub(LAST_FRAME.swap(frame, Relaxed));
    let c = COUNTS.each_ref().map(|v| v.swap(0, Relaxed));
    let r = REFUSED.each_ref().map(|v| v.swap(0, Relaxed));
    let s = SWITCHES.each_ref().map(|v| v.swap(0, Relaxed));
    if next == 0 || frames == 0 {
        return;
    }
    let per = |v: u64| v as f64 / frames as f64;
    tracing::info!(
        frames,
        batches_per_frame = per(c[0]),
        copies_per_frame = per(c[1]),
        dispatches_per_frame = per(c[2]),
        layer_barriers_per_frame = per(c[3]),
        mb_per_frame = per(c[4]) / 1e6,
        cpu_ms_per_frame = per(c[5]) / 1e6,
        refused_few = r[0],
        refused_unaligned = r[1],
        refused_empty = r[2],
        refused_destinations = r[3],
        refused_range = r[4],
        refused_not_unordered = r[5],
        refused_ring = r[6],
        refused_lists = r[7],
        refused_setup = r[8],
        refused_recording = r[9],
        scatter_behind_copy = s[0],
        copy_behind_scatter = s[1],
        copy_fence_behind_scatter = s[2],
        contended = CONTENDED.swap(0, Relaxed),
        "copy queue: fed heap copies scattered, last ten seconds (R8-16k, LARP_U6_COPY_SCATTER=1)"
    );
}

/// The scatter fence and the value behind the last scatter (hardware test).
#[cfg(test)]
pub(super) fn last_scatter() -> Option<(ID3D12Fence, u64)> {
    let guard = STATE.lock().unwrap_or_else(|e| e.into_inner());
    match guard.as_ref() {
        Some(Ok(state)) => Some((state.fence.clone(), state.value)),
        _ => None,
    }
}

/// The real scatter on the real device, read back (`#[ignore]`: run by hand on a GPU).
#[cfg(test)]
#[path = "scatter_hw.rs"]
mod hw;

#[cfg(test)]
mod tests {
    use super::*;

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

    const UNTOUCHED: u8 = 0xEE;

    /// The fed heap after the copies in the order they were taken (the copy queue's result).
    fn copied(pieces: &[Piece], sources: &[Vec<u8>], size: usize) -> Vec<u8> {
        let mut dst = vec![UNTOUCHED; size];
        for p in pieces {
            let src = &sources[p.from];
            dst[p.at as usize..(p.at + p.len) as usize].copy_from_slice(&src[p.offset as usize..(p.offset + p.len) as usize]);
        }
        dst
    }

    /// The fed heap after the scatter as the shader runs it: layers in order, the groups of a
    /// layer and their entries in any order (here reversed), dwords copied whole.
    fn scattered(plan: &Plan, pieces: &[Piece], sources: &[Vec<u8>], size: usize) -> Vec<u8> {
        let mut dst = vec![UNTOUCHED; size];
        for layer in 0..plan.layers {
            for g in plan.groups.iter().rev().filter(|g| g.layer == layer) {
                let src = &sources[pieces[g.rep].from];
                for e in plan.entries[g.first as usize..(g.first + g.count) as usize].iter().rev() {
                    let [s, d, n] = *e;
                    assert!(n > 0 && n <= ENTRY_DWORDS);
                    for k in 0..n as usize {
                        let (s, d) = ((s as usize + k) * 4, (d as usize + k) * 4);
                        dst[d..d + 4].copy_from_slice(&src[s..s + 4]);
                    }
                }
            }
        }
        dst
    }

    /// Byte for byte the copy queue's result, overlaps and untouched gaps included, with
    /// several upload buffers, long copies cut into entries and many layers.
    #[test]
    fn the_scatter_writes_exactly_the_bytes_the_copies_write_and_no_other() {
        let mut rng = Rng(0xD1B5_4A32_D192_ED03);
        const SIZE: usize = 64 << 10;
        for case in 0..200 {
            let sources: Vec<Vec<u8>> = (0..3).map(|_| (0..SIZE).map(|_| rng.next() as u8).collect()).collect();
            let n = 1 + rng.below(if case % 5 == 0 { 300 } else { 40 }) as usize;
            let pieces: Vec<Piece> = (0..n)
                .map(|_| {
                    let long = rng.below(8) == 0;
                    let len = 4 * (1 + rng.below(if long { 3000 } else { 200 }));
                    let at = 4 * rng.below(((SIZE as u64 - len) / 4).max(1));
                    let offset = 4 * rng.below(((SIZE as u64 - len) / 4).max(1));
                    Piece { to: 7, from: rng.below(3) as usize, at, offset, len }
                })
                .collect();
            let plan = plan(&pieces).expect("aligned, one destination");
            assert_eq!(scattered(&plan, &pieces, &sources, SIZE), copied(&pieces, &sources, SIZE), "case {case}");
            // A dispatch reads one upload buffer and its entries never share a dword with another
            // entry of the same layer.
            for layer in 0..plan.layers {
                let mut dwords: Vec<(u32, u32)> = plan
                    .groups
                    .iter()
                    .filter(|g| g.layer == layer)
                    .flat_map(|g| plan.entries[g.first as usize..(g.first + g.count) as usize].iter().map(|e| (e[1], e[1] + e[2])))
                    .collect();
                dwords.sort_unstable();
                assert!(dwords.windows(2).all(|w| w[0].1 <= w[1].0), "case {case}: layer {layer} overlaps");
            }
            for g in &plan.groups {
                assert!(g.count > 0);
            }
        }
    }

    #[test]
    fn only_aligned_non_empty_copies_to_one_buffer_are_scattered() {
        let p = |to, at, offset, len| Piece { to, from: 0, at, offset, len };
        assert_eq!(plan(&[p(1, 2, 0, 4)]).unwrap_err(), Why::Unaligned);
        assert_eq!(plan(&[p(1, 0, 6, 4)]).unwrap_err(), Why::Unaligned);
        assert_eq!(plan(&[p(1, 0, 0, 6)]).unwrap_err(), Why::Unaligned);
        assert_eq!(plan(&[p(1, 0, 0, 0)]).unwrap_err(), Why::Empty);
        assert_eq!(plan(&[p(1, 0, 0, 4), p(2, 0, 0, 4)]).unwrap_err(), Why::Destinations);
        assert_eq!(plan(&[p(1, 1 << 40, 0, 4)]).unwrap_err(), Why::Range);
        let ok = plan(&[p(1, 0, 0, 4 * 2500)]).unwrap();
        assert_eq!(ok.entries.len(), 3, "a long copy is cut into entries of at most ENTRY_DWORDS");
        assert_eq!(ok.entries.iter().map(|e| e[2]).sum::<u32>(), 2500);
        assert_eq!(ok.groups, vec![Group { layer: 0, rep: 0, first: 0, count: 3 }]);
        assert!(plan(&[]).unwrap().entries.is_empty());
    }

    #[test]
    fn dispatches_spread_beyond_the_groups_of_one_dimension() {
        assert_eq!(dispatch_size(1), (1, 1));
        assert_eq!(dispatch_size(65535), (65535, 1));
        assert_eq!(dispatch_size(65536), (65535, 2));
        // The shader's entry index g.x + g.y * 65535 reaches every entry once.
        let (x, y) = dispatch_size(200_000);
        assert!(u64::from(x) * u64::from(y) >= 200_000);
    }

    #[test]
    fn the_ring_never_hands_out_bytes_in_flight() {
        let mut r = Ring::new(4096);
        let a = r.alloc(1000).unwrap();
        r.commit(1, a, 1000);
        let b = r.alloc(1000).unwrap();
        r.commit(2, b, 1000);
        assert_eq!((a, b), (0, 1024));
        let c = r.alloc(2000).unwrap();
        r.commit(3, c, 2000);
        assert_eq!(c, 2048);
        assert!(r.alloc(256).is_none(), "full until the fence passes");
        r.reclaim(1);
        // [0, 1024) is free again; the head wraps, strictly below the tail.
        assert_eq!(r.alloc(512), Some(0));
        assert!(r.alloc(1024).is_none(), "1024 would reach the tail exactly");
        r.commit(4, 0, 512);
        r.reclaim(3);
        // In use only [0, 512): free from the head to the end.
        assert_eq!(r.alloc(1024), Some(512));
        r.reclaim(4);
        assert_eq!(r.alloc(4096), Some(0), "empty: from the start");
        assert!(r.alloc(5000).is_none());
    }

    /// Every pair of fed-heap batches on different engines is ordered, in both directions, and
    /// waits are asked only at a switch.
    #[test]
    fn the_engines_order_the_fed_heap_at_every_switch_only() {
        let mut o = Order::default();
        // Copy queue first: nothing to wait for.
        assert_eq!(o.copy_needs(), None);
        o.heap_sent_on_copy();
        // A scatter behind them waits for the copy queue, once.
        assert!(o.scatter_needs_copy());
        o.scattered(1);
        assert!(!o.scatter_needs_copy(), "a second scatter needs no wait");
        o.scattered(2);
        // Copies (or the copy fence's signal) behind the scatters: one wait for value 2.
        assert_eq!(o.copy_needs(), Some(2));
        assert_eq!(o.copy_needs(), None, "asked once");
        o.heap_sent_on_copy();
        assert!(o.scatter_needs_copy());
        o.scattered(3);
        assert_eq!(o.copy_needs(), Some(3));
    }

    #[test]
    fn the_switch_and_its_threshold_are_opt_in() {
        assert!(!parse_on(None) && !parse_on(Some("0")));
        assert!(parse_on(Some("1")));
        assert_eq!(parse_min(None), 256);
        assert_eq!(parse_min(Some(" 64 ")), 64);
        assert_eq!(parse_min(Some("x")), 256);
    }

    #[test]
    fn the_shader_is_the_one_the_plan_is_written_for() {
        assert!(SHADER.contains("[numthreads(64, 1, 1)]"));
        assert!(SHADER.contains("group.x + group.y * 65535u"));
        assert!(SHADER.contains("(first + e) * 3u"));
        assert_eq!(GROUPS_X, 65535);
    }
}
