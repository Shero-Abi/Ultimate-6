//! Hot reload of one live compute program (developer mode only, `crate::devmode`).
//!
//! The launcher names a program (`target <hash>`). Its compute pipelines are
//! taken in as the title binds them ([`pick`] queues them, the `u6-dev`
//! worker registers them), the bytes the running pipeline was made from are
//! exported, and an alternative container (`load <file>`) is checked
//! ([`facts`], [`compatible`], `dxil.dll`) and made into a pipeline with the
//! **same root signature** for every pipeline taken in. Which of the two the
//! bind path sets is switched at a present ([`presented`]); every bind is
//! counted, so the status says what actually ran.
//!
//! Lifetimes: the registry keeps a reference to each original pipeline and
//! root signature (their addresses cannot be reused while the target is
//! armed) and to each alternative. A bind that sets an alternative hands the
//! list a reference of its own (`HostList::keep_pipeline`), kept until the
//! list is reset after the card ran it; dropping the registry's afterwards is
//! safe. Nothing here writes to the shader cache, the pipeline blobs or the
//! replacement folder. No driver call or file access runs on the bind path:
//! it reads atomics, takes a read lock with `try_read` and, for a pipeline
//! not seen yet, pushes onto a queue with `try_lock`.

use crate::pipeline::Translated;
use crate::pipeline::host::HostPipeline;
use larp_shader::{Container, DxilProgram, FourCC, ShaderKind};
use std::sync::atomic::{AtomicBool, AtomicU8, AtomicU64, Ordering::*};
use std::sync::{Arc, Mutex, RwLock};
use windows::Win32::Graphics::Direct3D12::{
    D3D12_COMPUTE_PIPELINE_STATE_DESC, D3D12_SHADER_BYTECODE, ID3D12PipelineState,
    ID3D12RootSignature,
};
use windows::core::Interface;

/// The most pipelines of one program taken in.
const LIMIT: usize = 16;
/// Largest container accepted.
pub(crate) const MAX_BYTES: u64 = 8 << 20;

/// Original or alternative, as requested and as bound ([`presented`]).
pub(crate) const ORIGINAL: u8 = 0;
pub(crate) const ALTERNATIVE: u8 = 1;

/// A target is armed: the one atomic the bind path reads otherwise.
static ARMED: AtomicBool = AtomicBool::new(false);
/// The armed program's hash (its 16 hex digits as a number).
static TARGET: AtomicU64 = AtomicU64::new(0);
static REQUESTED: AtomicU8 = AtomicU8::new(ORIGINAL);
static EFFECTIVE: AtomicU8 = AtomicU8::new(ORIGINAL);
/// The frame the effective mode last changed at.
static SINCE: AtomicU64 = AtomicU64::new(0);
/// Frames presented under each effective mode since the last report.
static WINDOW: [AtomicU64; 2] = [AtomicU64::new(0), AtomicU64::new(0)];
/// Binds of the program's pipelines that were not taken in, by reason:
/// another stage count, an uber twin or quad variant; the limit; a busy queue.
pub(crate) static REFUSED: [AtomicU64; 3] =
    [AtomicU64::new(0), AtomicU64::new(0), AtomicU64::new(0)];
pub(crate) const REFUSAL_NAMES: [&str; 3] = [
    "not a plain one-stage compute pipeline (uber twin, quad or several stages)",
    "more than 16 pipelines of the program",
    "registry busy at bind (retried at the next bind)",
];
/// Binds that found the registry locked by the worker and bound the original.
pub(crate) static BUSY: AtomicU64 = AtomicU64::new(0);

/// Real binds of one taken-in pipeline since the mode last changed.
#[derive(Default)]
pub(crate) struct Counters {
    pub(crate) original: AtomicU64,
    pub(crate) alternative: AtomicU64,
    pub(crate) last_frame: AtomicU64,
}

/// An alternative pipeline for one original.
pub(crate) struct Alt {
    pub(crate) pso: ID3D12PipelineState,
    pub(crate) generation: u64,
    /// What the card's time spent in it goes under (`crate::cardzones`).
    pub(crate) card_name: &'static str,
}

