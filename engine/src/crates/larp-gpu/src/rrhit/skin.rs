//! Adapted from 808squigg/Fidelity v1.5.1, 7816e711 (GPL-3.0-or-later).
//!
//! Where the title's skin lighting changed the picture, for Ray
//! Reconstruction (`DLSSD.ScreenSpaceSubsurfaceScatteringGuide`). NVIDIA asks
//! for the brightness of the colour after the screen-space subsurface
//! scattering less its brightness before, `(r + 2g + b) / 4`, 0 where there
//! is no such material, in one half-float channel at the render size
//! (Streamline's DLSS-RR programming guide, 4.1.12). As beer 0.13.0 makes
//! it.
//!
//! The title adds the skin's diffuse light, blurred under the skin and
//! times its albedo, to the scene's colour with a run of tile draws (pixel
//! programs [`RESOLVES`]: one code under two bindings, which writes the
//! first target alone). The guide is that run's change of the colour:
//! - before the run's first draw, the colour's brightness is stored
//!   ([`before`]);
//! - where the run ends, the stored brightness is taken from the colour's
//!   then, in place ([`after`]): before the next other draw into the
//!   colour, a resolve draw into another, a barrier of the title's that
//!   names the colour, or where the list closes. No barrier of the title's
//!   named the colour since the run began, so it is still in the target
//!   layout its draws had it in, which the passes take it out of and back
//!   to (`crate::barriers::target_read`);
//! - the upscaling only takes a current, ordered guide ([`take`]). An
//!   unprojected guide cannot follow moving faces into a later frame.
//!
//! The passes run in the title's list between its draws
//! (`crate::draw::State::skin_guide`), which sets its own state again after
//! them. A frame without such draws has a null source, so the guide pass
//! writes zero everywhere. Only while RR is watched (`crate::dlss::rr_active`).

use std::sync::atomic::{AtomicBool, AtomicU64, AtomicUsize, Ordering::Relaxed};
use std::sync::{Arc, Mutex, MutexGuard, OnceLock};

use windows::Win32::Graphics::Direct3D12::*;
use windows::Win32::Graphics::Dxgi::Common::*;

use crate::host::{HostList, transition};
use crate::resource::HostTexture;

/// The pixel programs of the title's skin light resolve.
const RESOLVES: [&str; 2] = ["e070816c3b889df0", "3fda18401a281695"];

/// Whether a pipeline of these stages draws the skin light resolve: asked
/// once, where the pipeline is made.
pub(crate) fn resolves(stages: &[crate::pipeline::host::Stage]) -> bool {
    stages.iter().any(|stage| resolve(&stage.shader.hash))
}

fn resolve(hash: &str) -> bool {
    RESOLVES.contains(&hash)
}

const FORMAT: DXGI_FORMAT = DXGI_FORMAT_R16_FLOAT;
/// The guides a run takes in turn: one is written while the upscalings of
/// the frames before may still read others.
const RING: usize = 4;
/// A change of brightness no larger than this is none.
const LEAST: f32 = 1e-6;
/// The heaps of the passes' two views at most (one a run, held by the lists
/// that name it until they have run).
const MOST_HEAPS: usize = 16;
/// The state the guides rest in: read by NGX's evaluation.
const REST: D3D12_RESOURCE_STATES = D3D12_RESOURCE_STATE_NON_PIXEL_SHADER_RESOURCE;
const GROUP: u32 = 8;
/// What the card's time in the passes goes under (`crate::cardzones`).
const CARD_SKIN: &str = "layer: Ray Reconstruction's skin guide";

/// The two passes: 4 constants; t0 the title's colour, u0 the guide.
const SOURCE: &str = r"
cbuffer Constants : register(b0) {
    uint width;
    uint height;
    // 0: the colour's brightness is stored; 1: the stored one is taken from
    // the colour's now.
    uint after;
    float least;
};
Texture2D<float4> colour : register(t0);
RWTexture2D<float> guide : register(u0);

// Tested on its bits: the compiler may fold isfinite away.
bool finite_bits(float x) {
    return (asuint(x) & 0x7f800000u) != 0x7f800000u;
}

