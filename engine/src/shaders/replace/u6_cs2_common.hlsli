#ifndef U6_CS2_COMMON_HLSLI
#define U6_CS2_COMMON_HLSLI

// U6 R14 shared Turing-optimized HLSL SM 6.6 helpers for heavy compute shaders (Sub1 CS2).
// Includes view_heap_layout.hlsli so apps/larp/build.rs emits both 1M and heap-2097152/ variants.
#include "view_heap_layout.hlsli"

static const uint U6_SHIFT_MAX_SLOT   = 2097151u;
static const uint U6_RAW_MAX_OFFSET   = 2147483584u;
static const uint U6_RAW_SAFE_OFFSET  = 2147418112u;
static const uint U6_BUF_MAX_INDEX    = 134217727u;
static const uint U6_SAMPLER_MAX_SLOT = 2047u;

struct U6BindlessCBV
{
    float4 m[4096];
};

// Descriptor heap accessors (uniform vs NonUniformResourceIndex).
ConstantBuffer<U6BindlessCBV> u6_cbv(uint slot)    { ConstantBuffer<U6BindlessCBV> r = ResourceDescriptorHeap[slot]; return r; }
ConstantBuffer<U6BindlessCBV> u6_cbv_nu(uint slot) { ConstantBuffer<U6BindlessCBV> r = ResourceDescriptorHeap[NonUniformResourceIndex(slot)]; return r; }

ByteAddressBuffer     u6_bab(uint slot)        { ByteAddressBuffer r     = ResourceDescriptorHeap[slot]; return r; }
ByteAddressBuffer     u6_bab_nu(uint slot)     { ByteAddressBuffer r     = ResourceDescriptorHeap[NonUniformResourceIndex(slot)]; return r; }
RWByteAddressBuffer   u6_rwbab(uint slot)      { RWByteAddressBuffer r   = ResourceDescriptorHeap[slot]; return r; }
Buffer<float4>        u6_buf_f4(uint slot)     { Buffer<float4> r        = ResourceDescriptorHeap[slot]; return r; }
Buffer<float4>        u6_buf_f4_nu(uint slot)  { Buffer<float4> r        = ResourceDescriptorHeap[NonUniformResourceIndex(slot)]; return r; }
Buffer<uint4>         u6_buf_u4(uint slot)     { Buffer<uint4> r         = ResourceDescriptorHeap[slot]; return r; }
RWBuffer<float4>      u6_rwbuf_f4(uint slot)   { RWBuffer<float4> r      = ResourceDescriptorHeap[slot]; return r; }
Texture1D<float4>     u6_tex1d(uint slot)      { Texture1D<float4> r     = ResourceDescriptorHeap[slot]; return r; }
Texture1D<float4>     u6_tex1d_nu(uint slot)   { Texture1D<float4> r     = ResourceDescriptorHeap[NonUniformResourceIndex(slot)]; return r; }
Texture2D<float4>     u6_tex2d(uint slot)      { Texture2D<float4> r     = ResourceDescriptorHeap[slot]; return r; }
Texture2D<float4>     u6_tex2d_nu(uint slot)   { Texture2D<float4> r     = ResourceDescriptorHeap[NonUniformResourceIndex(slot)]; return r; }
Texture2D<uint4>      u6_tex2d_u4(uint slot)   { Texture2D<uint4> r      = ResourceDescriptorHeap[slot]; return r; }
Texture2D<uint4>      u6_tex2d_u4_nu(uint slot){ Texture2D<uint4> r      = ResourceDescriptorHeap[NonUniformResourceIndex(slot)]; return r; }
Texture2DArray<float4> u6_tex2darr(uint slot)  { Texture2DArray<float4> r = ResourceDescriptorHeap[slot]; return r; }
Texture2DArray<float4> u6_tex2darr_nu(uint s)  { Texture2DArray<float4> r = ResourceDescriptorHeap[NonUniformResourceIndex(s)]; return r; }
Texture3D<uint4>      u6_tex3d_u4(uint slot)   { Texture3D<uint4> r      = ResourceDescriptorHeap[slot]; return r; }
TextureCube<float4>   u6_texcube(uint slot)    { TextureCube<float4> r   = ResourceDescriptorHeap[slot]; return r; }
TextureCube<float4>   u6_texcube_nu(uint slot) { TextureCube<float4> r   = ResourceDescriptorHeap[NonUniformResourceIndex(slot)]; return r; }
RWTexture2D<float4>   u6_rwtex2d(uint slot)    { RWTexture2D<float4> r   = ResourceDescriptorHeap[slot]; return r; }

