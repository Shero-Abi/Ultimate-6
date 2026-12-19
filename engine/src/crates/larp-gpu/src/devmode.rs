//! The developer mode (R7, `DEV-CONTRACT.md` beside the engine): an in-game
//! GPU analysis panel (F3), a machine-readable report for the launcher, and
//! hot reload of one live compute program ([`hot`], F4).
//!
//! Opt-in only: `LARP_U6_DEV_DIR=<absolute local folder>` **and**
//! `LARP_CARD_TIMES` on (`crate::cardzones::times`). Otherwise [`on`] is a
//! cached byte load and nothing else runs: no thread, no file, no key poll.
//! With only the folder set, `session.json` says why the mode is off.
//!
//! Threads: the present calls [`frame`] (the mode switch of [`hot`], the
//! frame count, F3/F4 at most every 50 ms); `crate::cardzones::report` hands
//! its window over ([`report::submit`]); everything that touches files, the
//! driver's pipeline creation or `dxil.dll` runs on the `u6-dev` worker
//! ([`worker`]). The bind path only reads [`hot::pick`].

#[path = "devmode/hot.rs"]
pub(crate) mod hot;
#[path = "devmode/panel.rs"]
mod panel;
#[path = "devmode/report.rs"]
pub(crate) mod report;
#[path = "devmode/worker.rs"]
mod worker;

use std::path::{Path, PathBuf};
use std::sync::OnceLock;
use std::sync::atomic::{AtomicBool, AtomicU8, AtomicU64, Ordering};

/// `0` unread, `1` off, `2` on.
static STATE: AtomicU8 = AtomicU8::new(0);

/// The mode's folder and session.
pub(crate) struct Dev {
    pub(crate) dir: PathBuf,
    pub(crate) token: String,
    pub(crate) started_ms: u128,
}

static DEV: OnceLock<Dev> = OnceLock::new();

/// Whether the developer mode runs.
#[inline(always)]
pub(crate) fn on() -> bool {
    match STATE.load(Ordering::Relaxed) {
        1 => false,
        2 => true,
        _ => init(),
    }
}

pub(crate) fn unix_ms() -> u128 {
    std::time::SystemTime::now()
        .duration_since(std::time::UNIX_EPOCH)
        .map_or(0, |d| d.as_millis())
}

/// The folder a `LARP_U6_DEV_DIR` value names: absolute, local, no `..`.
fn folder(value: &std::ffi::OsStr) -> Result<PathBuf, String> {
    let text = value.to_string_lossy();
    let text = text.trim().trim_matches('"');
    if text.is_empty() {
        return Err("LARP_U6_DEV_DIR is empty".into());
    }
    let path = PathBuf::from(text);
    if text.starts_with(r"\\") || text.starts_with("//") {
        return Err("LARP_U6_DEV_DIR must be a local folder, not a network path".into());
    }
    if !path.is_absolute() {
        return Err("LARP_U6_DEV_DIR must be an absolute path".into());
    }
    if path
        .components()
        .any(|c| matches!(c, std::path::Component::ParentDir))
    {
        return Err("LARP_U6_DEV_DIR must not contain ..".into());
    }
    Ok(path)
}

#[cold]
#[inline(never)]
fn init() -> bool {
    static ONCE: std::sync::Once = std::sync::Once::new();
    ONCE.call_once(|| {
        let on = decide();
        STATE.store(if on { 2 } else { 1 }, Ordering::Release);
    });
    STATE.load(Ordering::Acquire) == 2
}

fn decide() -> bool {
    let Some(value) = std::env::var_os("LARP_U6_DEV_DIR") else {
        return false;
    };
    let dir = match folder(&value) {
        Ok(dir) => dir,
        Err(why) => {
            tracing::warn!("developer mode: off, {why}");
            return false;
        }
    };
    if let Err(e) = std::fs::create_dir_all(dir.join("hot")) {
        tracing::warn!(dir = %dir.display(), "developer mode: off, the folder cannot be made: {e}");
        return false;
    }
    let started_ms = unix_ms();
    let token = format!("{}-{started_ms}", std::process::id());
    if !crate::cardzones::times() {
        let reason =
            "LARP_CARD_TIMES is not set (both LARP_U6_DEV_DIR and LARP_CARD_TIMES=1 are required)";
        let _ = write_atomic(
            &dir.join("session.json"),
            &session_json(&dir, &token, started_ms, false, reason, None),
        );
        tracing::warn!("developer mode: off, {reason}");
        return false;
    }
    tracing::info!(dir = %dir.display(), "developer mode: on (F3 analysis panel, F4 original/alternative)");
    let _ = DEV.set(Dev {
        dir,
        token,
        started_ms,
    });
    true
}