[numthreads(8, 8, 1)]
void main(uint3 id : SV_DispatchThreadID) {
    if (id.x >= width || id.y >= height) {
        return;
    }
    float3 c = colour[id.xy].rgb;
    // NVIDIA's luminance for the guide.
    float brightness = (c.r + 2.0 * c.g + c.b) * 0.25;
    brightness = finite_bits(brightness) ? clamp(brightness, -65504.0, 65504.0) : 0.0;
    if (after == 0u) {
        guide[id.xy] = brightness;
        return;
    }
    // As the half float holds it, so that a pixel the skin light left alone
    // gives 0, as NVIDIA asks of pixels without the material; a half
    // float's step of it (a store that rounds otherwise) is none too.
    float stored = guide[id.xy];
    float change = f16tof32(f32tof16(brightness)) - stored;
    float none = max(least, abs(stored) * (1.0 / 1024.0));
    guide[id.xy] = (finite_bits(change) && abs(change) > none) ? change : 0.0;
}
";

fn lock<T>(m: &Mutex<T>) -> MutexGuard<'_, T> {
    m.lock().unwrap_or_else(|e| e.into_inner())
}

/// The first time `flag` is set.
fn first(flag: &AtomicBool) -> bool {
    !flag.swap(true, Relaxed)
}

/// The root signature and pipeline, made once.
struct Pass {
    root: ID3D12RootSignature,
    pipeline: ID3D12PipelineState,
}

pub(crate) fn prewarm(device: &ID3D12Device) -> bool {
    pass(device).is_ok()
}

fn pass(device: &ID3D12Device) -> Result<&'static Pass, String> {
    static PASS: OnceLock<Result<Pass, String>> = OnceLock::new();
    PASS.get_or_init(|| {
        let made = (|| {
            let code = crate::host::compile(SOURCE, windows::core::s!("main"), windows::core::s!("cs_5_1"))
                .map_err(|e| format!("its pass did not compile ({e})"))?;
            let ranges = [
                D3D12_DESCRIPTOR_RANGE {
                    RangeType: D3D12_DESCRIPTOR_RANGE_TYPE_SRV,
                    NumDescriptors: 1,
                    BaseShaderRegister: 0,
                    RegisterSpace: 0,
                    OffsetInDescriptorsFromTableStart: 0,
                },
                D3D12_DESCRIPTOR_RANGE {
                    RangeType: D3D12_DESCRIPTOR_RANGE_TYPE_UAV,
                    NumDescriptors: 1,
                    BaseShaderRegister: 0,
                    RegisterSpace: 0,
                    OffsetInDescriptorsFromTableStart: 1,
                },
            ];
            let params = [
                crate::host::root_param_constants(0, 4),
                D3D12_ROOT_PARAMETER {
                    ParameterType: D3D12_ROOT_PARAMETER_TYPE_DESCRIPTOR_TABLE,
                    Anonymous: D3D12_ROOT_PARAMETER_0 {
                        DescriptorTable: D3D12_ROOT_DESCRIPTOR_TABLE {
                            NumDescriptorRanges: ranges.len() as u32,
                            pDescriptorRanges: ranges.as_ptr(),
                        },
                    },
                    ShaderVisibility: D3D12_SHADER_VISIBILITY_ALL,
                },
            ];
            let root = crate::host::root_signature_from_params(device, &params)
                .map_err(|e| format!("its root signature ({e})"))?;
            // SAFETY: the description points at the live code and root
            // signature through the call.
            let pipeline = unsafe {
                device.CreateComputePipelineState(&D3D12_COMPUTE_PIPELINE_STATE_DESC {
                    pRootSignature: std::mem::transmute_copy(&root),
                    CS: D3D12_SHADER_BYTECODE { pShaderBytecode: code.as_ptr().cast(), BytecodeLength: code.len() },
                    ..Default::default()
                })
            }
            .map_err(|e| format!("its pipeline ({e})"))?;
            Ok(Pass { root, pipeline })
        })();
        if let Err(why) = &made {
            tracing::warn!("Ray Reconstruction: the skin guide's pass was not made: {why}; there is no skin guide");
        }
        made
    })
    .as_ref()
    .map_err(Clone::clone)
}

/// A shader-visible heap of a run's two views (the colour, its guide), held
/// by every list that names it.
struct Heap {
    heap: ID3D12DescriptorHeap,
    cpu: usize,
    gpu: u64,
}

static HEAPS: Mutex<Vec<Arc<Heap>>> = Mutex::new(Vec::new());

