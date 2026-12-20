//! U6 local lights, adapted from the Fidelity regression tests (GPL-3.0-or-later).
//! The local shadows' two ray-traced passes with a tile per group of 64 threads,
//! CS_TraceShadowRays_Full (07c93bfb77fecebb) and TraceShadowRays_Fullres
//! (4e816e1ef600ddcf): the console runs a group as one wave of 64 lanes, and
//! reduces the tile's values (the visibilities' sums, the occluders' minimum,
//! the ballots that set the tile's flags) over all 64. The host runs it as two
//! waves of 32 (`[WaveSize(32)]`), so a reduction that stays in a host wave is
//! over half the tile: lane 0 then wrote the mean of the tile's upper four rows
//! for all eight, which showed as 8 x 4 blocks at the soft edges of local
//! lights' shadows. Each replacement now puts each host wave's reduction in its
//! group-shared array and takes both, behind a barrier.
//!
//! Read from the text of the replacements (`shaders/replace`): each
//! `WaveActiveSum` or `WaveActiveMin` gives a name ending in `_wave`, which a
//! host wave stores in the group-shared array, and the name without it is
//! made, after a barrier, from two of the array's dwords. That ties the test to
//! the files' form (one statement a line, SPIRV-Cross's names): a rewrite that
//! keeps the reductions whole can fail it.

use std::path::Path;

/// The two programs, and their group-shared array.
const PROGRAMS: [(&str, &str); 2] = [("07c93bfb77fecebb", "_79"), ("4e816e1ef600ddcf", "_65")];

/// The program's lines, without the lines that are comments.
fn code(hash: &str) -> Vec<String> {
    let path = Path::new(env!("CARGO_MANIFEST_DIR")).join(format!("../../shaders/replace/{hash}.compute.hlsl"));
    let text = std::fs::read_to_string(path).unwrap();
    text.lines()
        .map(str::trim)
        .filter(|l| !l.starts_with("//"))
        .map(str::to_owned)
        .collect()
}

/// The name a statement `<type> <name> = ...;` gives.
fn defined(line: &str) -> Option<&str> {
    let (head, _) = line.split_once(" = ")?;
    let name = head.rsplit(' ').next()?;
    name.starts_with('_').then_some(name)
}

/// The dword indices `array[<n>u]` in `text`, in order.
fn dwords(text: &str, array: &str) -> Vec<u32> {
    let open = format!("{array}[");
    text.match_indices(&open)
        .filter_map(|(at, _)| {
            let rest = &text[at + open.len()..];
            rest.split_once("u]").and_then(|(n, _)| n.parse().ok())
        })
        .collect()
}

#[test]
fn tile_reductions_take_both_host_waves() {
    for (hash, array) in PROGRAMS {
        let code = code(hash);
        assert!(code.iter().any(|l| l == "[WaveSize(32)]" || l.starts_with("[WaveSize(32)]")), "{hash}: wave size");
        assert!(code.iter().any(|l| l == "[numthreads(64, 1, 1)]"), "{hash}: group size");
        let size: u32 = code
            .iter()
            .find_map(|l| l.strip_prefix(&format!("groupshared uint {array}[")).and_then(|r| r.strip_suffix("];")))
            .and_then(|n| n.parse().ok())
            .unwrap_or_else(|| panic!("{hash}: no {array}"));
        let reductions: Vec<(usize, &str)> = code
            .iter()
            .enumerate()
            .filter(|(_, l)| l.contains("WaveActiveSum(") || l.contains("WaveActiveMin("))
            .map(|(i, l)| (i, defined(l).unwrap_or_else(|| panic!("{hash}: {l}"))))
            .collect();
        assert!(reductions.len() >= 3, "{hash}: {} reductions", reductions.len());
        for (at, wave) in reductions {
            let name = wave.strip_suffix("_wave").unwrap_or_else(|| panic!("{hash}: {wave} is one host wave's, used as is"));
            // A host wave stores its own.
            let stored = (at..code.len()).find(|&i| {
                code[i].starts_with(&format!("{array}["))
                    && (code[i].ends_with(&format!("= {wave};")) || code[i].ends_with(&format!("= asuint({wave});")))
            });
            let stored = stored.unwrap_or_else(|| panic!("{hash}: {wave} is not stored"));
            // The console wave's is made from two dwords, after a barrier.
            let made = (stored..code.len())
                .find(|&i| defined(&code[i]) == Some(name))
                .unwrap_or_else(|| panic!("{hash}: {name} is not made"));
            assert!(
                code[stored..made].iter().any(|l| l == "GroupMemoryBarrierWithGroupSync();"),
                "{hash}: no barrier between the store of {wave} and {name}"
            );
            let read = dwords(&code[made], array);
            assert_eq!(read.len(), 2, "{hash}: {}", code[made]);
            assert_eq!(read[1], read[0] + 1, "{hash}: {}", code[made]);
            assert!(
                code[made].contains(&format!("min(asfloat({array}[")) || code[made].contains(&format!("min({array}["))
                    || code[made].contains(") + asfloat("),
                "{hash}: {}",
                code[made]
            );
        }
        // No value of "any lane" from one host wave's ballot, its half of the console's 64 bits put
        // where that wave's lanes are and the other half taken as 0. (A branch on one, which a host
        // wave none of whose lanes take it skips, is kept: those lanes do nothing in it.)
        for line in code.iter().filter(|l| defined(l).is_some()) {
            let halves = line.matches("countbits(").count();
            let one_wave = line.contains(" ? 0u : ") && line.contains(" : 0u)) != 0u");
            assert!(!(halves == 2 && one_wave), "{hash}: {line}");
        }
        // Every dword the program names is inside its array.
        for line in &code {
            for n in dwords(line, array) {
                assert!(n < size, "{hash}: {array}[{n}] past {size}: {line}");
            }
        }
    }
}

