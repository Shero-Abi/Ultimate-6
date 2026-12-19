//! The reflections' two spatial filters while DLSS Ray Reconstruction takes the frames, by the
//! rules of `by_hash/rr_raw.rs` (U6 R13, ported from Fidelity's `reflection_raw.rs` and
//! `reflection_hit_sign.rs`).
//!
//! The layer writes a word at user-data dword 6 of the two programs, which is `s6` as a program
//! is entered: 31 while Ray Reconstruction takes the frames, 0 otherwise. The rules keep it in
//! `s97` and shift a thread's count of its neighbours' samples right by it, where only the
//! pixels with a ray of their own are in EXEC: by 31 it is 0, and such a pixel takes its own ray
//! alone, the title's path where the filter's radius is under a texel. By 0 the count is the
//! title's. The hit sign's rules (`s[100:101]`, `s100`, the mark `v56` [`v66`]) keep the sign of
//! the stored hit distance the title's while the word is 0, and make it say "a ray's own" while
//! it is 31.
//!
//! The rules are read from the text of the data files, in the order `by_hash` applies them:
//! `code.rs` (`CODE`), then `rr_raw.rs` (`RR_RAW`). The same layout as `code.rs` is assumed
//! (`Code {`, `fnv: 0x..,`, `from: 0x..,` and `to: 0x..,` each on one line, `words: &[` closed
//! by `]` outside comments). What a rule replaces is held here as the title's words, read from
//! the title's own code (the corpus of December 13, 2026; `r13_fidelity_corpus.rs`
//! `r13_corpus_dump` prints them).
//!
//! Here, not in `src/`: a test in the translator's sources would change the key of every kept
//! translation (`larp_shader::sources`).

use std::collections::HashMap;
use std::path::Path;

const STD: &str = "0x5760_82ff_a6c8_171c"; // 63381c3250b287fa, SpatialFilter_Std
const FULL: &str = "0x0af3_8db4_05c5_9ec3"; // ff6fdf23ce0b9048, SpatialFilter
const OPAQUE: &str = "0x425f_4f8e_ab8c_7578"; // 71883e40620a567a, the opaque temporal resolve

/// The word while Ray Reconstruction takes the frames.
const ON: u32 = 31;

const S_NOP: u32 = 0xBF80_0000;
const V_NOP: u32 = 0x7E00_0000;

/// A rule: its place among all rules in the order they are applied, its table, the bytes it
/// replaces and its words.
struct Rule {
    nth: usize,
    raw_table: bool,
    from: usize,
    to: usize,
    words: Vec<u32>,
}

impl Rule {
    fn text(&self) -> Vec<String> {
        text_at(self.from, &self.words)
    }

    /// The raw reflections' word or its shift: it names `s97`.
    fn raw(&self) -> bool {
        self.text().iter().any(|t| t.contains("s97"))
    }

    /// The hit sign's: it names the mask or a mark.
    fn of_the_sign(&self) -> bool {
        self.text().iter().any(|t| ["s[100:101]", "s100", "v56", "v66"].iter().any(|r| t.contains(r)))
    }
}

fn table(name: &str) -> String {
    let path = Path::new(env!("CARGO_MANIFEST_DIR")).join("src/emit/by_hash").join(name);
    std::fs::read_to_string(path).unwrap()
}

/// The rules of `code.rs` then `rr_raw.rs` whose `fnv` is `fnv`, in the order applied.
fn rules(fnv: &str) -> Vec<Rule> {
    let field = |rule: &str, name: &str| {
        let value = rule.split(&format!("{name}: 0x")).nth(1).unwrap().split(',').next().unwrap();
        usize::from_str_radix(&value.replace('_', ""), 16).unwrap()
    };
    let mut rules = Vec::new();
    let mut nth = 0;
    for (raw_table, text) in [(false, table("code.rs")), (true, table("rr_raw.rs"))] {
        for rule in text.split("Code {").skip(1) {
            nth += 1;
            if !rule.contains(&format!("fnv: {fnv},")) {
                continue;
            }
            let mut words = Vec::new();
            let list = rule.split("words: &[").nth(1).unwrap();
            for line in list.lines().map(|l| l.split("//").next().unwrap().trim()) {
                let (line, end) = match line.split_once(']') {
                    Some((line, _)) => (line, true),
                    None => (line, false),
                };
                for word in line.split(',').map(str::trim).filter(|w| !w.is_empty()) {
                    let hex = word.trim_start_matches("0x").replace('_', "");
                    words.push(u32::from_str_radix(&hex, 16).unwrap());
                }
                if end {
                    break;
                }
            }
            rules.push(Rule { nth, raw_table, from: field(rule, "from"), to: field(rule, "to"), words });
        }
    }
    assert!(!rules.is_empty(), "no rule with fnv {fnv}");
    rules
}