SamplerState          u6_samp(uint slot)       { SamplerState s          = SamplerDescriptorHeap[slot]; return s; }
SamplerState          u6_samp_nu(uint slot)    { SamplerState s          = SamplerDescriptorHeap[NonUniformResourceIndex(slot)]; return s; }

// Table & raw-view shift helpers (replacement ABI: t252 words have bits 29..30 stripped by draw.rs;
// raw buffer shifts live in t253).
uint u6_shift(ByteAddressBuffer t_shifts, uint w)
{
    return t_shifts.Load(min(w, U6_SHIFT_MAX_SLOT) << 2u);
}

uint u6_raw_addr(uint baseOff, uint relOff)
{
    return min(min(relOff, U6_RAW_SAFE_OFFSET) + baseOff, U6_RAW_SAFE_OFFSET);
}

// 32-wide Turing warp helpers.
uint u6_first_active_u32(uint val, bool active)
{
    uint mask = WaveActiveBallot(active).x;
    return select(mask != 0u, WaveReadLaneAt(val, firstbitlow(mask)), WaveReadLaneFirst(val));
}

uint u6_pack_h2(float2 v)
{
    uint2 p = f32tof16(v);
    return p.x | (p.y << 16u);
}

float u6_max_zero(float x)
{
    return select(x > 0.0f, x, 0.0f);
}

float u6_min_zero(float x)
{
    return select(x < 0.0f, x, 0.0f);
}

uint u6_tex_size(Texture1D<float4> tex, uint level, out uint levels)
{
    uint w;
    tex.GetDimensions(level, w, levels);
    return w;
}

uint2 u6_tex_size(Texture2D<float4> tex, uint level, out uint levels)
{
    uint2 wh;
    tex.GetDimensions(level, wh.x, wh.y, levels);
    return wh;
}

uint u6_ubfe(uint base, uint offset, uint count)
{
    uint mask = select(count >= 32u, 0xffffffffu, ((1u << count) - 1u));
    return (base >> offset) & mask;
}

int u6_ibfe(int base, uint offset, uint count)
{
    int mask = select(count >= 32u, -1, (int(1u << count) - 1));
    int masked = (base >> offset) & mask;
    uint ext = (32u - count) & 31u;
    return (masked << ext) >> ext;
}

void u6_umul_ext(uint x, uint y, out uint msb, out uint lsb)
{
    uint64_t p = (uint64_t)x * (uint64_t)y;
    lsb = (uint)p;
    msb = (uint)(p >> 32u);
}

// On-demand clustered-light clip-plane evaluator (planes 1..7):
// Eliminates 28 unconditional float preloads (-28 live VGPRs/light) and 4 x 7-deep ternary trees,
// loading only the active clip planes via 128-bit Load<float4> when numPlanes > 1.
float u6_eval_clip_planes_1_7(ByteAddressBuffer lightBuf, uint lightBaseOff, uint lightByteOff, uint numPlanes, float atten, float3 negDelta, uint defaultOff)
{
    [loop]
    for (uint k = 1u; k < numPlanes; ++k)
    {
        uint off = select(k < 8u, 160u + (k << 5u), defaultOff);
        float4 pk = lightBuf.Load<float4>(u6_raw_addr(lightBaseOff, lightByteOff | off));
        float dk = saturate(mad(negDelta.z, pk.z, mad(negDelta.x, pk.x, negDelta.y * pk.y)) + pk.w);
        atten *= (dk * dk);
    }
    return atten;
}

float u6_eval_clip_planes_1_7_legacy(ByteAddressBuffer lightBuf, uint lightBaseOff, uint lightByteOff, uint numPlanes, float atten, float3 negDelta, uint defaultOff)
{
    [loop]
    for (uint k = 1u; k < numPlanes; ++k)
    {
        uint off = select(k < 8u, 160u + (k << 5u), defaultOff);
        float4 pk = lightBuf.Load<float4>(u6_raw_addr(lightBaseOff, lightByteOff | off));
        float yk = select(pk.y == 0.0f, 0.0f, negDelta.y * pk.y);
        float dk = saturate(mad(negDelta.z, pk.z, mad(negDelta.x, pk.x, yk)) + pk.w);
        atten *= (dk * dk);
    }
    return atten;
}

#endif
