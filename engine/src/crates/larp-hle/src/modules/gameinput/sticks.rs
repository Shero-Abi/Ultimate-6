//! Radial response for each physical stick during gameplay (#2812). Scaling
//! the magnitude preserves direction, including diagonals beyond the unit
//! circle. Menus/overlays and scripted input keep full unmodified travel.
//!
//! Optional environment overrides (loaded once on first poll; unset leaves both
//! sticks at 100% linear identity with zero overhead):
//! - `LARP_LEFT_STICK_SENS` / `LARP_RIGHT_STICK_SENS`: factor (e.g. `1.25`) or
//!   percentage (e.g. `125%`), clamped to `0.10..=4.00`.
//! - `LARP_LEFT_STICK_CURVE` / `LARP_RIGHT_STICK_CURVE`: `quadratic` / `1` /
//!   `on` / `true` (default: `linear`).

use std::sync::OnceLock;
use std::sync::atomic::{AtomicBool, AtomicU32, Ordering::Relaxed};

use super::PadState;

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum Stick {
    Left,
    Right,
}

#[derive(Clone, Copy, Debug, PartialEq)]
struct Response {
    sensitivity: f32,
    quadratic: bool,
}

impl Response {
    /// The stick as it comes.
    const PLAIN: Self = Self { sensitivity: 1.0, quadratic: false };

    /// A stick at (`x`, `y`) through this response. Most pads reach past a
    /// distance of 1 on the diagonals: that distance is then the full push, so
    /// the plain curve and the quadratic one agree there too.
    fn shape(self, x: f32, y: f32) -> (f32, f32) {
        if self == Self::PLAIN {
            return (x, y);
        }
        let reach = x.hypot(y);
        if reach == 0.0 || !reach.is_finite() {
            return (x, y);
        }
        let pushed = reach.min(1.0);
        let eased = if self.quadratic { pushed * pushed } else { pushed };
        let scale = (eased * self.sensitivity).min(1.0) / pushed;
        (x * scale, y * scale)
    }
}

/// One stick's settings as runtime setters or environment variables leave them.
struct Setting {
    percent: AtomicU32,
    quadratic: AtomicBool,
}

impl Setting {
    const fn new() -> Self {
        Self { percent: AtomicU32::new(100), quadratic: AtomicBool::new(false) }
    }

    fn set_sensitivity(&self, factor: f64) {
        if !factor.is_finite() {
            return;
        }
        let clamped = factor.clamp(0.10, 4.00);
        self.percent.store((clamped * 100.0).round() as u32, Relaxed);
    }

    fn response(&self) -> Response {
        Response { sensitivity: self.percent.load(Relaxed) as f32 / 100.0, quadratic: self.quadratic.load(Relaxed) }
    }
}

static LEFT: Setting = Setting::new();
static RIGHT: Setting = Setting::new();
static ENV_INIT: OnceLock<()> = OnceLock::new();

fn setting(stick: Stick) -> &'static Setting {
    match stick {
        Stick::Left => &LEFT,
        Stick::Right => &RIGHT,
    }
}

fn parse_sensitivity(raw: &str) -> Option<f64> {
    let s = raw.trim();
    if let Some(pct) = s.strip_suffix('%') {
        let v: f64 = pct.trim().parse().ok()?;
        return (v.is_finite() && v > 0.0).then_some((v / 100.0).clamp(0.10, 4.00));
    }
    let v: f64 = s.parse().ok()?;
    (v.is_finite() && v > 0.0).then_some(v.clamp(0.10, 4.00))
}

fn parse_quadratic(raw: &str) -> Option<bool> {
    match raw.trim().to_ascii_lowercase().as_str() {
        "quadratic" | "quad" | "1" | "on" | "true" | "yes" => Some(true),
        "linear" | "plain" | "0" | "off" | "false" | "no" => Some(false),
        _ => None,
    }
}

fn ensure_env_loaded() {
    ENV_INIT.get_or_init(|| {
        if let Ok(raw) = std::env::var("LARP_LEFT_STICK_SENS")
            && let Some(factor) = parse_sensitivity(&raw)
        {
            LEFT.set_sensitivity(factor);
        }
        if let Ok(raw) = std::env::var("LARP_RIGHT_STICK_SENS")
            && let Some(factor) = parse_sensitivity(&raw)
        {
            RIGHT.set_sensitivity(factor);
        }
        if let Ok(raw) = std::env::var("LARP_LEFT_STICK_CURVE")
            && let Some(quad) = parse_quadratic(&raw)
        {
            LEFT.quadratic.store(quad, Relaxed);
        }
        if let Ok(raw) = std::env::var("LARP_RIGHT_STICK_CURVE")
            && let Some(quad) = parse_quadratic(&raw)
        {
            RIGHT.quadratic.store(quad, Relaxed);
        }
    });
}

/// How strong `stick` is; `1.0` leaves it as it comes.
#[allow(dead_code)]
pub(crate) fn set_sensitivity(stick: Stick, factor: f64) {
    ensure_env_loaded();
    setting(stick).set_sensitivity(factor);
}

/// Whether `stick` eases small deflections near center (quadratic response).
#[allow(dead_code)]
pub(crate) fn set_quadratic(stick: Stick, on: bool) {
    ensure_env_loaded();
    setting(stick).quadratic.store(on, Relaxed);
}

