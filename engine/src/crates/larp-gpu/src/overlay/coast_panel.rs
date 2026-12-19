//! Both F1 layouts share a history. Only the background thread queries
//! memory, aggregates percentiles and rasterizes text and graphs.
mod canvas;
mod logo;
mod paint;
mod small;

/// The ULTIMATE 6 wordmark as the U6 panel draws it (`small::wordmark_picture`).
pub(super) fn wordmark_picture(height: f32) -> (u32, u32, Vec<u8>) {
    small::wordmark_picture(height)
}

use std::collections::VecDeque;
use std::sync::atomic::{AtomicU64, Ordering};
use std::sync::mpsc::{Receiver, SyncSender};
use std::sync::{Arc, Mutex};
use std::time::{Duration, Instant};

use super::coast::{self as perf, Size};
use paint::Snapshot;

/// How often the panel is painted anew.
const EVERY: Duration = Duration::from_millis(333);
/// What the 1 % low is of.
const MINUTE_MS: f64 = 60_000.0;
/// After the panel opens, frames are not counted for this long (the first frames after a load or
/// a switch are not the game's usual ones).
const WARM_MS: f64 = 2000.0;
/// The shortest while a rate is figured over.
const MIN_RATE_MS: f64 = 100.0;

/// The output's size the panel was last asked for, as `width << 32 | height` (0: not yet).
static OUTPUT: AtomicU64 = AtomicU64::new(0);

/// The frames recorded while the panel shows.
struct Recorder {
    start: Instant,
    /// The last minute's counted frames: when each ended (ms since `start`) and its time.
    minute: VecDeque<(f64, f32)>,
    /// The presents' count and the time at the last paint, and the title's frames since.
    counts: (u64, f64, u32),
    last_paint: f64,
    /// When the last frame was noted.
    last_frame: Option<Instant>,
    to_paint: SyncSender<Snapshot>,
}

static RECORDER: Mutex<Option<Recorder>> = Mutex::new(None);

/// The pipeline cache's progress while the title stands at its menu or loading screen
/// (`pipeline::make`): made, of, and whether they come from the cache (else they are built).
/// Rendered in its own dedicated bottom-left Ultimate 6 card (`Place::Loading`) so the top-left
/// F1 performance strip stays uncluttered and the legacy blue top bar never returns.
pub(super) fn loading(progress: Option<(u64, u64, bool)>) {
    match progress {
        Some(p) => {
            let initial_output = output();
            let initial = {
                let canvas = small::paint_loading_card(initial_output, p);
                Arc::new((canvas.w, canvas.h, straight(&canvas.px)))
            };
            let painter: super::Painter = Arc::new(move |w, h| {
                OUTPUT.store((u64::from(w) << 32) | u64::from(h), Ordering::Relaxed);
                if (w, h) == initial_output && initial.1 > 0 {
                    Some((initial.0, initial.1, initial.2.clone()))
                } else {
                    let canvas = small::paint_loading_card((w, h), p);
                    (canvas.h > 0).then(|| (canvas.w, canvas.h, straight(&canvas.px)))
                }
            });
            super::put_content(super::Place::Loading, super::Content::Painted(painter));
        }
        None => {
            super::take_away(super::Place::Loading);
        }
    }
}

/// One of the title's frames reached the host's present, while either view shows.
pub(super) fn frame(presents: u64) {
    let mut held = RECORDER.lock().unwrap_or_else(|e| e.into_inner());
    // The size is read again under the lock that hiding the panel takes: a present that read it
    // before F1 turned the panel off must not make a record (and a thread) anew.
    if perf::size() == Size::Off {
        return;
    }
    let r = held.get_or_insert_with(|| Recorder {
        start: Instant::now(),
        minute: VecDeque::new(),
        counts: (presents, 0.0, 0),
        last_paint: -1e9,
        last_frame: None,
        to_paint: painter(),
    });
    let at = Instant::now();
    let now = at.duration_since(r.start).as_secs_f64() * 1000.0;
    // (The time since the last frame: none at the first.)
    let ms = r
        .last_frame
        .replace(at)
        .map_or(0.0, |last| at.duration_since(last).as_secs_f32() * 1000.0);
    r.counts.2 += 1;
    if ms > 0.0 && now >= WARM_MS {
        r.minute.push_back((now, ms));
        while r.minute.front().is_some_and(|f| now - f.0 > MINUTE_MS) {
            r.minute.pop_front();
        }
    }
    // (Not at the first frames: a rate over a few milliseconds is not one.)
    if now - r.last_paint < EVERY.as_secs_f64() * 1000.0 || now - r.counts.1 < MIN_RATE_MS {
        return;
    }
    r.last_paint = now;
    let snapshot = r.snapshot(now, presents);
    let _ = r.to_paint.try_send(snapshot);
}

