//! The raw reflections' table (`by_hash/rr_raw.rs`, U6 R13 from Fidelity): when it applies and
//! where its rules stand among the others of a program. Both settings are exercised through the
//! thread's override, without the environment of other tests.
use super::{
    CODE, Code, Feed, RR_RAW, RR_RAW_PROGRAMS, code_rules_for, feed_code, rr_raw_reflections, rr_raw_requested,
    with_rr_raw_reflections,
};

/// A rule by what it is (a `const` table's items have no one address).
fn same(a: &Code, b: &Code) -> bool {
    (a.len, a.fnv, a.from, a.to, a.words, a.every_host) == (b.len, b.fnv, b.from, b.to, b.words, b.every_host)
}

const STD: (usize, u64) = (5504, 0x5760_82ff_a6c8_171c);
const FULL: (usize, u64) = (14336, 0x0af3_8db4_05c5_9ec3);

#[test]
fn on_unless_switched_off() {
    for value in [None, Some(""), Some("1"), Some("on"), Some("yes")] {
        assert!(rr_raw_requested(value), "{value:?}");
    }
    for value in [Some("0"), Some("off"), Some("OFF"), Some(" false "), Some("no")] {
        assert!(!rr_raw_requested(value), "{value:?}");
    }
    assert!(with_rr_raw_reflections(true, rr_raw_reflections));
    assert!(!with_rr_raw_reflections(false, rr_raw_reflections));
}

#[test]
fn only_the_two_filters_have_rules_and_each_has_seven() {
    for r in RR_RAW {
        assert!([STD, FULL].contains(&(r.len, r.fnv)), "{:#x}", r.fnv);
        assert!(r.every_host);
        assert_eq!(r.to - r.from, 4 * r.words.len(), "{:#x} at {:#x}: nothing but its words", r.fnv, r.from);
    }
    for (len, fnv) in [STD, FULL] {
        assert_eq!(RR_RAW.iter().filter(|r| (r.len, r.fnv) == (len, fnv)).count(), 7);
    }
    assert_eq!(RR_RAW_PROGRAMS.len(), 2);
}

#[test]
fn the_rules_follow_code_and_go_with_the_switch() {
    for (len, fnv) in [STD, FULL] {
        let code: Vec<&Code> = CODE.iter().filter(|r| (r.len, r.fnv) == (len, fnv)).collect();
        let on: Vec<&Code> = with_rr_raw_reflections(true, || code_rules_for(len, fnv).collect());
        let off: Vec<&Code> = with_rr_raw_reflections(false, || code_rules_for(len, fnv).collect());
        // Off: the program's rules are CODE's, as before.
        assert_eq!(off.len(), code.len());
        assert!(off.iter().zip(&code).all(|(a, b)| same(a, b)));
        // On: CODE's first, then the table's seven, in its order (the tiles' rule of the head is
        // CODE's, and the word and the mask lie in its padding: rules are written in order).
        assert_eq!(on.len(), code.len() + 7);
        assert!(on[..code.len()].iter().zip(&code).all(|(a, b)| same(a, b)));
        assert!(on[code.len()..].iter().zip(RR_RAW.iter().filter(|t| (t.len, t.fnv) == (len, fnv))).all(|(a, b)| same(a, b)));
        let head = code.iter().find(|r| r.from == 0).expect("the tiles' rule of the head");
        assert_eq!((head.to, head.words.len()), (0x28, 7));
        // The cache key of the program's code follows the switch.
        let key = |on: bool| {
            with_rr_raw_reflections(on, || {
                let mut f = Feed(blake3::Hasher::new());
                assert!(feed_code(&mut f, len, fnv));
                *f.0.finalize().as_bytes()
            })
        };
        assert_ne!(key(true), key(false));
    }
    // Other programs: nothing changes.
    let other: Vec<&Code> = with_rr_raw_reflections(true, || code_rules_for(8512, 0x425f_4f8e_ab8c_7578).collect());
    let other_off: Vec<&Code> = with_rr_raw_reflections(false, || code_rules_for(8512, 0x425f_4f8e_ab8c_7578).collect());
    assert_eq!(other.len(), other_off.len());
}