#[test]
fn the_reads_helpers_take_the_forms() {
    assert_eq!(defined("float _6215 = min(asfloat(_65[2u]), asfloat(_65[3u]));"), Some("_6215"));
    assert_eq!(defined("uint _14819 = min(_79[1165u], _79[1166u]);"), Some("_14819"));
    assert_eq!(dwords("min(asfloat(_65[2u]), asfloat(_65[3u]))", "_65"), [2, 3]);
    assert_eq!(dwords("_65[(_190 ? 0u : _6333) >> 2u]", "_65"), Vec::<u32>::new());
}

// The four local-light shadow ray programs that append to shared lists (`CS_TraceShadowRays_Half`,
// `_Quarter`, `_Eighth` and `TraceShadowRays_FullAdaptive`, in `shaders/replace/`) count a
// reservation's slots on one ballot.
//
// A wave's lanes that write an entry take a ballot; the first of them adds their number to the
// list's count, and each lane stores at that base plus the number of the ballot's lanes below it.
// With a second ballot of the same predicate standing after the branch that holds the add, the
// compiled program loses entries: dxc at `-O3` copies that ballot into both arms of the branch,
// the arm without the first lane counts one lane too few, two lanes store one slot, and the last
// slot the wave reserved keeps an older frame's entry. `_Quarter` gives a group two tiles and
// `_Eighth` four, so a tile that asked for the denoiser is left out of its list (upstream #3958:
// every second 8-pixel column of a soft local-light shadow stays as the rays made it). So these
// sources ballot each such predicate once and count on that.



/// `CS_TraceShadowRays_Half`, `_Quarter`, `_Eighth` and `TraceShadowRays_FullAdaptive`.
const LIST_PROGRAMS: [&str; 4] = [
    "002e93a6cc2aa355",
    "0e64f14fae060d04",
    "96ccb14ef981fd85",
    "dbdbf36298727135",
];

/// The predicates of a source's statements `uint4 _a = WaveActiveBallot(_p);`, in its order.
fn balloted(source: &str) -> Vec<&str> {
    source
        .lines()
        .filter_map(|line| {
            let rest = line.trim_start().strip_prefix("uint4 _")?;
            let (_, call) = rest.split_once(" = WaveActiveBallot(")?;
            let predicate = call.trim_end().strip_suffix(");")?;
            let digits = predicate.strip_prefix('_')?;
            (!digits.is_empty() && digits.bytes().all(|b| b.is_ascii_digit())).then_some(predicate)
        })
        .collect()
}

#[test]
fn each_reservation_is_counted_on_one_ballot() {
    let sources = Path::new(env!("CARGO_MANIFEST_DIR"))
        .join("..")
        .join("..")
        .join("shaders")
        .join("replace");
    for hash in LIST_PROGRAMS {
        let path = sources.join(format!("{hash}.compute.hlsl"));
        let source =
            std::fs::read_to_string(&path).unwrap_or_else(|e| panic!("{}: {e}", path.display()));
        let predicates = balloted(&source);
        // Two reservations a program: its space in the atlas, then its entry for the denoiser.
        assert_eq!(predicates.len(), 2, "{hash}: {predicates:?}");
        assert_ne!(
            predicates[0], predicates[1],
            "{hash}: one predicate is balloted twice"
        );
    }
}

#[test]
fn the_reader_sees_a_second_ballot() {
    // The shape the programs had. Were it not read, the test above would pass on it.
    let was = concat!(
        "    uint4 _10 = WaveActiveBallot(_9);\n",
        "    if (_11)\n    {\n    }\n",
        "    uint4 _12 = WaveActiveBallot(_9);\r\n",
        "    uint4 _13 = _10;\n",
        "    uint4 _14 = WaveActiveBallot(4294967295u == _8);\n",
    );
    assert_eq!(balloted(was), ["_9", "_9"]);
}

