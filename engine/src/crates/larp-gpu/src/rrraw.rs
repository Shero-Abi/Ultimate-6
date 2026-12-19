//! The title's own reflection denoising while DLSS Ray Reconstruction takes
//! the frames (U6 R13, from Fidelity's `rr/raw.rs`).
//!
//! The title denoises its ray-traced reflections before the lighting reads
//! them, in two steps: a spatial filter (`SpatialFilter_Std` or
//! `SpatialFilter`) that gives each pixel a weighted mean of its own ray and
//! of 2 to N rays of its neighbours, and a temporal resolve
//! (`CS_TemporalResolve2_Opaque_FrameStatistics`, [`crate::rrhit::RESOLVE`])
//! that mixes the result with the earlier frames', never by less than a
//! quarter. Ray Reconstruction is a denoiser of its own and is given the
//! finished frame, so it gets reflections another denoiser has already been
//! over: what that one blurred is gone, and what it left boiling Ray
//! Reconstruction cannot tell from the scene.
//!
//! So while Ray Reconstruction takes the frames the two filters are told so
//! by a word in their user data ([`DWORD`]), which the draw state writes
//! where it fills a compute program's user data (`crate::draw`, the bind of a
//! stage whose [`crate::pipeline::host::Plan::rr_raw`] is set): [`ON`] while
//! the last upscaler dispatch was Ray Reconstruction's, 0 while it was Super
//! Resolution's or Ray Reconstruction is not the upscaler. What the programs
//! do with it is in their rules (`crates/larp-shader`, "Raw reflections",
//! built by the R13 shader track): a pixel that has a ray of its own this
//! frame keeps that ray's colour and hit distance with no neighbour's mixed
//! in. With the word 0 they compute what they did before.
//!
//! The resolve has a rule of its own (given [`ON`], it mixes no earlier frame
//! in), but it is given 0 whoever takes the frames ([`RUNS_RAW`]): with [`ON`]
//! a pixel's reflection was its one ray of the frame alone, and rippled
//! puddles shimmered as the view moved (Fidelity's run of December 15). The
//! resolve's blend carries the earlier frames' rays along as the view moves.
//!
//! What stays the title's:
//! - a pixel the title traced no ray for this frame (the filter's packed
//!   word, bit 29) is still filled from its neighbours' rays;
//! - the resolve's blend with the earlier frames;
//! - the glass and water reflections' resolve (`TemporalResolve1_Alpha`).
//!
//! Cost: nothing for any other program. Whether a stage reads the word is
//! settled once, when its host pipeline is made ([`plan`]); a bind of one of
//! the three reads two atomics. A translation made without the rules (no
//! rules in this build's `larp-shader`, or a cache from before them) reads no
//! dword 6, gets nothing written and runs exactly as before.
//!
//! `LARP_RR_RAW_REFLECTIONS` (default on): `0`/`off` gives every translation
//! that reads the word 0, so the title's denoising stays for an A/B test
//! (never the title's root constant there: the rules shift by it).

use std::sync::OnceLock;
use std::sync::atomic::{AtomicBool, AtomicU64, Ordering::Relaxed};

use larp_shader::RootType;
use larp_shader::emit::UserData;

/// The programs, sorted: `SpatialFilter_Std`, the opaque temporal resolve
/// ([`crate::rrhit::RESOLVE`]) and `SpatialFilter`.
pub(crate) const PROGRAMS: [&str; 3] = ["63381c3250b287fa", "71883e40620a567a", "ff6fdf23ce0b9048"];
/// What the log calls them.
const NAMES: [&str; 3] = ["SpatialFilter_Std", "TemporalResolve2_Opaque_FrameStatistics", "SpatialFilter"];
/// Whether each of [`PROGRAMS`] runs without the title's denoising while Ray
/// Reconstruction takes the frames. The two filters do. The resolve is given
/// 0 and keeps the title's blend with the earlier frames (the module's
/// notes); it stays in the list because its rule reads the dword, which
/// then holds 0 and not the title's argument.
const RUNS_RAW: [bool; 3] = [true, false, true];

/// The user-data dword the word is written at. The three programs' root
/// signature has four root constants there (root parameter 2, dwords 6 to 9)
/// that no build of them reads; their rules read the first, from the register
/// the console has it in as a program is entered (`s6`).
pub(crate) const DWORD: u32 = 6;

/// The word while Ray Reconstruction takes the frames. The rules shift by it:
/// a sample count or a weight shifted right by 31 is 0, and by 0 is itself.
pub(crate) const ON: u32 = 31;