/// Writes `text` to `path` through `path.tmp`, so a reader sees the old or the new file.
pub(crate) fn write_atomic(path: &Path, text: &str) -> std::io::Result<()> {
    let mut tmp = path.as_os_str().to_owned();
    tmp.push(".tmp");
    let tmp = PathBuf::from(tmp);
    std::fs::write(&tmp, text)?;
    std::fs::rename(&tmp, path)
}

pub(crate) fn session_json(
    dir: &Path,
    token: &str,
    started_ms: u128,
    enabled: bool,
    reason: &str,
    validator: Option<&str>,
) -> String {
    use report::esc;
    format!(
        "{{\n  \"schema\": \"u6-dev/1\",\n  \"enabled\": {enabled},\n  \"reason\": {},\n  \"pid\": {},\n  \"token\": {},\n  \
         \"started_unix_ms\": {started_ms},\n  \"dev_dir\": {},\n  \"card_times\": {},\n  \"keys\": {{ \"F3\": {}, \"F4\": {} }},\n  \
         \"hot_reload\": {{ \"stages\": [\"compute\"], \"validator\": {} }}\n}}\n",
        esc(reason),
        std::process::id(),
        esc(token),
        esc(&dir.display().to_string()),
        crate::cardzones::times(),
        esc("overlay: off -> summary -> detail -> off"),
        esc(
            "hot reload: original <-> alternative (only when ready; ignored with Alt, Ctrl or Shift held)"
        ),
        validator.map_or("null".into(), esc),
    )
}

/// The F3 panel: off, summary, detail.
pub(crate) static OVERLAY: AtomicU8 = AtomicU8::new(0);
/// F3 and F4 are read (`keys on|off`).
pub(crate) static KEYS: AtomicBool = AtomicBool::new(true);
/// F4 presses ignored because no alternative was ready.
pub(crate) static F4_IGNORED: AtomicU64 = AtomicU64::new(0);
/// An alternative is made for the target's pipelines (the worker says so).
pub(crate) static ALT_READY: AtomicBool = AtomicBool::new(false);

/// At each present.
#[inline(always)]
pub(crate) fn frame() {
    if on() {
        frame_on();
    }
}

#[inline(never)]
fn frame_on() {
    static STARTED: std::sync::Once = std::sync::Once::new();
    STARTED.call_once(|| {
        if let Some(dev) = DEV.get()
            && let Err(e) = std::thread::Builder::new()
                .name("u6-dev".into())
                .spawn(move || worker::run(dev))
        {
            tracing::warn!("developer mode: worker unavailable: {e}");
        }
    });
    hot::presented(crate::frame::current());
    poll_keys();
}

/// What a press of F3 or F4 does; `held` the key's state now.
#[derive(Default)]
struct Edge(AtomicBool);

impl Edge {
    /// Whether this reading is a press.
    fn pressed(&self, held: bool) -> bool {
        self.0.swap(held, Ordering::AcqRel) != held && held
    }
}

/// The next F3 size: off, summary, detail, off.
pub(crate) fn cycle_overlay() {
    let _ = OVERLAY.fetch_update(Ordering::AcqRel, Ordering::Acquire, |v| Some((v + 1) % 3));
}

/// F4: original and alternative swap places, if an alternative is ready.
pub(crate) fn toggle_hot() -> bool {
    if !ALT_READY.load(Ordering::Acquire) {
        F4_IGNORED.fetch_add(1, Ordering::Relaxed);
        return false;
    }
    hot::request(if hot::requested() == hot::ALTERNATIVE {
        hot::ORIGINAL
    } else {
        hot::ALTERNATIVE
    });
    true
}

