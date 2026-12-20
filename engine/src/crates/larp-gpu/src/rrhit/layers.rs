//! Adapted from 808squigg/Fidelity v1.5.1, 7816e711 (GPL-3.0-or-later).
//! Water and glass for Ray Reconstruction's guides, after Foxhound's beer
//! 0.13.0 (`beer-gpu`'s `rr::guides::water` and `rr::guides::glass`).
//!
//! The title draws its water and its glass after the G-buffer pass, so where
//! either stands in front of the G-buffer's surface the guides were of what
//! is behind it: a lake's bed (rough, with no hit distance of its own), the
//! room behind a window. Ray Reconstruction then smears the water's and the
//! pane's reflections away. Two of the title's programs read the layers
//! themselves, and the guide pass (`convert.hlsl`'s `layer_at`) takes, where
//! a layer is in front of the G-buffer's surface, the layer's normal,
//! roughness and reflectance (F0 0.02 for water, 0.04 for glass, as beer
//! has them), its depth (the reflector the specular motion starts from),
//! and its own rays' distance. Behind a reflecting pane the room's diffuse
//! albedo is darkened, as beer does, so that its edges are less likely to
//! be rebuilt over the reflection.
//!
//! - The water ray pre-pass ([`WATER_PRE_PASSES`], with its screen-space
//!   form) reads the water surface, an RGBA8 target at its table 1's dword
//!   72: an octahedral normal in 12:12 bits of red, green and blue, and the
//!   roughness, `(alpha & 63) / 63` plus a bias of the frame (the frame
//!   constants, table 0's dword 1032, at byte 0x264). It reads the water's
//!   depth at dword 24 and writes its rays' distances at dword 120 (`.x`,
//!   below 0 for a ray that left the scene). The normal's x is in the lower
//!   12 bits, as the G-buffer's (`convert.hlsl`'s `oct24`): the program's
//!   own decoding (0x338 to 0x42c) builds its tangent frame with them as x.
//!   Beer reads them as y. The water resolve ([`WATER_RESOLVE`]) reads each
//!   ray's word at its table 1's dword 40 (all ones: none; bit 29: not
//!   traced this frame).
//! - The alpha resolve ([`GLASS_RESOLVE`]) reads the glass layer at table
//!   0's dword 936, two words a pixel: an octahedral normal in 12:12 bits of
//!   the first one's three low bytes (x lower), the roughness in its top
//!   byte's low five bits as `n / 31`, and the glass's depth as the second
//!   word. It reads the glass rays' distances at its table 1's dword 16 and
//!   their words at dword 40 (a ray of this frame has bit 31 set and bit 29
//!   clear).
//!
//! Notes are accepted only in the render frame in which the pass was
//! bound, on the same reset generation. Validate both the live title
//! texture and host copy and require a shader-readable layout. If a
//! worker has yet to record the layer, ordinary opaque guides take over.

use super::{stats::Reject, staging::Saved};
use std::sync::atomic::{AtomicU64, Ordering};
use windows::core::Interface;
use std::sync::{Arc, Mutex, Weak};

use windows::Win32::Graphics::Direct3D12::*;
use windows::Win32::Graphics::Dxgi::Common::*;

use crate::descriptor::View;
use crate::host::HostList;
use crate::resource::HostTexture;

/// The water ray pre-pass and its screen-space form.
pub(crate) const WATER_PRE_PASSES: [&str; 2] = ["049459e0c78e0d50", "11276d0c8bbe180a"];
/// `CS_TemporalResolveWater`.
pub(crate) const WATER_RESOLVE: &str = "441c0b3940ddfa2d";
/// `CS_TemporalResolveAlpha`.
pub(crate) const GLASS_RESOLVE: &str = "1069ceb574bc92ca";

/// The views, by table root parameter and dword: the water pre-passes'.
pub(crate) const WATER_SURFACE: (usize, u64) = (1, 72);
pub(crate) const WATER_DEPTH: (usize, u64) = (1, 24);
pub(crate) const WATER_DISTANCE: (usize, u64) = (1, 120);
pub(crate) const FRAME_CONSTANTS: (usize, u64) = (0, 1032);
/// The byte of the frame constants the water's roughness bias is at.
pub(crate) const BIAS_AT: u64 = 0x264;
/// Both resolves': their rays' words.
pub(crate) const RAYS: (usize, u64) = (1, 40);
/// The alpha resolve's.
pub(crate) const GLASS_LAYER: (usize, u64) = (0, 936);
pub(crate) const GLASS_DISTANCE: (usize, u64) = (1, 16);


