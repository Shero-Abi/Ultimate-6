// Adapted from Fidelity 1.5.1 (808squigg/Fidelity, 7816e711), GPL-3.0-or-later.
//! Sparse guide diagnostics. One pair of buffers belongs to one sampled
//! dispatch. The normal command-list lifetime handles completion, with no
//! fence waits or CPU reads from buffers the GPU might still be writing.

use windows::Win32::Graphics::Direct3D12::*;
use windows::Win32::Graphics::Dxgi::Common::*;

use super::{BUFFER_REST, SRVS, Views, buffer};
use crate::host::{HostList, transition};

// Each screen ring holds paired relative-error histograms. The shader uses
// powers of two in parts per thousand, with a final open-ended bin.
const MIRROR: usize = 40;
const BINS: usize = 12;
const RINGS: [&str; 3] = ["center", "middle", "edge"];
const SKIN: usize = MIRROR + RINGS.len() * 2 * BINS;
const WORDS: usize = SKIN + 1;
const BYTES: u64 = (WORDS * std::mem::size_of::<u32>()) as u64;

pub(super) struct Probe {
    frame: u64,
    counters: ID3D12Resource,
    readback: ID3D12Resource,
}

/// The descriptor must be initialized even on unsampled dispatches.
/// The caller sets the shader's probe flag only when this returns Some.
pub(super) fn bind(device: &ID3D12Device, views: &Views, frame: u64, enabled: bool) -> Option<Probe> {
    let probe = if enabled {
        Probe::new(device, frame)
            .inspect_err(|why| tracing::warn!(frame, "Ray Reconstruction: skipping GPU guide probe ({why})"))
            .ok()
    } else {
        None
    };
    let desc = D3D12_UNORDERED_ACCESS_VIEW_DESC {
        Format: DXGI_FORMAT_R32_TYPELESS,
        ViewDimension: D3D12_UAV_DIMENSION_BUFFER,
        Anonymous: D3D12_UNORDERED_ACCESS_VIEW_DESC_0 {
            Buffer: D3D12_BUFFER_UAV {
                FirstElement: 0,
                NumElements: WORDS as u32,
                StructureByteStride: 0,
                CounterOffsetInBytes: 0,
                Flags: D3D12_BUFFER_UAV_FLAG_RAW,
            },
        },
    };
    // SAFETY: u7 is the last slot in this dispatch's heap. A null raw
    // buffer UAV has the same layout as a probe's counters.
    let resource = probe.as_ref().map(|p| &p.counters);
    unsafe { device.CreateUnorderedAccessView(resource, None, Some(&desc), views.at(SRVS + 7)) };
    probe
}

impl Probe {
    fn new(device: &ID3D12Device, frame: u64) -> Result<Self, String> {
        // A fresh committed default heap starts zeroed. The readback heap
        // stays in COPY_DEST for its entire lifetime.
        let counters = buffer(device, BYTES, D3D12_RESOURCE_FLAG_ALLOW_UNORDERED_ACCESS, "RR probe counters")?;
        let heap = D3D12_HEAP_PROPERTIES { Type: D3D12_HEAP_TYPE_READBACK, ..Default::default() };
        let desc = D3D12_RESOURCE_DESC {
            Dimension: D3D12_RESOURCE_DIMENSION_BUFFER,
            Width: BYTES,
            Height: 1,
            DepthOrArraySize: 1,
            MipLevels: 1,
            SampleDesc: DXGI_SAMPLE_DESC { Count: 1, Quality: 0 },
            Layout: D3D12_TEXTURE_LAYOUT_ROW_MAJOR,
            ..Default::default()
        };
        let mut made: Option<ID3D12Resource> = None;
        // SAFETY: the descriptor and output pointer live through creation.
        unsafe {
            device.CreateCommittedResource(&heap, D3D12_HEAP_FLAG_NONE, &desc, D3D12_RESOURCE_STATE_COPY_DEST, None, &mut made)
        }
        .map_err(|e| e.to_string())?;
        let readback = made.ok_or("no readback resource")?;
        crate::hostmem::committed(crate::hostmem::Pool::Sharpen, &heap, &readback);
        Ok(Self { frame, counters, readback })
    }

    pub(super) fn before(&self, list: &HostList) {
        // SAFETY: first use of this fresh buffer on the open guide list.
        unsafe {
            list.list.ResourceBarrier(&[transition(&self.counters, BUFFER_REST, D3D12_RESOURCE_STATE_UNORDERED_ACCESS)]);
        }
    }

    pub(super) fn after(self, list: &HostList) {
        // SAFETY: the transition orders shader writes before the copy.
        // Each buffer covers BYTES and both are held through completion.
        unsafe {
            list.list.ResourceBarrier(&[transition(
                &self.counters,
                D3D12_RESOURCE_STATE_UNORDERED_ACCESS,
                D3D12_RESOURCE_STATE_COPY_SOURCE,
            )]);
            list.list.CopyBufferRegion(&self.readback, 0, &self.counters, 0, BYTES);
            list.list.ResourceBarrier(&[transition(&self.counters, D3D12_RESOURCE_STATE_COPY_SOURCE, BUFFER_REST)]);
        }
        list.hold(Box::new(Completed(self)));
    }
}

