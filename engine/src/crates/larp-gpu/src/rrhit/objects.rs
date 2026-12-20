//! Adapted from 808squigg/Fidelity v1.5.1, 7816e711 (GPL-3.0-or-later).
//!
//! The motion of what the reflections show where it is not in view, for the
//! specular motion vectors (`rrdecode/convert.hlsl`'s `instance_motion`): the rigid
//! motion of the ray-tracing instance a pixel's reflection ray hit, between
//! its transforms at this upscaling and at the one before. As beer 0.13.0
//! makes it (`rr/guides/object_motion.rs`). The specular motion vectors
//! follow a reflected thing that is in view by the title's own motion
//! vectors where it shows; one off the screen (a car behind the camera in a
//! shop window) or hidden behind something nearer was taken as at rest.
//!
//! - The reflection trace, `CS_RaytraceVBuffer_RayBinning_ShaderBinning_Mixed_WithFar`
//!   ([`TRACE`]), traces structure view [`VIEW`] and writes three words a
//!   texel of its hits into the typed buffer of its table at root parameter
//!   1, 512 bytes in ([`WORDS`]): at word 3 x (pitch x y + x), at the
//!   reflections' resolution, the second word's top 15 bits the committed
//!   hit's instance index, all set on a miss (the translation's stores
//!   through `h_rwbuf_171_512` in Fidelity's reference; U6 translates
//!   the same 6d7f program with the matching `emit/sites/table` entry). That the third word
//!   marks a usable hit by bit 31 set and bit 29 clear, and that the
//!   instances' transforms are from the eye in world axes (so one at rest
//!   moves by the eye's step), are beer's readings, not checked here. Its
//!   binding notes the top level and the words ([`traced`]).
//! - Each build of that top level ([`built`], `crate::rt`; of either of the
//!   last two it traced, for a title that builds its frames' top levels in
//!   two places in turn) copies its instances, as the build reads them (64
//!   bytes each: the 3x4 transform, the bottom level's address at +56), into
//!   `now`.
//! - Before the guide pass ([`prepare`]), each instance is paired with the
//!   instance of the same bottom level that was nearest it at the upscaling
//!   before, after the eye's step, within 4 m (one beside its own index
//!   first, else from a hash of the bottom levels' addresses); an instance
//!   left without a pair is at rest. This upscaling's are then kept for the
//!   next.
//!
//! Only this render frame's opaque trace can identify the moving object.
//! If the command lists are recorded out of order, prefer the camera-only
//! fallback to applying an unverified instance to this frame's ray.
//! The nohit path does not consume reflected objects.

use std::sync::atomic::{AtomicBool, AtomicU64, Ordering::Relaxed};
use std::sync::{Mutex, MutexGuard, OnceLock};

use windows::Win32::Graphics::Direct3D12::*;

use crate::host::HostList;

/// `CS_RaytraceVBuffer_RayBinning_ShaderBinning_Mixed_WithFar`.
pub(crate) const TRACE: &str = "6d7fe7745ab9c6d8";
/// The structure view of [`TRACE`] whose top level the hits name.
pub(crate) const VIEW: u32 = 1;
/// Where [`TRACE`]'s hit words are: (root slot, dwords into its table).
pub(crate) const WORDS: (usize, u64) = (1, 128);

#[inline]
pub(crate) fn active() -> bool {
    crate::dlss::rr_active() && crate::rrdecode::fidelity() && super::wanted() && super::frame() != 0
}

/// User word six selects the trace layer. Glass and water must never
/// replace the opaque ray hit, even on a later bind of the same shader.
pub(crate) fn opaque(values: &[u32]) -> bool {
    values.get(6) == Some(&0)
}

/// The instances at most: a hit word names its instance in 15 bits, all set
/// for none.
const MOST: u32 = 32767;
/// A top level's instances: the count, render token and TLAS address, then 64 bytes
/// an instance (one more than [`MOST`]: a compiler may read ahead of the
/// test that leaves it out).
const INSTANCE_BYTES: u64 = 16 + (MOST as u64 + 1) * 64;
/// The count, then two 3x4 transforms an instance: at this upscaling and at
/// the one before; behind them a dword for each instance of the upscaling
/// before (who takes it), one for each of this one's (whom it asks for), a
/// link an instance and the buckets of the bottom levels' addresses.
const HASH_BUCKETS: u64 = 65536;
const PAIR_BYTES: u64 = 16 + (MOST as u64 + 1) * (96 + 4 + 4 + 4) + HASH_BUCKETS * 4;
/// The pairs' words, as the guide pass views them.
pub(crate) const PAIR_WORDS: u32 = (PAIR_BYTES / 4) as u32;
/// Words noted at most: of this frame and the ones before.
const NOTES: usize = 4;
const GROUP: u32 = 64;
const CARD_OBJECTS: &str = "layer: Ray Reconstruction's reflected objects";