/// A pipeline of the target program, as the title bound it.
pub(crate) struct Target {
    pub(crate) pso: ID3D12PipelineState,
    pub(crate) root: ID3D12RootSignature,
    pub(crate) shader: Arc<crate::pipeline::Shader>,
    pub(crate) fallback: bool,
    pub(crate) specialized: Option<Arc<Translated>>,
    pub(crate) name: Arc<str>,
    pub(crate) counters: Arc<Counters>,
    pub(crate) alt: Option<Alt>,
}

// SAFETY: COM pointers of free-threaded D3D12 objects, and shared program data.
unsafe impl Send for Target {}
// SAFETY: as above; the objects' methods used here are free-threaded.
unsafe impl Sync for Target {}

impl Target {
    fn raw(&self) -> usize {
        self.pso.as_raw() as usize
    }

    /// The translation the running pipeline was made from.
    pub(crate) fn translated(&self) -> Option<&Translated> {
        if let Some(t) = &self.specialized {
            return Some(t);
        }
        if self.fallback {
            self.shader.unreplaced_translated()
        } else {
            self.shader.translated()
        }
    }

    /// The bytes the running pipeline was made from.
    pub(crate) fn original_bytes(&self) -> Option<Arc<[u8]>> {
        self.translated()?.dxil_bytes(&self.shader)
    }
}

pub(crate) static REGISTRY: RwLock<Vec<Target>> = RwLock::new(Vec::new());
/// Pipelines seen at bind and not registered yet (the worker takes them).
pub(crate) static PENDING: Mutex<Vec<Target>> = Mutex::new(Vec::new());

/// The 16 hex digits of a program's hash as a number.
pub(crate) fn hash_number(hash: &str) -> Option<u64> {
    (hash.len() == 16
        && hash
            .bytes()
            .all(|b| b.is_ascii_digit() || (b'a'..=b'f').contains(&b)))
    .then(|| u64::from_str_radix(hash, 16).ok())
    .flatten()
}