/// The last upscaler dispatch was Ray Reconstruction's.
static TAKES: AtomicBool = AtomicBool::new(false);
/// Binds of the three programs given [`ON`], and given 0 while Ray
/// Reconstruction was the upscaler.
pub(crate) static RAW: AtomicU64 = AtomicU64::new(0);
pub(crate) static FILTERED: AtomicU64 = AtomicU64::new(0);
/// Host pipelines made of one of the three whose translation does not read
/// the word (made without the rules).
pub(crate) static UNREAD: AtomicU64 = AtomicU64::new(0);

/// `LARP_RR_RAW_REFLECTIONS`'s value: unset, blank, `1`/`on` on; `0`/`off`
/// off; anything else not known is refused (the caller keeps it on).
fn parse_enabled(value: Option<&str>) -> Result<bool, String> {
    match value.map(|v| v.trim().to_ascii_lowercase()).as_deref() {
        None | Some("" | "1" | "on" | "true" | "yes") => Ok(true),
        Some("0" | "off" | "false" | "no") => Ok(false),
        Some(other) => Err(other.to_owned()),
    }
}

/// `LARP_RR_RAW_REFLECTIONS`, read once.
pub(crate) fn enabled() -> bool {
    static ON: OnceLock<bool> = OnceLock::new();
    *ON.get_or_init(|| {
        let on = parse_enabled(std::env::var("LARP_RR_RAW_REFLECTIONS").ok().as_deref()).unwrap_or_else(|v| {
            tracing::warn!("LARP_RR_RAW_REFLECTIONS=\"{v}\" is not on or off: on");
            true
        });
        if !on {
            tracing::info!(
                "Ray Reconstruction: raw reflections off (LARP_RR_RAW_REFLECTIONS=0): the title's reflection \
                 denoising stays while Ray Reconstruction takes the frames"
            );
        }
        on
    })
}

/// An upscaler dispatch was recorded (`crate::dlss`): by Ray
/// Reconstruction, or by Super Resolution in its place.
pub(crate) fn upscaled(by_ray_reconstruction: bool) {
    TAKES.store(by_ray_reconstruction, Relaxed);
}

/// The word: [`ON`] where raw reflections are on, Ray Reconstruction is the
/// upscaler and took the last upscaler dispatch.
fn value(enabled: bool, watching: bool, takes: bool) -> u32 {
    if enabled && watching && takes { ON } else { 0 }
}

/// The word program `program` of [`PROGRAMS`] is given: [`value`] where it
/// runs raw ([`RUNS_RAW`]), else 0, by which its rule shifts nothing.
fn given(program: usize, enabled: bool, watching: bool, takes: bool) -> u32 {
    if RUNS_RAW[program] { value(enabled, watching, takes) } else { 0 }
}

/// Program `hash`'s place in [`PROGRAMS`].
pub(crate) fn program_of(hash: &str) -> Option<usize> {
    PROGRAMS.binary_search(&hash).ok()
}

/// The user-data entry a translation reads the word from: dword [`DWORD`] as
/// the console has it (`sparse`), of a root constant. `index` is where the
/// bind writes it.
fn reads(user_data: &[UserData]) -> Option<&UserData> {
    user_data.iter().find(|u| u.sparse == DWORD && u.root == RootType::Constants)
}

/// For a stage of program `hash` whose translation reads `user_data`, when
/// its host pipeline is made: `(program, user-data index)` where the bind
/// writes the word, if it is one of the three and its translation has the
/// rules. Counted and said once a program where one of the three has not.
pub(crate) fn plan(hash: &str, user_data: &[UserData]) -> Option<(u8, u32)> {
    let program = program_of(hash)?;
    match reads(user_data) {
        Some(u) => {
            if RUNS_RAW[program] {
                RULES.store(true, Relaxed);
            }
            Some((program as u8, u.index))
        }
        None => {
            // A translation made without the rules: no rules in this build, another build's code
            // (the rules go by the code's length and FNV), or a translation cache that was not
            // made again. The title's denoising stays for it; the resolve loses nothing either way.
            UNREAD.fetch_add(1, Relaxed);
            static SAID: [AtomicBool; 3] = [const { AtomicBool::new(false) }; 3];
            if RUNS_RAW[program] && !SAID[program].swap(true, Relaxed) {
                tracing::info!(
                    "Ray Reconstruction: raw reflections: {} ({hash}) is translated without its rule, so its part of \
                     the title's denoising stays",
                    NAMES[program]
                );
            }
            None
        }
    }
}

/// A filter's translation with the rules was made into a host pipeline: the filters can run raw.
static RULES: AtomicBool = AtomicBool::new(false);

