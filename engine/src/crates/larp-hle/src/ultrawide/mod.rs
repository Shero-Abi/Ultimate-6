// SPDX-License-Identifier: MIT AND GPL-3.0-or-later
//
// VI-Ultrawide v0.1.9 (commit 2368fc4) by outcome, <https://github.com/outcome/VI-Ultrawide>, MIT licence
// (see `LICENSE` and `CREDITS.txt` in this folder). Vendored as VODKA v0.7.7 `crates/larp-ultrawide`
// (`skuza-oss/vodka` tag v0.7.7, 6a4f304a73eb96a7ba3504a956ec93f4d6527614) and ported into U6 as this module of
// `larp-hle`; the U6 changes are under the layer's own licence (GPL-3.0-or-later).

//! Ultrawide and any-resolution support, built into the layer.
//!
//! This is VI-Ultrawide v0.1.9 by outcome (<https://github.com/outcome/VI-Ultrawide>, commit 2368fc4), as VODKA
//! v0.7.7 vendored it (options directory, image selection, memory budgets, outcome's pause map fix b97f616), moved
//! into `larp-hle` as a module so that the workspace and its `Cargo.lock` stay as they are. Its `dxgi.dll` proxy,
//! Wine check and test pad are left out, as in VODKA.
//!
//! `LARP_ULTRAWIDE` ([`Mode`], [`plan`]):
//! - `auto` (default; also unset or empty): only on a primary monitor wider than 16:9 and only while no resolution
//!   was chosen (`LARP_RESOLUTION` / `settings.ini`) and the layer's own native ultrawide output is not in use. On
//!   16:9 (2560x1440, 3840x2160, ...) nothing is read, written, started or patched: the title runs exactly as without
//!   this module.
//! - `on` (`1`, `true`, `yes`): as VODKA's Ultrawide toggle: `ultrawide\uw-options.ini` beside the executable is
//!   created on first use and read (auto_res: the monitor's size); a chosen resolution is taken as the size instead.
//! - `off` (`0`, `false`, `no`): never.
//!
//! U6 differences from VODKA: the patches are made once, synchronously, in the mapped title image before any title
//! thread runs ([`start`], from `apps/larp` hooks `capacities`), instead of a thread scanning the process; the
//! render-target heap and the page pool are left to the layer's own `capacities` hook when it grew them
//! ([`patches::Host`]); and the lighting-past-4096 px program rewrite packs with `zlib-rs` (see `tiles`).
#![allow(unsafe_code, clippy::all)]
mod options;
mod patches;
mod sys;
mod tiles;
mod window;

use std::path::{Path, PathBuf};

use options::Options;

/// What `LARP_ULTRAWIDE` asks for.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum Mode {
    /// On only for a monitor wider than 16:9 (the default).
    Auto,
    /// Always (VODKA's toggle).
    On,
    /// Never.
    Off,
}

/// `LARP_ULTRAWIDE`'s value: unset, empty and `auto` are [`Mode::Auto`]; anything unknown is an error.
pub fn parse_mode(raw: Option<&str>) -> Result<Mode, String> {
    let Some(raw) = raw.map(str::trim).filter(|v| !v.is_empty()) else { return Ok(Mode::Auto) };
    match raw.to_ascii_lowercase().as_str() {
        "auto" | "default" => Ok(Mode::Auto),
        "1" | "on" | "true" | "yes" | "always" => Ok(Mode::On),
        "0" | "off" | "false" | "no" | "never" => Ok(Mode::Off),
        _ => Err(format!("LARP_ULTRAWIDE={raw} is not auto, on or off")),
    }
}

/// The mode from the environment; an unknown value is logged and taken as [`Mode::Auto`].
pub fn mode() -> Mode {
    parse_mode(std::env::var("LARP_ULTRAWIDE").ok().as_deref()).unwrap_or_else(|why| {
        tracing::warn!("ultrawide: {why}; auto used");
        Mode::Auto
    })
}

/// Wider than 16:9 by more than 1% (21:9, 32:9; not 16:9 or 16:10): the same bound as the layer's letterbox switch.
pub fn wider_than_16_9((w, h): (u32, u32)) -> bool {
    h > 0 && f64::from(w) / f64::from(h) > 16.0 / 9.0 * 1.01
}

/// The primary monitor's size in pixels (per-monitor DPI aware), if it is one VI-Ultrawide accepts.
pub fn monitor_size() -> Option<(u32, u32)> {
    options::screen_size()
}

/// What [`start`] is to do.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum Plan {
    /// Nothing at all, for this reason.
    Skip(&'static str),
    /// `uw-options.ini`'s settings (auto_res: the monitor's size); `write`: create or top up the file.
    Ini { write: bool },
    /// Exactly this output size; the ini is neither read nor made.
    Size((u32, u32)),
}