/// A selected target must run the exported primary even while no alternative
/// is active. Otherwise the "original" side would time an aligned companion.
/// Take a single snapshot of the selection for both decisions.
#[inline(always)]
pub(crate) fn pick(p: &HostPipeline) -> (bool, Option<(ID3D12PipelineState, &'static str)>) {
    if !ARMED.load(Relaxed) || !p.compute {
        return (false, None);
    }
    let Some(stage) = p.stages.first() else { return (false, None) };
    if hash_number(&stage.shader.hash) != Some(TARGET.load(Acquire)) {
        return (false, None);
    }
    (true, pick_armed(p, stage))
}

#[inline(never)]
fn pick_armed(p: &HostPipeline, stage: &crate::pipeline::host::Stage) -> Option<(ID3D12PipelineState, &'static str)> {
    if p.stages.len() != 1 || p.uber.is_some() || p.quad_stage || stage.quad {
        REFUSED[0].fetch_add(1, Relaxed);
        return None;
    }
    let raw = p.pso.as_raw() as usize;
    let Ok(registry) = REGISTRY.try_read() else {
        BUSY.fetch_add(1, Relaxed);
        return None;
    };
    let Some(t) = registry.iter().find(|t| t.raw() == raw) else {
        let full = registry.len() >= LIMIT;
        drop(registry);
        if full {
            REFUSED[1].fetch_add(1, Relaxed);
        } else {
            enqueue(p, stage);
        }
        return None;
    };
    t.counters
        .last_frame
        .store(crate::frame::current(), Relaxed);
    if EFFECTIVE.load(Acquire) == ALTERNATIVE
        && let Some(alt) = &t.alt
    {
        t.counters.alternative.fetch_add(1, Relaxed);
        return Some((alt.pso.clone(), alt.card_name));
    }
    t.counters.original.fetch_add(1, Relaxed);
    None
}

#[cold]
fn enqueue(p: &HostPipeline, stage: &crate::pipeline::host::Stage) {
    let raw = p.pso.as_raw() as usize;
    let Ok(mut pending) = PENDING.try_lock() else {
        REFUSED[2].fetch_add(1, Relaxed);
        return;
    };
    if pending.len() >= LIMIT || pending.iter().any(|t| t.raw() == raw) {
        return;
    }
    pending.push(Target {
        pso: p.pso.clone(),
        root: p.root.clone(),
        shader: stage.shader.clone(),
        fallback: stage.fallback,
        specialized: stage.specialized.clone(),
        name: p.name.clone(),
        counters: Arc::default(),
        alt: None,
    });
}

/// At each present: the requested mode becomes the bound one, and the frame
/// is counted under it.
pub(crate) fn presented(frame: u64) {
    let requested = REQUESTED.load(Acquire);
    if EFFECTIVE.swap(requested, AcqRel) != requested {
        SINCE.store(frame, Relaxed);
        if let Ok(registry) = REGISTRY.try_read() {
            for t in registry.iter() {
                t.counters.original.store(0, Relaxed);
                t.counters.alternative.store(0, Relaxed);
            }
        }
    }
    WINDOW[usize::from(requested & 1)].fetch_add(1, Relaxed);
}

/// Frames under the original and the alternative since the last call.
pub(crate) fn window_frames() -> [u64; 2] {
    [WINDOW[0].swap(0, Relaxed), WINDOW[1].swap(0, Relaxed)]
}

pub(crate) fn requested() -> u8 {
    REQUESTED.load(Acquire)
}
pub(crate) fn effective() -> u8 {
    EFFECTIVE.load(Acquire)
}
pub(crate) fn since() -> u64 {
    SINCE.load(Relaxed)
}
/// Back to the original at once (`unload`), not at the next present: the
/// alternatives are released right after.
pub(crate) fn release_to_original(frame: u64) {
    REQUESTED.store(ORIGINAL, Release);
    if EFFECTIVE.swap(ORIGINAL, AcqRel) != ORIGINAL {
        SINCE.store(frame, Relaxed);
    }
}
pub(crate) fn request(mode: u8) {
    REQUESTED.store(mode, Release);
}

/// Arms `hash` (or nothing): the registry is emptied first, so no pipeline
/// of an earlier target stays bound in place of its original.
pub(crate) fn arm(hash: Option<u64>) {
    ARMED.store(false, Release);
    REQUESTED.store(ORIGINAL, Release);
    EFFECTIVE.store(ORIGINAL, Release);
    REGISTRY.write().unwrap_or_else(|e| e.into_inner()).clear();
    PENDING.lock().unwrap_or_else(|e| e.into_inner()).clear();
    for r in &REFUSED {
        r.store(0, Relaxed);
    }
    BUSY.store(0, Relaxed);
    if let Some(hash) = hash {
        TARGET.store(hash, Release);
        ARMED.store(true, Release);
    }
}

/// What a container says about itself, for [`compatible`].
#[derive(Debug, Clone, PartialEq)]
pub(crate) struct Facts {
    pub(crate) kind: ShaderKind,
    pub(crate) model: (u8, u8),
    pub(crate) bindings: Vec<Binding>,
    pub(crate) threads: Option<[u32; 3]>,
    /// Minimum and maximum wave lane count (`PSV0`).
    pub(crate) wave: (u32, u32),
}

/// A resource bound by register (`PSV0`): type (1 sampler, 2 CBV, 3..5 SRV,
/// 6..9 UAV), space, lower and upper register.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub(crate) struct Binding {
    pub(crate) kind: u32,
    pub(crate) space: u32,
    pub(crate) lower: u32,
    pub(crate) upper: u32,
}

impl std::fmt::Display for Binding {
    fn fmt(&self, f: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        let class = match self.kind {
            1 => 's',
            2 => 'b',
            3..=5 => 't',
            6..=9 => 'u',
            _ => '?',
        };
        write!(f, "type{} {class}{}", self.kind, self.lower)?;
        if self.upper != self.lower {
            write!(f, "..{}", self.upper)?;
        }
        write!(f, " space{}", self.space)
    }
}

