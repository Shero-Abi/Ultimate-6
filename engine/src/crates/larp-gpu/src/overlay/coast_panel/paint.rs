//! Inputs to one repaint, with no renderer references carried to the worker.
use super::perf::{self, Size};

pub(super) struct Snapshot {
    pub revision: u32,
    pub fps: f64,
    pub frame_ms: f64,
    pub generation: &'static str,
    pub screen_fps: Option<f64>,
    pub times: Vec<f32>,
    pub output: (u32, u32),
    /// The pipeline cache's progress: made, of, from the cache.
    pub loading: Option<(u64, u64, bool)>,
}

impl Snapshot {
    pub fn lows(&self) -> Option<[f32; 3]> {
        crate::overlay::perf::frame_lows(self.times.iter().copied())
    }
}

/// The hardware for the detailed view: the card, the processor and the PC's memory
/// (`overlay::hw`), and the game's share of the processor.
pub(super) struct Hardware {
    pub gpu_name: String,
    pub cpu_name: String,
    pub ram_kind: Option<String>,
    pub gpu: super::super::hw::Gpu,
    pub cpu: super::super::hw::Cpu,
    pub ram: super::super::hw::Ram,
    /// The game's processor time as a share of every logical core's.
    pub game_cpu: Option<f64>,
}

pub(super) struct System {
    pub hardware: Option<Hardware>,
    pub meters: [f32; 4],
    pub video: Option<(f64, f64, f64)>,
    pub ram: Option<(f64, f64)>,
    pub commit: f64,
    pub pipelines: [u64; 4],
    pub pools: Vec<(&'static str, f64)>,
}

fn gb(bytes: u64) -> f64 {
    bytes as f64 / (1u64 << 30) as f64
}

impl System {
    pub fn read(size: Size, hardware: Option<Hardware>) -> Self {
        use crate::hostmem::Place;
        use windows_sys::Win32::System::SystemInformation::{GlobalMemoryStatusEx, MEMORYSTATUSEX};
        let video = crate::host::host()
            .and_then(|h| h.video_memory_groups())
            .map(|[own, shared]| (gb(own[1]), gb(own[0]), gb(shared[1])));
        let mut m = MEMORYSTATUSEX {
            dwLength: size_of::<MEMORYSTATUSEX>() as u32,
            ..Default::default()
        };
        // SAFETY: sized, writable structure. Failure leaves memory information unavailable.
        let ram = (unsafe { GlobalMemoryStatusEx(&mut m) } != 0).then(|| {
            (
                gb(m.ullTotalPhys.saturating_sub(m.ullAvailPhys)),
                gb(m.ullTotalPhys),
            )
        });
        let mut pools = Vec::new();
        if size == Size::Medium {
            let a = crate::hostmem::now();
            let largest = a.largest(Place::Card);
            pools.extend(largest.iter().take(3).map(|&(p, b)| (p.name(), gb(b))));
            let rest = a
                .total(Place::Card)
                .saturating_sub(largest.iter().take(3).map(|p| p.1).sum());
            if rest > 0 {
                pools.push(("Other pools + free", gb(rest)));
            }
        }
        Self {
            hardware,
            meters: perf::meters(),
            video,
            ram,
            commit: gb(crate::host::private_bytes()),
            pipelines: crate::pipeline::host_counts(),
            pools,
        }
    }
}