#[test]
fn replacements_keep_the_visibility_in_the_high_bits() {
    let dir = Path::new(env!("CARGO_MANIFEST_DIR")).join("../../shaders/replace");
    for hash in [
        "96ccb14ef981fd85",
        "0e64f14fae060d04",
        "002e93a6cc2aa355",
        "07c93bfb77fecebb",
        "dbdbf36298727135",
        "b1eb5db361c10621",
        "c07823591d4c66c0",
    ] {
        let text = std::fs::read_to_string(dir.join(format!("{hash}.compute.hlsl"))).unwrap();
        let code: Vec<&str> = text
            .lines()
            .filter(|l| !l.trim_start().starts_with("//"))
            .collect();
        let stores = code.iter().filter(|l| l.contains("mad(63.0f")).count();
        let ours = code
            .iter()
            .filter(|l| l.contains("mad(63.0f") && l.contains("<< 2u) |"))
            .count();
        assert!(
            stores > 0 && stores == ours,
            "{hash}: {ours} of {stores} stores ours"
        );
        let class_at_6 = code.iter().any(|l| l.contains(">> 6u) & 3u"));
        assert!(!class_at_6, "{hash} reads the class at bit 6");
    }
}

/// Whether `line` is `precise float _a = _b * _b;`: a value times itself. A comment
/// after the statement does not hide it.
fn squares(line: &str) -> bool {
    let statement = line.split("//").next().unwrap_or(line).trim();
    let Some(rest) = statement.strip_prefix("precise float _") else {
        return false;
    };
    let Some((_, product)) = rest.split_once(" = ") else {
        return false;
    };
    let Some((a, b)) = product.strip_suffix(';').and_then(|p| p.split_once(" * ")) else {
        return false;
    };
    a == b && a.starts_with('_')
}

#[test]
fn replacements_store_the_value_itself() {
    let dir = Path::new(env!("CARGO_MANIFEST_DIR")).join("../../shaders/replace");
    // Each program's reads and stores of the atlas.
    for (hash, reads, stores) in [
        ("96ccb14ef981fd85", 8, 4),
        ("0e64f14fae060d04", 4, 4),
        ("002e93a6cc2aa355", 2, 2),
        ("07c93bfb77fecebb", 1, 1),
        ("dbdbf36298727135", 2, 2),
        ("b1eb5db361c10621", 9, 2),
        ("c07823591d4c66c0", 9, 2),
    ] {
        let text = std::fs::read_to_string(dir.join(format!("{hash}.compute.hlsl"))).unwrap();
        let code: Vec<&str> = text
            .lines()
            .filter(|l| !l.trim_start().starts_with("//"))
            .collect();
        // A store rounds 63 times the value: no square root of it.
        let stored: Vec<&&str> = code.iter().filter(|l| l.contains("mad(63.0f")).collect();
        assert_eq!(stored.len(), stores, "{hash}: stores");
        for line in stored {
            assert!(
                !line.contains("sqrt("),
                "{hash} stores a square root: {}",
                line.trim()
            );
        }
        // A read takes the 6 bits times 1/63, 0 kept as 0, and that is the value: the
        // statement after those two does not square it.
        let read: Vec<usize> = (0..code.len())
            .filter(|&i| code[i].contains("0.01587301678955554962158203125f * "))
            .collect();
        assert_eq!(read.len(), reads, "{hash}: reads");
        for i in read {
            assert!(
                code[i + 1].contains("== 0.0f) ? 0.0f : "),
                "{hash}: {}",
                code[i + 1].trim()
            );
            assert!(
                !squares(code[i + 2]),
                "{hash} squares a read: {}",
                code[i + 2].trim()
            );
        }
    }
    assert!(squares("    precise float _15974 = _15970 * _15970;"));
    assert!(squares(
        "    precise float _15974 = _15970 * _15970; // squared"
    ));
    assert!(!squares("    precise float _15974 = _15970; // no square"));
    assert!(!squares("    precise float _15967 = 0.5f * _15966;"));
}

/// The names in `precise float _m = <1/9> * _s;`: (`_m`, `_s`).
fn ninth(line: &str) -> Option<(&str, &str)> {
    let rest = line.trim().strip_prefix("precise float ")?;
    let (mean, product) = rest.split_once(" = ")?;
    let sum = product
        .strip_prefix("0.111111111938953399658203125f * ")?
        .strip_suffix(';')?;
    (mean.starts_with('_') && sum.starts_with('_')).then_some((mean, sum))
}

