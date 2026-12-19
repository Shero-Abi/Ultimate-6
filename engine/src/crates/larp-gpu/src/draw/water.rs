//! Full-resolution water resolve at GI Ultra (U6 R13, from Fidelity's
//! `draw/water.rs`: Nerr/larp-nerr f73e22b via aqu1nex, VODKA #533, as
//! skuza-oss/vodka 0.7.3 8ae22b0 has it). See the paired tile and coordinate
//! rules in larp-shader's `by_hash/code.rs` (`CS_TemporalResolve2_Water`),
//! which U6 already has. The title uses the half-size dispatch record even
//! when only the full-size record has been populated: at GI Ultra the water's
//! reflections are traced at the screen's resolution, and the resolve (four
//! groups per tile there) is dispatched with the full-size record, 64 bytes
//! before the one the title names.
//!
//! Only where the traced extent equals the written one (GI Ultra) and both
//! records lie in the one title buffer; every other quality, and so the
//! default and every preset (GI High), dispatches the title's record as
//! before. U6 runs this program in one dispatch (it is not among
//! `crate::indirect::split_parts`): a full-size grid past the host's group
//! limit keeps the title's record (said once). `LARP_WATER_FULL_RECORD=0`
//! turns the redirect off for an A/B test.

use super::*;

const RESOLVE: &str = "9a33a94e28209a2f";
const RECORD_DISTANCE: u64 = 64;

type Extent = (u64, u32);

/// One indirect dispatch's record as the title passed it: where the record
/// is, its bytes, and where the title buffer that holds it starts.
pub(super) struct Records {
    pub address: u64,
    pub bytes: u64,
    pub buffer_start: u64,
}

/// `LARP_WATER_FULL_RECORD`: unset, blank, `1`/`on` on; `0`/`off` off.
fn parse_enabled(value: Option<&str>) -> bool {
    !matches!(value.map(|v| v.trim().to_ascii_lowercase()).as_deref(), Some("0" | "off" | "false" | "no"))
}

fn enabled() -> bool {
    static ON: std::sync::OnceLock<bool> = std::sync::OnceLock::new();
    *ON.get_or_init(|| parse_enabled(std::env::var("LARP_WATER_FULL_RECORD").ok().as_deref()))
}

// The +0 record counts four 8x8 groups per active 16x16 tile. We know
// the grid, not the GPU's active count: a grid that can pass the host's
// group limit in one dimension would need the dispatch in parts.
fn needs_split((width, height): Extent) -> bool {
    let tiles = width.div_ceil(16).saturating_mul(u64::from(height.div_ceil(16)));
    tiles > u64::from(crate::indirect::PART / 4)
}

// Settings and internal resolution can change during play. Report each
// observed layout once, with a hard limit for dynamic resolution. Repeated
// dispatches read only the initialised entries, even on recording workers.
type Layout = (Extent, Extent, bool);

fn first_layout(seen: &[std::sync::OnceLock<Layout>], layout: Layout) -> bool {
    for slot in seen {
        let mut first = false;
        let saved = slot.get_or_init(|| {
            first = true;
            layout
        });
        if *saved == layout {
            return first;
        }
    }
    false
}

fn full_record(
    records: &Records,
    (start, bytes): (u64, u64),
    traced: Extent,
    written: Extent,
) -> Option<u64> {
    if traced != written || traced.0 == 0 || traced.1 == 0 || records.bytes < 12 {
        return None;
    }
    let offset = records.address.checked_sub(start)?;
    if offset % 4 != 0 || offset.checked_add(records.bytes)? > bytes {
        return None;
    }
    // A shadow may contain adjacent title buffers. Never redirect into
    // the preceding one, even if both addresses share the same copy.
    let at = records.address.checked_sub(RECORD_DISTANCE)?;
    (at >= start && at >= records.buffer_start).then_some(at)
}

/// Where the full-size record may be dispatched from: `record`, unless the
/// grid needs parts U6 does not run this program in (then none: the title's).
fn usable(record: Option<u64>, written: Extent) -> Option<u64> {
    record.filter(|_| !needs_split(written))
}

// Heap::index accepts any byte in a slot. The descriptor reader needs a
// complete slot, even for the optional diagnostics at the end of the table.
fn view_handle(heap: &crate::descriptor::Heap, table: u64, offset_dwords: u32) -> Option<u64> {
    let handle = table.checked_add(u64::from(offset_dwords) * 4)?;
    (heap.handle(heap.index(handle)?)? == handle).then_some(handle)
}