/// A heap no run or list holds (its views may be written), or a new one.
fn heap(device: &ID3D12Device) -> Result<Arc<Heap>, String> {
    let mut heaps = lock(&HEAPS);
    if let Some(idle) = heaps.iter().find(|h| Arc::strong_count(h) == 1) {
        return Ok(idle.clone());
    }
    if heaps.len() >= MOST_HEAPS {
        return Err(format!("all {MOST_HEAPS} of its heaps are still in use"));
    }
    // SAFETY: plain creation and queries of a heap.
    let made = unsafe {
        let heap: ID3D12DescriptorHeap = device
            .CreateDescriptorHeap(&D3D12_DESCRIPTOR_HEAP_DESC {
                Type: D3D12_DESCRIPTOR_HEAP_TYPE_CBV_SRV_UAV,
                NumDescriptors: 2,
                Flags: D3D12_DESCRIPTOR_HEAP_FLAG_SHADER_VISIBLE,
                NodeMask: 0,
            })
            .map_err(|e| format!("its heap could not be made ({e})"))?;
        Heap {
            cpu: heap.GetCPUDescriptorHandleForHeapStart().ptr,
            gpu: heap.GetGPUDescriptorHandleForHeapStart().ptr,
            heap,
        }
    };
    let made = Arc::new(made);
    heaps.push(made.clone());
    Ok(made)
}

/// The guides at one size, taken in turn.
struct Ring {
    size: [u32; 2],
    guides: Vec<Arc<ID3D12Resource>>,
    next: usize,
}

static RING_GUIDES: Mutex<Option<Ring>> = Mutex::new(None);

/// The pool owns one reference. A recording or in-flight list owns
/// another until reset. Never overwrite a guide that NGX may still read.
fn idle<T>(slots: &[Arc<T>], next: usize) -> Option<usize> {
    (0..slots.len()).map(|i| (next + i) % slots.len()).find(|&i| Arc::strong_count(&slots[i]) == 1)
}

/// The next guide of the ring at `size` (made anew at another size; the old
/// ones go once the lists that named them have run). Its note goes: it is
/// a new run's now.
fn next_guide(device: &ID3D12Device, size: [u32; 2]) -> Result<Arc<ID3D12Resource>, String> {
    let guide = {
        let mut ring = lock(&RING_GUIDES);
        if ring.as_ref().is_none_or(|r| r.size != size) {
            *ring = None;
            let desc = D3D12_RESOURCE_DESC {
                Dimension: D3D12_RESOURCE_DIMENSION_TEXTURE2D,
                Width: u64::from(size[0]),
                Height: size[1],
                DepthOrArraySize: 1,
                MipLevels: 1,
                Format: FORMAT,
                SampleDesc: DXGI_SAMPLE_DESC { Count: 1, Quality: 0 },
                Flags: D3D12_RESOURCE_FLAG_ALLOW_UNORDERED_ACCESS,
                ..Default::default()
            };
            let guides = (0..RING)
                .map(|_| crate::rrdecode::convert::texture(device, &desc, REST, "the skin guide").map(Arc::new))
                .collect::<Result<Vec<_>, _>>()?;
            tracing::info!(
                size = format_args!("{}x{}", size[0], size[1]),
                "Ray Reconstruction: skin guides made ({RING} R16F)"
            );
            *ring = Some(Ring { size, guides, next: 0 });
        }
        let ring = ring.as_mut().ok_or("no skin guides")?;
        // Serialize the last possible Weak::upgrade with the idle test.
        let mut finished = lock(&FINISHED);
        let i = idle(&ring.guides, ring.next).ok_or("all skin guides are still in use")?;
        ring.next = (i + 1) % RING;
        let guide = ring.guides[i].clone();
        finished.retain(|f| f.guide.strong_count() > 0 && f.guide.as_ptr() != Arc::as_ptr(&guide));
        guide
    };
    Ok(guide)
}

/// The format a shader reads the title's colour in, by its host texture's.
fn view_format(format: DXGI_FORMAT) -> Option<DXGI_FORMAT> {
    match format {
        DXGI_FORMAT_R16G16B16A16_TYPELESS | DXGI_FORMAT_R16G16B16A16_FLOAT => Some(DXGI_FORMAT_R16G16B16A16_FLOAT),
        DXGI_FORMAT_R32G32B32A32_TYPELESS | DXGI_FORMAT_R32G32B32A32_FLOAT => Some(DXGI_FORMAT_R32G32B32A32_FLOAT),
        DXGI_FORMAT_R11G11B10_FLOAT => Some(DXGI_FORMAT_R11G11B10_FLOAT),
        _ => None,
    }
}