/// Reads `bytes` as a compute program container.
pub(crate) fn facts(bytes: &[u8]) -> Result<Facts, String> {
    let c = Container::parse(bytes).map_err(|e| format!("not a DXBC container ({e})"))?;
    if c.size != bytes.len() {
        return Err(format!(
            "{} bytes, the container says {}",
            bytes.len(),
            c.size
        ));
    }
    let dxil: Vec<_> = c
        .parts
        .iter()
        .filter(|p| p.fourcc == FourCC::DXIL)
        .collect();
    if dxil.len() != 1 {
        return Err(format!("{} DXIL parts (one wanted)", dxil.len()));
    }
    if c.part(FourCC::RTS0).is_some() {
        return Err("it carries a root signature (RTS0); the running pipeline's is used".into());
    }
    let program = DxilProgram::parse(dxil[0].data)
        .map_err(|e| format!("its DXIL part does not parse: {e}"))?;
    let psv = c
        .part(FourCC::PSV0)
        .ok_or("no PSV0 part: bindings and thread group cannot be checked")?
        .data;
    let word = |at: usize| {
        psv.get(at..at + 4)
            .map(|b| u32::from_le_bytes(b.try_into().expect("4 bytes")))
            .ok_or("PSV0 cut short".to_owned())
    };
    let info = word(0)? as usize;
    let wave = if info >= 24 {
        (word(4 + 16)?, word(4 + 20)?)
    } else {
        (0, u32::MAX)
    };
    let threads = if info >= 48 {
        Some([word(4 + 36)?, word(4 + 40)?, word(4 + 44)?])
    } else {
        None
    };
    let count = word(4 + info)? as usize;
    if count > psv.len().saturating_sub(12 + info) / 16 {
        return Err("PSV0 resource count exceeds the table".to_owned());
    }
    let mut bindings = Vec::with_capacity(count);
    if count > 0 {
        let stride = word(8 + info)? as usize;
        if stride < 16 || stride > psv.len().saturating_sub(12 + info) / count {
            return Err(format!("PSV0 resource records of {stride} bytes"));
        }
        for i in 0..count {
            let at = 12 + info + i * stride;
            bindings.push(Binding {
                kind: word(at)?,
                space: word(at + 4)?,
                lower: word(at + 8)?,
                upper: word(at + 12)?,
            });
        }
    }
    Ok(Facts {
        kind: program.kind,
        model: program.shader_model,
        bindings,
        threads,
        wave,
    })
}

/// Whether a program with `alt`'s facts may run with the root signature and
/// dispatches of one with `original`'s: compute, each binding inside one of
/// the same type and space, the same thread group, a fixed wave size kept.
pub(crate) fn compatible(original: &Facts, alt: &Facts) -> Result<(), String> {
    if alt.kind != ShaderKind::Compute || original.kind != ShaderKind::Compute {
        return Err(format!("a {:?} program, compute wanted", alt.kind));
    }
    for b in &alt.bindings {
        let covered = original.bindings.iter().any(|o| {
            o.kind == b.kind && o.space == b.space && o.lower <= b.lower && b.upper <= o.upper
        });
        if !covered {
            return Err(format!(
                "binds {b}, which the running pipeline does not (only a subset of its bindings may be used)"
            ));
        }
    }
    match (original.threads, alt.threads) {
        (Some(a), Some(b)) if a == b => {}
        (Some(a), Some(b)) => return Err(format!("numthreads {b:?}, the original has {a:?}")),
        _ => {
            return Err(
                "numthreads cannot be proven equal (PSV0 runtime info before version 2)".into(),
            );
        }
    }
    let fixed = |(min, max): (u32, u32)| (min == max && min != 0).then_some(min);
    if let Some(n) = fixed(original.wave)
        && fixed(alt.wave) != Some(n)
    {
        return Err(format!(
            "the original requires wave size {n}, the alternative {:?}",
            alt.wave
        ));
    }
    Ok(())
}

