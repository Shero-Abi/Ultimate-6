//! The hardware, sampled on the F9 panel's painting thread while the detailed view shows (from
//! `u6-mess-panel`'s measurement), from sources every
//! Windows PC has or that come with the card's driver; no kernel driver of ours:
//!
//! - The card the device is on (DXGI's adapter: its name, its LUID):
//!   - NVIDIA: NVML (`nvml.dll`, the driver's, loaded from System32 at run time; nothing linked):
//!     the load (the share of the last sample period in which a kernel ran,
//!     `nvmlDeviceGetUtilizationRates`), the board's power, the temperature, the card's memory in
//!     use by every process; the clocks where the kernel's data below lacks them (NVML's clock
//!     calls cost about a millisecond each; the kernel gives the same figures). NVML has no
//!     hotspot temperature: "–".
//!   - Every card: the kernel's performance data of the adapter (D3DKMT, what Task Manager reads:
//!     the 3D engine's and the memory's clocks, the temperature, the power as a share of the card's
//!     limit, where the driver gives them), the system's performance counters (`\GPU
//!     Engine(*)\Utilization Percentage`, the 3D engines' instances of the adapter summed, Task
//!     Manager's figure, asked only without NVML: hundreds of instances; `\GPU Adapter
//!     Memory(*)\Dedicated Usage`). They stand in for NVML's on other cards and are logged beside
//!     them on NVIDIA's.
//!   - The game's own memory on the card: DXGI's `QueryVideoMemoryInfo` (the layer's figure).
//! - The processor: its name (the registry's `ProcessorNameString`); per logical core
//!   `\Processor Information(*)`: the load is `% Processor Time` (the share of the time the core
//!   ran something, as Task Manager's per-core graph and RTSS have it); the clock is
//!   `Processor Frequency` (the base clock) times `% Processor Performance` / 100: the clock the
//!   core ran at while it ran (the hardware's APERF/MPERF ratio, which Windows reads; Task
//!   Manager's "speed" is the same figure for the whole processor). `% Processor Utility` (time
//!   times performance, Task Manager's "utilization") is logged too. The package's power:
//!   `\Energy Meter(*)\Power` of its RAPL package instance where the system has one (Windows'
//!   energy meters, AMD and Intel). Its temperature: no source without a kernel driver ("–"; the
//!   ACPI thermal zone is not the processor's).
//! - The PC's memory: installed modules from the firmware's SMBIOS table (type 17: size, kind,
//!   speed, what WMI's `Win32_PhysicalMemory` reads too), in use (`GlobalMemoryStatusEx`), the
//!   game's working set and commit (`GetProcessMemoryInfo`, counters, no walk of the pages).

use std::ffi::c_void;

/// QueryPerformanceCounter's ticks and their rate.
fn qpc() -> i64 {
    let mut t = 0;
    // SAFETY: a plain read of the counter into a local.
    unsafe { windows_sys::Win32::System::Performance::QueryPerformanceCounter(&mut t) };
    t
}
fn qpc_hz() -> i64 {
    let mut f = 1;
    // SAFETY: a plain read of the counter's rate into a local.
    unsafe { windows_sys::Win32::System::Performance::QueryPerformanceFrequency(&mut f) };
    f.max(1)
}

use windows_sys::Win32::System::Performance::{
    PDH_FMT_COUNTERVALUE_ITEM_W, PDH_FMT_DOUBLE, PDH_HCOUNTER, PDH_HQUERY, PDH_MORE_DATA,
    PdhAddEnglishCounterW, PdhCollectQueryData, PdhGetFormattedCounterArrayW, PdhOpenQueryW,
};

/// What does not change in a run, and where each figure comes from.
#[derive(Clone, Debug, Default)]
pub(crate) struct Static {
    pub(crate) gpu_name: String,
    pub(crate) gpu_vendor: u32,
    pub(crate) cpu_name: String,
    pub(crate) logical_cores: usize,
    /// Installed memory and its kind ("DDR4-3200"), from SMBIOS; the modules ("2 × 16 GB").
    pub(crate) ram_installed: Option<u64>,
    pub(crate) ram_kind: Option<String>,
    pub(crate) ram_modules: Option<String>,
    /// Each figure's source, for `system.txt`.
    pub(crate) sources: Vec<(&'static str, String)>,
}

/// The card, at a sample. None where no source gives the figure.
#[derive(Clone, Debug, Default, PartialEq)]
pub(crate) struct Gpu {
    pub(crate) core_mhz: Option<f64>,
    pub(crate) memory_mhz: Option<f64>,
    pub(crate) load_percent: Option<f64>,
    pub(crate) power_w: Option<f64>,
    pub(crate) temperature_c: Option<f64>,
    pub(crate) hotspot_c: Option<f64>,
    /// The card's memory in use by every process, its size, the game's use and budget (bytes).
    pub(crate) card_used: Option<u64>,
    pub(crate) card_total: Option<u64>,
    pub(crate) game_used: Option<u64>,
    pub(crate) game_budget: Option<u64>,
    /// The system's figures, beside NVML's: the 3D engines' load, the card's memory in use.
    pub(crate) counters_3d_percent: Option<f64>,
    pub(crate) counters_used: Option<u64>,
    /// D3DKMT's: the 3D engine's clock, the memory's, the temperature, the power in percent.
    pub(crate) kmt_core_mhz: Option<f64>,
    pub(crate) kmt_memory_mhz: Option<f64>,
    pub(crate) kmt_temperature_c: Option<f64>,
    pub(crate) kmt_power_percent: Option<f64>,
}

/// A logical core, at a sample.
#[derive(Clone, Debug, Default, PartialEq)]
pub(crate) struct Core {
    /// Its group and number as the counters name it ("0,7").
    pub(crate) name: String,
    pub(crate) mhz: Option<f64>,
    pub(crate) load_percent: Option<f64>,
    pub(crate) utility_percent: Option<f64>,
}

/// The processor, at a sample.
#[derive(Clone, Debug, Default, PartialEq)]
pub(crate) struct Cpu {
    pub(crate) cores: Vec<Core>,
    /// The whole processor's (`_Total`).
    pub(crate) load_percent: Option<f64>,
    pub(crate) utility_percent: Option<f64>,
    pub(crate) mhz: Option<f64>,
    pub(crate) package_w: Option<f64>,
    pub(crate) temperature_c: Option<f64>,
}

/// The PC's memory and the game's, bytes.
#[derive(Clone, Debug, Default, PartialEq)]
pub(crate) struct Ram {
    pub(crate) used: u64,
    pub(crate) total: u64,
    pub(crate) game_working_set: u64,
    pub(crate) game_commit: u64,
}

/// One sample.
#[derive(Clone, Debug, Default, PartialEq)]
pub(crate) struct Sample {
    /// Seconds since the process's start (as `frames.csv`'s `t_s`).
    pub(crate) t_s: f64,
    pub(crate) gpu: Gpu,
    pub(crate) cpu: Cpu,
    pub(crate) ram: Ram,
}

/// The sources, opened once.
pub(crate) struct Sampler {
    statics: Static,
    nvml: Option<Nvml>,
    pdh: Option<Pdh>,
    kmt: Option<Kmt>,
    /// The adapter's LUID as the counters' instance names spell it.
    luid: Option<String>,
    /// [`qpc`] ticks spent per source so far ([`SOURCES`]), for the cost's line.
    pub(crate) spent: [i64; SOURCES.len()],
}

/// The sources [`Sampler::spent`] counts, in its order.
pub(crate) const SOURCES: [&str; 5] = ["NVML", "D3DKMT", "counters", "DXGI", "memory"];

// SAFETY: the handles are only used on the measuring thread, which owns the sampler.
unsafe impl Send for Sampler {}

impl Sampler {
    pub(crate) fn new() -> Self {
        Self::of(crate::host::host_if_initialized().and_then(|h| h.adapter_desc()))
    }

