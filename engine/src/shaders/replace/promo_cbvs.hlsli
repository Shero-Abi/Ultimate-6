#ifndef LARP_PROMO_CBVS_INCLUDED
#define LARP_PROMO_CBVS_INCLUDED

// Promoted constant buffers in `space2` (`W11-PROMO-CBV-ULDC`, larp-shader emit/lower.rs).
// Each `b<reg>, space2` root CBV holds a 64 KiB (4096 x 16B) constant window backed directly
// by the title's CBV virtual address, read via `cbufferLoadLegacy` (`ULDC` + uniform registers).
//
// In the primary `.dxil`, `USER_PROMO_DELTAS_WIDE` (`Other(268)`) packs two 12-bit row deltas
// per user-data dword (`dw = (delta_odd << 12) | delta_even`) to compensate for 256B D3D12 CBV
// root alignment. When compiled with `-DLARP_ALIGNED_PROMO` for `<hash>.compute.aligned.dxil`,
// deltas fold to 0 so every read emits an immediate-offset `ULDC`; `draw.rs` dispatches the
// aligned companion only when every masked `space2` register has effective delta 0.

#define LARP_PROMO_CBV(reg) \
    cbuffer PromoCbv##reg : register(b##reg, space2) { uint4 promo_cbv_##reg[4096]; }

#ifdef LARP_ALIGNED_PROMO
#define LARP_PROMO_DELTA_LO(dw) 0u
#define LARP_PROMO_DELTA_HI(dw) 0u
#else
#define LARP_PROMO_DELTA_LO(dw) ((dw) & 0xFFFu)
#define LARP_PROMO_DELTA_HI(dw) (((dw) >> 12u) & 0xFFFu)
#endif

#define LARP_PROMO_U1(reg, delta, off) (promo_cbv_##reg[((off) >> 4u) + (delta)][((off) >> 2u) & 3u])
#define LARP_PROMO_U2(reg, delta, off) uint2( \
    LARP_PROMO_U1(reg, delta, (off)), \
    LARP_PROMO_U1(reg, delta, (off) + 4u))
#define LARP_PROMO_U3(reg, delta, off) uint3( \
    LARP_PROMO_U1(reg, delta, (off)), \
    LARP_PROMO_U1(reg, delta, (off) + 4u), \
    LARP_PROMO_U1(reg, delta, (off) + 8u))
#define LARP_PROMO_U4(reg, delta, off) uint4( \
    LARP_PROMO_U1(reg, delta, (off)), \
    LARP_PROMO_U1(reg, delta, (off) + 4u), \
    LARP_PROMO_U1(reg, delta, (off) + 8u), \
    LARP_PROMO_U1(reg, delta, (off) + 12u))

#define LARP_PROMO_F1(reg, delta, off) asfloat(LARP_PROMO_U1(reg, delta, (off)))
#define LARP_PROMO_F2(reg, delta, off) asfloat(LARP_PROMO_U2(reg, delta, (off)))
#define LARP_PROMO_F3(reg, delta, off) asfloat(LARP_PROMO_U3(reg, delta, (off)))
#define LARP_PROMO_F4(reg, delta, off) asfloat(LARP_PROMO_U4(reg, delta, (off)))

#endif
