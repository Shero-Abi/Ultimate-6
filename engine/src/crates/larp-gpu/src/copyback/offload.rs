//! Asynchronous D2H readback copy-queue offload (`LARP_U6_COPYBACK_OFFLOAD`).
//!
//! Instead of copying readback textures (3.1 MB/f) and readback buffers (365 KB/f)
//! directly from VRAM across PCIe into `D3D12_HEAP_TYPE_READBACK` on the graphics
//! queue (~12 GB/s PCIe, ~0.29 ms/frame), the graphics queue copies them into a
//! fast `D3D12_HEAP_TYPE_DEFAULT` VRAM staging buffer (~616 GB/s, ~5 us), and a
//! dedicated D2H `D3D12_COMMAND_LIST_TYPE_COPY` queue drains VRAM -> READBACK in
//! parallel with subsequent graphics submissions (full-duplex PCIe, never
//! contending with `Host::copy_queue`'s H2D uploads).

use std::sync::atomic::{AtomicU64, Ordering};
use std::sync::{Mutex, OnceLock};

use windows::Win32::Foundation::{HANDLE, WAIT_OBJECT_0};
use windows::Win32::Graphics::Direct3D12::{
    D3D12_COMMAND_LIST_TYPE_COPY, D3D12_COMMAND_QUEUE_DESC, D3D12_FENCE_FLAG_NONE,
    D3D12_HEAP_FLAG_NONE, D3D12_HEAP_PROPERTIES, D3D12_HEAP_TYPE_DEFAULT,
    D3D12_RESOURCE_DESC, D3D12_RESOURCE_DIMENSION_BUFFER, D3D12_RESOURCE_STATE_COMMON,
    D3D12_TEXTURE_LAYOUT_ROW_MAJOR, ID3D12CommandAllocator, ID3D12CommandList,
    ID3D12CommandQueue, ID3D12Device, ID3D12Fence, ID3D12GraphicsCommandList, ID3D12Resource,
};
use windows::Win32::Graphics::Dxgi::Common::DXGI_SAMPLE_DESC;
use windows::Win32::System::Threading::{CreateEventW, INFINITE, WaitForSingleObject};
use windows::core::Interface;

const SLOT_COUNT: usize = 32;
const MIN_STAGING_BYTES: u64 = 512 << 10;

#[inline]
const fn staging_capacity(min_bytes: u64) -> u64 {
    let clamped = if min_bytes < MIN_STAGING_BYTES {
        MIN_STAGING_BYTES
    } else {
        min_bytes
    };
    clamped.next_multiple_of(64 << 10)
}

pub(crate) struct D2hOp {
    pub(crate) dst: ID3D12Resource,
    pub(crate) dst_offset: u64,
    pub(crate) src_offset: u64,
    pub(crate) len: u64,
}

pub(crate) struct PendingD2h {
    slot_idx: usize,
    staging: ID3D12Resource,
    ops: Vec<D2hOp>,
}

struct Slot {
    allocator: ID3D12CommandAllocator,
    list: ID3D12GraphicsCommandList,
    staging: Option<(ID3D12Resource, u64)>,
    held: Vec<ID3D12Resource>,
    in_flight_fence: u64,
    reserved: bool,
}

struct OffloadInner {
    queue: ID3D12CommandQueue,
    next_fence: u64,
    slots: Vec<Slot>,
}

struct OffloadState {
    fence: ID3D12Fence,
    wait_event: Mutex<HANDLE>,
    inner: Mutex<OffloadInner>,
}

// SAFETY: D3D12 COM interfaces and Win32 event HANDLE are thread-safe when synchronized by our mutexes.
unsafe impl Send for OffloadState {}
unsafe impl Sync for OffloadState {}

static STATE: OnceLock<Option<OffloadState>> = OnceLock::new();
static OFFLOAD_STATS: [AtomicU64; 3] = [const { AtomicU64::new(0) }; 3]; // [dispatched, bytes, fallback_full]
static LAST_REPORT_MS: AtomicU64 = AtomicU64::new(0);

fn state(device: &ID3D12Device) -> Option<&'static OffloadState> {
    STATE.get_or_init(|| init_state(device)).as_ref()
}