    /// The sources for the adapter `desc` describes (none: the processor's and memory's only).
    fn of(desc: Option<windows::Win32::Graphics::Dxgi::DXGI_ADAPTER_DESC1>) -> Self {
        let mut statics = Static::default();
        let mut luid = None;
        let mut kmt = None;
        let mut nvml = None;
        if let Some(d) = desc {
            let end = d
                .Description
                .iter()
                .position(|&c| c == 0)
                .unwrap_or(d.Description.len());
            statics.gpu_name = String::from_utf16_lossy(&d.Description[..end])
                .trim()
                .to_owned();
            statics.gpu_vendor = d.VendorId;
            let (high, low) = (d.AdapterLuid.HighPart, d.AdapterLuid.LowPart);
            luid = Some(format!("luid_0x{:08X}_0x{:08X}", high as u32, low));
            kmt = Kmt::open(low, high);
            let bus = kmt.as_ref().and_then(Kmt::bus);
            nvml = Nvml::load(d.VendorId, d.DeviceId, d.SubSysId, bus);
        }
        let pdh = Pdh::open(nvml.is_none());
        statics.cpu_name = cpu_name().unwrap_or_else(|| "–".to_owned());
        statics.logical_cores = std::thread::available_parallelism().map_or(0, |n| n.get());
        let modules = smbios_memory();
        if !modules.is_empty() {
            let (installed, kind, list) = describe_memory(&modules);
            statics.ram_installed = Some(installed);
            statics.ram_kind = kind;
            statics.ram_modules = Some(list);
        }
        let named = |on: bool, yes: &str, no: &str| if on { yes.to_owned() } else { no.to_owned() };
        let has_nvml = nvml.is_some();
        statics.sources = vec![
            ("gpu clocks", "D3DKMT node (3D engine) and adapter performance data (NVML nvmlDeviceGetClockInfo where they are not given)".to_owned()),
            ("gpu load", named(has_nvml, "NVML nvmlDeviceGetUtilizationRates", "PDH \\GPU Engine(*engtype_3D)\\Utilization Percentage, summed")),
            ("gpu power", named(has_nvml, "NVML nvmlDeviceGetPowerUsage (board)", "none (D3DKMT gives a share of the limit, logged)")),
            ("gpu temperature", named(has_nvml, "NVML nvmlDeviceGetTemperature (GPU)", "D3DKMT adapter performance data")),
            ("gpu hotspot", "none (no documented interface)".to_owned()),
            ("vram on the card", named(has_nvml, "NVML nvmlDeviceGetMemoryInfo", "PDH \\GPU Adapter Memory(*)\\Dedicated Usage")),
            ("vram of the game", "DXGI QueryVideoMemoryInfo (local segment group)".to_owned()),
            ("cpu load per core", "PDH \\Processor Information(*)\\% Processor Time".to_owned()),
            ("cpu clock per core", "PDH Processor Frequency x % Processor Performance / 100".to_owned()),
            ("cpu package power", "PDH \\Energy Meter(*PKG)\\Power, where the system has it".to_owned()),
            ("cpu temperature", "none (needs a kernel driver)".to_owned()),
            ("ram modules", named(!modules.is_empty(), "SMBIOS type 17 (GetSystemFirmwareTable RSMB)", "none")),
            ("ram in use", "GlobalMemoryStatusEx; the game: GetProcessMemoryInfo".to_owned()),
        ];
        let mut s = Sampler {
            statics,
            nvml,
            pdh,
            kmt,
            luid,
            spent: [0; SOURCES.len()],
        };
        // Rate counters give their first figure at the second collection.
        if let Some(p) = s.pdh.as_mut() {
            p.collect();
        }
        s
    }