fn poll_keys() {
    static LAST: AtomicU64 = AtomicU64::new(0);
    static F3: Edge = Edge(AtomicBool::new(false));
    static F4: Edge = Edge(AtomicBool::new(false));
    if !KEYS.load(Ordering::Relaxed) || crate::overlay::perf::bench() {
        return;
    }
    let now = unix_ms() as u64;
    if now.saturating_sub(LAST.load(Ordering::Relaxed)) < 50 {
        return;
    }
    LAST.store(now, Ordering::Relaxed);
    use windows::Win32::UI::Input::KeyboardAndMouse::GetAsyncKeyState;
    use windows::Win32::UI::WindowsAndMessaging::{GetForegroundWindow, GetWindowThreadProcessId};
    let mut pid = 0u32;
    // SAFETY: plain queries of the foreground window.
    let ours = unsafe {
        let window = GetForegroundWindow();
        !window.is_invalid()
            && GetWindowThreadProcessId(window, Some(&mut pid)) != 0
            && pid == std::process::id()
    };
    if !ours {
        return;
    }
    // SAFETY: a plain query of a key's state.
    let down = |vk: i32| unsafe { GetAsyncKeyState(vk) < 0 };
    if F3.pressed(down(0x72)) {
        cycle_overlay();
    }
    // Alt+F4 closes the window; Ctrl and Shift are left to others.
    let modified = [0x10, 0x11, 0x12].into_iter().any(down);
    if F4.pressed(down(0x73)) && !modified {
        toggle_hot();
    }
}

#[cfg(test)]
pub(crate) static TEST_LOCK: std::sync::Mutex<()> = std::sync::Mutex::new(());

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn the_folder_must_be_absolute_and_local() {
        assert!(folder("E:\\dev\\u6".as_ref()).is_ok());
        assert!(folder("\"E:\\dev\\u6\"".as_ref()).is_ok());
        assert!(folder("dev\\u6".as_ref()).unwrap_err().contains("absolute"));
        assert!(
            folder("\\\\server\\share".as_ref())
                .unwrap_err()
                .contains("network")
        );
        assert!(
            folder("E:\\dev\\..\\x".as_ref())
                .unwrap_err()
                .contains("..")
        );
        assert!(folder("  ".as_ref()).is_err());
    }

    #[test]
    fn a_held_key_is_one_press() {
        let e = Edge::default();
        assert!(e.pressed(true));
        assert!(!e.pressed(true));
        assert!(!e.pressed(false));
        assert!(e.pressed(true));
    }

    #[test]
    fn f4_without_an_alternative_changes_nothing() {
        let _lock = TEST_LOCK.lock().unwrap_or_else(|e| e.into_inner());
        hot::arm(None);
        ALT_READY.store(false, Ordering::Release);
        let before = F4_IGNORED.load(Ordering::Relaxed);
        assert!(!toggle_hot());
        assert_eq!(hot::requested(), hot::ORIGINAL);
        assert_eq!(F4_IGNORED.load(Ordering::Relaxed), before + 1);
        ALT_READY.store(true, Ordering::Release);
        assert!(toggle_hot());
        assert_eq!(hot::requested(), hot::ALTERNATIVE);
        assert!(toggle_hot());
        assert_eq!(hot::requested(), hot::ORIGINAL);
        ALT_READY.store(false, Ordering::Release);
    }

    #[test]
    fn f3_cycles_three_sizes() {
        let _lock = TEST_LOCK.lock().unwrap_or_else(|e| e.into_inner());
        OVERLAY.store(0, Ordering::Release);
        cycle_overlay();
        assert_eq!(OVERLAY.load(Ordering::Acquire), 1);
        cycle_overlay();
        cycle_overlay();
        assert_eq!(OVERLAY.load(Ordering::Acquire), 0);
    }

    #[test]
    fn session_json_says_why_it_is_off() {
        let s = session_json(
            Path::new("E:\\dev"),
            "1-2",
            2,
            false,
            "LARP_CARD_TIMES is not set",
            None,
        );
        assert!(s.contains("\"enabled\": false"));
        assert!(s.contains("\"reason\": \"LARP_CARD_TIMES is not set\""));
        assert!(s.contains("\"validator\": null"));
        assert!(s.contains("\"dev_dir\": \"E:\\\\dev\""));
    }
}