const SOURCE: &str = r"
cbuffer Constants : register(b0) {
    float3 eye_step;
    uint count_or_history;
    uint token;
    uint2 top_level;
};
ByteAddressBuffer built : register(t0);
RWStructuredBuffer<uint> now : register(u0);
RWStructuredBuffer<uint> before : register(u1);
RWStructuredBuffer<uint> pairs : register(u2);
// Dwords at byte addresses (multiples of 4).
#define LD(b, a) b[(a) >> 2]
#define LD2(b, a) uint2(b[(a) >> 2], b[((a) >> 2) + 1])
#define LD4(b, a) uint4(b[(a) >> 2], b[((a) >> 2) + 1], b[((a) >> 2) + 2], b[((a) >> 2) + 3])
#define ST(b, a, v) b[(a) >> 2] = (v)
#define ST2(b, a, v) { uint2 st_v = (v); uint st_a = (a) >> 2; b[st_a] = st_v.x; b[st_a + 1] = st_v.y; }
#define ST4(b, a, v) { uint4 st_v = (v); uint st_a = (a) >> 2; b[st_a] = st_v.x; b[st_a + 1] = st_v.y; b[st_a + 2] = st_v.z; b[st_a + 3] = st_v.w; }
static const uint MOST = 32767;
static const int NEAR = 4;
// An instance that moved farther between two upscalings is another one.
static const float REACH = 4.0;
static const uint HASH_BUCKETS = 65536;
static const uint HASH_MASK = HASH_BUCKETS - 1;
static const uint TAKERS = 16 + 96 * 32768;
static const uint ASKED = TAKERS + 4 * 32768;
static const uint NEXT = ASKED + 4 * 32768;
static const uint HEADS = NEXT + 4 * 32768;

uint blas_bucket(uint2 blas) {
    uint h = blas.x ^ (blas.y * 0x9e3779b9u);
    h ^= h >> 16;
    h *= 0x7feb352du;
    h ^= h >> 15;
    return h & HASH_MASK;
}

// A build of the traced top level: its count_or_history instances, as the
// build reads them.
[numthreads(64, 1, 1)]
void take(uint3 id : SV_DispatchThreadID) {
    uint count = min(count_or_history, MOST);
    if (id.x == 0) {
        ST4(now, 0, uint4(count, token, top_level));
    }
    if (id.x >= count) {
        return;
    }
    uint from = 64 * min(id.x, count - 1);
    for (uint part = 0; part < 64; part += 16) {
        ST4(now, 16 + 64 * id.x + part, built.Load4(from + part));
    }
}

// The opaque dispatch must name the same TLAS the GPU actually copied.
// A stale, reordered or different build yields no movement, even if an
// instance index happens to fall within both arrays.
uint matching_count() {
    uint4 h = LD4(now, 0);
    // The CPU only narrows work on the same command list. Even a
    // mismatched count must never advertise unwritten pairs or history.
    uint capacity = count_or_history >> 1;
    return h.y == token && all(h.zw == top_level) && h.x <= capacity ? min(h.x, MOST) : 0u;
}

// How far instance `other` of the upscaling before was from `at`, after
// the eye's step: REACH where it is of another bottom level.
float distance_to(uint2 blas, float3 at, uint other) {
    uint4 name = LD4(before, 16 + 64 * other + 48);
    float3 was = float3(asfloat(LD(before, 16 + 64 * other + 12)), asfloat(LD(before, 16 + 64 * other + 28)),
        asfloat(LD(before, 16 + 64 * other + 44)));
    return any(name.zw != blas) ? REACH : length(at - was - eye_step);
}