/// Read the resource only while its registry entry protects the address.
pub(super) fn live_copy(address: usize) -> Option<Arc<HostTexture>> {
    let _live = crate::resource::lock_live_texture(address)?;
    crate::resource::host_copy_made(address as crate::object::This)
}

/// A title texture a program read or wrote, and its host copy then.
#[derive(Clone)]
struct Tex {
    address: usize,
    copy: Weak<HostTexture>,
    receipt: super::order::Receipt,
    // Set only while recording the title's water commands. The private
    // target is held by the producer and every consuming decoder.
    saved: Option<Arc<std::sync::OnceLock<Result<Saved, Reject>>>>,
}

impl Tex {
    fn live(&self, name: &'static str) -> Result<Arc<HostTexture>, Reject> {
        live_copy(self.address).filter(|c| Weak::ptr_eq(&Arc::downgrade(c), &self.copy))
            .ok_or(Reject::Replaced(name))
    }

    fn keep(&self) -> Option<Saved> {
        self.saved.as_ref()?.get()?.as_ref().ok().cloned()
    }
}

// One cheap check on the title-barrier path. Only the water pre-pass
// arms it, for its own list ID and this render token, never the decoder.
static WATCH: AtomicU64 = AtomicU64::new(0);

#[inline]
pub(crate) fn watching(id: u64) -> bool {
    id != 0 && WATCH.load(Ordering::Relaxed) == id
}

fn stop(id: u64) {
    let _ = WATCH.compare_exchange(id, 0, Ordering::Relaxed, Ordering::Relaxed);
}

/// Called before the state update and before recording the title's
/// barriers. No undetermined layout is read. The *input* of the explicit
/// release names the last valid texture state. Do not copy if this batch
/// also has another transition on the same resource or a split.
pub(crate) fn before_release(list: &HostList, textures: &[crate::barriers::Texture]) {
    use crate::barriers::{LAYOUT_UNDEFINED, subresource_in_range};
    if !textures.iter().any(|t| t.layout[1] == LAYOUT_UNDEFINED && t.layout[0] != LAYOUT_UNDEFINED) {
        return;
    }
    let Some(batch) = super::batch(super::frame()) else { return };
    let Some(Ok(note)) = lock(&batch.notes.water).clone() else { return };
    let distance = note.distance;
    if distance.receipt.producer() != list.id() { return; }
    let Some(saved) = distance.saved.as_ref() else { return };
    if saved.get().is_some() { return; }
    let Some(copy) = distance.copy.upgrade() else { return };
    let mut matched = textures.iter().filter(|t| t.resource() == copy.texture.as_raw());
    let Some(t) = matched.next() else { return };
    if t.layout[1] != LAYOUT_UNDEFINED || t.layout[0] == LAYOUT_UNDEFINED { return; }
    stop(list.id());
    let local = list.rr_input(&copy, true);
    let result = if matched.next().is_some() || !subresource_in_range(copy.shape(), t.sub, 0) {
        Err(Reject::Reason("ambiguous water release"))
    } else if let Some(layout) = super::staging::release_layout(t.layout, t.sync, t.access, local) {
        distance.live("water distance").and_then(|source| {
            super::staging::save(list, &source, true, layout, false)
        })
    } else {
        Err(Reject::Layout("water release", Some(t.layout[0]), "unproven"))
    };
    if super::stats::enabled() {
        static SAID: AtomicU64 = AtomicU64::new(0);
        if SAID.fetch_add(1, Ordering::Relaxed) < 2 {
            tracing::info!(list = list.id(), frame = batch.frame, local = ?local,
                layout = ?t.layout, sync = ?t.sync, access = ?t.access, saved = result.is_ok(), "RR water release");
        }
    }
    let _ = saved.set(result);
}

