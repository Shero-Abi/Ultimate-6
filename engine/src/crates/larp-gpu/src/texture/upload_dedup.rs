//! Uploads into title texture objects' host copies (`crate::texevents`
//! `take_objects`, recorded by `Host::object_send`, card zone "layer: uploads
//! into texture objects"). One list per submission copies every waiting
//! upload in event order, each copy a whole subresource (its footprint from
//! `GetCopyableFootprints` of the host texture, no source box), between one
//! barrier into the copy layout and one out of it. Nothing reads in between.
//! A copy into a subresource that a later copy of the same list writes again
//! is overwritten unread. It can be left out, and the result stays bit for
//! bit the same.
//! The upload memory is still held until the submission finished (every
//! `ObjectUpload` stays in the batch, only its dead copies go).
//!
//! A copy writes the region its footprint names from the subresource's
//! origin (no box): it is left out only where the later copy's footprint
//! covers it, of the same format and at least as wide, high and deep
//! ([`covers`]); copies of one texture from shapes of different size stay.
//!
//! Opt-in by `LARP_U6_OBJECT_UPLOAD_DEDUP` (`1`, `on`, `true`); `count`
//! keeps every copy and counts the dead ones. Counts go to an INFO line
//! every 5 seconds.

use std::collections::HashMap;
use std::sync::OnceLock;
use std::sync::atomic::{AtomicU64, Ordering::Relaxed};

/// What `LARP_U6_OBJECT_UPLOAD_DEDUP` asks for.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub(crate) enum Mode {
    Off,
    Count,
    On,
}

pub(crate) fn parse_mode(value: Option<&str>) -> Mode {
    match value.map(str::trim) {
        Some(v) if v.eq_ignore_ascii_case("count") => Mode::Count,
        Some(v)
            if v == "0"
                || v.eq_ignore_ascii_case("off")
                || v.eq_ignore_ascii_case("false")
                || v.eq_ignore_ascii_case("no") =>
        {
            Mode::Off
        }
        _ => Mode::On,
    }
}

pub(crate) fn mode() -> Mode {
    static MODE: OnceLock<Mode> = OnceLock::new();
    *MODE.get_or_init(|| {
        let mode = parse_mode(std::env::var("LARP_U6_OBJECT_UPLOAD_DEDUP").ok().as_deref());
        tracing::info!(
            ?mode,
            "texture objects: leave out upload copies a later copy of the same list overwrites (LARP_U6_OBJECT_UPLOAD_DEDUP, default on, =0 disables)"
        );
        mode
    })
}

/// What a copy's footprint writes from the subresource's origin: width,
/// height, depth, format.
pub(crate) type Extent = [u32; 4];

/// Whether a copy of extent `later` writes every texel a copy of extent
/// `earlier` writes (both from the origin, no box).
pub(crate) fn covers(later: Extent, earlier: Extent) -> bool {
    later[3] == earlier[3] && later[0] >= earlier[0] && later[1] >= earlier[1] && later[2] >= earlier[2]
}