/// F1 or the menu changed the panel's size to `size`: the record goes with the panel.
pub(super) fn sized(size: perf::Size) {
    // Under the record's lock, with the painting thread's showing the picture: what it paints for
    // the size left is not shown after this.
    let mut held = RECORDER.lock().unwrap_or_else(|e| e.into_inner());
    if size == Size::Off {
        *held = None;
        super::take_away(super::Place::Coast);
    } else if let Some(r) = held.as_mut() {
        r.last_paint = -1e9;
    }
}

impl Recorder {
    fn snapshot(&mut self, now: f64, presents: u64) -> Snapshot {
        // Rates over the last paint's while.
        let (presents0, at0, frames) = self.counts;
        let secs = ((now - at0) / 1000.0).max(0.001);
        let title = f64::from(frames) / secs;
        let screen = (presents.saturating_sub(presents0)) as f64 / secs;
        self.counts = (presents, now, 0);
        let (times, name, _, streamline) = perf::generation();
        Snapshot {
            revision: perf::revision(),
            fps: title,
            frame_ms: secs * 1000.0 / f64::from(frames.max(1)),
            generation: name,
            screen_fps: if times > 1 {
                Some(if streamline {
                    title * f64::from(times)
                } else {
                    screen
                })
            } else {
                None
            },
            times: self.minute.iter().map(|f| f.1).collect(),
            output: output(),
            loading: None,
        }
    }
}

fn output() -> (u32, u32) {
    match OUTPUT.load(Ordering::Relaxed) {
        0 => (1920, 1080),
        v => ((v >> 32) as u32, v as u32),
    }
}

/// A painted picture: its size and straight-alpha pixels.
type Strip = Arc<(u32, u32, Vec<[u8; 4]>)>;

/// Starts the painting thread; it ends when the recorder (the sender) goes.
fn painter() -> SyncSender<Snapshot> {
    let (to, from) = std::sync::mpsc::sync_channel::<Snapshot>(1);
    let _ = std::thread::Builder::new()
        .name("larp-perf-panel".into())
        .spawn(move || paint_loop(from));
    to
}

/// The game's processor time so far (100 ns units).
fn process_time() -> u64 {
    use windows_sys::Win32::Foundation::FILETIME;
    use windows_sys::Win32::System::Threading::{GetCurrentProcess, GetProcessTimes};
    let (mut a, mut b, mut kernel, mut user) = (FILETIME::default(), FILETIME::default(), FILETIME::default(), FILETIME::default());
    // SAFETY: the current process's times into locals.
    unsafe { GetProcessTimes(GetCurrentProcess(), &mut a, &mut b, &mut kernel, &mut user) };
    let t = |f: FILETIME| (u64::from(f.dwHighDateTime) << 32) | u64::from(f.dwLowDateTime);
    t(kernel) + t(user)
}

/// The hardware sources, opened on the painting thread when the detailed view first shows.
struct Hardware {
    sampler: super::hw::Sampler,
    /// The process's time and when it was read, for the game's share.
    last: (u64, Instant),
}

impl Hardware {
    fn read(&mut self) -> paint::Hardware {
        let sample = self.sampler.sample();
        let (time, at) = (process_time(), Instant::now());
        let secs = at.duration_since(self.last.1).as_secs_f64();
        let cores = self.sampler.statics().logical_cores.max(1) as f64;
        let game_cpu = (secs > 0.05)
            .then(|| (time.saturating_sub(self.last.0) as f64 / 1e7 / secs / cores * 100.0).min(100.0));
        self.last = (time, at);
        let st = self.sampler.statics();
        paint::Hardware {
            gpu_name: st.gpu_name.clone(),
            cpu_name: st.cpu_name.clone(),
            ram_kind: st.ram_kind.clone(),
            gpu: sample.gpu,
            cpu: sample.cpu,
            ram: sample.ram,
            game_cpu,
        }
    }
}

fn paint_loop(from: Receiver<Snapshot>) {
    let mut hardware: Option<Hardware> = None;
    while let Ok(mut s) = from.recv() {
        // Only the newest.
        while let Ok(newer) = from.try_recv() {
            s = newer;
        }
        if s.revision != perf::revision() || Size::of(s.revision) == Size::Off {
            continue;
        }
        let size = Size::of(s.revision);
        // The hardware only for the detailed view: the compact strip costs nothing more.
        let figures = (size == Size::Medium).then(|| {
            hardware
                .get_or_insert_with(|| Hardware { sampler: super::hw::Sampler::new(), last: (process_time(), Instant::now()) })
                .read()
        });
        let canvas = small::paint(&s, &paint::System::read(size, figures));
        let strip = Arc::new((canvas.w, canvas.h, straight(&canvas.px)));
        // Under the record's lock, which a change of size takes: a picture made as the panel is
        // hidden is not shown after.
        let held = RECORDER.lock().unwrap_or_else(|e| e.into_inner());
        if held.is_some() && perf::revision() == s.revision {
            super::put_content(super::Place::Coast, super::Content::Painted(shows(strip, s.output)));
        }
    }
}