/// A compute pipeline from `bytes` with `root`, no cached blob.
pub(crate) fn create(
    root: &ID3D12RootSignature,
    bytes: &[u8],
) -> Result<ID3D12PipelineState, String> {
    let host = crate::host::host().ok_or("no host device")?;
    let device = &host.device;
    // SAFETY: a live device; the query has no inputs.
    unsafe { device.GetDeviceRemovedReason() }
        .map_err(|e| format!("device removed before creation: {e}"))?;
    let desc = D3D12_COMPUTE_PIPELINE_STATE_DESC {
        // SAFETY: borrowed for the synchronous call; the field never releases it.
        pRootSignature: unsafe { std::mem::transmute_copy(root) },
        CS: D3D12_SHADER_BYTECODE {
            pShaderBytecode: bytes.as_ptr().cast(),
            BytecodeLength: bytes.len(),
        },
        ..Default::default()
    };
    // SAFETY: root and bytes outlive the synchronous driver call.
    let pso: ID3D12PipelineState = unsafe { device.CreateComputePipelineState(&desc) }
        .map_err(|e| format!("CreateComputePipelineState: {e}"))?;
    // SAFETY: as above.
    unsafe { device.GetDeviceRemovedReason() }
        .map_err(|e| format!("device removed after creation: {e}"))?;
    Ok(pso)
}

#[cfg(test)]
mod tests {
    use super::*;

    fn psv(info: usize, threads: [u32; 3], wave: (u32, u32), bindings: &[[u32; 4]]) -> Vec<u8> {
        let mut out = (info as u32).to_le_bytes().to_vec();
        let mut i = vec![0u8; info];
        if info >= 24 {
            i[16..20].copy_from_slice(&wave.0.to_le_bytes());
            i[20..24].copy_from_slice(&wave.1.to_le_bytes());
        }
        if info >= 48 {
            for (k, n) in threads.iter().enumerate() {
                i[36 + 4 * k..40 + 4 * k].copy_from_slice(&n.to_le_bytes());
            }
        }
        out.extend(i);
        out.extend((bindings.len() as u32).to_le_bytes());
        if !bindings.is_empty() {
            out.extend(24u32.to_le_bytes());
            for b in bindings {
                for w in b {
                    out.extend(w.to_le_bytes());
                }
                out.extend([0u8; 8]);
            }
        }
        out
    }

    fn facts_of(threads: Option<[u32; 3]>, wave: (u32, u32), bindings: &[[u32; 4]]) -> Facts {
        Facts {
            kind: ShaderKind::Compute,
            model: (6, 6),
            bindings: bindings
                .iter()
                .map(|b| Binding {
                    kind: b[0],
                    space: b[1],
                    lower: b[2],
                    upper: b[3],
                })
                .collect(),
            threads,
            wave,
        }
    }

    #[test]
    fn a_subset_of_bindings_with_the_same_group_is_compatible() {
        let o = facts_of(
            Some([64, 1, 1]),
            (0, u32::MAX),
            &[[2, 0, 0, 0], [4, 1, 3, 3], [7, 1, 5, 5], [1, 0, 0, 3]],
        );
        let a = facts_of(
            Some([64, 1, 1]),
            (0, u32::MAX),
            &[[2, 0, 0, 0], [7, 1, 5, 5], [1, 0, 1, 2]],
        );
        assert_eq!(compatible(&o, &a), Ok(()));
        assert_eq!(compatible(&o, &o), Ok(()));
    }

    #[test]
    fn foreign_bindings_other_groups_and_unprovable_groups_are_refused() {
        let o = facts_of(Some([64, 1, 1]), (0, u32::MAX), &[[7, 1, 5, 5]]);
        let typed = facts_of(Some([64, 1, 1]), (0, u32::MAX), &[[6, 1, 5, 5]]);
        assert!(
            compatible(&o, &typed)
                .unwrap_err()
                .contains("binds type6 u5 space1")
        );
        let other_register = facts_of(Some([64, 1, 1]), (0, u32::MAX), &[[7, 1, 6, 6]]);
        assert!(compatible(&o, &other_register).is_err());
        let wider = facts_of(Some([64, 1, 1]), (0, u32::MAX), &[[7, 1, 5, 6]]);
        assert!(compatible(&o, &wider).is_err());
        let group = facts_of(Some([32, 2, 1]), (0, u32::MAX), &[]);
        assert!(compatible(&o, &group).unwrap_err().contains("numthreads"));
        let unknown = facts_of(None, (0, u32::MAX), &[]);
        assert!(
            compatible(&o, &unknown)
                .unwrap_err()
                .contains("cannot be proven")
        );
        let mut pixel = facts_of(Some([64, 1, 1]), (0, u32::MAX), &[]);
        pixel.kind = ShaderKind::Pixel;
        assert!(compatible(&o, &pixel).is_err());
    }