/// Bindings at the actual water resolve are still live. The prepass's
/// distance, when sampled here, and the marker can be copied without any
/// change to title layouts. Do not substitute an unrelated RG16F surface.
fn preserve_resolve(
    list: &HostList, notes: &Notes, rays: &Tex, used: impl Fn(usize) -> Option<u64>,
) {
    let Some(Ok(w)) = lock(&notes.water).clone() else { return };
    let distance = &w.distance;
    if distance.receipt.producer() != list.id() { return; }
    let at = used(distance.address);
    let save = |tex: &Tex, distance: bool| {
        let saved = tex.saved.as_ref()?;
        if saved.get().is_some() { return None; }
        let source = tex.live("water resolve source").ok()?;
        let layout = list.rr_input(&source, true)?;
        if matches!(layout, 1 | 19) {
            let result = super::staging::save(list, &source, distance, layout, true);
            if distance && result.is_ok() { stop(list.id()); }
            if result.is_ok() { let _ = saved.set(result); }
        }
        Some(layout)
    };
    let local = at.and_then(|_| save(distance, true));
    let marker = save(rays, false);
    if super::stats::enabled() {
        static SAID: AtomicU64 = AtomicU64::new(0);
        if SAID.fetch_add(1, Ordering::Relaxed) < 2 {
            tracing::info!(list = list.id(), distance_dword = ?at, distance_layout = ?local,
                marker_layout = ?marker, distance_saved = distance.keep().is_some(),
                marker_saved = rays.keep().is_some(), "RR water resolve");
        }
    }
}

/// The water pre-pass's views.
#[derive(Clone)]
struct WaterNote {
    surface: Tex,
    depth: Tex,
    distance: Tex,
    /// The frame's roughness bias, as title memory held it.
    bias: Option<f32>,
}

/// The alpha resolve's views.
#[derive(Clone)]
struct GlassNote {
    layer: Tex,
    distance: Tex,
    rays: Option<Tex>,
}

/// One independent set per render token. A decode already being recorded
/// keeps this set through submission even after the next render begins.
#[derive(Default)]
pub(super) struct Notes {
    water: Mutex<Option<Result<WaterNote, Reject>>>,
    rays: Mutex<Option<Result<Tex, Reject>>>,
    glass: Mutex<Option<Result<GlassNote, Reject>>>,
}

impl Notes {
    pub(super) fn early(&self) -> [bool; 2] {
        let water = lock(&self.water).as_ref().is_some_and(Result::is_ok);
        let rays = lock(&self.rays).as_ref().is_some_and(Result::is_ok);
        let glass = lock(&self.glass).as_ref().is_some_and(Result::is_ok);
        [water && rays, glass]
    }

    pub(super) fn water(&self, cx: &Reader<'_>) -> Result<Water, Reject> {
        let note = lock(&self.water).clone().ok_or(Reject::Reason("missing water prepass"))??;
        let rays = lock(&self.rays).clone().ok_or(Reject::Reason("missing water resolve"))??;
        if !note.surface.receipt.ready() { return Err(Reject::Unsubmitted("water prepass")); }
        if !rays.receipt.ready() { return Err(Reject::Unsubmitted("water resolve")); }
        if !note.surface.receipt.precedes(&rays.receipt) {
            return Err(Reject::Reason("water resolve before prepass"));
        }
        let (surface, a) = cx.take(&note.surface, "water surface")?;
        let (depth, b) = cx.take(&note.depth, "water depth")?;
        let (distance, d) = cx.take(&note.distance, "water distance")?;
        let (words, r) = cx.take(&rays, "water rays")?;
        if !matches!(a.Format, DXGI_FORMAT_R8G8B8A8_UNORM | DXGI_FORMAT_R8G8B8A8_TYPELESS) {
            return Err(Reject::Format("water surface", a.Format.0));
        }
        let depth_format = crate::rrdecode::depth_view_format(b.Format)
            .ok_or(Reject::Format("water depth", b.Format.0))?;
        if size(&a) != cx.render { return Err(Reject::Shape("water surface")); }
        if size(&b) != cx.render { return Err(Reject::Shape("water depth")); }
        check_rays(&d, &r, cx.render, "water distance", "water rays")?;
        let saved = [note.distance.keep(), rays.keep()];
        Ok(Water { surface, depth, depth_format, distance, rays: Some(words), saved })
    }