/// The raw reflections' two rules of a filter, in the order applied: the word, the shift.
fn raw_rules(fnv: &str) -> [Rule; 2] {
    let raw: Vec<Rule> = rules(fnv).into_iter().filter(Rule::raw).collect();
    raw.try_into().unwrap_or_else(|r: Vec<Rule>| panic!("{fnv}: {} rules name s97", r.len()))
}

/// The hit sign's five rules of a filter, in the order applied: the mask, the mark at each
/// pixel, the mark of a ray's own, the flag, the fill.
fn sign_rules(fnv: &str) -> [Rule; 5] {
    let sign: Vec<Rule> = rules(fnv).into_iter().filter(Rule::of_the_sign).collect();
    sign.try_into().unwrap_or_else(|r: Vec<Rule>| panic!("{fnv}: {} rules of the sign", r.len()))
}

/// `words`, which start at `at` in their program, in SP3 syntax (the programs are of 64-lane
/// waves), with a branch as its name and its target's place in the program.
fn text_at(at: usize, words: &[u32]) -> Vec<String> {
    let own = |w: u32| matches!(w >> 16, 0xBF81 | 0xBF82 | 0xBF84 | 0xBF85 | 0xBF88);
    let plain: Vec<u32> = words.iter().map(|&w| if own(w) { S_NOP } else { w }).collect();
    let mut bytes: Vec<u8> = plain.iter().flat_map(|w| w.to_le_bytes()).collect();
    bytes.extend(0xBF81_0000u32.to_le_bytes());
    let insts = larp_shader::gfx10::decode(&bytes).unwrap();
    let mut out: Vec<String> = insts[..insts.len() - 1].iter().map(|i| i.text(true)).collect();
    if words.iter().any(|&w| own(w)) {
        assert_eq!(out.len(), words.len(), "a branch among instructions of two words");
        for (k, &w) in words.iter().enumerate().filter(|(_, w)| own(**w)) {
            let to = (at + 4 * k + 4).wrapping_add_signed(4 * isize::from(w as u16 as i16));
            out[k] = match w >> 16 {
                0xBF81 => "s_endpgm".to_owned(),
                0xBF82 => format!("s_branch {to:#x}"),
                0xBF84 => format!("s_cbranch_scc0 {to:#x}"),
                0xBF85 => format!("s_cbranch_scc1 {to:#x}"),
                _ => format!("s_cbranch_execz {to:#x}"),
            };
        }
    }
    out
}

fn shifted(value: u32, word: u32) -> u32 {
    value >> (word & 31)
}

#[test]
fn each_filter_keeps_the_word_before_anything_writes_s6() {
    for fnv in [STD, FULL] {
        let [keep, _] = raw_rules(fnv);
        assert!(keep.raw_table, "{fnv}: the word's rule is RR_RAW's");
        assert_eq!((keep.from, keep.to), (0x1c, 0x20), "{fnv}");
        assert_eq!(keep.text(), ["s_mov_b32 s97, s6"], "{fnv}");
        assert_eq!(keep.words[0], 0xBEE1_0306, "{fnv}: `s6` is user-data dword 6");
        // The tiles' rule of the head (`code.rs`): 0x0..0x28, its words take 0x0..0x1c. Rules
        // are written in order, each with `s_nop` after its words, so the word's rule comes later.
        let all = rules(fnv);
        let head = all.iter().find(|r| r.from == 0).unwrap();
        assert!(!head.raw_table, "{fnv}");
        assert_eq!((head.from, head.to, head.words.len()), (0x0, 0x28, 7), "{fnv}");
        assert!(head.from + 4 * head.words.len() <= keep.from && keep.to <= head.to, "{fnv}");
        assert!(head.nth < keep.nth, "{fnv}: the word's rule before the head's");
        // Once a group: the passes' loop comes back in behind it (0x28).
        let back: Vec<String> = all.iter().flat_map(Rule::text).filter(|t| t.starts_with("s_branch 0x28")).collect();
        assert_eq!(back.len(), 1, "{fnv}");
    }
}