fn init_state(device: &ID3D12Device) -> Option<OffloadState> {
    unsafe {
        let queue: ID3D12CommandQueue = device
            .CreateCommandQueue(&D3D12_COMMAND_QUEUE_DESC {
                Type: D3D12_COMMAND_LIST_TYPE_COPY,
                ..Default::default()
            })
            .ok()?;
        let fence: ID3D12Fence = device.CreateFence(0, D3D12_FENCE_FLAG_NONE).ok()?;
        let event = CreateEventW(None, false, false, None).ok()?;
        let mut slots = Vec::with_capacity(SLOT_COUNT);
        for _ in 0..SLOT_COUNT {
            let allocator: ID3D12CommandAllocator =
                device.CreateCommandAllocator(D3D12_COMMAND_LIST_TYPE_COPY).ok()?;
            let list: ID3D12GraphicsCommandList =
                device.CreateCommandList(0, D3D12_COMMAND_LIST_TYPE_COPY, &allocator, None).ok()?;
            list.Close().ok()?;
            slots.push(Slot {
                allocator,
                list,
                staging: None,
                held: Vec::new(),
                in_flight_fence: 0,
                reserved: false,
            });
        }
        tracing::info!(
            slots = SLOT_COUNT,
            "copyback: dedicated async D2H copy queue initialized (LARP_U6_COPYBACK_OFFLOAD=1)"
        );
        Some(OffloadState {
            fence,
            wait_event: Mutex::new(event),
            inner: Mutex::new(OffloadInner { queue, next_fence: 0, slots }),
        })
    }
}

fn make_default_buffer(device: &ID3D12Device, bytes: u64) -> Option<ID3D12Resource> {
    let heap = D3D12_HEAP_PROPERTIES { Type: D3D12_HEAP_TYPE_DEFAULT, ..Default::default() };
    let desc = D3D12_RESOURCE_DESC {
        Dimension: D3D12_RESOURCE_DIMENSION_BUFFER,
        Width: bytes,
        Height: 1,
        DepthOrArraySize: 1,
        MipLevels: 1,
        SampleDesc: DXGI_SAMPLE_DESC { Count: 1, Quality: 0 },
        Layout: D3D12_TEXTURE_LAYOUT_ROW_MAJOR,
        ..Default::default()
    };
    let mut res: Option<ID3D12Resource> = None;
    // SAFETY: plain committed DEFAULT buffer creation starting in COMMON state.
    unsafe {
        device
            .CreateCommittedResource(&heap, D3D12_HEAP_FLAG_NONE, &desc, D3D12_RESOURCE_STATE_COMMON, None, &mut res)
            .ok()?;
    }
    let res = res?;
    crate::hostmem::committed(crate::hostmem::Pool::ReadBack, &heap, &res);
    Some(res)
}

/// Acquires a free VRAM staging slot of at least `min_bytes`.
/// Returns `None` if all slots are busy or allocation fails (caller falls back to direct copy).
pub(crate) fn acquire_slot(device: &ID3D12Device, min_bytes: u64) -> Option<(usize, ID3D12Resource)> {
    let st = state(device)?;
    let completed = unsafe { st.fence.GetCompletedValue() };
    let mut inner = st.inner.lock().unwrap_or_else(|e| e.into_inner());
    let slot_idx = inner
        .slots
        .iter()
        .position(|s| !s.reserved && s.in_flight_fence <= completed);
    let Some(slot_idx) = slot_idx else {
        OFFLOAD_STATS[2].fetch_add(1, Ordering::Relaxed);
        return None;
    };
    let slot = &mut inner.slots[slot_idx];
    slot.held.clear();
    let need = staging_capacity(min_bytes);
    let staging = match &slot.staging {
        Some((buf, cap)) if *cap >= need => buf.clone(),
        _ => {
            let buf = make_default_buffer(device, need)?;
            slot.staging = Some((buf.clone(), need));
            buf
        }
    };
    slot.reserved = true;
    Some((slot_idx, staging))
}

pub(crate) fn make_pending(slot_idx: usize, staging: ID3D12Resource, ops: Vec<D2hOp>) -> PendingD2h {
    PendingD2h { slot_idx, staging, ops }
}

pub(crate) fn abort_slot(slot_idx: usize) {
    let Some(st) = STATE.get().and_then(|s| s.as_ref()) else { return };
    let mut inner = st.inner.lock().unwrap_or_else(|e| e.into_inner());
    if let Some(slot) = inner.slots.get_mut(slot_idx) {
        slot.reserved = false;
        slot.held.clear();
    }
}

pub(crate) fn abort_pending(pending: PendingD2h) {
    abort_slot(pending.slot_idx);
}