/// Runs under way in any list ([`Run`]).
static RUNS: AtomicUsize = AtomicUsize::new(0);

/// Whether a list has a run under way: the title's barriers and list closes
/// look for a run's end only then.
pub(crate) fn running() -> bool {
    RUNS.load(Relaxed) != 0
}

/// A copy or clear is not a skin-light draw. Invalidate both an open
/// difference pass and a finished guide still waiting for its consumer.
/// Weak flags keep no texture alive. Only rare skin draws arm this check.
struct Watch {
    target: usize,
    valid: std::sync::Weak<AtomicBool>,
}

static WATCHES: Mutex<Vec<Watch>> = Mutex::new(Vec::new());
static WATCH_FRAME: AtomicU64 = AtomicU64::new(0);

fn watch(target: usize, frame: u64) -> Arc<AtomicBool> {
    let valid = Arc::new(AtomicBool::new(true));
    let mut watches = lock(&WATCHES);
    watches.retain(|w| w.valid.strong_count() != 0);
    watches.push(Watch { target, valid: Arc::downgrade(&valid) });
    WATCH_FRAME.fetch_max(frame, std::sync::atomic::Ordering::Release);
    valid
}

fn invalidate(watches: &[Watch], target: usize) {
    for w in watches.iter().filter(|w| w.target == target) {
        if let Some(valid) = w.valid.upgrade() {
            valid.store(false, std::sync::atomic::Ordering::Release);
        }
    }
}

#[inline]
pub(crate) fn overwrite(target: usize) {
    let frame = WATCH_FRAME.load(std::sync::atomic::Ordering::Acquire);
    if frame != 0 && frame == super::frame() {
        invalidate(&lock(&WATCHES), target);
    }
}

/// A run of the skin light's draws under way in a list: the colour's
/// brightness stored in `guide`, waiting for the run's end.
pub(crate) struct Run {
    /// The title's colour texture the run draws into.
    pub(crate) target: usize,
    valid: Arc<AtomicBool>,
    colour: Arc<HostTexture>,
    guide: Arc<ID3D12Resource>,
    heap: Arc<Heap>,
    size: [u32; 2],
    frame: u64,
    generation: u64,
}

impl Drop for Run {
    fn drop(&mut self) {
        RUNS.fetch_sub(1, Relaxed);
    }
}

/// Records one of the two passes into `list`: the colour's brightness into
/// the guide (`after` false), or the guide taken from it (`after` true).
/// Nothing is recorded where it fails.
fn record(list: &HostList, run: &Run, after: bool) -> Result<(), String> {
    let device = &crate::host::host().ok_or("no host device")?.device;
    let pass = pass(device)?;
    let words = [run.size[0], run.size[1], u32::from(after), LEAST.to_bits()];
    let [read, back] = crate::barriers::target_read(&run.colour.texture);
    // U6 can coalesce a title transition until the next bind or close.
    // These passes run before those operations, so consume it here first.
    crate::barriers::flush(list);
    list.mark_work();
    list.keep(&pass.root);
    list.keep(&pass.pipeline);
    list.hold(Box::new((run.heap.clone(), run.colour.clone(), run.guide.clone())));
    crate::cardzones::own(list, CARD_SKIN);
    // SAFETY: an open list; our heap, root signature, pipeline and guide,
    // and the title's colour, alive through the list's run (held and kept
    // above). The colour is in the target layout the title's draws had it
    // in (the caller's word), taken to a read layout and back; the guide
    // rests in REST in every list.
    unsafe {
        crate::barriers::record_textures7(&list.list7, &[read]);
        list.list.ResourceBarrier(&[transition(&run.guide, REST, D3D12_RESOURCE_STATE_UNORDERED_ACCESS)]);
        list.list.SetDescriptorHeaps(&[Some(run.heap.heap.clone())]);
        list.list.SetComputeRootSignature(&pass.root);
        list.list.SetPipelineState(&pass.pipeline);
        list.list.SetComputeRoot32BitConstants(0, words.len() as u32, words.as_ptr().cast(), 0);
        list.list.SetComputeRootDescriptorTable(1, D3D12_GPU_DESCRIPTOR_HANDLE { ptr: run.heap.gpu });
        list.list.Dispatch(run.size[0].div_ceil(GROUP), run.size[1].div_ceil(GROUP), 1);
        list.list.ResourceBarrier(&[transition(&run.guide, D3D12_RESOURCE_STATE_UNORDERED_ACCESS, REST)]);
        crate::barriers::record_textures7(&list.list7, &[back]);
    }
    Ok(())
}