    #[test]
    fn a_fixed_wave_size_must_be_kept() {
        let o = facts_of(Some([64, 1, 1]), (32, 32), &[]);
        assert!(compatible(&o, &facts_of(Some([64, 1, 1]), (0, u32::MAX), &[])).is_err());
        assert!(compatible(&o, &facts_of(Some([64, 1, 1]), (32, 32), &[])).is_ok());
        let free = facts_of(Some([64, 1, 1]), (0, u32::MAX), &[]);
        assert!(compatible(&free, &facts_of(Some([64, 1, 1]), (32, 32), &[])).is_ok());
    }

    #[test]
    fn psv0_layout_is_read_like_the_translator_writes_it() {
        // The translator's PSV0: info size 48, wave at 16/20, numthreads at 36.
        let part = psv(48, [8, 8, 1], (32, 32), &[[7, 1, 2, 2], [2, 0, 0, 0]]);
        let mut parts = vec![(*b"PSV0", part)];
        // A container with no DXIL part is refused before PSV0 is read.
        assert!(
            facts(&container(&parts))
                .unwrap_err()
                .contains("DXIL parts")
        );
        parts.push((*b"RTS0", vec![0; 4]));
        parts.push((*b"DXIL", vec![0; 4]));
        assert!(facts(&container(&parts)).unwrap_err().contains("RTS0"));
    }

    #[test]
    fn a_truncated_or_padded_file_is_refused() {
        let bytes = container(&[(*b"PSV0", psv(48, [1, 1, 1], (0, 0), &[]))]);
        let mut padded = bytes.clone();
        padded.push(0);
        assert!(facts(&padded).unwrap_err().contains("the container says"));
        assert!(facts(&bytes[..bytes.len() - 1]).is_err());
        assert!(facts(b"not a container at all, really not").is_err());
    }

    /// A DXBC container of `parts` (digest left zero).
    fn container(parts: &[([u8; 4], Vec<u8>)]) -> Vec<u8> {
        let header = 32 + 4 * parts.len();
        let mut body = Vec::new();
        let mut offsets = Vec::new();
        for (fourcc, data) in parts {
            offsets.push((header + body.len()) as u32);
            body.extend(fourcc);
            body.extend((data.len() as u32).to_le_bytes());
            body.extend(data);
        }
        let total = header + body.len();
        let mut out = b"DXBC".to_vec();
        out.extend([0u8; 16]);
        out.extend(1u16.to_le_bytes());
        out.extend(0u16.to_le_bytes());
        out.extend((total as u32).to_le_bytes());
        out.extend((parts.len() as u32).to_le_bytes());
        for o in offsets {
            out.extend(o.to_le_bytes());
        }
        out.extend(body);
        out
    }

    #[test]
    fn hashes_are_sixteen_lower_case_hex_digits() {
        assert_eq!(hash_number("3f12a9c0d4e5b6a7"), Some(0x3f12_a9c0_d4e5_b6a7));
        assert_eq!(hash_number("3F12A9C0D4E5B6A7"), None);
        assert_eq!(hash_number("3f12"), None);
        assert_eq!(hash_number("3f12a9c0d4e5b6ag"), None);
    }

    #[test]
    fn the_mode_changes_at_a_present_and_frames_are_counted_under_it() {
        let _lock = crate::devmode::TEST_LOCK
            .lock()
            .unwrap_or_else(|e| e.into_inner());
        arm(None);
        window_frames();
        request(ALTERNATIVE);
        assert_eq!(effective(), ORIGINAL, "not before the present");
        presented(10);
        assert_eq!((effective(), since()), (ALTERNATIVE, 10));
        presented(11);
        request(ORIGINAL);
        presented(12);
        assert_eq!(window_frames(), [1, 2]);
        assert_eq!((effective(), since()), (ORIGINAL, 12));
        // Arming resets both to the original at once.
        request(ALTERNATIVE);
        presented(13);
        arm(None);
        assert_eq!((requested(), effective()), (ORIGINAL, ORIGINAL));
        window_frames();
    }
}