#[test]
fn denoise_stores_the_mean_of_the_nine_lanes() {
    let dir = Path::new(env!("CARGO_MANIFEST_DIR")).join("../../shaders/replace");
    // The two denoise programs, and whether a group of the program is two tiles.
    for (hash, two_tiles) in [("b1eb5db361c10621", false), ("c07823591d4c66c0", true)] {
        let text = std::fs::read_to_string(dir.join(format!("{hash}.compute.hlsl"))).unwrap();
        let code: Vec<&str> = text
            .lines()
            .map(str::trim)
            .filter(|l| !l.starts_with("//"))
            .collect();
        // Eight reads of other lanes' values.
        let reads = code.iter().filter(|l| l.contains("= xch[")).count();
        assert_eq!(reads, 8, "{hash}: reads");
        // Their sum with the lane's own, times 1/9, once. The lanes of the reads take that
        // mean, and nothing takes the sum.
        let means: Vec<(&str, &str)> = code.iter().filter_map(|l| ninth(l)).collect();
        assert_eq!(means.len(), 1, "{hash}: the mean");
        let (mean, sum) = means[0];
        let last_add = format!("precise float {sum} = asfloat(");
        assert!(
            code.iter().any(|l| l.starts_with(&last_add)),
            "{hash}: {sum} is not the reads' sum"
        );
        let takes = |name: &str| {
            let select = format!(" ? asuint({name}) : ");
            code.iter()
                .filter(|l| l.starts_with("uint ") && l.contains(&select))
                .count()
        };
        assert_eq!(takes(mean), 1, "{hash}: the mean is not what is stored");
        assert_eq!(takes(sum), 0, "{hash}: the sum is stored");
        // Where a group is two tiles, the columns two lanes away stay in the lane's own
        // tile (v0 & 4 at the least, v0 | 3 at the most); one tile needs no such bound.
        let low = code.iter().any(|l| l.contains("(_73 & 4u)"));
        let high = code.iter().any(|l| l.contains("(_73 | 3u)"));
        assert_eq!((low, high), (two_tiles, two_tiles), "{hash}: columns");
    }
    assert_eq!(
        ninth("    precise float _5348 = 0.111111111938953399658203125f * _5347;"),
        Some(("_5348", "_5347"))
    );
    assert_eq!(
        ninth("    precise float _5347 = asfloat(_5309) + asfloat(_5303);"),
        None
    );
}

// The four Wave32 replacements need no unsynchronized group memory. In particular,
// Quarter's second row of lanes is 16 lanes away, not the adjacent eight lanes.
#[test]
fn one_wave_tiles_share_only_their_own_records_and_samples() {
    for hash in LIST_PROGRAMS {
        let lines = code(hash);
        assert!(lines.iter().any(|l| l.starts_with("[WaveSize(32)]")));
        assert!(lines.iter().any(|l| l.contains("[numthreads(32, 1, 1)]")));
        assert!(lines.iter().all(|l| !l.contains("groupshared")), "{hash}: shared data");
        let (quarter, tile) = match hash {
            "0e64f14fae060d04" => (true, "_261"),
            "96ccb14ef981fd85" => (false, "_237"),
            _ => {
                assert!(lines.iter().any(|l| l == "tileRecord = WaveReadLaneFirst(tileRecord);"));
                continue;
            }
        };
        let broadcast = format!("tileRecord = WaveReadLaneAt(tileRecord, {tile} << 3u);");
        let reduce = format!("reduce_shadow_tile(tileLo, tileHi, moments, {quarter});");
        assert!(lines.contains(&broadcast) && lines.contains(&reduce), "{hash}: tile selection");
        // Classify lanes by the console's pixel coordinates, independently of
        // the host's XOR exchanges. Every source must appear exactly once.
        let coords = |lane: u32| {
            let (x, y) = (lane % 8, lane / 8);
            let col = ((y & 1) << 2) | (x & 1) | ((x >> 1) & 2);
            let row = ((x >> 1) & 1) | if quarter { y & 2 } else { 0 };
            let tile = (col >> 2) + if quarter { 0 } else { y & 2 };
            (tile, (col & 3) | (row << 2))
        };
        for lane in 0..32 {
            let (tile, _) = coords(lane);
            assert_eq!(coords(tile << 3), (tile, 0), "{hash}: wrong tile leader");
            let mut seen = 0u32;
            for x in 0..if quarter { 16 } else { 8 } {
                let partner = lane ^ (x & 7) ^ ((x & 8) << 1);
                let (other, pos) = coords(partner);
                assert_eq!(other, tile, "{hash}: cross-tile sample at lane {lane}");
                seen |= 1 << pos;
            }
            assert_eq!(seen, if quarter { 0xffff } else { 0xff }, "{hash}: incomplete tile");
        }
    }
}
