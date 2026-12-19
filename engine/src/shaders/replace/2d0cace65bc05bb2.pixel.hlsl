// 2d0cace65bc05bb2, pixel: PS_HairStrandVBuffer (hair visibility-buffer rasterizer).
// Runs in 20/33 Prologue windows (0.124 ms avg / 0.394 ms max).
//
// Interface (matches translation 1:1):
// - b0, space0: UserData (16 dwords): ud[2].z = flagBits, ud[3].y = hairInstIdx; tab0 is root parameter 0
//   (vodka: its dword ud[2].x, which U6 does not fill for this stage)
// - b<slot>, space3: the tables' lists of view slots (U6 flat tables, flat_tables.hlsli; vodka read
//   them from t252 at the table dwords of the user data)
// - t253, space1: per-slot raw buffer view byte shifts
// - Inputs: SV_Position (xyz), nointerpolation uint TEXCOORD0, float TEXCOORD6, SV_Barycentrics
// - Output: uint2 SV_Target0
//
// Optimizations vs translated DXIL (321 lines -> ~145 lines):
// - Immediate early discard on 2x2 pixel mask before loading frame-noise buffer or running IGN.
// - Eliminates all 64-bit integer (i64) bit-packing shifts and dead SV_Barycentrics.z packing
//   (pure 32-bit bit-packing; removes 64-bit integer shader requirement completely).

#include "view_heap_layout.hlsli"
#include "flat_tables.hlsli"

cbuffer UserData : register(b0, space0)
{
    uint4 ud[4];
};

LARP_FLAT_TABLE(0)
ByteAddressBuffer t_shifts : register(t253, space1);

static const uint NULL_VIEW_SLOT = NULL_SLOT;
static const uint SHIFT_MAX_SLOT = 2097151u;
static const uint RAW_MAX_OFFSET = 2147483584u;

uint table_word(uint table, uint byte_off)
{
    // `table`: the table's root parameter, a constant at every call; its list is the flat
    // table b<table> space3 (flat_tables.hlsli), as U6 translates this stage (vodka: t252).
    return LARP_FLAT_WORD(0, byte_off);
}

ByteAddressBuffer open_raw(uint table_base, uint byte_off, out uint base_off)
{
    uint w = table_word(table_base, byte_off);
    bool hi = (w >> 31u) != 0u;
    base_off = hi ? (w << 4u) : t_shifts.Load(min(w, SHIFT_MAX_SLOT) << 2u);
    uint slot = min(hi ? HEAP_VIEW_SLOT : w, NULL_VIEW_SLOT);
    return ResourceDescriptorHeap[slot];
}

uint raw_off(uint base_off, uint off)
{
    uint sum = base_off + off;
    return min(max(off, sum), RAW_MAX_OFFSET);
}

struct PSIn
{
    float4 pos  : SV_Position;
    nointerpolation uint tc0 : TEXCOORD0;
    float  tc6  : TEXCOORD6;
    float3 bary : SV_Barycentrics;
};

uint2 main(PSIn inp) : SV_Target0
{
    const uint tab0        = 0u; // root parameter 0: flat table b0 space3 (vodka: ud[2].x)
    const uint flagBits    = ud[2].z;
    const uint hairInstIdx = ud[3].y;

    uint px = uint(inp.pos.x);
    uint py = uint(inp.pos.y);
    uint quadBit = 1u << ((px & 1u) | ((py & 1u) << 1u));

    uint hairMetaBase;
    ByteAddressBuffer hairMetaBuf = open_raw(tab0, 672u, hairMetaBase);
    uint maskWord = hairMetaBuf.Load(raw_off(hairMetaBase, hairInstIdx * 336u + 140u));

    [branch]
    if (((maskWord >> 24u) & quadBit) == 0u)
    {
        discard;
        return uint2(0u, 0u);
    }

    uint frameBase;
    ByteAddressBuffer frameBuf = open_raw(tab0, 416u, frameBase);
    uint frameIdx = frameBuf.Load(frameBase + 1520u);

    uint seed = ((inp.tc0 >> 23u) + frameIdx + 37u) & 63u;
    float fseed = float(seed);
    float sx = mad(5.588238f, fseed, inp.pos.x);
    float sy = mad(5.588238f, fseed, inp.pos.y);
    float ign = frac(52.982918f * frac(mad(0.06711056f, sx, 0.00583715f * sy)));

    [branch]
    if (inp.tc6 < ign)
    {
        discard;
        return uint2(0u, 0u);
    }

    // Pure 32-bit packing identical to the 64-bit shift chain:
    // bits 40..63 = depth24, 27..39 = hairInstIdx, 4..26 = tc0[22:0], 1..3 = flagBits, 0 = 0.
    uint depth24 = uint(mad(16777215.0f, saturate(inp.pos.z), 0.5f));
    uint s1_lo = (depth24 << 13u) | hairInstIdx;
    uint s1_hi = depth24 >> 19u;
    uint s2_lo = (s1_lo << 23u) | (inp.tc0 & 0x7FFFFFu);
    uint s2_hi = (s1_hi << 23u) | (s1_lo >> 9u);
    uint s3_lo = (s2_lo << 3u) | flagBits;
    uint s3_hi = (s2_hi << 3u) | (s2_lo >> 29u);
    uint out_lo = s3_lo << 1u;
    uint out_hi = (s3_hi << 1u) | (s3_lo >> 31u);

    return uint2(out_lo, out_hi);
}
