// The entries of `by_hash::RR_RAW`: data only, read by the code there (which says what an
// entry means and when the table applies: `LARP_RR_RAW_REFLECTIONS`, default on); not part of
// the translator's identity (`crate::sources`): each program's cache key takes what applies to
// it (`crate::emit::rules_for`). Applied after `by_hash::CODE`, whose tiles' rule of the head
// (0x0..0x28: seven words, then `s_nop`) these entries overlap at 0x1c..0x28: rules are written
// in order. Ported from Fidelity (Larp 1.3.0 + fixes, December 2026), `by_hash/code.rs`.
//
// Raw reflections: the reflections' two spatial filters, SpatialFilter_Std (63381c3250b287fa)
// and SpatialFilter (ff6fdf23ce0b9048), while DLSS Ray Reconstruction takes the frames. It is a
// denoiser of its own and is given the finished frame, so what these programs do to the
// reflections before the lighting reads them is denoising done twice.
//
// The word. The programs' root signature has four root constants no build of them reads (root
// parameter 2, user-data dwords 6 to 9: `s6`-`s9` as a program is entered, each written over as
// scratch soon after). The layer writes dword 6 itself for these two programs, whatever the
// title's argument holds (`larp_gpu`'s raw reflections, `by_hash::RR_RAW_DWORD`): 31
// (`by_hash::RR_RAW_ON`) while the last upscaler dispatch was Ray Reconstruction's, 0 otherwise.
// Each program keeps it in `s97`, which no build names, taken from `s6` before anything writes
// `s6`, and shifts one value right by it: by 0 the value is the title's, by 31 it is 0.
//
// The filters (offsets SpatialFilter_Std's, SpatialFilter's in brackets). A thread's count of
// its neighbours' samples, `v32` [`v17`], is 0 where the filter's radius is under a texel and
// otherwise 2 to the title's most by roughness (0x6d4-0x704 [0x2610-0x2664]). A pixel whose
// packed word has bit 29 clear has a ray of its own this frame (0x714-0x724 [0x283c-0x2860]: the
// others leave EXEC there until 0xa60 [0x2c58]). With the count 0 such a pixel takes its own
// traced distance with weight 1 (0x740-0x754 [0x287c-0x2890]) and its own colour (0xa0c-0xa5c
// [0x2c04-0x2c54]), and no neighbour's sample: the loop from 0xa60 [0x2c58] is not entered.
// Where the sum is divided by the weight and its tone map undone (0x1070-0x10c4
// [0x3300-0x3354]) the one sample is itself again, to rounding: the colour and hit distance
// stored are the ray's own. That is the title's path for a mirror, which it runs every frame.
//
// The rule: where only the pixels with a ray of their own are in EXEC, and before the count is
// first read there, the count is shifted right by `s97`. The three instructions that follow move
// down one word, over an `s_waitcnt` (two `s_nop` follow it in the title's code), and the branch
// among them is a word shorter. A pixel without a ray of its own keeps its count and is filled
// from its neighbours' rays as before: it has nothing else.
//
// `s97` is made in the first `s_nop` the tiles' rule of the head leaves (0x1c: once, before the
// passes' loop enters at 0x28, and before 0x50 writes `s6`).
//
// The opaque temporal resolve (71883e40620a567a), which Fidelity also gives a rule here, has
// none in U6: Fidelity's layer gives that program 0 whoever takes the frames, so its rule changes
// nothing, and its `s98` would take the 0.25 literal of `FMax(0.25, x)` that U6's
// `LARP_RR_RT_BLEND` finds the history weight by (`bitcode::opt::cap_rt_temporal_resolve`).
//
// Hit sign: the same two filters. The sign of the hit distance they store says, while the word
// is 31, whether the distance is the pixel's own ray's.
//
// A filter stores a texel's hit distance times -1 where the sum of its samples' weights is
// above 0, and times +1 where it is not: a flag, `v7` [`v10`], is set to 0 (0x1058 [0x32e8])
// and to 1 where the sum is divided by (0x10fc [0x338c]), and picks the sign (0x13ac-0x13c8
// [0x363c-0x3658]); nothing else reads it. The distance goes to the view at the table's +0x140
// (0x14d4 [0x3764]), which the filter does not read. The resolve takes its absolute value before
// any other use (its 0xec4).
//
// With the raw reflections' rule, a pixel with a ray of its own takes that ray's distance with
// weight 1, and one without (bit 29 of its word) is filled from its neighbours' rays where it has
// any: the sums of both are above 0, and both store a distance below 0. A ray that missed (its
// distance below 0, made 10000.0 at 0x750-0x754 [0x288c-0x2890]) then takes the distance of the
// first of the eight pixels around it, in the order the filter looks, that has a ray of its own
// and a distance from 0 to under 10000.0 (0x1110-0x1300 [0x33a0-0x3590]; the `v_min_f32` at
// 0x128c [0x351c] takes it).
//
// The rule: while the word is 31, the flag is set only where the distance is the pixel's own
// ray's. A distance below 0 is then a ray's own; one above 0 was taken from the neighbours, or
// there was none to take. `s[100:101]`, which no build names, are all ones while the word is 0
// and 0 while it is 31; they are made from `s6`, which holds the word until 0x50, in the two
// `s_nop` the tiles' rule of the head leaves after `s97` (0x20, 0x24: once, before the passes'
// loop enters at 0x28; SCC is next written at 0xcc, with nothing reading it before). A thread's
// mark, `v56` [`v66`], past the VGPRs either build names (v55 [v65] is the highest), is set to
// `s100` in the `v_nop` after the pixel's word is loaded (0x694 [0x2810]: each pixel of the pass,
// with the EXEC the flag is later set in, before bit 29 is tested), and to all ones by a pixel
// with a ray of its own and the count 0 (the first `s_nop` after that branch, 0x738 [0x2874]).
// The flag is set to the mark where it was set to 1, and is `and`ed with `s100` where a ray that
// missed takes a neighbour's distance (the `s_nop` after that `v_min_f32`, 0x1294 [0x3524]).
// While the word is 0 the mark is all ones and the `and` keeps the flag: it is not 0 wherever
// the title's is 1, and its one reader (`v_cmp_ne_u32 vcc, 0, v7` [`v10`]) tests it against 0.
//
// The title's words each entry replaces were read from the title's own code (the corpus of
// December 13, 2026): `tests/rr_raw_reflections.rs` holds them.
&[
    // 63381c3250b287fa (SpatialFilter_Std): the word.
    Code {
        len: 5504,
        fnv: 0x5760_82ff_a6c8_171c,
        from: 0x1c,
        to: 0x20,
        every_host: true,
        words: &[
            0xBEE1_0306, // 1c s_mov_b32 s97, s6: the word (s_nop, the tiles' rule's)
        ],
    },
    // The count, where only the pixels with a ray of their own are in EXEC.
    Code {
        len: 5504,
        fnv: 0x5760_82ff_a6c8_171c,
        from: 0x728,
        to: 0x738,
        every_host: true,
        words: &[
            0x2C40_4061, // 728 v_lshrrev_b32 v32, s97, v32: no neighbour's sample
            0xBE98_047E, // 72c s_mov_b64 s[24:25], exec (the title's 0x728)
            0x7DA4_4080, // 730 v_cmpx_eq_u32 exec, 0, v32 (0x72c)
            0xBF88_0009, // 734 s_cbranch_execz 0x75c (0x730; s_waitcnt lgkmcnt(0))
        ],
    },
    // The hit sign: the mask, from the word.
    Code {
        len: 5504,
        fnv: 0x5760_82ff_a6c8_171c,
        from: 0x20,
        to: 0x28,
        every_host: true,
        words: &[
            0xBF06_8006, // 20 s_cmp_eq_u32 s6, 0: the word (s_nop, the tiles' rule's)
            0x85E4_80C1, // 24 s_cselect_b64 s[100:101], -1, 0 (s_nop)
        ],
    },
    Code {
        len: 5504,
        fnv: 0x5760_82ff_a6c8_171c,
        from: 0x694,
        to: 0x698,
        every_host: true,
        words: &[
            0x7E70_0264, // 694 v_mov_b32 v56, s100: the mark (v_nop)
        ],
    },
    Code {
        len: 5504,
        fnv: 0x5760_82ff_a6c8_171c,
        from: 0x738,
        to: 0x73c,
        every_host: true,
        words: &[
            0x7E70_02C1, // 738 v_mov_b32 v56, -1: a ray of its own (s_nop)
        ],
    },
    Code {
        len: 5504,
        fnv: 0x5760_82ff_a6c8_171c,
        from: 0x10fc,
        to: 0x1100,
        every_host: true,
        words: &[
            0x7E0E_0338, // 10fc v_mov_b32 v7, v56 (v_mov_b32 v7, 1)
        ],
    },
    Code {
        len: 5504,
        fnv: 0x5760_82ff_a6c8_171c,
        from: 0x1294,
        to: 0x1298,
        every_host: true,
        words: &[
            0x360E_0E64, // 1294 v_and_b32 v7, s100, v7: a neighbour's distance (s_nop)
        ],
    },
    // ff6fdf23ce0b9048 (SpatialFilter): the same.
    Code {
        len: 14336,
        fnv: 0x0af3_8db4_05c5_9ec3,
        from: 0x1c,
        to: 0x20,
        every_host: true,
        words: &[
            0xBEE1_0306, // 1c s_mov_b32 s97, s6: the word (s_nop, the tiles' rule's)
        ],
    },
    Code {
        len: 14336,
        fnv: 0x0af3_8db4_05c5_9ec3,
        from: 0x2864,
        to: 0x2874,
        every_host: true,
        words: &[
            0x2C22_2261, // 2864 v_lshrrev_b32 v17, s97, v17: no neighbour's sample
            0xBEAA_047E, // 2868 s_mov_b64 s[42:43], exec (the title's 0x2864)
            0x7DA4_2280, // 286c v_cmpx_eq_u32 exec, 0, v17 (0x2868)
            0xBF88_0009, // 2870 s_cbranch_execz 0x2898 (0x286c; s_waitcnt lgkmcnt(0))
        ],
    },
    Code {
        len: 14336,
        fnv: 0x0af3_8db4_05c5_9ec3,
        from: 0x20,
        to: 0x28,
        every_host: true,
        words: &[
            0xBF06_8006, // 20 s_cmp_eq_u32 s6, 0: the word (s_nop, the tiles' rule's)
            0x85E4_80C1, // 24 s_cselect_b64 s[100:101], -1, 0 (s_nop)
        ],
    },
    Code {
        len: 14336,
        fnv: 0x0af3_8db4_05c5_9ec3,
        from: 0x2810,
        to: 0x2814,
        every_host: true,
        words: &[
            0x7E84_0264, // 2810 v_mov_b32 v66, s100: the mark (v_nop)
        ],
    },
    Code {
        len: 14336,
        fnv: 0x0af3_8db4_05c5_9ec3,
        from: 0x2874,
        to: 0x2878,
        every_host: true,
        words: &[
            0x7E84_02C1, // 2874 v_mov_b32 v66, -1: a ray of its own (s_nop)
        ],
    },
    Code {
        len: 14336,
        fnv: 0x0af3_8db4_05c5_9ec3,
        from: 0x338c,
        to: 0x3390,
        every_host: true,
        words: &[
            0x7E14_0342, // 338c v_mov_b32 v10, v66 (v_mov_b32 v10, 1)
        ],
    },
    Code {
        len: 14336,
        fnv: 0x0af3_8db4_05c5_9ec3,
        from: 0x3524,
        to: 0x3528,
        every_host: true,
        words: &[
            0x3614_1464, // 3524 v_and_b32 v10, s100, v10: a neighbour's distance (s_nop)
        ],
    },
]