/// Traverse the batch from newest to oldest without cloning any copies.
/// One scratch mask is shared by all uploads. Keep the upload buffers and
/// preserve relative order even when a subresource occurs twice in one upload.
/// A copy goes only where the newest copy of its texture and subresource
/// covers it ([`covers`]).
pub(crate) fn apply<'a, F: 'a>(
    mode: Mode,
    uploads: impl DoubleEndedIterator<Item = (usize, &'a mut Vec<(u32, F)>)> + ExactSizeIterator,
    size: impl Fn(&F) -> u64,
    extent: impl Fn(&F) -> Extent,
) -> (u64, u64) {
    if mode == Mode::Off || uploads.len() < 2 {
        return (0, 0);
    }
    let mut later: HashMap<(usize, u32), Extent> = HashMap::with_capacity(uploads.len());
    let mut mask = Vec::new();
    let (mut dead, mut bytes) = (0u64, 0u64);
    for (texture, copies) in uploads.rev() {
        let before = dead;
        mask.clear();
        for (sub, footprint) in copies.iter().rev() {
            let mine = extent(footprint);
            let keep = match later.get(&(texture, *sub)) {
                Some(&newest) => !covers(newest, mine),
                None => {
                    later.insert((texture, *sub), mine);
                    true
                }
            };
            if !keep {
                dead += 1;
                bytes += size(footprint);
            }
            if mode == Mode::On {
                mask.push(keep);
            }
        }
        if dead != before && mode == Mode::On {
            copies.retain(|_| mask.pop().expect("one live bit per copy"));
        }
    }
    BATCHES.fetch_add(1, Relaxed);
    DEAD.fetch_add(dead, Relaxed);
    DEAD_BYTES.fetch_add(bytes, Relaxed);
    report_maybe(mode);
    (dead, bytes)
}

static BATCHES: AtomicU64 = AtomicU64::new(0);
static DEAD: AtomicU64 = AtomicU64::new(0);
static DEAD_BYTES: AtomicU64 = AtomicU64::new(0);
static LAST_LINE_MS: AtomicU64 = AtomicU64::new(0);

fn report_maybe(mode: Mode) {
    static START: OnceLock<std::time::Instant> = OnceLock::new();
    let now = START.get_or_init(std::time::Instant::now).elapsed().as_millis() as u64;
    let last = LAST_LINE_MS.load(Relaxed);
    if now < last + 5000 || LAST_LINE_MS.compare_exchange(last, now, Relaxed, Relaxed).is_err() {
        return;
    }
    tracing::info!(
        ?mode,
        batches = BATCHES.swap(0, Relaxed),
        dead_copies = DEAD.swap(0, Relaxed),
        dead_bytes = DEAD_BYTES.swap(0, Relaxed),
        "texture objects: upload batches of more than one upload in the last 5 s, and copies a later copy overwrote \
         (left out with LARP_U6_OBJECT_UPLOAD_DEDUP=1)"
    );
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn mode_is_on_unless_disabled() {
        assert_eq!(parse_mode(None), Mode::On);
        assert_eq!(parse_mode(Some("0")), Mode::Off);
        assert_eq!(parse_mode(Some("off")), Mode::Off);
        assert_eq!(parse_mode(Some("1")), Mode::On);
        assert_eq!(parse_mode(Some("count")), Mode::Count);
    }

    #[test]
    fn leaving_dead_copies_out_never_changes_a_byte() {
        let mut x = 0x9e37_79b9_7f4a_7c15u64;
        let mut next = |n: u64| {
            x ^= x << 13;
            x ^= x >> 7;
            x ^= x << 17;
            x % n
        };
        let mut dead_total = 0;
        for _ in 0..20_000 {
            let mut uploads = Vec::new();
            let mut expected = std::collections::BTreeMap::new();
            let mut value = 0u32;
            for _ in 0..2 + next(8) {
                let key = next(6) as usize;
                let mut copies = Vec::new();
                for _ in 0..next(7) {
                    value += 1;
                    let sub = next(4) as u32;
                    copies.push((sub, value));
                    expected.insert((key, sub), value);
                }
                uploads.push((key, copies));
            }
            let unchanged = uploads.clone();
            let count = apply(Mode::Count, uploads.iter_mut().map(|(k, c)| (*k, c)), |_| 8, |_| [4, 4, 1, 28]);
            assert_eq!(uploads, unchanged);
            let actual = apply(Mode::On, uploads.iter_mut().map(|(k, c)| (*k, c)), |_| 8, |_| [4, 4, 1, 28]);
            assert_eq!(count, actual);
            let gone = u64::from(value) - expected.len() as u64;
            assert_eq!(actual, (gone, gone * 8));
            dead_total += gone;
            let mut seen = std::collections::BTreeMap::new();
            for (key, copies) in uploads {
                assert!(copies.windows(2).all(|c| c[0].1 < c[1].1));
                for (sub, v) in copies {
                    assert_eq!(seen.insert((key, sub), v), None);
                }
            }
            assert_eq!(seen, expected);
        }
        assert!(dead_total > 1000);
    }

    /// A later copy of a smaller footprint (another shape of the texture),
    /// or of another format, does not cover an earlier one: both stay. A
    /// larger one does.
    #[test]
    fn only_a_covering_later_copy_leaves_an_earlier_out() {
        // (sub, (width, height, depth, format))
        let shapes = |w: u32, h: u32, f: u32| (0u32, (w, h, 1u32, f));
        let mut uploads = vec![(1usize, vec![shapes(64, 64, 28)]), (1, vec![shapes(32, 32, 28)])];
        let ext = |&(w, h, d, f): &(u32, u32, u32, u32)| [w, h, d, f];
        assert_eq!(apply(Mode::On, uploads.iter_mut().map(|(k, c)| (*k, c)), |_| 1, ext), (0, 0), "smaller later");
        assert_eq!(uploads[0].1.len(), 1);
        let mut uploads = vec![(1usize, vec![shapes(64, 64, 28)]), (1, vec![shapes(64, 64, 87)])];
        assert_eq!(apply(Mode::On, uploads.iter_mut().map(|(k, c)| (*k, c)), |_| 1, ext), (0, 0), "another format");
        let mut uploads = vec![(1usize, vec![shapes(32, 32, 28)]), (1, vec![shapes(64, 64, 28)])];
        assert_eq!(apply(Mode::On, uploads.iter_mut().map(|(k, c)| (*k, c)), |_| 1, ext), (1, 1), "larger later");
        assert!(uploads[0].1.is_empty());
        assert!(covers([8, 8, 2, 1], [8, 4, 1, 1]));
        assert!(!covers([8, 8, 1, 1], [8, 8, 2, 1]));
    }

    #[test]
    fn disabled_and_single_upload_keep_all_copies() {
        let mut copies = [vec![(0u32, 1u64), (0, 2)], vec![(0, 3)]];
        let original = copies.clone();
        assert_eq!(apply(Mode::Off, copies.iter_mut().map(|c| (1, c)), |_| panic!(), |_| panic!()), (0, 0));
        assert_eq!(apply(Mode::On, copies[..1].iter_mut().map(|c| (1, c)), |_| panic!(), |_| panic!()), (0, 0));
        assert_eq!(copies, original);
        assert_eq!(apply(Mode::On, copies.iter_mut().map(|c| (1, c)), |&n| n, |_| [8, 8, 1, 28]), (2, 3));
        assert!(copies[0].is_empty());
        assert_eq!(copies[1], vec![(0, 3)]);
    }
}