// Each instance asks for the instance of its bottom level that was nearest
// it at the upscaling before; an instance of the upscaling before goes to
// the nearest that asks for it. count_or_history: whether the one before is
// the upscaling just before (bit 0), with dispatch capacity above it.
[numthreads(64, 1, 1)]
void ask(uint3 id : SV_DispatchThreadID) {
    uint2 old = LD2(before, 0);
    if (id.x >= matching_count()) {
        return;
    }
    uint at = 16 + 64 * id.x;
    uint2 blas = LD4(now, at + 48).zw;
    float3 place = float3(asfloat(LD(now, at + 12)), asfloat(LD(now, at + 28)), asfloat(LD(now, at + 44)));
    float best = REACH;
    uint found = MOST;
    if ((count_or_history & 1u) != 0u && old.y + 1u == token && any(blas != 0)) {
        uint last = min(old.x, MOST);
        int first = max(0, int(id.x) - NEAR);
        int end = min(int(last), int(id.x) + NEAR + 1);
        for (int near = first; near < end; ++near) {
            float d = distance_to(blas, place, near);
            if (d < best) {
                best = d;
                found = near;
            }
        }
        // (One at rest is found beside its own index; one that moved or
        // shifted in the array, in the bucket of its bottom level.)
        if (best > 0.002) {
            uint entry = LD(pairs, HEADS + 4 * blas_bucket(blas));
            for (uint step = 0; step < 512 && entry != 0 && entry <= last; ++step) {
                uint other = entry - 1;
                float d = distance_to(blas, place, other);
                if (d < best) {
                    best = d;
                    found = other;
                }
                entry = LD(pairs, NEXT + 4 * other);
            }
        }
    }
    uint millimetres = uint(best * 1000.0);
    ST(pairs, ASKED + 4 * id.x, (millimetres << 15) | found);
    if (found != MOST) {
        uint ignored;
        InterlockedMin(pairs[(TAKERS + 4 * found) >> 2], (millimetres << 15) | id.x, ignored);
    }
}

// Each instance with the transform of its partner; without one, as an
// instance at rest.
[numthreads(64, 1, 1)]
void pair(uint3 id : SV_DispatchThreadID) {
    uint count = matching_count();
    if (id.x == 0) {
        ST(pairs, 0, count);
    }
    if (id.x >= count) {
        return;
    }
    uint at = 16 + 64 * id.x;
    float4 rows[3] = { asfloat(LD4(now, at)), asfloat(LD4(now, at + 16)), asfloat(LD4(now, at + 32)) };
    uint asked = LD(pairs, ASKED + 4 * id.x);
    uint found = asked & MOST;
    if (found != MOST && (LD(pairs, TAKERS + 4 * found) & MOST) != id.x) {
        found = MOST;
    }
    uint out_at = 16 + 96 * id.x;
    for (uint r = 0; r < 3; ++r) {
        ST4(pairs, out_at + 16 * r, asuint(rows[r]));
        float4 was = asfloat(LD4(before, 16 + 64 * (found != MOST ? found : id.x) + 16 * r));
        if (found == MOST) {
            was = float4(rows[r].xyz, rows[r].w - eye_step[r]);
        }
        ST4(pairs, out_at + 48 + 16 * r, asuint(was));
    }
}

// Clears the buckets and the partners' claims ahead of keep.
[numthreads(64, 1, 1)]
void reset(uint3 id : SV_DispatchThreadID) {
    if (id.x < HASH_BUCKETS / 4) {
        ST4(pairs, HEADS + 16 * id.x, uint4(0, 0, 0, 0));
    }
    if (id.x < (MOST + 1) / 4) {
        ST4(pairs, TAKERS + 16 * id.x, uint4(0xffffffff, 0xffffffff, 0xffffffff, 0xffffffff));
    }
}

// This upscaling's instances, for the next, in buckets by bottom level.
[numthreads(64, 1, 1)]
void keep(uint3 id : SV_DispatchThreadID) {
    uint count = matching_count();
    if (id.x == 0) {
        ST2(before, 0, uint2(count, token));
    }
    if (id.x >= count) {
        return;
    }
    uint at = 16 + 64 * id.x;
    for (uint part = 0; part < 64; part += 16) {
        ST4(before, at + part, LD4(now, at + part));
    }
    uint2 blas = LD4(now, at + 48).zw;
    if (any(blas != 0)) {
        uint prev;
        InterlockedExchange(pairs[(HEADS + 4 * blas_bucket(blas)) >> 2], id.x + 1, prev);
        ST(pairs, NEXT + 4 * id.x, prev);
    }
}
";

/// [`SOURCE`]'s entries, in [`Store::stages`]' order.
const ENTRIES: [&str; 5] = ["take", "ask", "pair", "reset", "keep"];

fn lock<T>(m: &Mutex<T>) -> MutexGuard<'_, T> {
    m.lock().unwrap_or_else(|e| e.into_inner())
}

/// The first time `flag` is set.
fn first(flag: &AtomicBool) -> bool {
    !flag.swap(true, Relaxed)
}