/// The background's colour gradient under a premultiplied picture `w` wide, `strength(row)` (0 to
/// 1) at each row.
fn shade(px: &mut [u8], w: u32, strength: impl Fn(usize) -> f32) {
    // The colour chosen in the menu, at the picture's corners (top left, top right, bottom left,
    // bottom right).
    let colour = super::panels::background();
    let rows = px.len() / (w as usize * 4).max(1);
    for (y, row) in px.chunks_exact_mut((w * 4) as usize).enumerate() {
        let s = strength(y).clamp(0.0, 1.0);
        if s <= 0.0 {
            continue;
        }
        let fy = y as f32 / rows.max(2).saturating_sub(1) as f32;
        for (x, p) in row.chunks_exact_mut(4).enumerate() {
            let fx = x as f32 / w.max(2).saturating_sub(1) as f32;
            let a = f32::from(p[3]) / 255.0;
            let under = s * (1.0 - a);
            for i in 0..3 {
                let top = colour[0][i] + (colour[1][i] - colour[0][i]) * fx;
                let bottom = colour[2][i] + (colour[3][i] - colour[2][i]) * fx;
                let at = top + (bottom - top) * fy;
                p[i] = (f32::from(p[i]) + under * at).round().min(255.0) as u8;
            }
            p[3] = ((a + under) * 255.0).round() as u8;
        }
    }
}

/// Premultiplied RGBA bytes as straight-alpha pixels.
fn straight(px: &[u8]) -> Vec<[u8; 4]> {
    px.chunks_exact(4)
        .map(|p| {
            let a = p[3];
            if a == 0 {
                [0, 0, 0, 0]
            } else {
                let un =
                    |c: u8| ((u32::from(c) * 255 + u32::from(a) / 2) / u32::from(a)).min(255) as u8;
                [un(p[0]), un(p[1]), un(p[2]), a]
            }
        })
        .collect()
}

/// A painter for the overlay giving `strip`, if it was painted for that output.
fn shows(strip: Strip, painted_for: (u32, u32)) -> super::Painter {
    Arc::new(move |w, h| {
        OUTPUT.store((u64::from(w) << 32) | u64::from(h), Ordering::Relaxed);
        // (Whether it fits is the overlay's to say, once squeezed as the picture is.)
        ((w, h) == painted_for && strip.1 > 0).then(|| (strip.0, strip.1, strip.2.clone()))
    })
}

#[cfg(test)]
mod tests {
    use super::*;

    /// Example hardware figures, as an RTX 2080 Ti PC gives them.
    pub(super) fn sample_hardware() -> paint::Hardware {
        use super::super::hw::{Core, Cpu, Gpu, Ram};
        let gb = |g: f64| (g * (1u64 << 30) as f64) as u64;
        paint::Hardware {
            gpu_name: "NVIDIA GeForce RTX 2080 Ti".into(),
            cpu_name: "AMD Ryzen 7 5800X 8-Core Processor".into(),
            ram_kind: Some("DDR4-3600".into()),
            gpu: Gpu {
                core_mhz: Some(1950.0),
                memory_mhz: Some(7000.0),
                load_percent: Some(97.0),
                power_w: Some(248.0),
                temperature_c: Some(68.0),
                card_used: Some(gb(8.9)),
                card_total: Some(gb(11.0)),
                game_used: Some(gb(7.4)),
                game_budget: Some(gb(10.6)),
                ..Default::default()
            },
            cpu: Cpu {
                cores: (0..16)
                    .map(|i| Core {
                        name: format!("0,{i}"),
                        mhz: Some(4450.0),
                        load_percent: Some([92.0, 35.0, 61.0, 18.0, 74.0, 22.0, 48.0, 9.0][i % 8]),
                        utility_percent: None,
                    })
                    .collect(),
                load_percent: Some(41.0),
                mhz: Some(4450.0),
                package_w: Some(96.0),
                ..Default::default()
            },
            ram: Ram { used: gb(22.3), total: gb(31.9), game_working_set: gb(9.8), game_commit: gb(24.7) },
            game_cpu: Some(27.0),
        }
    }

    /// A recorder with `frames` counted frames in its last minute, as 10 ms ones.
    fn recorder_with(frames: usize) -> Recorder {
        let (to_paint, _) = std::sync::mpsc::sync_channel(1);
        Recorder {
            start: Instant::now(),
            minute: (0..frames).map(|i| (i as f64, 10.0)).collect(),
            counts: (0, 0.0, 0),
            last_paint: -1e9,
            last_frame: None,
            to_paint,
        }
    }

