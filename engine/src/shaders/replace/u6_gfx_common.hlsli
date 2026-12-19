#ifndef U6_GFX_COMMON_HLSLI
#define U6_GFX_COMMON_HLSLI

// U6 R14 shared universal SM 6.6 HLSL helpers for Pane 6 graphics replacements (all NVIDIA RTX 20/30/40/50 & SM 6.6 GPUs).
// Includes view_heap_layout.hlsli so apps/larp/build.rs compiles both 1M and heap-2097152/ variants,
// and flat_tables.hlsli for U6 space3 flat descriptor tables.
#include "view_heap_layout.hlsli"
#include "flat_tables.hlsli"

static const uint U6_GFX_SHIFT_MAX_SLOT  = 2097151u;
static const uint U6_GFX_RAW_SAFE_OFFSET = 0x7FFF0000u;

// Raw view shift from t253 (host strips packed shift bits from flat-table words for replacements).
uint u6_raw_shift(ByteAddressBuffer t_shifts, uint w)
{
    return t_shifts.Load(min(w & 0x1FFFFFFFu, U6_GFX_SHIFT_MAX_SLOT) << 2u);
}

// Flat-table descriptor word decode (constant view in heap view vs raw view at slot).
uint u6_flat_slot(uint w)
{
    return min(select(asint(w) < 0, HEAP_VIEW_SLOT, w & 0x1FFFFFFFu), NULL_SLOT);
}

uint u6_flat_cbv_base(uint w)
{
    return min(select(asint(w) < 0, w << 4u, 0u), U6_GFX_RAW_SAFE_OFFSET);
}

uint u6_flat_raw_base(ByteAddressBuffer t_shifts, uint w)
{
    return select(asint(w) < 0, min(w << 4u, U6_GFX_RAW_SAFE_OFFSET), u6_raw_shift(t_shifts, w));
}

// SRV / bindless descriptor slot clamps.
uint u6_srv_slot(uint w)
{
    return min(w & 0x9FFFFFFFu, NULL_SLOT);
}

uint u6_title_slot(uint w)
{
    return min(w & 0x07FFFFFFu, TITLE_LIMIT);
}

// Clamped raw buffer byte address (base + relative).
uint u6_raw_addr(uint baseOff, uint relOff)
{
    return min(min(relOff, U6_GFX_RAW_SAFE_OFFSET) + baseOff, U6_GFX_RAW_SAFE_OFFSET);
}

// Quad-wide boolean tests using 3 lane exchanges (QuadReadAcrossX/Y/Diagonal).
bool u6_quad_any(uint v)
{
    return ((v | QuadReadAcrossX(v) | QuadReadAcrossY(v) | QuadReadAcrossDiagonal(v)) != 0u);
}

bool u6_quad_all(uint v)
{
    return ((v & QuadReadAcrossX(v) & QuadReadAcrossY(v) & QuadReadAcrossDiagonal(v)) != 0u);
}

// Dynamic bitfield & wide multiply helpers (only used when width/offset are non-constant).
uint u6_ubfe(uint w, uint o, uint v)
{
    w &= 31u;
    o &= 31u;
    if (w == 0u) return 0u;
    if (w + o < 32u) return (v << (32u - w - o)) >> (32u - w);
    return v >> o;
}

uint u6_ibfe(uint w, uint o, uint v)
{
    w &= 31u;
    o &= 31u;
    if (w == 0u) return 0u;
    if (w + o < 32u) return asuint(asint(v << (32u - w - o)) >> (32u - w));
    return asuint(asint(v) >> o);
}

uint u6_umul_hi(uint a, uint b)
{
    return (uint)(((uint64_t)a * (uint64_t)b) >> 32u);
}

#endif