impl State {
    /// For an indirect dispatch of `pipeline` with `records` in a title buffer
    /// whose host copy spans `span`: the full-size record's address where the
    /// water's resolve at GI Ultra is to run from it, else none.
    pub(super) fn water_arguments(&self, pipeline: &HostPipeline, records: &Records, span: (u64, u64)) -> Option<u64> {
        let stage = pipeline.stages.first()?;
        if !stage.shader.hash.eq_ignore_ascii_case(RESOLVE) || !enabled() {
            return None;
        }
        let &Root::Table(table) = self.roots_ref(true).get(1)? else {
            return None;
        };
        let heap = self.heap_of(table)?;
        if heap.samplers() {
            return None;
        }
        let extent = |offset: u32, kind| -> Option<Extent> {
            if !stage.translated().used.iter().any(|u| {
                u.root == RootType::Table && u.slot == 1 && u.kind == kind && u.table_offset_dwords == offset
            }) {
                return None;
            }
            let handle = view_handle(heap, table, offset)?;
            let view = crate::descriptor::view(handle)?;
            let view = crate::descriptor::host::placed_texture(&view).unwrap_or(view);
            // SRV MostDetailedMip and UAV MipSlice are at different offsets.
            let (resource, mip) = match (kind, view) {
                (ResourceType::Srv, View::Shader(r, None)) | (ResourceType::Uav, View::Unordered(r, _, None)) => (r, 0),
                (ResourceType::Srv, View::Shader(r, Some(d))) if d[1] == D3D12_SRV_DIMENSION_TEXTURE2D.0 as u32 => {
                    (r, d[4])
                }
                (ResourceType::Uav, View::Unordered(r, _, Some(d))) if d[1] == D3D12_UAV_DIMENSION_TEXTURE2D.0 as u32 => {
                    (r, d[2])
                }
                _ => return None,
            };
            let copy = crate::resource::host_copy(resource as This)?;
            // SAFETY: the shared host copy retains the texture for this call.
            let desc = unsafe { copy.texture.GetDesc() };
            if desc.Dimension != D3D12_RESOURCE_DIMENSION_TEXTURE2D || mip >= u32::from(desc.MipLevels) {
                return None;
            }
            Some((desc.Width.checked_shr(mip)?.max(1), desc.Height.checked_shr(mip)?.max(1)))
        };
        let traced = extent(104, ResourceType::Srv)?;
        let written = extent(128, ResourceType::Uav)?;
        let found = full_record(records, span, traced, written);
        let record = usable(found, written);
        static SEEN: [std::sync::OnceLock<Layout>; 16] = [const { std::sync::OnceLock::new() }; 16];
        if first_layout(&SEEN, (traced, written, record.is_some())) {
            tracing::info!(
                ?traced,
                ?written,
                full_record = record.is_some(),
                kept_for_the_group_limit = found.is_some() && record.is_none(),
                "water reflections: temporal resolve"
            );
        }
        record
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn a_grid_past_the_group_limit_keeps_the_titles_record() {
        assert!(!needs_split((127 * 16, 129 * 16))); // 16,383 tiles
        assert!(needs_split((2048, 2048))); // 16,384 tiles
        assert!(!needs_split((1920, 1080)));
        assert!(!needs_split((1488, 832)), "the PS5 Pro reference's render size");
        assert!(needs_split((3840, 2160)));
        // 4 groups a tile in one dimension of at most PART.
        let tiles = u64::from(crate::indirect::PART / 4);
        assert!(tiles * 4 <= u64::from(crate::indirect::PART));
        assert_eq!(usable(Some(4096), (1920, 1080)), Some(4096));
        assert_eq!(usable(Some(4096), (3840, 2160)), None);
        assert_eq!(usable(None, (1920, 1080)), None);
    }

    #[test]
    fn water_views_require_complete_slots_in_the_bound_heap() {
        let heap = crate::descriptor::test_view_heap();
        let table = heap.end() - 32 - 144 * 4;
        for offset in [48, 104, 128, 144] {
            assert_eq!(view_handle(&heap, table, offset), Some(table + u64::from(offset) * 4));
        }
        // The old range check accepted a read starting four bytes from the end.
        assert!(heap.index(heap.end() - 4).is_some());
        assert_eq!(view_handle(&heap, table + 28, 144), None);
        assert_eq!(view_handle(&heap, table + 32, 144), None);
        assert_eq!(view_handle(&heap, u64::MAX - 3, 104), None);
    }

    #[test]
    fn water_reports_distinct_layouts_and_record_changes_with_a_limit() {
        let seen = [const { std::sync::OnceLock::new() }; 3];
        let full = (1280, 720);
        let half = (640, 360);
        assert!(first_layout(&seen, (half, full, false)));
        assert!(!first_layout(&seen, (half, full, false)));
        assert!(first_layout(&seen, (full, full, false)));
        assert!(first_layout(&seen, (full, full, true)));
        assert!(!first_layout(&seen, (half, full, false)));
        assert!(!first_layout(&seen, ((960, 540), (1920, 1080), false)));
    }

    #[test]
    fn water_record_requires_equal_nonzero_extents_and_both_records_in_one_buffer() {
        let full = (1920, 1080);
        let args = |address, bytes, buffer_start| Records { address, bytes, buffer_start };
        let record = |offset: u64, traced| full_record(&args(4096 + offset, 12, 4096), (4096, 96), traced, full);
        assert_eq!(record(64, full), Some(4096));
        assert_eq!(record(84, full), Some(4116));
        for offset in [0, 60, 65, 88] {
            assert_eq!(record(offset, full), None);
        }
        // GI High and below: traced at half size, the title's record.
        for traced in [(960, 540), (960, 1080), (1920, 540)] {
            assert_eq!(record(64, traced), None);
        }
        // Both records are covered by the shadow but only the second
        // belongs to the resource passed to ExecuteIndirect.
        assert_eq!(full_record(&args(4160, 12, 4160), (4096, 96), full, full), None);
        assert_eq!(full_record(&args(64, 12, 0), (0, 96), (0, 0), (0, 0)), None);
        assert_eq!(full_record(&args(32, 12, 0), (0, 96), full, full), None);
        assert_eq!(full_record(&args(64, 8, 0), (0, 96), full, full), None);
        assert_eq!(full_record(&args(u64::MAX - 3, 12, 0), (0, u64::MAX), full, full), None);
    }

    #[test]
    fn the_switch_is_on_unless_asked_off() {
        for on in [None, Some(""), Some("1"), Some("on"), Some(" ON ")] {
            assert!(parse_enabled(on), "{on:?}");
        }
        for off in [Some("0"), Some("off"), Some(" OFF "), Some("false"), Some("no")] {
            assert!(!parse_enabled(off), "{off:?}");
        }
    }
}