/// Upper bound in parts per thousand. None denotes the overflow bin or no
/// samples. The log includes the sample count to distinguish the two.
fn percentile(bins: &[u32], percent: u64) -> Option<u32> {
    let total: u64 = bins.iter().copied().map(u64::from).sum();
    if total == 0 {
        return None;
    }
    let rank = (total * percent).div_ceil(100);
    let mut seen = 0;
    for (i, &count) in bins.iter().take(BINS - 1).enumerate() {
        seen += u64::from(count);
        if seen >= rank {
            return Some(1 << i);
        }
    }
    None
}

fn mirror_report(frame: u64, n: &[u32; WORDS]) {
    for (ring, pair) in RINGS.iter().zip(n[MIRROR..SKIN].chunks_exact(2 * BINS)) {
        let (raw, scaled) = pair.split_at(BINS);
        let samples: u32 = raw.iter().sum();
        if samples == 0 {
            continue;
        }
        tracing::info!(
            frame, ring = *ring, samples,
            unscaled_p50 = ?percentile(raw, 50), unscaled_p95 = ?percentile(raw, 95),
            scaled_p50 = ?percentile(scaled, 50), scaled_p95 = ?percentile(scaled, 95),
            "Ray Reconstruction: mirror distance error bounds per thousand (scaled is current, None above 1024)"
        );
    }
}

/// Only probes handed to the list after recording the copy are read back.
struct Completed(Probe);

impl Drop for Completed {
    fn drop(&mut self) {
        let Probe { frame, readback, .. } = &self.0;
        let mut data = std::ptr::null_mut();
        // SAFETY: HostList releases its holds after GPU use. Read the
        // dedicated buffer once, copying every word before unmapping.
        let n = unsafe {
            if let Err(e) = readback.Map(0, None, Some(&mut data)) {
                tracing::warn!(frame = *frame, "Ray Reconstruction: probe readback unavailable ({e})");
                return;
            }
            let words = if data.is_null() { None } else { Some(data.cast::<[u32; WORDS]>().read_unaligned()) };
            readback.Unmap(0, Some(&D3D12_RANGE { Begin: 0, End: 0 }));
            words
        };
        let Some(n) = n else { return };
        // An abandoned command list can release its holds without running.
        if n[0] == 0 {
            return;
        }
        tracing::info!(
            frame = *frame,
            samples = n[0], sky = n[1], no_hit_bound = n[2],
            ticket_ok = n[3], ticket_failed = n[4],
            phase_applied = n[5], phase_unavailable = n[6], surface_rejected = n[7],
            direct_hit = n[8], direct_miss = n[9], spatial = n[10], history = n[11], filled = n[24],
            unresolved = n[12],
            jitter_normal = n[13], jitter_opposite = n[14], jitter_none = n[15],
            distance_samples = n[16], minus_one = n[17], plus_one = n[18], other_negative = n[19],
            sequence_match = n[20], sequence_unavailable = n[21],
            owner_tested = n[22], owner_rejected = n[23],
            specular_surface = n[25], specular_image = n[26], specular_hit_in_view = n[27],
            specular_hit_moving = n[28], specular_surface_moving = n[29],
            specular_shown_half = n[30], specular_shown_one = n[31], specular_shown_two = n[32],
            specular_shown_more = n[33], specular_along_view = n[34],
            specular_hit_hidden = n[35], specular_hit_hidden_by_moving = n[36],
            specular_solved = n[37], specular_guessed = n[38], specular_instance_moved = n[39],
            mirror_samples = n[MIRROR..SKIN].iter().sum::<u32>() / 2,
            skin_nonzero = n[SKIN],
            "Ray Reconstruction: GPU guide samples"
        );
        mirror_report(*frame, &n);
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn mirror_histograms_have_a_distinct_overflow_bin() {
        let source = super::super::SOURCE;
        assert!(source.contains("40u + 24u * ring"));
        assert!(source.contains("base + 12u + mirror_bin(scaled, ray_t)"));
        assert_eq!(SKIN, 112);
        assert!(source.contains(&format!("count_probe({SKIN}u)")));
        assert_eq!(WORDS, 113);
        let mut counts = [0u32; BINS];
        assert_eq!(percentile(&counts, 50), None);
        counts[0] = 10;
        counts[4] = 8;
        counts[10] = 1;
        counts[11] = 1;
        assert_eq!(percentile(&counts, 50), Some(1));
        assert_eq!(percentile(&counts, 90), Some(16));
        assert_eq!(percentile(&counts, 95), Some(1024));
        assert_eq!(percentile(&counts, 100), None);
    }
}