/// The passes and their buffers, made once. The buffers rest in common and
/// are only ever unordered access (a buffer's promotion), the passes in
/// order by barriers.
struct Store {
    /// `take`'s: the constants, the build's instances (t0), `now` (u0).
    take_root: ID3D12RootSignature,
    /// The others': the constants, `now`, `before` and `pairs` (u0-u2).
    root: ID3D12RootSignature,
    /// [`ENTRIES`]' pipelines.
    stages: [ID3D12PipelineState; 5],
    now: ID3D12Resource,
    before: ID3D12Resource,
    pairs: ID3D12Resource,
}

/// The five pipelines and their fixed buffers. Only `built` and `prepare`
/// may record work or advance the transform history.
pub(crate) fn prewarm() -> bool {
    store().is_some()
}

fn store() -> Option<&'static Store> {
    static STORE: OnceLock<Option<Store>> = OnceLock::new();
    STORE
        .get_or_init(|| {
            let made = make()
                .inspect_err(|why| tracing::warn!("Ray Reconstruction: no motion for reflected objects: {why}"))
                .ok()?;
            tracing::info!(
                megabytes = (2 * INSTANCE_BYTES + PAIR_BYTES) >> 20,
                "Ray Reconstruction: buffers for the reflected objects' transforms made"
            );
            Some(made)
        })
        .as_ref()
}

fn make() -> Result<Store, String> {
    let host = crate::host::host().ok_or("no host device")?;
    let device = &host.device;
    let uav = |register| crate::host::root_param_descriptor(D3D12_ROOT_PARAMETER_TYPE_UAV, register);
    let take_root = crate::host::root_signature_from_params(
        device,
        &[
            crate::host::root_param_constants(0, 7),
            crate::host::root_param_descriptor(D3D12_ROOT_PARAMETER_TYPE_SRV, 0),
            uav(0),
        ],
    )
    .map_err(|e| format!("a root signature ({e})"))?;
    let root = crate::host::root_signature_from_params(
        device,
        &[crate::host::root_param_constants(0, 7), uav(0), uav(1), uav(2)],
    )
    .map_err(|e| format!("a root signature ({e})"))?;
    let mut stages = Vec::with_capacity(ENTRIES.len());
    for (i, entry) in ENTRIES.into_iter().enumerate() {
        let name = std::ffi::CString::new(entry).map_err(|e| e.to_string())?;
        let code = crate::host::compile(SOURCE, windows::core::PCSTR(name.as_ptr().cast()), windows::core::s!("cs_5_1"))
            .map_err(|e| format!("{entry} did not compile ({e})"))?;
        let root = if i == 0 { &take_root } else { &root };
        // SAFETY: the description points at the live code and root signature
        // through the call.
        let pipeline: ID3D12PipelineState = unsafe {
            device.CreateComputePipelineState(&D3D12_COMPUTE_PIPELINE_STATE_DESC {
                pRootSignature: std::mem::transmute_copy(root),
                CS: D3D12_SHADER_BYTECODE { pShaderBytecode: code.as_ptr().cast(), BytecodeLength: code.len() },
                ..Default::default()
            })
        }
        .map_err(|e| format!("{entry}'s pipeline ({e})"))?;
        stages.push(pipeline);
    }
    let buffer = |bytes, what| crate::rrdecode::convert::buffer(device, bytes, D3D12_RESOURCE_FLAG_ALLOW_UNORDERED_ACCESS, what);
    Ok(Store {
        take_root,
        root,
        stages: stages.try_into().map_err(|_| "pipelines".to_owned())?,
        now: buffer(INSTANCE_BYTES, "the reflected objects' instances")?,
        before: buffer(INSTANCE_BYTES, "the reflected objects' instances before")?,
        pairs: buffer(PAIR_BYTES, "the reflected objects' transforms")?,
    })
}

/// A UAV barrier of `resource`, which the barrier borrows.
fn settled(resource: &ID3D12Resource) -> D3D12_RESOURCE_BARRIER {
    D3D12_RESOURCE_BARRIER {
        Type: D3D12_RESOURCE_BARRIER_TYPE_UAV,
        Flags: D3D12_RESOURCE_BARRIER_FLAG_NONE,
        Anonymous: D3D12_RESOURCE_BARRIER_0 {
            UAV: std::mem::ManuallyDrop::new(D3D12_RESOURCE_UAV_BARRIER {
                // SAFETY: a borrowed pointer, not released by the barrier
                // (as `crate::host::transition`).
                pResource: unsafe { std::mem::transmute_copy(resource) },
            }),
        },
    }
}