    pub(super) fn glass(&self, cx: &Reader<'_>) -> Result<Glass, Reject> {
        let note = lock(&self.glass).clone().ok_or(Reject::Reason("missing alpha resolve"))??;
        let (layer, a) = cx.take(&note.layer, "glass layer")?;
        let (distance, d) = cx.take(&note.distance, "glass distance")?;
        let (words, r) = cx.take(note.rays.as_ref().ok_or(Reject::View("glass rays"))?, "glass rays")?;
        if !matches!(a.Format, DXGI_FORMAT_R32G32_UINT | DXGI_FORMAT_R32G32_TYPELESS) {
            return Err(Reject::Format("glass layer", a.Format.0));
        }
        if size(&a) != cx.render { return Err(Reject::Shape("glass layer")); }
        check_rays(&d, &r, cx.render, "glass distance", "glass rays")?;
        Ok(Glass { layer, distance, rays: Some(words) })
    }

    pub(super) fn bias(&self) -> f32 {
        lock(&self.water).as_ref().and_then(|n| n.as_ref().ok())
            .and_then(|n| n.bias).filter(|b| b.is_finite() && b.abs() <= 1.0).unwrap_or(0.0)
    }
}

fn check_rays(
    d: &D3D12_RESOURCE_DESC, r: &D3D12_RESOURCE_DESC, render: [u32; 2],
    distance: &'static str, rays: &'static str,
) -> Result<(), Reject> {
    if distance_format(d.Format).is_none() { return Err(Reject::Format(distance, d.Format.0)); }
    if !rays_fit(size(d), render) { return Err(Reject::Shape(distance)); }
    if size(d) != size(r) { return Err(Reject::Shape(rays)); }
    if !rays_match(r, size(d)) { return Err(Reject::Format(rays, r.Format.0)); }
    Ok(())
}

/// Whether the compute program `hash` is one whose views are noted here.
pub(crate) fn notes(hash: &str) -> bool {
    WATER_PRE_PASSES.contains(&hash) || hash == WATER_RESOLVE || hash == GLASS_RESOLVE
}

/// After an execution of `hash`, one of [`notes`]': its views, as `view`
/// gives what a table root parameter's dword names.
pub(crate) fn noted(
    list: &HostList, hash: &str, view: impl Fn((usize, u64)) -> Option<View>,
    water_srv: impl Fn(usize) -> Option<u64>,
) {
    // The title texture a view names and its host copy, which the program's
    // use of it made.
    let frame = super::frame();
    let Some(batch) = super::batch(frame) else { return };
    let receipt = super::order::Receipt::record(list);
    let notes = &batch.notes;
    let tex = |at, name: &'static str| {
        let address = match (at == WATER_DISTANCE, view(at)) {
            (false, Some(View::Shader(resource, None))) | (true, Some(View::Unordered(resource, _, None))) => resource,
            (false, Some(View::Shader(resource, Some(d)))) if d[1] == D3D12_SRV_DIMENSION_TEXTURE2D.0 as u32 && d[4] == 0 => resource,
            (true, Some(View::Unordered(resource, _, Some(d)))) if d[1] == D3D12_UAV_DIMENSION_TEXTURE2D.0 as u32 && d[2] == 0 => resource,
            _ => return None,
        };
        let copy = live_copy(address)?;
        // The GLASS/WATER producer and the eventual reader must be
        // ordered on different queues even if both title views were SRVs.
        let local = list.rr_input(&copy, true);
        if super::stats::enabled() {
            static SEEN: Mutex<Vec<(&str, i32, [u32; 2], bool)>> = Mutex::new(Vec::new());
            // SAFETY: held live host copy.
            let desc = unsafe { copy.texture.GetDesc() };
            let key = (name, desc.Format.0, size(&desc), copy.pooled());
            let mut seen = lock(&SEEN);
            if seen.len() < 64 && !seen.contains(&key) {
                seen.push(key);
                tracing::info!(name, hash, frame, producer = receipt.producer(), format = key.1,
                    size = ?key.2, pooled = key.3, local = ?local, shape = ?copy.shape(), "RR guide source");
            }
        }
        let transient = at == WATER_DISTANCE || (hash == WATER_RESOLVE && at == RAYS);
        let saved = transient.then(|| Arc::new(std::sync::OnceLock::new()));
        Some(Tex { address, copy: Arc::downgrade(&copy), receipt: receipt.clone(), saved })
    };
    if WATER_PRE_PASSES.contains(&hash) {
        let surface = tex(WATER_SURFACE, "water surface");
        let depth = tex(WATER_DEPTH, "water depth");
        let distance = tex(WATER_DISTANCE, "water distance");
        let result = (|| Ok(WaterNote {
            surface: surface.ok_or(Reject::View("water surface"))?,
            depth: depth.ok_or(Reject::View("water depth"))?,
            distance: distance.ok_or(Reject::View("water distance"))?,
            bias: bias(&view),
        }))();
        let armed = result.is_ok();
        *lock(&notes.water) = Some(result);
        if armed { WATCH.store(list.id(), Ordering::Relaxed); }
    } else if hash == WATER_RESOLVE {
        let rays = tex(RAYS, "water rays").ok_or(Reject::View("water rays"));
        if let Ok(ref words) = rays {
            preserve_resolve(list, notes, words, water_srv);
        }
        *lock(&notes.rays) = Some(rays);
    } else if hash == GLASS_RESOLVE {
        let layer = tex(GLASS_LAYER, "glass layer");
        let distance = tex(GLASS_DISTANCE, "glass distance");
        let rays = tex(RAYS, "glass rays");
        *lock(&notes.glass) = Some((|| Ok(GlassNote {
            layer: layer.ok_or(Reject::View("glass layer"))?,
            distance: distance.ok_or(Reject::View("glass distance"))?,
            rays,
        }))());
    }
}

