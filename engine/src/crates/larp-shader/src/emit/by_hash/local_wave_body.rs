// The entries of `by_hash::LOCAL_WAVE_BODY`: data only, read by the code there (which says what an
// entry means); not part of the translator's identity (`crate::sources`): each program's cache
// key takes what applies to it (`crate::emit::rules_for`).
// From Vodka v0.8.0 `599d6c4` (motixo PR #1850 via recompdev/tequila 49973e7, GPL-3.0): the
// console byte range `[from, to)` of the shadow sampling body whose lane reads each Wave32 host
// wave takes on its own. The body starts at the spill of s2/s3 into lanes 0 and 1 of v73 (none in
// the raytraced variant) and ends at `s_mov_b64 exec, s[36:37]`, before the join whose reductions
// and atomics still need both halves of the console wave.
&[
    (0x0a5e_cfee_6b79_e13b, 0x1138, 0x7040), // CS_GenerateShadowMasks_HairOnly
    (0xbc76_c37f_9fa3_672b, 0x1108, 0x7010), // CS_GenerateShadowMasks
    (0x12b0_005a_30bc_18a9, 0x12a0, 0x6fb0), // CS_GenerateShadowMasks_Raytraced
]