#[test]
fn the_resolve_keeps_u6s_own_history_rule() {
    // U6 gives the opaque temporal resolve no raw reflections' rule (`rr_raw.rs` says why):
    // `LARP_RR_RT_BLEND` finds its history weight by the 0.25 literal of `FMax(0.25, x)`.
    assert!(rules(OPAQUE).iter().all(|r| !r.raw_table && !r.raw()));
    assert!(!table("rr_raw.rs").contains(&format!("fnv: {OPAQUE},")));
}

#[test]
fn only_these_rules_name_the_words_registers() {
    for fnv in [STD, FULL] {
        let mut written = Vec::new();
        for rule in rules(fnv) {
            let text = rule.text();
            let names = text.iter().any(|t| t.contains("s97") || t.contains("s98"));
            assert_eq!(names, rule.raw(), "{fnv}: the rule at {:#x}", rule.from);
            written.extend(text.into_iter().filter(|t| {
                let first = t.split_once(' ').map_or("", |(_, ops)| ops.split(", ").next().unwrap());
                first == "s97" || first == "s98"
            }));
        }
        assert_eq!(written, ["s_mov_b32 s97, s6"], "{fnv}");
    }
}

#[test]
fn a_pixel_with_a_ray_of_its_own_takes_no_neighbours_sample() {
    for (fnv, at, count, mask, to) in [(STD, 0x728, "v32", "s[24:25]", 0x75c), (FULL, 0x2864, "v17", "s[42:43]", 0x2898)] {
        let [_, shift] = raw_rules(fnv);
        assert_eq!((shift.from, shift.to), (at, at + 0x10), "{fnv}");
        assert_eq!(
            shift.text(),
            [
                format!("v_lshrrev_b32 {count}, s97, {count}"),
                format!("s_mov_b64 {mask}, exec"),
                format!("v_cmpx_eq_u32 exec, 0, {count}"),
                format!("s_cbranch_execz {to:#x}"),
            ],
            "{fnv}"
        );
    }
    // What the rules replace, the title's words there: three instructions and a wait. The three
    // are the rule's last three, one word further on, and the branch still goes where it went.
    for (fnv, title) in [
        (STD, [0xBE98_047E, 0x7DA4_4080, 0xBF88_000A, 0xBF8C_C07F]),
        (FULL, [0xBEAA_047E, 0x7DA4_2280, 0xBF88_000A, 0xBF8C_C07F]),
    ] {
        let [_, shift] = raw_rules(fnv);
        let was = text_at(shift.from, &title);
        assert_eq!(was[3], "s_waitcnt lgkmcnt(0)", "{fnv}");
        assert_eq!(shift.text()[1..], was[..3], "{fnv}");
        assert_eq!(shift.words[1..3], title[..2], "{fnv}");
        assert_eq!(shift.words[3], title[2] - 1, "{fnv}: the branch, a word shorter");
    }
}

#[test]
fn a_rule_fills_its_stretch_and_only_the_head_padding_is_shared() {
    for fnv in [STD, FULL] {
        let all = rules(fnv);
        for rule in all.iter().filter(|r| r.raw_table) {
            assert_eq!(rule.to - rule.from, 4 * rule.words.len(), "{fnv}: the rule at {:#x}", rule.from);
            let over: Vec<usize> = all
                .iter()
                .filter(|o| o.nth != rule.nth && o.from < rule.to && rule.from < o.to)
                .map(|o| o.from)
                .collect();
            let want: &[usize] = if matches!(rule.from, 0x1c | 0x20) { &[0x0] } else { &[] };
            assert_eq!(over, want, "{fnv}: the rule at {:#x}", rule.from);
        }
    }
}