/// The decision, from the mode, the resolution chosen for the layer (`requested`), whether the layer's own native
/// ultrawide output already took it (`native`), and the monitor (asked only in [`Mode::Auto`] when needed).
pub fn plan(mode: Mode, requested: Option<(u32, u32)>, native: bool, monitor: impl FnOnce() -> Option<(u32, u32)>) -> Plan {
    match mode {
        Mode::Off => Plan::Skip("LARP_ULTRAWIDE=off"),
        _ if native => Plan::Skip("the layer's own native ultrawide output has the resolution"),
        Mode::Auto if requested.is_some() => Plan::Skip("a resolution was chosen; the layer's own resolution path keeps it"),
        Mode::Auto => match monitor() {
            Some(size) if wider_than_16_9(size) => Plan::Ini { write: false },
            _ => Plan::Skip("the monitor is not wider than 16:9"),
        },
        Mode::On => match requested {
            Some(size) => Plan::Size(size),
            None => Plan::Ini { write: true },
        },
    }
}

/// What [`start`] did.
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct Started {
    /// The resolution the title is patched for, when one is set (res_x/res_y, auto_res or the chosen size).
    pub res: Option<(u32, u32)>,
    /// UI target including hud_scale and the pause map adjustment.
    pub ui: Option<(u32, u32)>,
    /// The layer's `capacities` own the render-target heap and the page pool.
    pub hosted: bool,
    /// Patches made in the title image.
    pub patches: usize,
    /// The options file, when one was read or made.
    pub ini: Option<PathBuf>,
}

/// The options for `custom` (exactly that size, the ini untouched) or from the ini, with U6's capacities: the
/// render-target heap and the page pool are the host's when `pools_hosted`, the back-buffer block is always this
/// module's (U6 has no back-buffer budget of its own).
fn resolve_options(custom: Option<(u32, u32)>, pools_hosted: bool, ini: impl FnOnce() -> Options) -> Options {
    let o = match custom {
        Some(res) => Options { res: Some(res), ..Default::default() },
        None => ini(),
    };
    Options { hosted: pools_hosted, hosted_backbuffer: false, ..o }
}

/// Carries out `plan` for the title image mapped at `base`: reads the options (`dir`: the folder of
/// `uw-options.ini`), checks every byte it would change and makes all patches or none. `pools_hosted`: the layer's
/// `capacities` grew the render-target heap and the page pool (they are left alone then). `Ok(None)`: nothing asked.
///
/// # Safety
/// `base` is the mapped title image and no title thread runs yet.
pub unsafe fn start(plan: Plan, dir: &Path, base: usize, game_dir: Option<&Path>, pools_hosted: bool) -> Result<Option<Started>, String> {
    let (custom, write) = match plan {
        Plan::Skip(_) => return Ok(None),
        Plan::Ini { write } => (None, write),
        Plan::Size(size) => (Some(size), false),
    };
    let o = resolve_options(custom, pools_hosted, || options::options(dir, write));
    if !patches::wanted(&o) {
        return Ok(None);
    }
    if o.hosted && !patches::host_covers(&o) {
        return Err(format!(
            "{} needs more render-target memory than the layer's capacities give (3840 MB heap); no ultrawide patches",
            o.res.map_or("this setting".to_owned(), |(w, h)| format!("{w}x{h}"))
        ));
    }
    let ui = patches::ui_size(&o);
    // SAFETY: the caller's mapped title image, before any title thread.
    let made = unsafe { patches::patch_image(&o, base, game_dir) }?;
    if o.borderless != options::Borderless::Off {
        let (mode, res) = (o.borderless, o.res);
        std::thread::Builder::new()
            .name("ultrawide-window".into())
            .spawn(move || window::borderless_watcher(mode, res))
            .ok();
    }
    Ok(Some(Started {
        res: o.res,
        ui,
        hosted: o.hosted,
        patches: made,
        ini: custom.is_none().then(|| dir.join("uw-options.ini")),
    }))
}

#[cfg(test)]
mod tests {
    use super::{Mode, Plan, options, parse_mode, patches, plan, resolve_options, wider_than_16_9};

    #[test]
    fn toggle_path_is_hosted_while_preserving_ini_options() {
        let ini_opts = options::Options {
            res: Some((3440, 1440)),
            fov: Some(1.15),
            hud_scale: Some(0.8),
            loading_fill: true,
            hosted: false,
            ..Default::default()
        };
        let resolved = resolve_options(None, true, || ini_opts);
        assert!(resolved.hosted && !resolved.hosted_backbuffer);
        assert_eq!(resolved.res, Some((3440, 1440)));
        assert_eq!(resolved.fov, Some(1.15));
        assert_eq!(resolved.hud_scale, Some(0.8));
        assert!(resolved.loading_fill);
        assert_eq!(patches::ui_size(&resolved), Some((6450, 2700)));
    }

