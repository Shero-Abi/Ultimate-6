//! F1 cycles through compact, expanded and hidden. Both visible views use one
//! recorder and an off-thread painter, so expanding preserves the current minute.
use std::sync::atomic::{AtomicU32, Ordering};
use std::sync::Mutex;

static SWITCH: Mutex<()> = Mutex::new(());

/// The panel's size: off, small or medium.
#[derive(Clone, Copy, PartialEq, Eq, Debug)]
pub enum Size {
    Off = 0,
    Small = 1,
    Medium = 2,
}

impl Size {
    pub fn of(n: u32) -> Size {
        match n % 3 {
            1 => Size::Small,
            2 => Size::Medium,
            _ => Size::Off,
        }
    }
}

/// Presses of F1 so far (the size is this modulo 3, [`Size::of`]), with the environment's start
/// size; [`UNREAD`] until the environment was read.
static TOGGLES: AtomicU32 = AtomicU32::new(UNREAD);
const UNREAD: u32 = u32::MAX;

/// [`TOGGLES`], read from the environment the first time.
fn toggles() -> u32 {
    let t = TOGGLES.load(Ordering::Acquire);
    if t != UNREAD {
        return t;
    }
    let start = match std::env::var("LARP_U6_OVERLAY").unwrap_or_default().trim().to_ascii_lowercase().as_str() {
        "0" | "off" => Size::Off,
        "" | "1" | "on" | "true" | "mini" | "small" => Size::Small,
        _ => Size::Medium,
    };
    let _ = TOGGLES.compare_exchange(UNREAD, start as u32, Ordering::AcqRel, Ordering::Acquire);
    TOGGLES.load(Ordering::Acquire)
}

/// The panel's size now.
pub fn size() -> Size {
    Size::of(toggles())
}

/// The panel's key: F1 (virtual key 0x70).
pub const KEY: u8 = 0x70;

/// Whether F1 is held, as last seen.
static HELD: std::sync::atomic::AtomicBool = std::sync::atomic::AtomicBool::new(false);

/// The shared performance-key poll passes F1 edges here, including while loading.
pub fn key(held: bool) {
    if HELD.swap(held, Ordering::AcqRel) != held && held {
        toggle();
    }
}

/// The next size: small, medium, off, and small again.
pub fn toggle() {
    toggles();
    let _guard = SWITCH.lock().unwrap_or_else(|e| e.into_inner());
    let now = Size::of(TOGGLES.fetch_add(1, Ordering::AcqRel).wrapping_add(1));
    super::coast_panel::sized(now);
}

/// Shows the U6 panel at `size` from now on (from the settings menu or tests).
pub fn set_size(size: Size) {
    let _guard = SWITCH.lock().unwrap_or_else(|e| e.into_inner());
    let t = toggles();
    let ahead = (size as u32 + 3 - t % 3) % 3;
    if ahead == 0 {
        return;
    }
    TOGGLES.store(t + ahead, Ordering::Release);
    super::coast_panel::sized(size);
}

pub(super) fn generation() -> (u32, &'static str, bool, bool) {
    super::perf::generation()
}

/// One entry per second, independent of how fast the overlay repaints.
/// The last time is the CPU's wait for the card, not a GPU timestamp.
static METERS: [AtomicU32; 4] = [const { AtomicU32::new(u32::MAX) }; 4];

pub(crate) fn second(busy: Option<f64>, copied: f64, submit: f64, wait: f64) {
    for (meter, v) in METERS.iter().zip([busy.unwrap_or(f64::NAN), copied, submit, wait]) {
        meter.store((v as f32).to_bits(), Ordering::Relaxed);
    }
}

pub(super) fn meters() -> [f32; 4] {
    METERS.each_ref().map(|m| f32::from_bits(m.load(Ordering::Relaxed)))
}

pub(crate) fn frame() {
    if super::perf::bench() || super::ingame::bench() { return; }
    let t = toggles();
    if Size::of(t) != Size::Off {
        super::coast_panel::frame(super::perf::presents());
    }
}

pub(super) fn revision() -> u32 {
    toggles()
}

#[test]
fn expand_then_hide() {
    assert_eq!([0, 1, 2, 3, 4].map(Size::of), [Size::Off, Size::Small, Size::Medium, Size::Off, Size::Small]);
}