/// Before the first draw of a run into the title's colour `target`, which
/// the draw's targets have in the target layout: its brightness stored, the
/// list's state then the pass's. `None` where it could not be (said once).
pub(crate) fn before(list: &HostList, target: usize) -> Option<Run> {
    let (generation, frame) = (super::generation(), super::frame());
    if !crate::dlss::rr_active() || !crate::rrdecode::fidelity() || frame == 0 {
        return None;
    }
    let begun = (|| {
        let device = &crate::host::host().ok_or("no host device")?.device;
        let colour = super::layers::live_copy(target).ok_or("the colour has no live host copy")?;
        // SAFETY: a live texture.
        let desc = unsafe { colour.texture.GetDesc() };
        let view = view_format(desc.Format).ok_or_else(|| format!("the colour's format {} is not one it reads", desc.Format.0))?;
        if colour.rest().is_some() || desc.Dimension != D3D12_RESOURCE_DIMENSION_TEXTURE2D
            || desc.Flags.contains(D3D12_RESOURCE_FLAG_DENY_SHADER_RESOURCE)
            || !desc.Flags.contains(D3D12_RESOURCE_FLAG_ALLOW_RENDER_TARGET)
            || desc.Width == 0 || desc.Width > u64::from(u32::MAX) || desc.Height == 0
        {
            return Err("unsupported skin colour texture".to_owned());
        }
        if colour.shape() != [1, 1, 1] || desc.SampleDesc.Count != 1 {
            return Err(format!(
                "the colour has {:?} mips, slices and planes and {} samples",
                colour.shape(),
                desc.SampleDesc.Count
            ));
        }
        let size = [desc.Width as u32, desc.Height];
        let guide = next_guide(device, size)?;
        let heap = heap(device)?;
        // SAFETY: views of live textures into a heap no list holds.
        unsafe {
            let step = device.GetDescriptorHandleIncrementSize(D3D12_DESCRIPTOR_HEAP_TYPE_CBV_SRV_UAV) as usize;
            let srv = D3D12_SHADER_RESOURCE_VIEW_DESC {
                Format: view,
                ViewDimension: D3D12_SRV_DIMENSION_TEXTURE2D,
                Shader4ComponentMapping: D3D12_DEFAULT_SHADER_4_COMPONENT_MAPPING,
                Anonymous: D3D12_SHADER_RESOURCE_VIEW_DESC_0 {
                    Texture2D: D3D12_TEX2D_SRV { MipLevels: 1, ..Default::default() },
                },
            };
            let uav = D3D12_UNORDERED_ACCESS_VIEW_DESC {
                Format: FORMAT,
                ViewDimension: D3D12_UAV_DIMENSION_TEXTURE2D,
                Anonymous: D3D12_UNORDERED_ACCESS_VIEW_DESC_0 { Texture2D: D3D12_TEX2D_UAV::default() },
            };
            device.CreateShaderResourceView(&colour.texture, Some(&srv), D3D12_CPU_DESCRIPTOR_HANDLE { ptr: heap.cpu });
            device.CreateUnorderedAccessView(
                guide.as_ref(),
                None,
                Some(&uav),
                D3D12_CPU_DESCRIPTOR_HANDLE { ptr: heap.cpu + step },
            );
        }
        let valid = watch(target, frame);
        if generation != super::generation() || frame != super::frame() {
            return Err("render changed during skin capture".to_owned());
        }
        RUNS.fetch_add(1, Relaxed);
        let run = Run { target, colour, guide, heap, size, frame, generation, valid };
        record(list, &run, false)?;
        Ok::<_, String>(run)
    })();
    static SAID: AtomicBool = AtomicBool::new(false);
    match begun {
        Ok(run) => Some(run),
        Err(why) => {
            if first(&SAID) {
                tracing::warn!("Ray Reconstruction: no skin guide: {why} (said once)");
            }
            None
        }
    }
}