    pub(crate) fn statics(&self) -> &Static {
        &self.statics
    }

    pub(crate) fn sample(&mut self) -> Sample {
        let t_s = qpc() as f64 / qpc_hz() as f64;
        let mut gpu = Gpu::default();
        let mut cpu = Cpu::default();
        let mut at = qpc();
        let mut spent = |source: usize| {
            let now = qpc();
            self.spent[source] += now - at;
            at = now;
        };
        // The kernel's figures first: where they give the clocks, NVML is not asked for them (its
        // clock calls are a driver escape of about a millisecond each; the kernel's two queries
        // give both clocks and the temperature in about as long, the same figures).
        if let Some(k) = self.kmt.as_ref() {
            k.sample(&mut gpu);
        }
        spent(1);
        if let Some(n) = self.nvml.as_ref() {
            let clocks = gpu.kmt_core_mhz.is_none() || gpu.kmt_memory_mhz.is_none();
            n.sample(&mut gpu, clocks);
        }
        spent(0);
        if let Some(p) = self.pdh.as_mut() {
            p.collect();
            p.cpu(&mut cpu);
            if let Some(luid) = self.luid.as_deref() {
                p.gpu(luid, &mut gpu);
            }
        }
        spent(2);
        // The clocks from the kernel where NVML was not asked for them; on other cards the
        // system's figures throughout.
        gpu.core_mhz = gpu.core_mhz.or(gpu.kmt_core_mhz);
        gpu.memory_mhz = gpu.memory_mhz.or(gpu.kmt_memory_mhz);
        if self.nvml.is_none() {
            gpu.load_percent = gpu.counters_3d_percent.map(|p| p.min(100.0));
            gpu.card_used = gpu.counters_used;
            gpu.temperature_c = gpu.kmt_temperature_c;
        }
        if let Some(g) = crate::host::host_if_initialized().and_then(|h| h.video_memory_groups()) {
            gpu.game_budget = Some(g[0][0]);
            gpu.game_used = Some(g[0][1]);
        }
        spent(3);
        let ram = ram();
        spent(4);
        Sample { t_s, gpu, cpu, ram }
    }
}

/// `s` as a wide string with its terminating zero.
fn wide(s: &str) -> Vec<u16> {
    s.encode_utf16().chain(std::iter::once(0)).collect()
}

/// A zero-terminated wide string at `p`.
///
/// # Safety
/// `p` must be null or point at a zero-terminated wide string.
unsafe fn from_wide(p: *const u16) -> String {
    if p.is_null() {
        return String::new();
    }
    let mut n = 0;
    // SAFETY: the caller's string, read up to its zero.
    unsafe {
        while *p.add(n) != 0 {
            n += 1;
        }
        String::from_utf16_lossy(std::slice::from_raw_parts(p, n))
    }
}

// ---- NVML ----------------------------------------------------------------------------------

type NvmlDevice = *mut c_void;

/// `nvmlPciInfo_t` (every field of the library's layout, read or not).
#[allow(dead_code)]
#[repr(C)]
struct NvmlPci {
    bus_id_legacy: [u8; 16],
    domain: u32,
    bus: u32,
    device: u32,
    pci_device_id: u32,
    pci_sub_system_id: u32,
    bus_id: [u8; 32],
}

/// NVML's functions the sampler calls, on the device of the host's adapter.
struct Nvml {
    device: NvmlDevice,
    clock: unsafe extern "C" fn(NvmlDevice, u32, *mut u32) -> i32,
    utilization: unsafe extern "C" fn(NvmlDevice, *mut [u32; 2]) -> i32,
    power: unsafe extern "C" fn(NvmlDevice, *mut u32) -> i32,
    temperature: unsafe extern "C" fn(NvmlDevice, u32, *mut u32) -> i32,
    memory: unsafe extern "C" fn(NvmlDevice, *mut [u64; 3]) -> i32,
}

/// `NVML_CLOCK_GRAPHICS`, `NVML_CLOCK_MEM`, `NVML_TEMPERATURE_GPU`.
const NVML_CLOCK_GRAPHICS: u32 = 0;
const NVML_CLOCK_MEM: u32 = 2;
const NVML_TEMPERATURE_GPU: u32 = 0;

impl Nvml {
    /// NVML on the NVIDIA card with these PCI ids (and bus, where known); None on other cards or
    /// without the library.
    fn load(vendor: u32, device: u32, subsystem: u32, bus: Option<u32>) -> Option<Nvml> {
        use windows_sys::Win32::System::LibraryLoader::{
            GetProcAddress, LOAD_LIBRARY_SEARCH_SYSTEM32, LoadLibraryExW,
        };
        if vendor != 0x10de {
            return None;
        }
        // From System32 only (the driver's), never a file beside the game.
        // SAFETY: plain library loads by name and by full path.
        let lib = unsafe {
            let lib = LoadLibraryExW(
                wide("nvml.dll").as_ptr(),
                std::ptr::null_mut(),
                LOAD_LIBRARY_SEARCH_SYSTEM32,
            );
            if lib.is_null() {
                let older = wide(r"C:\Program Files\NVIDIA Corporation\NVSMI\nvml.dll");
                LoadLibraryExW(older.as_ptr(), std::ptr::null_mut(), 0)
            } else {
                lib
            }
        };
        if lib.is_null() {
            tracing::info!(
                "measurement: no nvml.dll; the card's clocks, power and temperature come from the system"
            );
            return None;
        }
        // SAFETY: a loaded library and a zero-terminated name.
        let sym = |name: &std::ffi::CStr| unsafe { GetProcAddress(lib, name.as_ptr().cast()) };
        macro_rules! function {
            ($name:literal, $ty:ty) => {{
                // SAFETY: NVML's documented function of this signature.
                sym($name).map(|f| unsafe {
                    std::mem::transmute::<unsafe extern "system" fn() -> isize, $ty>(f)
                })
            }};
        }
        let init = function!(c"nvmlInit_v2", unsafe extern "C" fn() -> i32)?;
        let count = function!(
            c"nvmlDeviceGetCount_v2",
            unsafe extern "C" fn(*mut u32) -> i32
        )?;
        let by_index = function!(
            c"nvmlDeviceGetHandleByIndex_v2",
            unsafe extern "C" fn(u32, *mut NvmlDevice) -> i32
        )?;
        let pci = function!(
            c"nvmlDeviceGetPciInfo_v3",
            unsafe extern "C" fn(NvmlDevice, *mut NvmlPci) -> i32
        )
        .or_else(|| {
            function!(
                c"nvmlDeviceGetPciInfo_v2",
                unsafe extern "C" fn(NvmlDevice, *mut NvmlPci) -> i32
            )
        })?;
        let nvml = |device| -> Option<Nvml> {
            Some(Nvml {
                device,
                clock: function!(
                    c"nvmlDeviceGetClockInfo",
                    unsafe extern "C" fn(NvmlDevice, u32, *mut u32) -> i32
                )?,
                utilization: function!(
                    c"nvmlDeviceGetUtilizationRates",
                    unsafe extern "C" fn(NvmlDevice, *mut [u32; 2]) -> i32
                )?,
                power: function!(
                    c"nvmlDeviceGetPowerUsage",
                    unsafe extern "C" fn(NvmlDevice, *mut u32) -> i32
                )?,
                temperature: function!(
                    c"nvmlDeviceGetTemperature",
                    unsafe extern "C" fn(NvmlDevice, u32, *mut u32) -> i32
                )?,
                memory: function!(
                    c"nvmlDeviceGetMemoryInfo",
                    unsafe extern "C" fn(NvmlDevice, *mut [u64; 3]) -> i32
                )?,
            })
        };
        // SAFETY: NVML's documented calls with locals to fill.
        unsafe {
            if init() != 0 {
                tracing::info!(
                    "measurement: NVML did not start; the card's figures come from the system"
                );
                return None;
            }
            let mut n = 0u32;
            if count(&mut n) != 0 {
                return None;
            }
            // Of the cards with the adapter's device id: the one on its bus, else the one with its
            // subsystem, else the only one.
            let mut found: Vec<(NvmlDevice, bool, bool)> = Vec::new();
            for i in 0..n {
                let mut d: NvmlDevice = std::ptr::null_mut();
                let mut p: NvmlPci = std::mem::zeroed();
                if by_index(i, &mut d) != 0 || pci(d, &mut p) != 0 {
                    continue;
                }
                if p.pci_device_id == (device << 16 | vendor) {
                    found.push((d, bus == Some(p.bus), p.pci_sub_system_id == subsystem));
                }
            }
            let chosen = found
                .iter()
                .find(|f| f.1)
                .or_else(|| found.iter().find(|f| f.2 && bus.is_none()))
                .or_else(|| (found.len() == 1).then(|| &found[0]))?;
            nvml(chosen.0)
        }
    }