#[test]
fn a_shift_by_the_word_is_the_titles_count_or_none() {
    for count in [0u32, 2, 3, 8, 16, 64, 255] {
        assert_eq!(shifted(count, 0), count);
        assert_eq!(shifted(count, ON), 0);
    }
}

/// What differs between the two builds for the sign: the mark (the first VGPR past those the
/// build names: its highest is v55 [v65]), the flag, and the places.
struct Build {
    fnv: &'static str,
    mark: &'static str,
    flag: &'static str,
    init: usize,
    own: usize,
    flag_at: usize,
    fill: usize,
    title_flag: u32,
    title_read: [u32; 3],
}

const BUILDS: [Build; 2] = [
    Build {
        fnv: STD,
        mark: "v56",
        flag: "v7",
        init: 0x694,
        own: 0x738,
        flag_at: 0x10fc,
        fill: 0x1294,
        title_flag: 0x7E0E_0281,
        title_read: [0x7D8A_0E80, 0xD501_000A, 0x01A9_E6F2],
    },
    Build {
        fnv: FULL,
        mark: "v66",
        flag: "v10",
        init: 0x2810,
        own: 0x2874,
        flag_at: 0x338c,
        fill: 0x3524,
        title_flag: 0x7E14_0281,
        title_read: [0x7D8A_1480, 0xD501_000A, 0x01A9_E6F2],
    },
];

#[test]
fn each_sign_rule_takes_a_word_the_title_has_nothing_in_but_the_flags() {
    for b in &BUILDS {
        let [head, init, own, flag, fill] = sign_rules(b.fnv);
        let at = |r: &Rule| (r.from, r.to);
        assert_eq!(at(&head), (0x20, 0x28), "{}", b.fnv);
        assert_eq!(head.text(), ["s_cmp_eq_u32 s6, 0", "s_cselect_b64 s[100:101], -1, 0"], "{}", b.fnv);
        assert_eq!(at(&init), (b.init, b.init + 4), "{}", b.fnv);
        assert_eq!(init.text(), [format!("v_mov_b32 {}, s100", b.mark)], "{}", b.fnv);
        assert_eq!(at(&own), (b.own, b.own + 4), "{}", b.fnv);
        assert_eq!(own.text(), [format!("v_mov_b32 {}, -1", b.mark)], "{}", b.fnv);
        assert_eq!(at(&flag), (b.flag_at, b.flag_at + 4), "{}", b.fnv);
        assert_eq!(flag.text(), [format!("v_mov_b32 {}, {}", b.flag, b.mark)], "{}", b.fnv);
        assert_eq!(at(&fill), (b.fill, b.fill + 4), "{}", b.fnv);
        assert_eq!(fill.text(), [format!("v_and_b32 {f}, s100, {f}", f = b.flag)], "{}", b.fnv);
        // What they replace in the title's code: `v_nop`, `s_nop`, and where it sets the flag to
        // 1; and the flag's one reader.
        assert_eq!(text_at(b.init, &[V_NOP]), ["v_nop"]);
        assert_eq!(text_at(b.own, &[S_NOP]), ["s_nop 0x0000"]);
        assert_eq!(text_at(b.flag_at, &[b.title_flag]), [format!("v_mov_b32 {}, 1", b.flag)], "{}", b.fnv);
        assert_eq!(
            text_at(0, &b.title_read),
            [format!("v_cmp_ne_u32 vcc, 0, {}", b.flag), "v_cndmask_b32 v10, 1.0, -1.0, vcc".to_owned()],
            "{}: the one reader: a flag not 0 is a distance times -1",
            b.fnv
        );
        for r in [&head, &init, &own, &flag, &fill] {
            assert!(r.raw_table, "{}: the rule at {:#x} is RR_RAW's", b.fnv, r.from);
            assert_eq!(r.to - r.from, 4 * r.words.len(), "{}: the rule at {:#x}", b.fnv, r.from);
        }
    }
}