/// Whether the reflections' hit distance the title's resolve reads this frame was written by
/// filters given [`ON`] ([`word`]), so that its sign tells a ray measured this frame (below 0)
/// from one borrowed from neighbours (above 0): asked by the guide decode
/// (`crate::rrdecode`) before this frame's upscaler dispatch is recorded, so [`TAKES`] is still
/// the last frame's, the one the filters of this frame were given.
pub(crate) fn signs_now() -> bool {
    signs(enabled(), RULES.load(Relaxed), crate::dlss::rr_active(), TAKES.load(Relaxed))
}

fn signs(enabled: bool, rules: bool, watching: bool, takes: bool) -> bool {
    rules && value(enabled, watching, takes) == ON
}

/// The word a bind of program `program` ([`plan`]) writes now.
pub(crate) fn word(program: u8) -> u32 {
    let program = usize::from(program).min(PROGRAMS.len() - 1);
    let watching = crate::dlss::rr_active();
    let takes = TAKES.load(Relaxed);
    let word = given(program, enabled(), watching, takes);
    if word == ON {
        RAW.fetch_add(1, Relaxed);
        static SAID: [AtomicBool; 3] = [const { AtomicBool::new(false) }; 3];
        if !SAID[program].swap(true, Relaxed) {
            tracing::info!(
                "Ray Reconstruction: raw reflections: {} ({}) runs without the title's denoising while Ray \
                 Reconstruction takes the frames",
                NAMES[program],
                PROGRAMS[program]
            );
        }
    } else if watching {
        FILTERED.fetch_add(1, Relaxed);
    }
    word
}

#[cfg(test)]
mod tests {
    use super::*;

    /// The user data the three programs' translations read with their rules:
    /// two tables, the word and the first group's number.
    fn with_the_rules() -> Vec<UserData> {
        let u = |index, slot, root, sparse| UserData { index, slot, root, dword: 0, sparse };
        vec![
            u(4, 0, RootType::Table, 4),
            u(5, 1, RootType::Table, 5),
            u(DWORD, 2, RootType::Constants, DWORD),
            u(10, 0, RootType::Other(larp_shader::emit::USER_GROUP_BASE), 10),
        ]
    }

    #[test]
    fn the_programs_are_sorted_and_the_resolve_is_rrhits() {
        // `program_of` finds a program by binary search.
        assert!(PROGRAMS.windows(2).all(|w| w[0] < w[1]));
        assert!(
            PROGRAMS
                .iter()
                .all(|p| p.len() == 16 && p.bytes().all(|b| b.is_ascii_digit() || (b'a'..=b'f').contains(&b)))
        );
        // The resolve is the one the hit distance is taken at.
        assert_eq!(PROGRAMS[1], crate::rrhit::RESOLVE);
        assert_eq!(NAMES.len(), PROGRAMS.len());
        assert_eq!(RUNS_RAW.len(), PROGRAMS.len());
    }

    #[test]
    fn only_the_three_programs_are_planned() {
        let user_data = with_the_rules();
        for (at, p) in PROGRAMS.iter().enumerate() {
            assert_eq!(plan(p, &user_data), Some((at as u8, DWORD)), "{p}");
        }
        // The glass and water reflections' resolve, a hash between two of the list's, one before and one after
        // them all.
        for other in ["34992f2b65a789a5", "63381c3250b287fb", "0000000000000000", "ffffffffffffffff", ""] {
            assert_eq!(plan(other, &user_data), None, "{other}");
        }
    }

    #[test]
    fn a_translation_without_the_rules_gets_nothing_written() {
        // It reads no dword 6, so nothing is written there for it: the title's root constants are as they were.
        let mut user_data = with_the_rules();
        user_data.retain(|u| u.sparse != DWORD);
        assert!(reads(&user_data).is_none());
        for p in PROGRAMS {
            assert_eq!(plan(p, &user_data), None, "{p}");
        }
        assert_eq!(plan(PROGRAMS[0], &[]), None);
        // Dword 6 read as a table is not the word's.
        let mut tabled = with_the_rules();
        tabled[2].root = RootType::Table;
        assert_eq!(plan(PROGRAMS[0], &tabled), None);
    }

    #[test]
    fn the_word_goes_where_the_translation_keeps_dword_6() {
        // Packed user data (a dense layout): the console's dword 6 at another place of ours.
        let mut packed = with_the_rules();
        packed[2].index = 1;
        assert_eq!(plan(PROGRAMS[2], &packed), Some((2, 1)));
    }