    /// The card's figures; its clocks only if `clocks`.
    fn sample(&self, gpu: &mut Gpu, clocks: bool) {
        let (mut a, mut b) = (0u32, 0u32);
        let mut u = [0u32; 2];
        let mut m = [0u64; 3];
        // SAFETY: NVML's calls on its device handle with locals to fill.
        unsafe {
            if clocks && (self.clock)(self.device, NVML_CLOCK_GRAPHICS, &mut a) == 0 {
                gpu.core_mhz = Some(f64::from(a));
            }
            if clocks && (self.clock)(self.device, NVML_CLOCK_MEM, &mut b) == 0 {
                gpu.memory_mhz = Some(f64::from(b));
            }
            if (self.utilization)(self.device, &mut u) == 0 {
                gpu.load_percent = Some(f64::from(u[0]));
            }
            if (self.power)(self.device, &mut a) == 0 {
                gpu.power_w = Some(f64::from(a) / 1000.0);
            }
            if (self.temperature)(self.device, NVML_TEMPERATURE_GPU, &mut b) == 0 {
                gpu.temperature_c = Some(f64::from(b));
            }
            // total, free, used.
            if (self.memory)(self.device, &mut m) == 0 {
                gpu.card_total = Some(m[0]);
                gpu.card_used = Some(m[2]);
            }
        }
    }
}

// ---- PDH -----------------------------------------------------------------------------------

/// `PDH_FMT_NOCAP100`: utility and performance go past 100 with a boost.
const PDH_FMT_NOCAP100: u32 = 0x8000;

/// The counters, one query.
struct Pdh {
    query: PDH_HQUERY,
    time: Option<PDH_HCOUNTER>,
    utility: Option<PDH_HCOUNTER>,
    performance: Option<PDH_HCOUNTER>,
    frequency: Option<PDH_HCOUNTER>,
    energy: Option<PDH_HCOUNTER>,
    card_memory: Option<PDH_HCOUNTER>,
    engines: Option<PDH_HCOUNTER>,
}

impl Pdh {
    /// The query, with the GPU engines' counter (hundreds of instances, the dearest to collect)
    /// only where `engines` (no NVML: the load's only source).
    fn open(engines: bool) -> Option<Pdh> {
        let mut query: PDH_HQUERY = std::ptr::null_mut();
        // SAFETY: a new query into a local.
        if unsafe { PdhOpenQueryW(std::ptr::null(), 0, &mut query) } != 0 {
            tracing::info!(
                "measurement: no performance counters; the processor's figures stay unknown"
            );
            return None;
        }
        let add = |path: &str| {
            let mut counter: PDH_HCOUNTER = std::ptr::null_mut();
            // SAFETY: our query, a zero-terminated path, a local to fill.
            (unsafe { PdhAddEnglishCounterW(query, wide(path).as_ptr(), 0, &mut counter) } == 0)
                .then_some(counter)
        };
        Some(Pdh {
            query,
            time: add(r"\Processor Information(*)\% Processor Time"),
            utility: add(r"\Processor Information(*)\% Processor Utility"),
            performance: add(r"\Processor Information(*)\% Processor Performance"),
            frequency: add(r"\Processor Information(*)\Processor Frequency"),
            energy: add(r"\Energy Meter(*)\Power"),
            card_memory: add(r"\GPU Adapter Memory(*)\Dedicated Usage"),
            engines: if engines {
                add(r"\GPU Engine(*)\Utilization Percentage")
            } else {
                None
            },
        })
    }

