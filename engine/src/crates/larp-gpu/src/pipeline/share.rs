//! One host pipeline object for every host pipeline of one name
//! (`LARP_U6_PSO_SHARE`).
//!
//! A host pipeline's name (`super::super::blobs::name_with_hdr_mode`) is a
//! hash of everything its D3D12 description holds: kind, root signature,
//! the translated shaders' code, the graphics state, the layer's HDR mode.
//! Two descriptions of one name make the same pipeline; title shaders that
//! translate to the same code give such pairs (R8-17f: 75 to 84 of them
//! compiled side by side in each first run of a build). The layer already
//! shares the object of one name between graphics pipelines with dynamic
//! depth bias (`super::shared_pipeline`, a weak index of slots); with the
//! switch every kind shares it, the first creation making it and those
//! after taking it from the slot: no second driver call at all.
//!
//! What the object's identity is used for, and why sharing keeps each:
//! - Binding (`crate::draw`): `SetPipelineState` is left out when the bound
//!   object is the same. The same object is the same pipeline; everything
//!   else a bind sets comes from the host pipeline (its stages, root
//!   signature, depth bias) and is set for it as before.
//! - The constant-only fast bind (`crate::draw`, `bind_cache`) reuses the
//!   tables of the last bind when the bound object and root signature are
//!   the same, and those tables are a host pipeline's own (its title
//!   stages): two host pipelines of one object can read their tables
//!   differently. So a host pipeline that took its object from another is
//!   never one for the fast bind ([`fast_bind`]): its binds are whole, and a
//!   whole bind drops the cache, so no fast bind of the first can follow on
//!   the second's tables or the other way round. The first keeps the fast
//!   bind; it fills the cache only with its own tables.
//! - Lists keep the pipelines they bind (`keep_pipeline`, by object): one
//!   object kept once keeps it for all.
//! - The card's time by pipeline (`crate::cardzones`, by object) puts the
//!   sharers under one name: a report's label only.
//! - Developer mode's hot reload (`crate::devmode::hot`) keys pipelines by
//!   object: with developer mode on, nothing is shared ([`mode`]).
//! - Warm-up: a graphics or mesh pipeline whose blob is on disk is passed
//!   over while warming (`super::super::blobs::unless_on_disk`) and made at
//!   its first draw; sharing would make it resident instead, so graphics
//!   and mesh pipelines share only outside the warm-up ([`decide`]).
//!   Compute pipelines are made in the warm-up either way.
//! - Residency: the slot holds the object while a host pipeline holds the
//!   slot (`HostPipeline::_shared_shadow`), as for depth bias: when the last
//!   of them goes, the object goes.
//! - The blob cache: the first creation makes and writes the blob under the
//!   same name; one that takes the object writes nothing. Names and blobs
//!   are as before.
//! - Variants the dual programs make (`super::super::dual`) never share.
//!
//! `LARP_U6_PSO_SHARE`: unset, `0` or `off` as before; `count` counts the
//! names asked for again (an upper bound of what would be shared: a name
//! whose host pipelines are all gone is made again either way), shares
//! nothing; `1`, `on` or `true` shares. The counts go into the line that
//! ends the warm-up (`super::super::make`).

use std::collections::HashSet;
use std::hash::{Hash, Hasher};
use std::sync::atomic::{AtomicU64, Ordering::Relaxed};
use std::sync::{Mutex, OnceLock};

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub(crate) enum Mode {
    Off,
    Count,
    On,
}

pub(crate) fn parse_mode(value: Option<&str>) -> Mode {
    match value.map(str::trim) {
        Some(v) if v.eq_ignore_ascii_case("count") => Mode::Count,
        Some(v) if v == "1" || v.eq_ignore_ascii_case("on") || v.eq_ignore_ascii_case("true") || v.eq_ignore_ascii_case("yes") => {
            Mode::On
        }
        _ => Mode::Off,
    }
}

/// The mode, off whatever the switch says while developer mode is on.
pub(crate) fn mode() -> Mode {
    static MODE: OnceLock<Mode> = OnceLock::new();
    *MODE.get_or_init(|| {
        let asked = parse_mode(std::env::var("LARP_U6_PSO_SHARE").ok().as_deref());
        let mode = if crate::devmode::on() { Mode::Off } else { asked };
        tracing::info!(
            ?mode,
            ?asked,
            "pipelines: one host pipeline object for every host pipeline of one name (LARP_U6_PSO_SHARE, default off; \
             off in developer mode)"
        );
        mode
    })
}

/// How a creation goes through the slots (`super::shared_pipeline`).
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub(crate) enum Share {
    /// Made on its own.
    No,
    /// Graphics with dynamic depth bias: shared as before the switch.
    Dynamic,
    /// Shared by the switch.
    Opted,
}

/// How a creation of host pipeline `name` shares, by `mode`: a compute
/// pipeline (`compute`), with dynamic depth bias (`dynamic`), while the
/// warm-up passes over pipelines with blobs on disk (`warming`).
pub(crate) fn decide_with(mode: Mode, compute: bool, dynamic: bool, warming: bool) -> Share {
    if dynamic {
        return Share::Dynamic;
    }
    match mode {
        Mode::On if compute || !warming => Share::Opted,
        _ => Share::No,
    }
}

/// [`decide_with`] by the switch; with `count`, the name is noted.
pub(crate) fn decide(name: &str, compute: bool, dynamic: bool, warming: bool) -> Share {
    let mode = mode();
    if mode == Mode::Count && !dynamic && (compute || !warming) {
        census(name);
    }
    decide_with(mode, compute, dynamic, warming)
}