/// The water's roughness bias of the frame, from the frame constants' bytes
/// in title memory; none where the card holds them (`crate::regions`: the
/// title's memory is stale there).
fn bias(view: &impl Fn((usize, u64)) -> Option<View>) -> Option<f32> {
    let Some(View::Constant(address, size)) = view(FRAME_CONSTANTS) else { return None };
    if u64::from(size) < BIAS_AT + 4 {
        return None;
    }
    let at = address.checked_add(BIAS_AT)? as usize;
    if crate::regions::touches_taken(at, 4) {
        return None;
    }
    let mut bytes = [0u8; 4];
    crate::host::read_into(at as *const u8, &mut bytes).then(|| f32::from_le_bytes(bytes))
}

fn lock<T>(m: &Mutex<T>) -> std::sync::MutexGuard<'_, T> {
    m.lock().unwrap_or_else(|e| e.into_inner())
}

/// The water's textures for a dispatch, made readable on its list.
pub(crate) struct Water {
    pub(super) saved: [Option<Saved>; 2],
    pub surface: ID3D12Resource,
    pub depth: ID3D12Resource,
    /// The format the depth is read in.
    pub depth_format: DXGI_FORMAT,
    pub distance: ID3D12Resource,
    /// The rays' words, of the distances' size.
    pub rays: Option<ID3D12Resource>,
}

/// The glass's textures for a dispatch, made readable on its list.
pub(crate) struct Glass {
    pub layer: ID3D12Resource,
    pub distance: ID3D12Resource,
    /// The rays' words, of the distances' size.
    pub rays: Option<ID3D12Resource>,
}

/// Resolves only at queue preparation, after the predecessor layouts are
/// committed. A local barrier at the precise decode cursor takes precedence.
pub(super) struct Reader<'a> {
    pub list: &'a HostList,
    pub cursor: usize,
    pub render: [u32; 2],
}

fn readable(local: Option<u32>, inherited: impl FnOnce() -> Option<u32>) -> bool {
    local.or_else(inherited).is_some_and(|layout| {
        crate::barriers::holds(layout, crate::barriers::ACCESS_SHADER_RESOURCE)
    })
}

impl Reader<'_> {
    fn take(&self, tex: &Tex, name: &'static str) -> Result<(ID3D12Resource, D3D12_RESOURCE_DESC), Reject> {
        if !tex.receipt.ready() { return Err(Reject::Unsubmitted(name)); }
        let copy = tex.live(name)?;
        // SAFETY: held live host copy.
        let desc = unsafe { copy.texture.GetDesc() };
        if desc.Dimension != D3D12_RESOURCE_DIMENSION_TEXTURE2D || desc.DepthOrArraySize != 1
            || desc.SampleDesc.Count != 1 || desc.Width > u64::from(u32::MAX)
            || (desc.Flags & D3D12_RESOURCE_FLAG_DENY_SHADER_RESOURCE) != D3D12_RESOURCE_FLAG_NONE
            || copy.rest().is_some()
        {
            return Err(Reject::Shape(name));
        }
        let local = self.list.rr_read(&copy, self.cursor);
        if let Some(saved) = tex.saved.as_ref().and_then(|slot| slot.get()) {
            let saved = saved.as_ref().map_err(|why| *why)?;
            if !saved.receipt.ready() || !tex.receipt.precedes(&saved.receipt) {
                return Err(Reject::Unsubmitted(saved.name));
            }
            return Ok((saved.texture(), desc));
        }
        let layout = local.or_else(|| copy.layout_of(0));
        if readable(layout, || None) {
            Ok((copy.texture.clone(), desc))
        } else {
            Err(Reject::Layout(name, layout, if local.is_some() { "local" } else { "inherited" }))
        }
    }
}