    fn collect(&mut self) {
        // SAFETY: our query.
        unsafe { PdhCollectQueryData(self.query) };
    }

    /// Every instance of `counter` with a valid figure: its name and the figure.
    fn values(counter: Option<PDH_HCOUNTER>) -> Vec<(String, f64)> {
        let Some(counter) = counter else {
            return Vec::new();
        };
        let format = PDH_FMT_DOUBLE | PDH_FMT_NOCAP100;
        let (mut bytes, mut count) = (0u32, 0u32);
        // SAFETY: the size query of our counter.
        let asked = unsafe {
            PdhGetFormattedCounterArrayW(
                counter,
                format,
                &mut bytes,
                &mut count,
                std::ptr::null_mut(),
            )
        };
        if asked != PDH_MORE_DATA || bytes == 0 {
            return Vec::new();
        }
        // In 8-byte words: the items hold doubles, their names follow them.
        let mut buffer = vec![0u64; (bytes as usize).div_ceil(8)];
        let items = buffer.as_mut_ptr().cast::<PDH_FMT_COUNTERVALUE_ITEM_W>();
        // SAFETY: a buffer of the size asked for.
        if unsafe { PdhGetFormattedCounterArrayW(counter, format, &mut bytes, &mut count, items) }
            != 0
        {
            return Vec::new();
        }
        (0..count as usize)
            .filter_map(|i| {
                // SAFETY: `count` items filled, their names inside the buffer.
                let item = unsafe { &*items.add(i) };
                // `PDH_CSTATUS_VALID_DATA`, `PDH_CSTATUS_NEW_DATA`.
                (item.FmtValue.CStatus <= 1)
                    // SAFETY: as above; a double was asked for.
                    .then(|| unsafe {
                        (from_wide(item.szName), item.FmtValue.Anonymous.doubleValue)
                    })
            })
            .collect()
    }

    fn cpu(&self, cpu: &mut Cpu) {
        let time = Self::values(self.time);
        let utility = Self::values(self.utility);
        let performance = Self::values(self.performance);
        let frequency = Self::values(self.frequency);
        let of =
            |list: &[(String, f64)], name: &str| list.iter().find(|(n, _)| n == name).map(|v| v.1);
        let mut names: Vec<(u32, u32, String)> = time
            .iter()
            .filter_map(|(n, _)| {
                let (g, c) = n.split_once(',')?;
                Some((g.parse().ok()?, c.parse().ok()?, n.clone()))
            })
            .collect();
        names.sort_unstable();
        let mhz = |name: &str| Some(of(&frequency, name)? * of(&performance, name)? / 100.0);
        cpu.cores = names
            .into_iter()
            .map(|(_, _, name)| Core {
                mhz: mhz(&name),
                load_percent: of(&time, &name).map(|v| v.clamp(0.0, 100.0)),
                utility_percent: of(&utility, &name),
                name,
            })
            .collect();
        cpu.load_percent = of(&time, "_Total").map(|v| v.clamp(0.0, 100.0));
        cpu.utility_percent = of(&utility, "_Total");
        cpu.mhz = mhz("_Total");
        // Milliwatts, per RAPL package.
        let packages: Vec<f64> = Self::values(self.energy)
            .into_iter()
            .filter(|(n, _)| n.to_ascii_uppercase().ends_with("_PKG"))
            .map(|v| v.1)
            .collect();
        if !packages.is_empty() {
            cpu.package_w = Some(packages.iter().sum::<f64>() / 1000.0);
        }
    }