    /// The 1 % low is shown from 100 frames and includes the whole slow tail.
    #[test]
    fn low_needs_enough_frames() {
        assert!(recorder_with(0).snapshot(1000.0, 0).lows().is_none());
        assert!(recorder_with(1).snapshot(1000.0, 0).lows().is_none());
        assert!(recorder_with(99).snapshot(1000.0, 0).lows().is_none());
        assert!(recorder_with(100).snapshot(1000.0, 0).lows().is_some());
        let mut r = recorder_with(200);
        r.minute[0].1 = 90.0;
        assert_eq!(1000.0 / r.snapshot(2000.0, 0).lows().unwrap()[0], 20.0);
    }

    #[test]
    fn both_views_fit_and_have_transparent_corners() {
        for (w, h) in [
            (1280, 720),
            (1920, 1080),
            (2560, 1440),
            (3840, 2160),
            (2560, 1600),
        ] {
            for (revision, loading) in [(0, true), (1, false), (1, true), (2, false), (2, true)] {
                let s = Snapshot {
                    revision,
                    fps: 58.8,
                    frame_ms: 17.0,
                    generation: "DLSS",
                    screen_fps: Some(117.6),
                    times: (0..400)
                        .map(|i| {
                            if i % 53 == 0 {
                                44.0
                            } else {
                                16.0 + ((i * 17) % 11) as f32 * 0.6
                            }
                        })
                        .collect(),
                    output: (w, h),
                    loading: loading.then_some((1840, 7981, true)),
                };
                let sys = paint::System {
                    hardware: Some(sample_hardware()),
                    meters: [92.0, 15.0, 6.7, 2.8],
                    video: Some((7.4, 10.6, 0.3)),
                    ram: Some((22.3, 31.9)),
                    commit: 24.7,
                    pipelines: [7981, 0, 1, 20],
                    pools: vec![
                        ("Textures", 3.7),
                        ("Geometry", 1.3),
                        ("Buffer copies", 0.9),
                        ("Other pools + free", 0.5),
                    ],
                };
                let c = small::paint(&s, &sys);
                assert!(c.w + w / 20 < w && c.h + h / 20 < h);
                assert_eq!(c.px[3], 0);
                assert!(c.px.chunks_exact(4).any(|p| p[0] > 220 && p[3] > 220));
                if let Some(dir) = std::env::var_os("LARP_PANEL_PICTURES") {
                    let path = std::path::Path::new(&dir)
                        .join(format!("panel-{revision}{}-{w}x{h}-{}-{}.rgba", if loading { "l" } else { "" }, c.w, c.h));
                    std::fs::write(path, c.px).unwrap();
                    if (w, h) == (1920, 1080) && !loading {
                        let mut native = s;
                        native.screen_fps = None;
                        native.generation = "";
                        small::preview_body(&native, &sys, std::path::Path::new(&dir));
                        let c = small::paint(&native, &sys);
                        let path = std::path::Path::new(&dir)
                            .join(format!("native-{revision}-{}-{}.rgba", c.w, c.h));
                        std::fs::write(path, c.px).unwrap();
                    }
                }
            }
        }
    }

    #[test]
    fn loading_card_renders_bottom_left_without_legacy_blue() {
        for (w, h) in [(1280, 720), (1920, 1080), (2560, 1440), (3840, 2160)] {
            for from_cache in [true, false] {
                let c = small::paint_loading_card((w, h), (1840, 7981, from_cache));
                assert!(c.w < w / 2 && c.h < h / 4, "loading card too large for {w}x{h}: {}x{}", c.w, c.h);
                assert_eq!(c.px[3], 0, "45-degree top-left corner must stay transparent");
                assert!(c.px.chunks_exact(4).any(|p| p[0] > 200 && p[3] > 220), "missing U6 pink/white content");
                // Legacy blue bar was [120, 170, 255]; guarantee no legacy blue pixels ever return.
                assert!(
                    !c.px.chunks_exact(4).any(|p| p[3] > 200 && p[2] > 200 && p[2] > p[0].saturating_add(50) && p[0] < 140),
                    "unexpected legacy blue pixels in U6 bottom-left loading card"
                );
            }
        }
        loading(Some((100, 1000, true)));
        assert!(super::super::SLOTS[super::super::Place::Loading as usize].shown.load(std::sync::atomic::Ordering::Acquire));
        loading(None);
        assert!(!super::super::SLOTS[super::super::Place::Loading as usize].shown.load(std::sync::atomic::Ordering::Acquire));
    }
}
