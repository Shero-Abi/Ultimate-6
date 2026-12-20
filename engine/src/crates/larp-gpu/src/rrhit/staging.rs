//! Private water data, copied on the actual producing list while it
//! still owns the alias. Never read a released pool member at the decoder.

use super::{order::Receipt, stats::Reject};
use crate::{barriers, host::HostList, resource::HostTexture};
use std::sync::{Arc, Mutex};
use windows::Win32::Graphics::Direct3D12::*;
use windows::Win32::Graphics::Dxgi::Common::*;

#[derive(Clone)]
pub(crate) struct Saved {
    pub(super) name: &'static str,
    pub(super) layout: u32,
    pub(super) receipt: Receipt,
    slot: Arc<Slot>,
}

struct Slot {
    resource: ID3D12Resource,
    size: [u32; 2],
    format: DXGI_FORMAT,
}

impl Saved {
    pub(super) fn texture(&self) -> ID3D12Resource {
        self.slot.resource.clone()
    }
}

// Limit this path to a verified active read or a final, non-split
// transition *out of* an active SRV/UAV, never *out of* UNDEFINED.
pub(super) fn release_layout(
    layout: [u32; 2], sync: [u32; 2], access: [u32; 2], local: Option<u32>,
) -> Option<u32> {
    let before = layout[0];
    if layout[1] != barriers::LAYOUT_UNDEFINED || sync.contains(&0x8000_0000)
        || sync[0] == barriers::SYNC_NONE || access[0] == barriers::ACCESS_NO_ACCESS
        || local.is_some_and(|l| l != before)
    {
        return None;
    }
    match before {
        1 | 19 if access[0] & barriers::ACCESS_COPY_SOURCE != 0 => Some(before),
        3 | 20 if access[0] & barriers::ACCESS_UNORDERED_ACCESS != 0 => Some(before),
        _ => None,
    }
}

fn acquire(size: [u32; 2], format: DXGI_FORMAT) -> Result<Arc<Slot>, Reject> {
    static POOL: Mutex<Vec<Arc<Slot>>> = Mutex::new(Vec::new());
    let free = |s: &Arc<Slot>| Arc::strong_count(s) == 1;
    {
        let slots = POOL.lock().unwrap_or_else(|e| e.into_inner());
        if let Some(slot) = slots.iter().find(|s| free(s) && s.size == size && s.format == format) {
            return Ok(slot.clone());
        }
        if slots.len() >= 8 && !slots.iter().any(free) {
            return Err(Reject::Reason("water slots busy"));
        }
    }
    let host = crate::host::host().ok_or(Reject::Reason("no device"))?;
    let resource = super::snapshot_texture(&host.device, size, format, false)
        .ok_or(Reject::Reason("water allocation"))?.texture;
    let slot = Arc::new(Slot { resource, size, format });
    let mut slots = POOL.lock().unwrap_or_else(|e| e.into_inner());
    if slots.len() >= 8 {
        let i = slots.iter().position(free).ok_or(Reject::Reason("water slots busy"))?;
        slots.swap_remove(i);
    }
    slots.push(slot.clone());
    Ok(slot)
}

/// After the title's water resolve or immediately before an explicitly
/// verified release. Only the current list may supply the before-layout.
pub(super) fn save(
    list: &HostList, source: &Arc<HostTexture>, distance: bool, layout: u32, at_resolve: bool,
) -> Result<Saved, Reject> {
    let name = match (distance, at_resolve) {
        (true, true) => "water distance at resolve",
        (true, false) => "water distance before release",
        (false, _) => "water rays at resolve",
    };
    let from = &source.texture;
    // SAFETY: held live host copy and recording command list.
    let (desc, kind) = unsafe { (from.GetDesc(), list.list.GetType()) };
    let bracket = matches!(layout, 3 | 20) && !at_resolve;
    if kind != D3D12_COMMAND_LIST_TYPE_DIRECT || !(matches!(layout, 1 | 19) || bracket)
        || source.rest().is_some() || source.shape() != [1, 1, 1]
        || desc.Dimension != D3D12_RESOURCE_DIMENSION_TEXTURE2D || desc.DepthOrArraySize != 1
        || desc.SampleDesc.Count != 1 || desc.Width == 0 || desc.Width > u64::from(u32::MAX) || desc.Height == 0
    {
        return Err(Reject::Shape(name));
    }
    let format = match (distance, desc.Format) {
        (true, DXGI_FORMAT_R16G16_FLOAT | DXGI_FORMAT_R16G16_TYPELESS) => DXGI_FORMAT_R16G16_FLOAT,
        (false, DXGI_FORMAT_R32_UINT | DXGI_FORMAT_R32_TYPELESS) => DXGI_FORMAT_R32_UINT,
        _ => return Err(Reject::Format(name, desc.Format.0)),
    };
    let slot = acquire([desc.Width as u32, desc.Height], format)?;
    let to = &slot.resource;
    list.hold(Box::new(slot.clone()));
    let _ = list.rr_input(source, true);
    barriers::flush(list);
    let transitions = bracket.then(|| barriers::around(from, [0; 6], layout, barriers::ACCESS_COPY_SOURCE));
    if let Some([before, _]) = transitions {
        barriers::record_textures7(&list.list7, &[before]);
    }
    let dest = D3D12_RESOURCE_STATE_COPY_DEST;
    // SAFETY: live source at its known read or explicit UAV release.
    // Exact format family, one subresource, private exclusive destination.
    unsafe {
        let at = |r: &ID3D12Resource| D3D12_TEXTURE_COPY_LOCATION {
            pResource: std::mem::transmute_copy(r),
            Type: D3D12_TEXTURE_COPY_TYPE_SUBRESOURCE_INDEX,
            Anonymous: D3D12_TEXTURE_COPY_LOCATION_0 { SubresourceIndex: 0 },
        };
        list.list.ResourceBarrier(&[crate::host::transition(to, super::REST, dest)]);
        list.list.CopyTextureRegion(&at(to), 0, 0, 0, &at(from), None);
        list.list.ResourceBarrier(&[crate::host::transition(to, dest, super::REST)]);
    }
    if let Some([_, after]) = transitions {
        barriers::record_textures7(&list.list7, &[after]);
    }
    Ok(Saved { slot, name, layout, receipt: Receipt::record(list) })
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn only_a_proven_final_transition_can_supply_water() {
        let u = barriers::LAYOUT_UNDEFINED;
        let ua = barriers::ACCESS_UNORDERED_ACCESS;
        let read = barriers::ACCESS_COPY_SOURCE | barriers::ACCESS_SHADER_RESOURCE;
        let at = |a, b, access, local| release_layout([a, b], [1, 0], [access, barriers::ACCESS_NO_ACCESS], local);
        assert_eq!(at(3, u, ua, None), Some(3));
        assert_eq!(at(1, u, read, Some(1)), Some(1));
        assert_eq!(at(1, u, read, Some(3)), None);
        assert_eq!(at(u, 1, read, None), None);
        assert_eq!(at(u, u, read, None), None);
        assert_eq!(at(3, 1, ua, Some(3)), None);
        assert_eq!(at(3, u, read, Some(3)), None);
        assert_eq!(at(1, u, barriers::ACCESS_NO_ACCESS, None), None);
        for sync in [[0, 0], [1, 0x8000_0000], [0x8000_0000, 1]] {
            assert_eq!(release_layout([3, u], sync, [ua, 0], None), None);
        }
    }
}