#[test]
fn the_sign_head_comes_after_the_tiles_and_the_word() {
    for b in &BUILDS {
        let all = rules(b.fnv);
        let [head, ..] = sign_rules(b.fnv);
        let tiles = all.iter().find(|r| r.from == 0).unwrap();
        assert_eq!((tiles.from, tiles.to, tiles.words.len()), (0x0, 0x28, 7), "{}", b.fnv);
        assert!(tiles.nth < head.nth, "{}", b.fnv);
        let word = all.iter().find(|r| r.from == 0x1c).unwrap();
        assert_eq!(word.text(), ["s_mov_b32 s97, s6"], "{}", b.fnv);
        for r in sign_rules(b.fnv) {
            let over: Vec<usize> =
                all.iter().filter(|o| o.nth != r.nth && o.from < r.to && r.from < o.to).map(|o| o.from).collect();
            let want: &[usize] = if r.from == 0x20 { &[0x0] } else { &[] };
            assert_eq!(over, want, "{}: the rule at {:#x}", b.fnv, r.from);
        }
    }
}

#[test]
fn only_the_sign_rules_name_the_mask_and_the_marks() {
    for b in &BUILDS {
        let sign = sign_rules(b.fnv);
        let mut written = Vec::new();
        for rule in rules(b.fnv) {
            let mine = sign.iter().any(|s| s.nth == rule.nth);
            assert_eq!(rule.of_the_sign(), mine, "{}: the rule at {:#x}", b.fnv, rule.from);
            for t in rule.text() {
                let first = t.split_once(' ').map_or("", |(_, ops)| ops.split(", ").next().unwrap()).to_owned();
                if ["s[100:101]", "s100", "v56", "v66"].contains(&first.as_str()) {
                    written.push(t);
                }
            }
        }
        assert_eq!(
            written,
            [
                "s_cselect_b64 s[100:101], -1, 0".to_owned(),
                format!("v_mov_b32 {}, s100", b.mark),
                format!("v_mov_b32 {}, -1", b.mark),
            ],
            "{}",
            b.fnv
        );
    }
}

/// A lane's registers, as the sign's rules leave them.
#[derive(Clone, Default)]
struct Lane {
    regs: HashMap<String, u32>,
    scc: bool,
}

impl Lane {
    fn get(&self, op: &str) -> u32 {
        match op.parse::<i32>() {
            Ok(n) => n as u32,
            Err(_) => *self.regs.get(op).unwrap_or_else(|| panic!("{op} read before it is written")),
        }
    }

    fn run(&mut self, text: &[String]) {
        for t in text {
            let (name, ops) = t.split_once(' ').unwrap();
            let ops: Vec<&str> = ops.split(", ").collect();
            match name {
                "s_cmp_eq_u32" => self.scc = self.get(ops[0]) == self.get(ops[1]),
                "s_cselect_b64" => {
                    let v = if self.scc { self.get(ops[1]) } else { self.get(ops[2]) };
                    let (lo, hi) = ops[0].trim_start_matches("s[").trim_end_matches(']').split_once(':').unwrap();
                    self.regs.insert(format!("s{lo}"), v);
                    self.regs.insert(format!("s{hi}"), v);
                }
                "v_mov_b32" => {
                    let v = self.get(ops[1]);
                    self.regs.insert(ops[0].to_owned(), v);
                }
                "v_and_b32" => {
                    let v = self.get(ops[1]) & self.get(ops[2]);
                    self.regs.insert(ops[0].to_owned(), v);
                }
                _ => panic!("{t}: not one of the sign's"),
            }
        }
    }
}

#[derive(Clone, Copy, Debug)]
struct Pixel {
    own: bool,
    count: u32,
    weighed: bool,
    fill: bool,
}

fn sign(b: &Build, word: u32, p: Pixel) -> i32 {
    let [head, init, own, flag, fill] = sign_rules(b.fnv).map(|r| r.text());
    let mut lane = Lane::default();
    lane.regs.insert("s6".to_owned(), word);
    lane.run(&head);
    lane.run(&init);
    if p.own && p.count >> (word & 31) == 0 {
        lane.run(&own);
    }
    lane.regs.insert(b.flag.to_owned(), 0);
    if p.weighed {
        lane.run(&flag);
    }
    if p.fill {
        lane.run(&fill);
    }
    if lane.get(b.flag) != 0 { -1 } else { 1 }
}