/// Fits into the unused dwords of Fidelity's original 16-byte header.
/// A reset moves the token away from the adjacent frames. CPU-side note
/// selection uses the full 64-bit generation and frame.
fn tag(frame: u64, generation: u64, top: u64) -> [u32; 3] {
    let token = (frame as u32).wrapping_add((generation as u32).wrapping_mul(0x9e37_79b9));
    [token, top as u32, (top >> 32) as u32]
}

/// The host addresses of the top levels [`TRACE`] traced last, the newest
/// first: two, for a title that builds the frames' top levels in turn in
/// two places (a build comes before the trace of its frame).
static TRACED: [AtomicU64; 2] = [AtomicU64::new(0), AtomicU64::new(0)];
/// The builds of it taken ([`built`]).
static TAKEN: AtomicU64 = AtomicU64::new(0);

/// Only a build recorded earlier in this exact command list proves an
/// upper bound on this GPU dispatch. Other lists may submit out of order.
#[derive(Clone, Copy, PartialEq, Eq)]
struct Build {
    list: u64,
    frame: u64,
    generation: u64,
    top: u64,
}

static LAST_BUILD: Mutex<Option<(Build, u32)>> = Mutex::new(None);

fn capacity(build: Option<(Build, u32)>, current: Build) -> u32 {
    match build {
        Some((b, n)) if b == current && b.list != 0 && b.top != 0 && n > 0 => n.min(MOST),
        _ => MOST,
    }
}

/// The render frame and generation of the last [`prepare`]: `before` holds
/// that upscaling's instances.
static KEPT: Mutex<Option<(u64, u64)>> = Mutex::new(None);

/// Hit words [`TRACE`] wrote: the host copy, their first word in it and
/// their count, and when.
struct Words {
    buffer: ID3D12Resource,
    first: u64,
    count: u64,
    top_level: u64,
    at: Note,
}

#[derive(Clone, Copy, Debug, PartialEq)]
struct Note {
    /// The order they were noted in.
    seq: u64,
    frame: u64,
    generation: u64,
}

/// The newest last, [`NOTES`] at most.
static NOTED: Mutex<Vec<Words>> = Mutex::new(Vec::new());
static SEQ: AtomicU64 = AtomicU64::new(0);

/// Forgets the words noted (a new generation).
pub(crate) fn forget() {
    lock(&NOTED).clear();
    *lock(&LAST_BUILD) = None;
    *lock(&KEPT) = None;
    for address in &TRACED {
        address.store(0, Relaxed);
    }
}

/// [`TRACE`] is bound with its structure view [`VIEW`] at the host top level
/// `top_level`, and `words` the view of its table at [`WORDS`].
pub(crate) fn traced(top_level: u64, words: &crate::descriptor::View) {
    use crate::descriptor::View;
    if top_level == 0 || !active()
        || !matches!(words, View::Unordered(..) | View::Placed(true, ..))
    {
        return;
    }
    let newest = TRACED[0].swap(top_level, Relaxed);
    if newest != top_level {
        TRACED[1].store(newest, Relaxed);
    }
    static SEEN: AtomicBool = AtomicBool::new(false);
    if first(&SEEN) {
        tracing::info!(
            "Ray Reconstruction: the reflection trace is seen; the builds of its top level are followed for the \
             motion of reflected objects (said once)"
        );
    }
    let Some((copy, address, len)) = crate::descriptor::host::buffer_copy(words) else {
        static SAID: AtomicBool = AtomicBool::new(false);
        if first(&SAID) {
            tracing::info!("Ray Reconstruction: the reflection trace's hit words have no host copy (said once)");
        }
        return;
    };
    // A clipped view is not a smaller grid. A ray consumes three whole
    // words. The consumer reads the same backing resource as a UAV.
    if len > copy.left(address) || len < 12 || len % 12 != 0 {
        return;
    }
    let Some(offset) = copy.offset_in(address).filter(|at| at % 4 == 0) else { return };
    // SAFETY: the live shadow owns this buffer.
    let desc = unsafe { copy.buffer.GetDesc() };
    if !desc.Flags.contains(D3D12_RESOURCE_FLAG_ALLOW_UNORDERED_ACCESS)
        || offset.checked_add(len).is_none_or(|end| end > desc.Width)
    {
        return;
    }
    let at = Note { seq: SEQ.fetch_add(1, Relaxed) + 1, frame: super::frame(), generation: super::generation() };
    let words = Words { buffer: copy.buffer.clone(), first: offset / 4, count: len / 4, top_level, at };
    let mut noted = lock(&NOTED);
    noted.retain(|n| n.at.frame != at.frame || n.at.generation != at.generation);
    if noted.len() >= NOTES {
        noted.remove(0);
    }
    noted.push(words);
}