    #[test]
    fn the_word_is_on_only_where_enabled_watched_and_rr_took_the_last_frame() {
        assert_eq!(value(true, true, true), ON);
        for (enabled, watching, takes) in [
            (true, true, false),
            (true, false, true),
            (true, false, false),
            (false, true, true),
            (false, true, false),
            (false, false, true),
            (false, false, false),
        ] {
            assert_eq!(value(enabled, watching, takes), 0, "{enabled} {watching} {takes}");
        }
    }

    #[test]
    fn the_word_is_0_while_ray_reconstruction_is_not_the_upscaler() {
        // No test makes Ray Reconstruction the upscaler: the programs find 0 and compute what they did before,
        // whatever the last dispatch was.
        assert!(!crate::dlss::rr_active());
        for takes in [false, true] {
            upscaled(takes);
            for program in 0..PROGRAMS.len() as u8 {
                assert_eq!(word(program), 0, "{program}");
            }
        }
        upscaled(false);
    }

    #[test]
    fn the_filters_run_raw_and_the_resolve_keeps_the_titles_blend_whoever_takes_the_frames() {
        for (program, hash) in PROGRAMS.iter().enumerate() {
            let resolve = *hash == crate::rrhit::RESOLVE;
            assert_eq!(RUNS_RAW[program], !resolve, "{hash}");
            for (watching, takes) in [(false, false), (false, true), (true, false), (true, true)] {
                let want = if resolve { 0 } else { value(true, watching, takes) };
                assert_eq!(given(program, true, watching, takes), want, "{hash} {watching} {takes}");
                // The switch off: 0 for all of them, whoever takes the frames.
                assert_eq!(given(program, false, watching, takes), 0, "{hash} {watching} {takes}");
            }
        }
        // While Ray Reconstruction takes the frames: the filters ON, the resolve 0.
        assert_eq!([0, 1, 2].map(|p| given(p, true, true, true)), [ON, 0, ON]);
    }

    #[test]
    fn the_resolves_weight_shifted_by_what_it_is_given_is_the_titles() {
        // Its rule shifts its weight `w` (0.25 to 0.98, a float) right by the word: by what the resolve is
        // given, whoever takes the frames, `w` is unchanged.
        let resolve = program_of(crate::rrhit::RESOLVE).unwrap();
        for (watching, takes) in [(false, false), (false, true), (true, false), (true, true)] {
            let word = given(resolve, true, watching, takes);
            for weight in [0.25f32, 0.5, 0.75, 0.9375, 0.98] {
                assert_eq!(f32::from_bits(weight.to_bits() >> (word & 31)), weight, "{watching} {takes}");
            }
        }
        // And the filters' sample count is emptied while Ray Reconstruction takes the frames.
        for filter in [0, 2] {
            assert_eq!(16u32 >> (given(filter, true, true, true) & 31), 0);
            assert_eq!(16u32 >> (given(filter, true, true, false) & 31), 16);
        }
    }

    #[test]
    fn a_shift_by_the_word_empties_a_count_and_a_weight() {
        // What the rules do with it (`v_lshrrev_b32 v, s, v`: `v >> (s & 31)`).
        let shifted = |v: u32, word: u32| v >> (word & 31);
        for count in [0u32, 1, 2, 16, 64, 4096] {
            assert_eq!(shifted(count, ON), 0);
            assert_eq!(shifted(count, 0), count);
        }
        for weight in [0.25f32, 0.5, 0.9375, 0.98, 1.0] {
            assert_eq!(f32::from_bits(shifted(weight.to_bits(), ON)), 0.0);
            assert_eq!(f32::from_bits(shifted(weight.to_bits(), 0)), weight);
        }
    }

    #[test]
    fn the_signs_mean_measured_or_borrowed_only_while_the_filters_had_the_rules_and_the_word() {
        assert!(signs(true, true, true, true));
        for (enabled, rules, watching, takes) in [
            (false, true, true, true),
            (true, false, true, true),
            (true, true, false, true),
            (true, true, true, false),
        ] {
            assert!(!signs(enabled, rules, watching, takes), "{enabled} {rules} {watching} {takes}");
        }
        // No test makes Ray Reconstruction the upscaler.
        assert!(!signs_now());
    }

    #[test]
    fn the_switch_is_on_unless_asked_off() {
        for on in [None, Some(""), Some(" "), Some("1"), Some("on"), Some(" ON "), Some("true")] {
            assert_eq!(parse_enabled(on), Ok(true), "{on:?}");
        }
        for off in [Some("0"), Some("off"), Some(" OFF\r\n"), Some("false"), Some("no")] {
            assert_eq!(parse_enabled(off), Ok(false), "{off:?}");
        }
        assert_eq!(parse_enabled(Some("raw")), Err("raw".to_owned()));
    }
}