/// Where the run ends, its colour in the target layout still: the stored
/// brightness taken from the colour's, and the guide noted for the
/// upscaling. True if the pass was recorded (the list's state is then its
/// own).
pub(crate) fn after(list: &HostList, run: Run) -> bool {
    if run.frame != super::frame() || run.generation != super::generation()
        || !run.valid.load(std::sync::atomic::Ordering::Acquire)
        || !crate::dlss::rr_active() || !crate::rrdecode::fidelity()
    {
        return false;
    }
    let finished = match super::layers::live_copy(run.target) {
        Some(alive) if Arc::ptr_eq(&alive, &run.colour) => record(list, &run, true),
        _ => Err("the colour's host copy is gone".to_owned()),
    };
    if let Err(why) = finished {
        static SAID: AtomicBool = AtomicBool::new(false);
        if first(&SAID) {
            tracing::warn!("Ray Reconstruction: a skin guide is left unfinished: {why} (said once)");
        }
        return false;
    }
    let _ = list.rr_input(&run.colour, true);
    let receipt = super::order::Receipt::record(list);
    let at = Note { seq: SEQ.fetch_add(1, Relaxed) + 1, frame: run.frame, generation: run.generation, size: run.size };
    {
        let mut finished = lock(&FINISHED);
        finished.retain(|f| f.guide.strong_count() > 0 && f.guide.as_ptr() != Arc::as_ptr(&run.guide));
        if finished.len() >= RING {
            finished.remove(0);
        }
        finished.push(Finished {
            at, receipt, valid: run.valid.clone(),
            colour: Arc::downgrade(&run.colour), guide: Arc::downgrade(&run.guide),
        });
    }
    static SAID: AtomicBool = AtomicBool::new(false);
    if first(&SAID) {
        tracing::info!(
            size = format_args!("{}x{}", at.size[0], at.size[1]),
            "Ray Reconstruction: the skin light's change is taken for the skin guide (said once)"
        );
    }
    true
}

/// What tells the finished guides apart.
#[derive(Clone, Copy, Debug, PartialEq)]
struct Note {
    /// The order they were finished in.
    seq: u64,
    frame: u64,
    generation: u64,
    size: [u32; 2],
}

struct Finished {
    at: Note,
    valid: Arc<AtomicBool>,
    receipt: super::order::Receipt,
    colour: std::sync::Weak<HostTexture>,
    guide: std::sync::Weak<ID3D12Resource>,
}

/// The finished guides, the newest last; one a guide, [`RING`] at most.
static FINISHED: Mutex<Vec<Finished>> = Mutex::new(Vec::new());
static SEQ: AtomicU64 = AtomicU64::new(0);

/// The guide an upscaling of `render` in render frame `frame` of
/// `generation` takes. No previous, future or differently sized guide.
fn pick(notes: impl Iterator<Item = Note>, render: [u32; 2], frame: u64, generation: u64) -> Option<usize> {
    notes
        .enumerate()
        .filter(|(_, n)| n.size == render && n.generation == generation && n.frame == frame)
        .max_by_key(|(_, n)| n.seq)
        .map(|(i, _)| i)
}

/// Called from the consumer's deferred descriptor update. Both the same
/// list and a different producer must have passed the producer receipt
/// in submission order. Recording order alone cannot establish that.
/// The caller retains the returned lease in that submission's OnceLock.
pub(crate) fn take(
    list: &HostList, cursor: usize, render: [u32; 2], frame: u64, generation: u64,
) -> Option<Arc<ID3D12Resource>> {
    let candidate = (|| {
        if frame == 0 || generation != super::generation() {
            return Err("reset");
        }
        let finished = lock(&FINISHED);
        let i = pick(finished.iter().map(|f| f.at), render, frame, generation)
            .ok_or("no current skin resolve")?;
        let f = &finished[i];
        if !f.valid.load(std::sync::atomic::Ordering::Acquire) {
            return Err("colour cleared or copied");
        }
        let producer = f.receipt.producer();
        if !ordered(producer, list.id(), f.receipt.ready()) {
            return Err("skin producer not submitted before decode");
        }
        Ok((f.guide.upgrade().ok_or("guide retired")?,
            f.colour.upgrade().ok_or("colour retired")?, producer))
    })();
    if super::objects::logging() {
        tracing::info!(
            frame, generation, list = list.id(), bound = candidate.is_ok(),
            producer = ?candidate.as_ref().ok().map(|(_, _, producer)| *producer),
            reason = ?candidate.as_ref().err(), "RR skin input at submission"
        );
    }
    let (guide, colour, _) = candidate.ok()?;
    // Match the producer's rr_input(write) dependency on this same
    // colour. Never call hold or defer again inside the deferred FIFO.
    let _ = list.rr_read(&colour, cursor);
    static SAID: AtomicBool = AtomicBool::new(false);
    if first(&SAID) {
        tracing::info!("Ray Reconstruction: the skin guide is given (said once)");
    }
    Some(guide)
}