/// Optional CPU evidence. The GPU checks the full build tag independently.
/// A recorded TLAS count does not claim that every instance moved.
pub(crate) fn logging() -> bool {
    static AUDIT: OnceLock<bool> = OnceLock::new();
    super::stats::enabled() || *AUDIT.get_or_init(|| {
        std::env::var("LARP_RR_AUDIT").is_ok_and(|s| matches!(s.trim().to_ascii_lowercase().as_str(), "1" | "on"))
    })
}

/// A build of the top level at host address `top_level` is recorded on
/// `list`, of `count` instances at card address `instances`, which the
/// build has read as a shader resource. Whether a pass of ours was recorded
/// (the list's compute bindings are then ours).
pub(crate) fn built(list: &HostList, top_level: u64, instances: u64, count: u32) -> bool {
    let traced = TRACED.iter().any(|t| t.load(Relaxed) == top_level);
    if top_level == 0 || instances == 0 || count == 0 || !traced || !active() {
        return false;
    }
    let Some(store) = store() else { return false };
    let (frame, generation) = (super::frame(), super::generation());
    let [token, low, high] = tag(frame, generation, top_level);
    let words = [0, 0, 0, count.min(MOST), token, low, high];
    crate::barriers::flush_for_dispatch(list);
    list.mark_work();
    // SAFETY: an open list; the store lives as long as the process, the
    // instances as long as the build's (the list holds them).
    unsafe {
        list.list.SetComputeRootSignature(&store.take_root);
        list.list.SetPipelineState(&store.stages[0]);
        list.list.SetComputeRoot32BitConstants(0, 7, words.as_ptr().cast(), 0);
        list.list.SetComputeRootShaderResourceView(1, instances);
        list.list.SetComputeRootUnorderedAccessView(2, store.now.GetGPUVirtualAddress());
        list.list.ResourceBarrier(&[settled(&store.now)]);
        list.list.Dispatch(count.min(MOST).div_ceil(GROUP), 1, 1);
        list.list.ResourceBarrier(&[settled(&store.now)]);
    }
    *lock(&LAST_BUILD) = Some((Build { list: list.id(), frame, generation, top: top_level }, count));
    if logging() {
        tracing::info!(
            frame, generation, list = list.id(), token, tlas = top_level,
            requested = count, recorded = count.min(MOST), "RR motion TLAS capture"
        );
    }
    if TAKEN.fetch_add(1, Relaxed) == 0 {
        tracing::info!(count, "Ray Reconstruction: the instances of the traced top level are taken at its build");
    }
    true
}

/// What the guide pass reads for the motion of reflected objects: views of
/// the hit words and the pairs of transforms (`rrdecode/convert.hlsl`'s `hit_words`,
/// `instance_pairs`).
pub(crate) struct Bound {
    /// The host copy of the hit words, their first word and their count.
    pub(crate) words: (ID3D12Resource, u64, u32),
    pub(crate) pairs: ID3D12Resource,
    /// The words' texels across, and a pixel's texel is `pixel >> shift`.
    pub(crate) pitch: u32,
    pub(crate) shift: u32,
}

/// The texels across of [`TRACE`]'s hit words, `words` of them, at the
/// reflections' `shift` for `render`: where they are three a texel of the
/// render size at that shift, rounded up or down.
fn pitch(words: u64, render: [u32; 2], shift: u32) -> Option<u32> {
    if shift > 1 || words > u64::from(u32::MAX) {
        return None;
    }
    let up = |n: u32| n.div_ceil(1 << shift);
    let down = |n: u32| n >> shift;
    [[up(render[0]), up(render[1])], [down(render[0]), down(render[1])]]
        .into_iter()
        .find(|t| t[0] > 0 && t[1] > 0 && (u64::from(t[0]) * u64::from(t[1])).checked_mul(3) == Some(words))
        .map(|t| t[0])
}

/// Read the actual grid from the UAV extent. Either full- or half-rate
/// is supported, including the two possible roundings of an odd size.
fn grid(count: u64, render: [u32; 2]) -> Option<(u32, u32)> {
    [0, 1].into_iter().find_map(|shift| pitch(count, render, shift).map(|p| (p, shift)))
}

/// A note in the same frame and generation as the hit, newest first.
fn pick(notes: impl Iterator<Item = Note>, frame: u64, generation: u64) -> Option<usize> {
    notes
        .enumerate()
        .filter(|(_, n)| n.generation == generation && n.frame == frame)
        .max_by_key(|(_, n)| n.seq)
        .map(|(i, _)| i)
}