    fn gpu(&self, luid: &str, gpu: &mut Gpu) {
        let ours = |n: &str| n.to_ascii_lowercase().contains(&luid.to_ascii_lowercase());
        let used: Vec<f64> = Self::values(self.card_memory)
            .into_iter()
            .filter(|(n, _)| ours(n))
            .map(|v| v.1)
            .collect();
        if !used.is_empty() {
            gpu.counters_used = Some(used.iter().sum::<f64>() as u64);
        }
        if self.engines.is_some() {
            let load: f64 = Self::values(self.engines)
                .into_iter()
                .filter(|(n, _)| ours(n) && n.ends_with("engtype_3D"))
                .map(|v| v.1)
                .sum();
            gpu.counters_3d_percent = Some(load);
        }
    }
}

// ---- D3DKMT --------------------------------------------------------------------------------

/// `D3DKMT_OPENADAPTERFROMLUID`.
#[repr(C)]
struct OpenFromLuid {
    low: u32,
    high: i32,
    adapter: u32,
}

/// `D3DKMT_QUERYADAPTERINFO`.
#[repr(C)]
struct QueryInfo {
    adapter: u32,
    kind: i32,
    data: *mut c_void,
    size: u32,
}

/// `D3DKMT_ADAPTER_PERFDATA` (the kernel's layouts here: every field, read or not).
#[allow(dead_code)]
#[repr(C)]
#[derive(Default)]
struct AdapterPerf {
    physical: u32,
    memory_frequency: u64,
    max_memory_frequency: u64,
    max_memory_frequency_oc: u64,
    memory_bandwidth: u64,
    pcie_bandwidth: u64,
    fan_rpm: u32,
    power: u32,
    temperature: u32,
    power_state_override: u8,
}

/// `D3DKMT_NODE_PERFDATA`.
#[allow(dead_code)]
#[repr(C)]
#[derive(Default)]
struct NodePerf {
    node: u32,
    physical: u32,
    frequency: u64,
    max_frequency: u64,
    max_frequency_oc: u64,
    voltage: u32,
    voltage_max: u32,
    voltage_max_oc: u32,
    max_transition_latency: u64,
}

/// `D3DKMT_NODEMETADATA` (with `DXGK_NODEMETADATA` inside).
#[allow(dead_code)]
#[repr(C)]
struct NodeMeta {
    node_and_adapter: u32,
    engine_type: i32,
    name: [u16; 32],
    flags: u32,
    gpu_mmu: u8,
    io_mmu: u8,
}

/// `D3DKMT_ADAPTERADDRESS`.
#[allow(dead_code)]
#[repr(C)]
#[derive(Default)]
struct AdapterAddress {
    bus: u32,
    device: u32,
    function: u32,
}

/// `KMTQAITYPE_ADAPTERADDRESS`, `_NODEMETADATA`, `_NODEPERFDATA`, `_ADAPTERPERFDATA`;
/// `DXGK_ENGINE_TYPE_3D`.
const KMT_ADAPTER_ADDRESS: i32 = 6;
const KMT_NODE_METADATA: i32 = 25;
const KMT_NODE_PERF: i32 = 61;
const KMT_ADAPTER_PERF: i32 = 62;
const ENGINE_3D: i32 = 1;

#[link(name = "gdi32")]
unsafe extern "system" {
    fn D3DKMTOpenAdapterFromLuid(open: *mut OpenFromLuid) -> i32;
    fn D3DKMTQueryAdapterInfo(query: *mut QueryInfo) -> i32;
}

/// The kernel's adapter, for its performance data.
struct Kmt {
    adapter: u32,
    /// The 3D engine's node.
    node: u32,
}

impl Kmt {
    fn open(low: u32, high: i32) -> Option<Kmt> {
        let mut open = OpenFromLuid {
            low,
            high,
            adapter: 0,
        };
        // SAFETY: a plain open into a local.
        if unsafe { D3DKMTOpenAdapterFromLuid(&mut open) } != 0 {
            return None;
        }
        let mut k = Kmt {
            adapter: open.adapter,
            node: 0,
        };
        k.node = (0..64u32)
            .map_while(|node| {
                // SAFETY: zeroed plain data.
                let mut meta: NodeMeta = unsafe { std::mem::zeroed() };
                meta.node_and_adapter = node;
                k.query(KMT_NODE_METADATA, &mut meta)
                    .then_some((node, meta.engine_type))
            })
            .find(|&(_, kind)| kind == ENGINE_3D)
            .map_or(0, |(node, _)| node);
        Some(k)
    }

    /// Asks the adapter for `kind` into `data`; whether it answered.
    fn query<T>(&self, kind: i32, data: &mut T) -> bool {
        let mut q = QueryInfo {
            adapter: self.adapter,
            kind,
            data: std::ptr::from_mut(data).cast(),
            size: size_of::<T>() as u32,
        };
        // SAFETY: our adapter and a structure of the kind's size.
        unsafe { D3DKMTQueryAdapterInfo(&mut q) == 0 }
    }

    /// The adapter's PCI bus.
    fn bus(&self) -> Option<u32> {
        let mut a = AdapterAddress::default();
        self.query(KMT_ADAPTER_ADDRESS, &mut a).then_some(a.bus)
    }