/// Submits the asynchronous VRAM -> READBACK copy list on the D2H copy queue,
/// ordered behind `gfx_fence >= gfx_val`, and returns the D2H fence value to wait on
/// when landing readbacks.
pub(crate) fn dispatch(gfx_fence: &ID3D12Fence, gfx_val: u64, pending: PendingD2h) -> Option<u64> {
    let st = STATE.get().and_then(|s| s.as_ref())?;
    let mut inner = st.inner.lock().unwrap_or_else(|e| e.into_inner());
    let next_val = inner.next_fence + 1;
    let total_bytes: u64 = pending.ops.iter().map(|op| op.len).sum();
    let submitted = (|| -> windows::core::Result<()> {
        let slot = &mut inner.slots[pending.slot_idx];
        // SAFETY: slot allocator/list are idle (`in_flight_fence <= completed` at acquire);
        // staging and dst resources stay alive via `slot.held` until `next_val` completes.
        unsafe {
            slot.allocator.Reset()?;
            slot.list.Reset(&slot.allocator, None)?;
            for op in &pending.ops {
                slot.list.CopyBufferRegion(&op.dst, op.dst_offset, &pending.staging, op.src_offset, op.len);
            }
            slot.list.Close()?;
        }
        let cmd: ID3D12CommandList = slot.list.cast()?;
        slot.held.clear();
        slot.held.reserve(pending.ops.len());
        for op in pending.ops {
            slot.held.push(op.dst);
        }
        unsafe {
            inner.queue.Wait(gfx_fence, gfx_val)?;
            inner.queue.ExecuteCommandLists(&[Some(cmd)]);
            inner.queue.Signal(&st.fence, next_val)?;
        }
        inner.next_fence = next_val;
        inner.slots[pending.slot_idx].in_flight_fence = next_val;
        inner.slots[pending.slot_idx].reserved = false;
        Ok(())
    })();
    if let Err(e) = submitted {
        inner.slots[pending.slot_idx].reserved = false;
        inner.slots[pending.slot_idx].held.clear();
        tracing::warn!(error = %e, "copyback: D2H copy-queue dispatch failed");
        return None;
    }
    OFFLOAD_STATS[0].fetch_add(1, Ordering::Relaxed);
    OFFLOAD_STATS[1].fetch_add(total_bytes, Ordering::Relaxed);
    maybe_report();
    Some(next_val)
}

/// Waits until the D2H copy queue has completed `fence_val` (called on the landing thread
/// before touching CPU-mapped readback memory). Never locks `OffloadInner`.
pub(crate) fn wait(fence_val: u64) {
    if fence_val == 0 {
        return;
    }
    let Some(st) = STATE.get().and_then(|s| s.as_ref()) else { return };
    if unsafe { st.fence.GetCompletedValue() } >= fence_val {
        return;
    }
    let ev = st.wait_event.lock().unwrap_or_else(|e| e.into_inner());
    if unsafe { st.fence.GetCompletedValue() } >= fence_val {
        return;
    }
    unsafe {
        if st.fence.SetEventOnCompletion(fence_val, *ev).is_ok() {
            let _ = WaitForSingleObject(*ev, INFINITE);
        } else {
            while st.fence.GetCompletedValue() < fence_val {
                std::thread::yield_now();
            }
        }
    }
    let _ = WAIT_OBJECT_0;
}

fn maybe_report() {
    static START: OnceLock<std::time::Instant> = OnceLock::new();
    let now = START.get_or_init(std::time::Instant::now).elapsed().as_millis() as u64;
    let last = LAST_REPORT_MS.load(Ordering::Relaxed);
    if now < last + 10_000
        || LAST_REPORT_MS
            .compare_exchange(last, now, Ordering::Relaxed, Ordering::Relaxed)
            .is_err()
    {
        return;
    }
    let dispatched = OFFLOAD_STATS[0].swap(0, Ordering::Relaxed);
    let bytes = OFFLOAD_STATS[1].swap(0, Ordering::Relaxed);
    let fallbacks = OFFLOAD_STATS[2].swap(0, Ordering::Relaxed);
    if dispatched > 0 || fallbacks > 0 {
        tracing::info!(
            dispatched,
            kb = bytes / 1024,
            fallbacks,
            "copyback: async D2H copy-queue offloads in last 10 s (LARP_U6_COPYBACK_OFFLOAD=1)"
        );
    }
}

#[cfg(test)]
mod tests {
    use super::{MIN_STAGING_BYTES, staging_capacity, wait};

    #[test]
    fn copyback_offload_staging_capacity_clamps_and_aligns() {
        assert_eq!(staging_capacity(0), MIN_STAGING_BYTES);
        assert_eq!(staging_capacity(1), MIN_STAGING_BYTES);
        assert_eq!(staging_capacity(MIN_STAGING_BYTES), MIN_STAGING_BYTES);
        assert_eq!(staging_capacity(MIN_STAGING_BYTES + 1), MIN_STAGING_BYTES + (64 << 10));
        assert_eq!(staging_capacity(4 << 20), 4 << 20);
        // Zero fence value returns immediately without touching GPU state.
        wait(0);
    }
}