fn size(desc: &D3D12_RESOURCE_DESC) -> [u32; 2] {
    [desc.Width as u32, desc.Height]
}

/// Whether a texture of `size` holds the layer's rays for the render size
/// `render`: at most one a pixel.
fn rays_fit(size: [u32; 2], render: [u32; 2]) -> bool {
    !render.contains(&0) && (size == render || size == render.map(|n| n.div_ceil(2)))
}

/// The format a distance texture is read in: `.x` of two half floats.
fn distance_format(format: DXGI_FORMAT) -> Option<DXGI_FORMAT> {
    matches!(format, DXGI_FORMAT_R16G16_FLOAT | DXGI_FORMAT_R16G16_TYPELESS).then_some(DXGI_FORMAT_R16G16_FLOAT)
}

/// Whether a texture of rays' words, of `desc`, goes with distances of
/// `size`.
fn rays_match(desc: &D3D12_RESOURCE_DESC, size: [u32; 2]) -> bool {
    matches!(desc.Format, DXGI_FORMAT_R32_UINT | DXGI_FORMAT_R32_TYPELESS) && self::size(desc) == size
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn local_barriers_override_submission_state_and_unknown_is_rejected() {
        assert!(!readable(None, || None));
        assert!(readable(None, || Some(1)));
        for layout in [2, 3, 5, crate::barriers::LAYOUT_UNDEFINED] {
            assert!(!readable(None, || Some(layout)));
            assert!(!readable(Some(layout), || panic!("local layout must win")));
            assert!(readable(Some(1), || Some(layout)));
        }
    }

    #[test]
    fn the_programs_noted_are_the_two_water_pre_passes_and_the_two_resolves() {
        for hash in WATER_PRE_PASSES.into_iter().chain([WATER_RESOLVE, GLASS_RESOLVE]) {
            assert!(notes(hash), "{hash}");
        }
        // The opaque resolves are the hit distance's (`super::hit`), not these.
        assert!(!notes(crate::rrhit::RESOLVE));
        assert!(!notes(crate::rrhit::ULTRA_RESOLVE));
        // The raw reflections give the two resolves their word (`super::raw`).
        for hash in [WATER_RESOLVE, GLASS_RESOLVE] {
            assert!(crate::rrraw::program_of(hash).is_some(), "{hash}");
        }
    }

    #[test]
    fn the_distances_are_read_at_most_one_a_pixel_with_their_words_beside_them() {
        let render = [3840, 2160];
        assert!(rays_fit(render, render));
        assert!(rays_fit([1920, 1080], render));
        assert!(!rays_fit([3841, 2160], render));
        assert!(!rays_fit([1920, 2160], render));
        assert!(!rays_fit([1280, 720], render));
        assert!(rays_fit([741, 416], [1481, 831]));
        assert!(!rays_fit([0, 1080], render));
        assert_eq!(distance_format(DXGI_FORMAT_R16G16_TYPELESS), Some(DXGI_FORMAT_R16G16_FLOAT));
        assert_eq!(distance_format(DXGI_FORMAT_R16G16B16A16_FLOAT), None);
        let words = D3D12_RESOURCE_DESC { Format: DXGI_FORMAT_R32_UINT, Width: 1920, Height: 1080, ..Default::default() };
        assert!(rays_match(&words, [1920, 1080]));
        assert!(!rays_match(&words, [3840, 2160]));
        assert!(!rays_match(&D3D12_RESOURCE_DESC { Format: DXGI_FORMAT_R32_FLOAT, ..words }, [1920, 1080]));
    }
}