/// Records, on `list`, the pairs of transforms for the upscaling of `render`
/// in render frame `frame` of `generation`, and keeps its instances for the
/// next. `eye_step`: where the last frame's eye is from this one's, in world
/// axes, where the last frame's camera is known. What the guide pass reads,
/// where the motion of reflected objects is known.
pub(crate) fn prepare(
    list: &HostList,
    render: [u32; 2],
    frame: u64,
    generation: u64,
    eye_step: Option<[f32; 3]>,
) -> Option<Bound> {
    if TAKEN.load(Relaxed) == 0 || !active() || generation != super::generation() || frame == 0 {
        return None;
    }
    let store = store()?;
    let (words, pitch, shift, top_level) = words(render, frame, generation)?;
    let eye_step = eye_step.filter(|s| s.iter().all(|x| x.is_finite()));
    let history = {
        let mut kept = lock(&KEPT);
        let follows = *kept == Some((frame.wrapping_sub(1), generation));
        *kept = Some((frame, generation));
        follows && eye_step.is_some()
    };
    let step = eye_step.unwrap_or_default();
    let [token, low, high] = tag(frame, generation, top_level);
    let bound = capacity(*lock(&LAST_BUILD), Build { list: list.id(), frame, generation, top: top_level });
    let mode = (bound << 1) | u32::from(history);
    let constants = [step[0].to_bits(), step[1].to_bits(), step[2].to_bits(), mode, token, low, high];
    let buffers = [&store.now, &store.before, &store.pairs];
    let settle = buffers.map(settled);
    let groups = bound.div_ceil(GROUP);
    // Always clear every bucket and every claimant, even on a tiny TLAS.
    let reset_groups = (HASH_BUCKETS as u32 / 4).div_ceil(GROUP);
    crate::barriers::flush_for_dispatch(list);
    list.mark_work();
    // The TLAS producer writes now and the trace fills the hit UAV. Order
    // both against this history update even on different U6 queues.
    list.note_rt_write();
    crate::cardzones::own(list, CARD_OBJECTS);
    // SAFETY: an open list; the store lives as long as the process.
    unsafe {
        let l = &list.list;
        l.SetComputeRootSignature(&store.root);
        l.SetComputeRoot32BitConstants(0, 7, constants.as_ptr().cast(), 0);
        for (i, buffer) in buffers.into_iter().enumerate() {
            l.SetComputeRootUnorderedAccessView(1 + i as u32, buffer.GetGPUVirtualAddress());
        }
        let passes: &[(usize, u32)] = if history {
            &[(1, groups), (2, groups), (3, reset_groups), (4, groups)]
        } else {
            &[(3, reset_groups), (4, groups)]
        };
        for &(stage, count) in passes {
            l.ResourceBarrier(&settle);
            l.SetPipelineState(&store.stages[stage]);
            l.Dispatch(count, 1, 1);
        }
        l.ResourceBarrier(&settle);
    }
    if logging() {
        tracing::info!(
            frame, generation, list = list.id(), token, tlas = top_level, history, pitch, shift,
            instance_capacity = bound, groups, reset_groups,
            "RR motion TLAS selected"
        );
    }
    if !history {
        return None;
    }
    list.keep(&words.0);
    // SAFETY: the title's trace writes this same UAV, held by this list.
    unsafe { list.list.ResourceBarrier(&[settled(&words.0)]) };
    static SAID: AtomicBool = AtomicBool::new(false);
    if first(&SAID) {
        tracing::info!(
            pitch,
            shift,
            "Ray Reconstruction: the specular motion follows reflected objects off the screen (said once)"
        );
    }
    Some(Bound { words, pairs: store.pairs.clone(), pitch, shift })
}