/// Shape all connected physical pads during active gameplay (`gameplay` true).
pub(super) fn shape_pads(pads: &mut [Option<PadState>], gameplay: bool) {
    if !gameplay {
        return;
    }
    ensure_env_loaded();
    let (left, right) = (LEFT.response(), RIGHT.response());
    if (left, right) == (Response::PLAIN, Response::PLAIN) {
        return;
    }
    for pad in pads.iter_mut().flatten() {
        *pad = with(*pad, left, right, true);
    }
}

fn with(mut pad: PadState, left: Response, right: Response, gameplay: bool) -> PadState {
    if (left, right) == (Response::PLAIN, Response::PLAIN) || !gameplay {
        return pad;
    }
    (pad.left_x, pad.left_y) = left.shape(pad.left_x, pad.left_y);
    (pad.right_x, pad.right_y) = right.shape(pad.right_x, pad.right_y);
    pad
}

#[cfg(test)]
mod tests {
    use super::*;

    const QUADRATIC: Response = Response { quadratic: true, ..Response::PLAIN };

    fn strong(sensitivity: f32) -> Response {
        Response { sensitivity, ..Response::PLAIN }
    }

    fn near(a: (f32, f32), b: (f32, f32)) {
        assert!((a.0 - b.0).abs() < 1e-5 && (a.1 - b.1).abs() < 1e-5, "{a:?} {b:?}");
    }

    #[test]
    fn the_defaults_pass_every_reading_through_unchanged() {
        assert_eq!(Setting::new().response(), Response::PLAIN);
        for (x, y) in [(0.0, 0.0), (0.013, -0.2), (1.0, 1.0), (-0.7071, 0.7072), (f32::NAN, 0.1)] {
            let (a, b) = Response::PLAIN.shape(x, y);
            assert_eq!((a.to_bits(), b.to_bits()), (x.to_bits(), y.to_bits()));
        }
    }

    #[test]
    fn the_quadratic_curve_eases_small_moves_and_keeps_the_full_push() {
        near(QUADRATIC.shape(0.5, 0.0), (0.25, 0.0));
        near(QUADRATIC.shape(0.0, -0.1), (0.0, -0.01));
        near(QUADRATIC.shape(-1.0, 0.0), (-1.0, 0.0));
        // A pad whose diagonals reach past 1 still gets there.
        near(QUADRATIC.shape(0.9, 0.9), (0.9, 0.9));
        assert_eq!(QUADRATIC.shape(0.0, 0.0), (0.0, 0.0));
    }

    #[test]
    fn sensitivity_scales_the_push_and_stops_at_the_sticks_own_reach() {
        near(strong(0.5).shape(1.0, 0.0), (0.5, 0.0));
        near(strong(1.5).shape(0.4, 0.2), (0.6, 0.3));
        near(strong(2.0).shape(0.8, 0.0), (1.0, 0.0));
        near(strong(2.0).shape(0.9, -0.9), (0.9, -0.9));
        near(Response { sensitivity: 2.0, quadratic: true }.shape(0.5, 0.0), (0.5, 0.0));
    }

    #[test]
    fn every_response_keeps_direction_order_and_range() {
        for quadratic in [false, true] {
            for sensitivity in [0.25f32, 0.5, 0.75, 1.0, 1.25, 1.5, 2.0] {
                let r = Response { sensitivity, quadratic };
                for degrees in (0..360).step_by(15) {
                    let (sin, cos) = (degrees as f32).to_radians().sin_cos();
                    let most = 1.0 / sin.abs().max(cos.abs());
                    let mut last = 0.0;
                    for step in 0..=100 {
                        let reach = most * step as f32 / 100.0;
                        let (x, y) = r.shape(cos * reach, sin * reach);
                        assert!(x.abs() <= 1.0001 && y.abs() <= 1.0001, "{r:?} {degrees} {reach}: {x} {y}");
                        assert!((x * sin - y * cos).abs() < 1e-4, "{r:?} turned at {degrees}");
                        let out = x * cos + y * sin;
                        assert!(out + 1e-5 >= last, "{r:?} fell back at {degrees} {reach}");
                        last = out;
                    }
                }
            }
        }
    }

    #[test]
    fn each_stick_has_its_own_response_and_menus_bypass_shaping() {
        let pad = PadState {
            buttons: 0x1234,
            left_trigger: 0.3,
            right_trigger: 0.6,
            left_x: 0.5,
            left_y: 0.0,
            right_x: 0.0,
            right_y: 0.5,
        };
        assert_eq!(with(pad, Response::PLAIN, QUADRATIC, true), PadState { right_y: 0.25, ..pad });
        assert_eq!(with(pad, strong(0.5), Response::PLAIN, true), PadState { left_x: 0.25, ..pad });
        assert_eq!(with(pad, strong(0.25), QUADRATIC, false), pad);
        assert!(!std::ptr::eq(setting(Stick::Left), setting(Stick::Right)));
    }

    #[test]
    fn env_parsers_handle_factors_percents_curves_and_invalid_values() {
        assert_eq!(parse_sensitivity("1.25"), Some(1.25));
        assert_eq!(parse_sensitivity("125%"), Some(1.25));
        assert_eq!(parse_sensitivity("50%"), Some(0.5));
        assert_eq!(parse_sensitivity("9.0"), Some(4.0));
        assert_eq!(parse_sensitivity("0"), None);
        assert_eq!(parse_sensitivity("abc"), None);
        assert_eq!(parse_quadratic("quadratic"), Some(true));
        assert_eq!(parse_quadratic("1"), Some(true));
        assert_eq!(parse_quadratic("linear"), Some(false));
        assert_eq!(parse_quadratic("0"), Some(false));
        assert_eq!(parse_quadratic("bogus"), None);
    }
}