#[test]
fn the_sign_is_the_titles_while_the_word_is_0_and_says_a_rays_own_while_it_is_31() {
    let mut pixels = Vec::new();
    for own in [false, true] {
        for count in [0u32, 2, 8, 255] {
            for weighed in [false, true] {
                for fill in [false, true] {
                    pixels.push(Pixel { own, count, weighed, fill });
                }
            }
        }
    }
    for b in &BUILDS {
        for &p in &pixels {
            let title = if p.weighed { -1 } else { 1 };
            assert_eq!(sign(b, 0, p), title, "{}: {p:?}", b.fnv);
            let own = p.own && p.weighed && !p.fill;
            assert_eq!(sign(b, ON, p), if own { -1 } else { 1 }, "{}: {p:?}", b.fnv);
        }
    }
}

#[test]
fn the_api_names_the_dword_the_value_and_the_two_filters() {
    assert_eq!(larp_shader::emit::RR_RAW_DWORD, 6);
    assert_eq!(larp_shader::emit::RR_RAW_ON, ON);
    assert_eq!(larp_shader::emit::RR_RAW_PROGRAMS, [0x6338_1c32_50b2_87fa, 0xff6f_df23_ce0b_9048]);
    assert!(larp_shader::emit::with_rr_raw_reflections(true, larp_shader::emit::rr_raw_reflections));
    assert!(!larp_shader::emit::with_rr_raw_reflections(false, larp_shader::emit::rr_raw_reflections));
}

/// On the title's own two filters (`LARP_R13_CORPUS`): with the rules each translates, passes
/// `dxil.dll` (`LARP_DXIL`) and reads user-data dword 6; without them it is what it was, and
/// the program's cache key (`rules_for`) differs between the two.
#[test]
#[ignore = "requires LARP_R13_CORPUS with the title's containers and LARP_DXIL"]
fn corpus_filters_translate_validate_and_read_the_word() {
    let dir = std::path::PathBuf::from(std::env::var_os("LARP_R13_CORPUS").expect("LARP_R13_CORPUS"));
    larp_shader::emit::set_host_native_16bit(true);
    larp_shader::emit::set_host_nvidia_windows(true);
    larp_shader::emit::set_host_max_wave(32);
    larp_shader::emit::set_host_nvidia(true);
    larp_shader::emit::set_view_heap_limit(999_999);
    larp_shader::emit::set_view_title_limit(1_000_000 - (2 + (1 << 17) + (1 << 18)));
    let path = larp_shader::emit::validator::Validator::default_path();
    let mut validator = larp_shader::emit::validator::Validator::load(path.as_deref()).expect("dxil.dll");
    for hash in ["63381c3250b287fa", "ff6fdf23ce0b9048"] {
        let bytes = std::fs::read(dir.join(format!("{hash}.cdxil"))).unwrap();
        let reads = |s: &larp_shader::emit::HostShader| s.user_data.iter().any(|u| u.sparse == 6);
        let mut on = larp_shader::emit::with_rr_raw_reflections(true, || larp_shader::emit::translate(&bytes)).unwrap();
        let mut off = larp_shader::emit::with_rr_raw_reflections(false, || larp_shader::emit::translate(&bytes)).unwrap();
        validator.validate(&mut on.dxil).unwrap_or_else(|e| panic!("{hash} on: {e}"));
        validator.validate(&mut off.dxil).unwrap_or_else(|e| panic!("{hash} off: {e}"));
        assert_ne!(on.dxil, off.dxil, "{hash}");
        assert!(reads(&on), "{hash}: with the rules the program reads dword 6: {:?}", on.user_data);
        assert!(!reads(&off), "{hash}: without them it does not: {:?}", off.user_data);
        let key_on = larp_shader::emit::with_rr_raw_reflections(true, || larp_shader::emit::rules_for(&bytes));
        let key_off = larp_shader::emit::with_rr_raw_reflections(false, || larp_shader::emit::rules_for(&bytes));
        assert_ne!(key_on, key_off, "{hash}: the cache key keeps the two apart");
        eprintln!(
            "{hash}: on {} bytes {} / off {} bytes {}; dword 6 {:?}",
            on.dxil.len(),
            blake3::hash(&on.dxil).to_hex(),
            off.dxil.len(),
            blake3::hash(&off.dxil).to_hex(),
            on.user_data.iter().find(|u| u.sparse == 6)
        );
    }
}