    fn sample(&self, gpu: &mut Gpu) {
        let mut a = AdapterPerf::default();
        if self.query(KMT_ADAPTER_PERF, &mut a) {
            gpu.kmt_memory_mhz = (a.memory_frequency > 0).then(|| a.memory_frequency as f64 / 1e6);
            gpu.kmt_temperature_c = (a.temperature > 0).then(|| f64::from(a.temperature) / 10.0);
            gpu.kmt_power_percent = (a.power > 0).then(|| f64::from(a.power) / 10.0);
        }
        let mut n = NodePerf {
            node: self.node,
            ..Default::default()
        };
        if self.query(KMT_NODE_PERF, &mut n) {
            gpu.kmt_core_mhz = (n.frequency > 0).then(|| n.frequency as f64 / 1e6);
        }
    }
}

// ---- The processor's name, the memory ------------------------------------------------------

fn cpu_name() -> Option<String> {
    use windows_sys::Win32::System::Registry::{HKEY_LOCAL_MACHINE, RRF_RT_REG_SZ, RegGetValueW};
    let mut buffer = [0u16; 256];
    let mut bytes = (buffer.len() * 2) as u32;
    // SAFETY: a plain read of a string value into a local buffer of `bytes`.
    let read = unsafe {
        RegGetValueW(
            HKEY_LOCAL_MACHINE,
            wide(r"HARDWARE\DESCRIPTION\System\CentralProcessor\0").as_ptr(),
            wide("ProcessorNameString").as_ptr(),
            RRF_RT_REG_SZ,
            std::ptr::null_mut(),
            buffer.as_mut_ptr().cast(),
            &mut bytes,
        )
    };
    if read != 0 {
        return None;
    }
    let end = buffer.iter().position(|&c| c == 0).unwrap_or(buffer.len());
    let name = String::from_utf16_lossy(&buffer[..end]);
    let name = name.split_whitespace().collect::<Vec<_>>().join(" ");
    (!name.is_empty()).then_some(name)
}

fn ram() -> Ram {
    use windows_sys::Win32::System::ProcessStatus::{
        K32GetProcessMemoryInfo, PROCESS_MEMORY_COUNTERS,
    };
    use windows_sys::Win32::System::SystemInformation::{GlobalMemoryStatusEx, MEMORYSTATUSEX};
    use windows_sys::Win32::System::Threading::GetCurrentProcess;
    let mut m = MEMORYSTATUSEX {
        dwLength: size_of::<MEMORYSTATUSEX>() as u32,
        ..Default::default()
    };
    let mut c = PROCESS_MEMORY_COUNTERS {
        cb: size_of::<PROCESS_MEMORY_COUNTERS>() as u32,
        ..Default::default()
    };
    // SAFETY: sized structures to fill; our own process.
    unsafe {
        GlobalMemoryStatusEx(&mut m);
        K32GetProcessMemoryInfo(GetCurrentProcess(), &mut c, c.cb);
    }
    Ram {
        used: m.ullTotalPhys.saturating_sub(m.ullAvailPhys),
        total: m.ullTotalPhys,
        game_working_set: c.WorkingSetSize as u64,
        game_commit: c.PagefileUsage as u64,
    }
}

/// A memory module from SMBIOS: bytes, its kind's code, its rated and its configured speed (MT/s,
/// 0 where not given).
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub(crate) struct Module {
    pub(crate) bytes: u64,
    pub(crate) kind: u8,
    pub(crate) rated: u32,
    pub(crate) configured: u32,
}

/// The firmware's SMBIOS table's memory devices (type 17) with a module in them.
fn smbios_memory() -> Vec<Module> {
    use windows_sys::Win32::System::SystemInformation::{GetSystemFirmwareTable, RSMB};
    // SAFETY: the size query, then a buffer of that size.
    let size = unsafe { GetSystemFirmwareTable(RSMB, 0, std::ptr::null_mut(), 0) };
    if size == 0 {
        return Vec::new();
    }
    let mut buffer = vec![0u8; size as usize];
    // SAFETY: as above.
    let got = unsafe { GetSystemFirmwareTable(RSMB, 0, buffer.as_mut_ptr(), size) };
    if got == 0 || got > size {
        return Vec::new();
    }
    memory_devices(&buffer[..got as usize])
}

/// The memory devices of a `RawSMBIOSData` block (an 8-byte head, then the table).
pub(crate) fn memory_devices(raw: &[u8]) -> Vec<Module> {
    if raw.len() < 8 {
        return Vec::new();
    }
    let length = u32::from_le_bytes([raw[4], raw[5], raw[6], raw[7]]) as usize;
    let table = &raw[8..(8 + length).min(raw.len())];
    let u16_at = |s: &[u8], at: usize| s.get(at..at + 2).map(|b| u16::from_le_bytes([b[0], b[1]]));
    let u32_at = |s: &[u8], at: usize| {
        s.get(at..at + 4)
            .map(|b| u32::from_le_bytes([b[0], b[1], b[2], b[3]]))
    };
    let mut modules = Vec::new();
    let mut i = 0;
    while i + 4 <= table.len() {
        let (kind, len) = (table[i], usize::from(table[i + 1]));
        if len < 4 || kind == 127 || i + len > table.len() {
            break;
        }
        let s = &table[i..i + len];
        if kind == 17 {
            let size = u16_at(s, 0x0C).unwrap_or(0);
            let bytes = match size {
                0 | 0xFFFF => 0,
                0x7FFF => u64::from(u32_at(s, 0x1C).unwrap_or(0) & 0x7FFF_FFFF) << 20,
                v if v & 0x8000 != 0 => u64::from(v & 0x7FFF) << 10,
                v => u64::from(v) << 20,
            };
            let speed = |at: usize, extended: usize| match u16_at(s, at) {
                Some(0xFFFF) => u32_at(s, extended).unwrap_or(0),
                Some(v) => u32::from(v),
                None => 0,
            };
            if bytes > 0 {
                modules.push(Module {
                    bytes,
                    kind: s.get(0x12).copied().unwrap_or(0),
                    rated: speed(0x15, 0x54),
                    configured: speed(0x20, 0x58),
                });
            }
        }
        // The strings after the formatted part end with two zeros.
        let mut j = i + len;
        while j + 1 < table.len() && !(table[j] == 0 && table[j + 1] == 0) {
            j += 1;
        }
        i = j + 2;
    }
    modules
}

/// A memory kind's name by its SMBIOS code.
fn kind_name(kind: u8) -> Option<&'static str> {
    Some(match kind {
        0x12 => "DDR",
        0x13 => "DDR2",
        0x18 => "DDR3",
        0x1A => "DDR4",
        0x1B => "LPDDR",
        0x1C => "LPDDR2",
        0x1D => "LPDDR3",
        0x1E => "LPDDR4",
        0x22 => "DDR5",
        0x23 => "LPDDR5",
        _ => return None,
    })
}

/// The modules' sum, their kind at the speed they run at ("DDR4-3200"), and the modules
/// ("2 x 16 GB, rated 3200 MT/s").
pub(crate) fn describe_memory(modules: &[Module]) -> (u64, Option<String>, String) {
    let installed = modules.iter().map(|m| m.bytes).sum();
    let first = modules[0];
    let running = modules
        .iter()
        .map(|m| {
            if m.configured > 0 {
                m.configured
            } else {
                m.rated
            }
        })
        .min()
        .unwrap_or(0);
    let kind = kind_name(first.kind).map(|k| {
        if running > 0 {
            format!("{k}-{running}")
        } else {
            k.to_owned()
        }
    });
    let same = modules.iter().all(|m| m.bytes == first.bytes);
    let gb = |b: u64| b as f64 / f64::from(1u32 << 30);
    let mut list = if same {
        format!("{} x {:.0} GB", modules.len(), gb(first.bytes))
    } else {
        modules
            .iter()
            .map(|m| format!("{:.0} GB", gb(m.bytes)))
            .collect::<Vec<_>>()
            .join(" + ")
    };
    let rated = modules.iter().map(|m| m.rated).max().unwrap_or(0);
    if rated > 0 {
        list.push_str(&format!(", rated {rated} MT/s"));
    }
    (installed, kind, list)
}