fn ordered(producer: u64, consumer: u64, submitted: bool) -> bool {
    producer != 0 && consumer != 0 && submitted
}

/// Nothing seen before holds (`super::invalidate`): the notes go, and the
/// guides once the lists that named them have run.
pub(crate) fn forget() {
    lock(&FINISHED).clear();
    *lock(&RING_GUIDES) = None;
}

#[cfg(test)]
mod tests {
    use super::*;

    fn note(seq: u64, frame: u64, size: [u32; 2]) -> Note {
        Note { seq, frame, generation: 1, size }
    }

    #[test]
    fn the_upscaling_takes_its_own_frames_guide_of_its_size() {
        let render = [1712, 960];
        let notes = [note(1, 9, render), note(2, 10, render), note(3, 10, [856, 480]), note(4, 9, render)];
        // Its own frame's, though one finished later is there.
        assert_eq!(pick(notes.iter().copied(), render, 10, 1), Some(1));
        // No skin draws this frame. Faces may have moved or left the view.
        assert_eq!(pick([notes[0], notes[3]].iter().copied(), render, 10, 1), None);
        assert_eq!(pick(notes.iter().copied(), [856, 480], 10, 1), Some(2));
        assert_eq!(pick(notes.iter().copied(), [640, 360], 10, 1), None);
    }

    #[test]
    fn a_stale_later_or_other_generations_guide_is_not_given() {
        let render = [1712, 960];
        let notes = [note(1, 3, render)];
        assert_eq!(pick(notes.iter().copied(), render, 3, 1), Some(0));
        assert_eq!(pick(notes.iter().copied(), render, 4, 1), None);
        assert_eq!(pick(notes.iter().copied(), render, 2, 1), None);
        assert_eq!(pick(notes.iter().copied(), render, 3, 2), None);
    }

    #[test]
    fn a_clear_or_copy_only_cancels_the_matching_colour() {
        let flags = [Arc::new(AtomicBool::new(true)), Arc::new(AtomicBool::new(true))];
        let watches = [0, 1].map(|i| Watch { target: i + 1, valid: Arc::downgrade(&flags[i]) });
        invalidate(&watches, 1);
        assert!(!flags[0].load(Relaxed));
        assert!(flags[1].load(Relaxed));
        assert!(!ordered(7, 8, false));
        assert!(!ordered(7, 7, false), "same list, producer after consumer");
        assert!(ordered(7, 7, true));
        assert!(ordered(7, 8, true));
        assert!(!ordered(0, 0, true));
    }

    #[test]
    fn held_skin_guides_are_never_reused_or_pinned_by_completed_notes() {
        let ring = [Arc::new(10), Arc::new(20)];
        let old_note = Arc::downgrade(&ring[0]);
        let reader = ring[0].clone();
        assert_eq!(idle(&ring, 0), Some(1));
        let producer = ring[1].clone();
        assert_eq!(idle(&ring, 1), None);
        drop(reader);
        assert_eq!(idle(&ring, 1), Some(0));
        drop(producer);
        assert_eq!(idle(&ring, 1), Some(1));
        assert_eq!(old_note.strong_count(), 1);
    }

    #[cfg(windows)]
    #[test]
    fn the_skin_guide_compiles() {
        let code = crate::host::compile(SOURCE, windows::core::s!("main"), windows::core::s!("cs_5_1"))
            .expect("skin guide must compile under FXC cs_5_1");
        assert!(!code.is_empty());
    }

    #[test]
    fn the_resolves_and_their_colours_are_known() {
        assert!(RESOLVES.iter().all(|hash| resolve(hash)));
        assert!(!resolve("441c0b3940ddfa2d"));
        assert_eq!(view_format(DXGI_FORMAT_R16G16B16A16_TYPELESS), Some(DXGI_FORMAT_R16G16B16A16_FLOAT));
        assert_eq!(view_format(DXGI_FORMAT_R11G11B10_FLOAT), Some(DXGI_FORMAT_R11G11B10_FLOAT));
        assert_eq!(view_format(DXGI_FORMAT_R8G8B8A8_UNORM), None);
    }
}