/// Whether a host pipeline is one for the constant-only fast bind:
/// `fast` as its stages say, never when it took its object from another
/// by the switch (`joined`, [`Share::Opted`]).
pub(crate) fn fast_bind(fast: bool, share: Share, joined: bool) -> bool {
    fast && !(joined && share == Share::Opted)
}

static NAMES: Mutex<Option<HashSet<u64>>> = Mutex::new(None);
static ASKED_AGAIN: AtomicU64 = AtomicU64::new(0);
static MADE: AtomicU64 = AtomicU64::new(0);
static TAKEN: AtomicU64 = AtomicU64::new(0);

/// With `count`: a name asked for before is counted.
fn census(name: &str) {
    let mut h = std::collections::hash_map::DefaultHasher::new();
    name.hash(&mut h);
    let mut names = NAMES.lock().unwrap_or_else(|e| e.into_inner());
    if !names.get_or_insert_with(HashSet::new).insert(h.finish()) {
        ASKED_AGAIN.fetch_add(1, Relaxed);
    }
}

/// A creation shared by the switch: made, or taken from another.
pub(crate) fn counted(share: Share, joined: bool) {
    if share == Share::Opted {
        (if joined { &TAKEN } else { &MADE }).fetch_add(1, Relaxed);
    }
}

/// Since the start: names asked for again (`count`), objects made and
/// objects taken by the switch.
pub(crate) fn counts() -> (u64, u64, u64) {
    (ASKED_AGAIN.load(Relaxed), MADE.load(Relaxed), TAKEN.load(Relaxed))
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn mode_is_off_unless_asked() {
        assert_eq!(parse_mode(None), Mode::Off);
        assert_eq!(parse_mode(Some("off")), Mode::Off);
        assert_eq!(parse_mode(Some("count")), Mode::Count);
        assert_eq!(parse_mode(Some(" 1 ")), Mode::On);
    }

    /// Off and `count` share what was shared before (dynamic depth bias)
    /// and nothing else; on shares compute always, graphics and mesh
    /// outside the warm-up.
    #[test]
    fn what_shares() {
        for mode in [Mode::Off, Mode::Count, Mode::On] {
            for warming in [false, true] {
                assert_eq!(decide_with(mode, false, true, warming), Share::Dynamic, "as before");
            }
        }
        for mode in [Mode::Off, Mode::Count] {
            for (compute, warming) in [(false, false), (false, true), (true, false), (true, true)] {
                assert_eq!(decide_with(mode, compute, false, warming), Share::No);
            }
        }
        assert_eq!(decide_with(Mode::On, true, false, true), Share::Opted);
        assert_eq!(decide_with(Mode::On, true, false, false), Share::Opted);
        assert_eq!(decide_with(Mode::On, false, false, false), Share::Opted);
        assert_eq!(decide_with(Mode::On, false, false, true), Share::No, "passed over while warming, as before");
    }

    /// A host pipeline that took its object by the switch never fast-binds;
    /// the one that made it, and those of depth bias as before, keep it.
    #[test]
    fn who_fast_binds() {
        assert!(fast_bind(true, Share::Opted, false), "the maker keeps it");
        assert!(!fast_bind(true, Share::Opted, true), "a taker never");
        assert!(fast_bind(true, Share::Dynamic, true), "depth bias variants as before");
        assert!(fast_bind(true, Share::No, false));
        assert!(!fast_bind(false, Share::Opted, false), "its stages said no");
        assert!(!fast_bind(false, Share::No, false));
    }

    /// The fast bind's cache (`crate::draw` `bind_cache`) modelled: filled
    /// only by a fast bind (the binding pipeline's tables), dropped by every
    /// whole bind, hit when the object and root signature are the bound
    /// ones. With takers never fast, no bind ever runs on another host
    /// pipeline's tables, whatever the order of binds; with takers fast (the
    /// mutant), one does.
    #[test]
    fn no_bind_runs_on_another_pipelines_tables() {
        // Host pipelines: (object, tables they read, fast by their stages).
        let pipelines = [(1u32, 10u32, true), (1, 11, true), (1, 12, true), (2, 20, true), (2, 21, false)];
        let joined = [false, true, true, false, true];
        let run = |taker_fast: bool, order: &[usize]| -> bool {
            let mut cache: Option<(u32, u32)> = None; // (object, tables)
            for &i in order {
                let (object, tables, stages_fast) = pipelines[i];
                let fast = if taker_fast { stages_fast } else { fast_bind(stages_fast, Share::Opted, joined[i]) };
                match cache {
                    Some((o, t)) if fast && o == object => {
                        if t != tables {
                            return false;
                        }
                    }
                    _ => cache = fast.then_some((object, tables)),
                }
            }
            true
        };
        let mut x = 0x1234_5678u64;
        let mut mutant_caught = false;
        for _ in 0..20_000 {
            let order: Vec<usize> = (0..12)
                .map(|_| {
                    x ^= x << 13;
                    x ^= x >> 7;
                    x ^= x << 17;
                    (x % pipelines.len() as u64) as usize
                })
                .collect();
            assert!(run(false, &order), "{order:?}");
            mutant_caught |= !run(true, &order);
        }
        assert!(mutant_caught, "the model sees the hazard the rule removes");
    }

    #[test]
    fn counts_only_what_the_switch_shares() {
        let before = counts();
        counted(Share::No, false);
        counted(Share::Dynamic, true);
        assert_eq!(counts(), before);
        counted(Share::Opted, false);
        counted(Share::Opted, true);
        let after = counts();
        assert_eq!((after.1 - before.1, after.2 - before.2), (1, 1));
    }

    #[test]
    fn the_census_counts_names_asked_again() {
        let before = counts().0;
        census("r8-17g census a");
        census("r8-17g census b");
        census("r8-17g census a");
        assert_eq!(counts().0 - before, 1);
    }
}