#[cfg(test)]
mod tests {
    use super::*;

    /// A type 17 structure of SMBIOS 3.3's length with its strings.
    fn device(size: u16, kind: u8, rated: u16, configured: u16) -> Vec<u8> {
        let mut s = vec![0u8; 0x5C];
        s[0] = 17;
        s[1] = 0x5C;
        s[0x0C..0x0E].copy_from_slice(&size.to_le_bytes());
        s[0x12] = kind;
        s[0x15..0x17].copy_from_slice(&rated.to_le_bytes());
        s[0x20..0x22].copy_from_slice(&configured.to_le_bytes());
        s.extend_from_slice(b"DIMM_A1\0BANK 0\0\0");
        s
    }

    fn raw(structures: &[Vec<u8>]) -> Vec<u8> {
        let mut table: Vec<u8> = structures.concat();
        // The end-of-table structure.
        table.extend_from_slice(&[127, 4, 0, 0, 0, 0]);
        let mut raw = vec![0, 3, 3, 0];
        raw.extend_from_slice(&(table.len() as u32).to_le_bytes());
        raw.extend(table);
        raw
    }

    #[test]
    fn smbios_memory_devices_give_size_kind_and_speed() {
        // A BIOS structure (type 0, no strings) first, two 16 GB DDR4 modules rated 3200 running
        // 3200, and an empty slot.
        let bios = {
            let mut b = vec![0u8; 0x18];
            b[1] = 0x18;
            b.extend_from_slice(&[0, 0]);
            b
        };
        let t = raw(&[
            bios,
            device(16384, 0x1A, 3200, 3200),
            device(0, 0x02, 0, 0),
            device(16384, 0x1A, 3200, 3200),
        ]);
        let modules = memory_devices(&t);
        assert_eq!(modules.len(), 2);
        assert_eq!(
            modules[0],
            Module {
                bytes: 16 << 30,
                kind: 0x1A,
                rated: 3200,
                configured: 3200
            }
        );
        let (installed, kind, list) = describe_memory(&modules);
        assert_eq!(installed, 32 << 30);
        assert_eq!(kind.as_deref(), Some("DDR4-3200"));
        assert_eq!(list, "2 x 16 GB, rated 3200 MT/s");
    }

    #[test]
    fn smbios_sizes_in_kilobytes_and_extended() {
        let mut big = device(0x7FFF, 0x22, 0xFFFF, 4800);
        big[0x1C..0x20].copy_from_slice(&(65536u32).to_le_bytes());
        big[0x54..0x58].copy_from_slice(&(6000u32).to_le_bytes());
        let small = device(0x8000 | 512, 0x22, 4800, 0);
        let modules = memory_devices(&raw(&[big, small]));
        assert_eq!(
            modules[0],
            Module {
                bytes: 64 << 30,
                kind: 0x22,
                rated: 6000,
                configured: 4800
            }
        );
        assert_eq!(modules[1].bytes, 512 << 10);
        // Mixed sizes are listed one by one; the kind runs at the slowest module's speed.
        let (_, kind, list) = describe_memory(&modules);
        assert_eq!(kind.as_deref(), Some("DDR5-4800"));
        assert!(list.starts_with("64 GB + 0 GB"), "{list}");
    }

    #[test]
    fn a_short_or_empty_table_gives_nothing() {
        assert!(memory_devices(&[]).is_empty());
        assert!(memory_devices(&raw(&[])).is_empty());
    }

    /// What a sample costs per source on this PC, on the first DXGI adapter (run by hand:
    /// `cargo test -p larp-gpu --lib sampler_costs -- --ignored --nocapture`).
    /// What collecting each counter costs on this PC (by hand, as [`sampler_costs`]).
    #[test]
    #[ignore]
    fn counter_costs() {
        for path in [
            r"\Processor Information(*)\% Processor Time",
            r"\Processor Information(*)\% Processor Utility",
            r"\Processor Information(*)\% Processor Performance",
            r"\Processor Information(*)\Processor Frequency",
            r"\Energy Meter(*)\Power",
            r"\GPU Adapter Memory(*)\Dedicated Usage",
            r"\GPU Engine(*)\Utilization Percentage",
        ] {
            let mut query: PDH_HQUERY = std::ptr::null_mut();
            let mut counter: PDH_HCOUNTER = std::ptr::null_mut();
            // SAFETY: a query and counter of our own, collected and read.
            unsafe {
                PdhOpenQueryW(std::ptr::null(), 0, &mut query);
                PdhAddEnglishCounterW(query, wide(path).as_ptr(), 0, &mut counter);
                PdhCollectQueryData(query);
            }
            std::thread::sleep(std::time::Duration::from_millis(100));
            let t = std::time::Instant::now();
            let mut n = 0;
            for _ in 0..10 {
                // SAFETY: as above.
                unsafe { PdhCollectQueryData(query) };
                n = Pdh::values(Some(counter)).len();
                std::thread::sleep(std::time::Duration::from_millis(50));
            }
            let ms = (t.elapsed().as_secs_f64() * 1e3 - 500.0) / 10.0;
            println!("{path}: {ms:.2} ms a collect and read ({n} instances)");
        }
    }

    #[test]
    fn the_kernel_structures_have_the_kernels_layout() {
        assert_eq!(size_of::<AdapterPerf>(), 64);
        assert_eq!(size_of::<NodePerf>(), 56);
        assert_eq!(size_of::<NodeMeta>(), 80);
        assert_eq!(size_of::<NvmlPci>(), 68);
        assert_eq!(std::mem::offset_of!(QueryInfo, data), 8);
    }
}