    #[test]
    fn oversized_ui_keeps_the_mods_pools_and_scale() {
        let resolved = resolve_options(None, false, || options::Options {
            res: Some((5120, 2160)),
            hud_scale: Some(0.8),
            ..Default::default()
        });
        assert!(!resolved.hosted);
        assert!(!patches::host_covers(&resolved), "U6 refuses this one while its own pools are in");
        assert_eq!(patches::ui_size(&resolved), Some((6400, 2700)));
    }

    #[test]
    fn explicit_hosted_size_ignores_ini_options() {
        let mut called = false;
        let resolved = resolve_options(Some((2560, 1600)), true, || {
            called = true;
            options::Options { res: Some((3440, 1440)), ..Default::default() }
        });
        assert!(!called);
        assert!(resolved.hosted);
        assert_eq!(resolved.res, Some((2560, 1600)));
        assert_eq!(resolved.hud_scale, None);
        assert_eq!(patches::ui_size(&resolved), Some((3840, 2400)));
    }

    #[test]
    fn mode_parses_auto_on_off_and_rejects_the_rest() {
        for v in [None, Some(""), Some("  "), Some("auto"), Some("AUTO"), Some("default")] {
            assert_eq!(parse_mode(v), Ok(Mode::Auto), "{v:?}");
        }
        for v in ["1", "on", "On", "true", "yes", "always"] {
            assert_eq!(parse_mode(Some(v)), Ok(Mode::On), "{v}");
        }
        for v in ["0", "off", "OFF", "false", "no", "never"] {
            assert_eq!(parse_mode(Some(v)), Ok(Mode::Off), "{v}");
        }
        assert!(parse_mode(Some("2")).is_err());
        assert!(parse_mode(Some("wide")).is_err());
    }

    #[test]
    fn only_shapes_wider_than_16_9_count_as_ultrawide() {
        for size in [(2560, 1440), (3840, 2160), (1920, 1080), (1280, 720), (2560, 1600), (1920, 1200), (1600, 1200)] {
            assert!(!wider_than_16_9(size), "{size:?}");
        }
        for size in [(3440, 1440), (2560, 1080), (3840, 1600), (5120, 1440), (5120, 2160), (3840, 1080)] {
            assert!(wider_than_16_9(size), "{size:?}");
        }
        assert!(!wider_than_16_9((3440, 0)));
    }

    #[test]
    fn auto_on_a_16_9_monitor_is_a_no_op() {
        // The PS5 Pro reference: 2560x1440 output, nothing chosen, no native ultrawide.
        assert!(matches!(plan(Mode::Auto, None, false, || Some((2560, 1440))), Plan::Skip(_)));
        assert!(matches!(plan(Mode::Auto, None, false, || Some((3840, 2160))), Plan::Skip(_)));
        assert!(matches!(plan(Mode::Auto, None, false, || None), Plan::Skip(_)), "monitor unknown");
        // Auto never writes the ini.
        assert_eq!(plan(Mode::Auto, None, false, || Some((3440, 1440))), Plan::Ini { write: false });
        assert_eq!(plan(Mode::Auto, None, false, || Some((5120, 1440))), Plan::Ini { write: false });
    }

    #[test]
    fn a_chosen_or_native_resolution_and_off_win_over_auto() {
        let asked = std::cell::Cell::new(false);
        let monitor = || {
            asked.set(true);
            Some((3440, 1440))
        };
        assert!(matches!(plan(Mode::Auto, Some((2560, 1440)), false, monitor), Plan::Skip(_)));
        assert!(matches!(plan(Mode::Auto, None, true, monitor), Plan::Skip(_)));
        assert!(matches!(plan(Mode::On, Some((3440, 1440)), true, monitor), Plan::Skip(_)), "native owns it");
        assert!(matches!(plan(Mode::Off, None, false, monitor), Plan::Skip(_)));
        assert!(!asked.get(), "the monitor is only asked when it decides");
        assert_eq!(plan(Mode::On, None, false, || Some((2560, 1440))), Plan::Ini { write: true });
        assert_eq!(plan(Mode::On, Some((2560, 1080)), false, || None), Plan::Size((2560, 1080)));
    }

    #[test]
    fn skip_reads_and_patches_nothing() {
        // `start` returns before touching the image (base 0 would fault on any read) or the disk.
        let dir = std::env::temp_dir().join(format!("larp-uw-skip-{}", std::process::id()));
        // SAFETY: Skip returns before any use of `base`.
        let r = unsafe { super::start(Plan::Skip("test"), &dir, 0, None, true) };
        assert_eq!(r, Ok(None));
        assert!(!dir.exists());
    }
}