/// The words an upscaling of `render` in render frame `frame` of
/// `generation` reads, if noted, with their pitch and the reflections'
/// shift.
fn words(render: [u32; 2], frame: u64, generation: u64) -> Option<((ID3D12Resource, u64, u32), u32, u32, u64)> {
    let noted = lock(&NOTED);
    let n = &noted[pick(noted.iter().map(|n| n.at), frame, generation)?];
    let Some((pitch, shift)) = grid(n.count, render) else {
        static SAID: AtomicBool = AtomicBool::new(false);
        if first(&SAID) {
            tracing::info!(
                words = n.count,
                render = format_args!("{}x{}", render[0], render[1]),
                "Ray Reconstruction: the reflection trace's hit words are not three a texel of the reflections; \
                 reflected objects off the screen are taken as at rest (said once)"
            );
        }
        return None;
    };
    Some(((n.buffer.clone(), n.first, u32::try_from(n.count).ok()?), pitch, shift, n.top_level))
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn only_a_proven_same_list_build_bounds_instance_work() {
        let b = Build { list: 3, frame: 9, generation: 1, top: 0x1234 };
        assert_eq!(capacity(Some((b, 65)), b).div_ceil(GROUP), 2);
        for other in [Build { list: 4, ..b }, Build { frame: 8, ..b },
            Build { generation: 2, ..b }, Build { top: 0x1235, ..b }]
        {
            assert_eq!(capacity(Some((other, 65)), b), MOST);
        }
        assert_eq!(capacity(None, b), MOST);
        assert_eq!(capacity(Some((b, 0)), b), MOST);
        assert_eq!(capacity(Some((b, u32::MAX)), b), MOST);
    }

    #[test]
    fn the_words_are_three_a_texel_of_the_reflections() {
        // Traced at the render size, and at half of it, rounded either way.
        assert_eq!(pitch(3 * 1920 * 1080, [1920, 1080], 0), Some(1920));
        assert_eq!(pitch(3 * 960 * 540, [1920, 1080], 1), Some(960));
        assert_eq!(pitch(3 * 1720 * 720, [3439, 1439], 1), Some(1720));
        assert_eq!(pitch(3 * 1719 * 719, [3439, 1439], 1), Some(1719));
        // Another size, or not whole texels: none.
        assert_eq!(pitch(3 * 960 * 540, [1920, 1080], 0), None);
        assert_eq!(pitch(3 * 1920 * 1080 + 1, [1920, 1080], 0), None);
        assert_eq!(pitch(0, [0, 0], 0), None);
    }

    fn note(seq: u64, frame: u64, generation: u64) -> Note {
        Note { seq, frame, generation }
    }

    #[test]
    fn an_upscaling_reads_only_its_own_frames_hit_words() {
        let notes = [note(1, 9, 1), note(2, 10, 1), note(3, 11, 1)];
        assert_eq!(pick(notes.iter().copied(), 10, 1), Some(1));
        // A one-frame-old instance index can describe an unrelated reflection.
        assert_eq!(pick(notes[..2].iter().copied(), 11, 1), None);
        assert_eq!(pick(notes[2..].iter().copied(), 10, 1), None);
        // Stale, or of another generation: none.
        assert_eq!(pick(notes.iter().copied(), 13, 1), None);
        assert_eq!(pick(notes.iter().copied(), 10, 2), None);
    }

    #[test]
    fn only_a_complete_opaque_root_word_selects_the_trace() {
        let mut values = [0; 7];
        assert!(opaque(&values));
        assert!(!opaque(&values[..6]));
        for layer in [1, 2, u32::MAX] {
            values[6] = layer;
            assert!(!opaque(&values));
        }
    }

    #[test]
    fn a_changed_tlas_or_frame_cannot_reuse_the_same_gpu_header() {
        let a = tag(100, 8, 0x1234_5678_89ab_cdef);
        assert_ne!(a, tag(100, 8, 0x4321_5678_89ab_cdef));
        assert_ne!(a, tag(100, 8, 0x1234_5678_89ab_0000));
        assert_ne!(a, tag(100, 9, 0x1234_5678_89ab_cdef));
        assert_eq!(a[0].wrapping_add(1), tag(101, 8, 0)[0]);
    }

    #[test]
    fn derives_the_grid_only_from_complete_hit_records() {
        assert_eq!(grid(1488 * 832 * 3, [1488, 832]), Some((1488, 0)));
        assert_eq!(grid(744 * 416 * 3, [1488, 832]), Some((744, 1)));
        assert_eq!(grid(744 * 416 * 3 - 1, [1488, 832]), None);
        assert_eq!(grid(3, [u32::MAX; 2]), None);
        assert_eq!(pitch(3, [1; 2], 32), None);
    }

    #[cfg(windows)]
    #[test]
    fn the_passes_compile() {
        for entry in ENTRIES {
            let name = std::ffi::CString::new(entry).expect("an entry name");
            let entry_name = windows::core::PCSTR(name.as_ptr().cast());
            let code = crate::host::compile(SOURCE, entry_name, windows::core::s!("cs_5_1"))
                .unwrap_or_else(|e| panic!("{entry}: {e}"));
            assert!(!code.is_empty(), "{entry}");
        }
    }
}
