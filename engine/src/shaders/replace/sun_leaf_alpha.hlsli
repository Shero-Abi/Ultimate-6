// sun_leaf_alpha.hlsli: alpha test for sun shadow rays in the twenty RTShadowTrace32HQ /
// RTShadowTrace32TemporalHQ replacement programs (toggleable via LARP_SUN_ALPHA_SHADOWS).
//
// Optimized for Turing / DXIL:
// - Caches `view_shifts` (t253) lookups and `ResourceDescriptorHeap` handles once per buffer
//   (`records`, `geometry`, `uvs`), cutting t253 loads from 23..26 to 3 and handle ops from
//   24..27 to 4 per candidate hit.
// - Checks `kinds` (at+0) early-exit masks (0x3C000, third-path bit 9 and one-sided back-face
//   culling) before touching `threshold` at at+84 (separate cache line).
// - Coalesces contiguous record/geometry/UV reads with Load2 and Load4.
// - Simplifies slot clamping to `min(word & 0x07FFFFFFu, TITLE_LIMIT)`, drops no-op 24-bit
//   masks on 16-bit vertex indices and 6-bit strides, folds snorm16 scale `(1/32767)` once
//   outside the 3 vertex UV unpacks with integer clamp `max(i16, -32767)`, and wraps UVs via
//   `frac()`.
//
// Needs, from the file that includes it: view_heap_layout.hlsli (NULL_SLOT, TITLE_LIMIT) and
// `view_shifts`, the program's t253 space1.

#ifndef LARP_SUN_LEAF_ALPHA_INCLUDED
#define LARP_SUN_LEAF_ALPHA_INCLUDED

// Bit 4 of the 8x8 block flags (console writes 16u to throttle leaf-block ray rate); 0 keeps
// foliage blocks at full ray rate so alpha-tested leaves do not lag behind moving trees.
static const uint SUN_LEAF_BLOCK_MARK = 0u;

// Candidate triangle facing noted in the RayQuery loop before calling siteN_commits().
static bool sun_cand_front = true;

bool sun_note_front(bool front)
{
    sun_cand_front = front;
    return true;
}

ByteAddressBuffer sun_leaf_raw(uint i) { ByteAddressBuffer r = ResourceDescriptorHeap[i]; return r; }
Texture2D<float4> sun_leaf_tex(uint i) { Texture2D<float4> r = ResourceDescriptorHeap[i]; return r; }

// Raw-view base byte shift from t253, looked up once per buffer handle.
uint sun_leaf_shift(uint slot)
{
    return view_shifts.Load<uint>(min(slot, 2097151u) * 4u);
}

// Byte offset through a raw view given its cached shift, bounded and 4-byte aligned as translated.
uint sun_leaf_off(uint shift, uint off)
{
    uint aligned = min(off, 2147483584u) & ~3u;
    uint sum = aligned + shift;
    return sum < shift ? aligned : sum;
}

// View heap slot from a record word: low 27 bits clamped to the title's heap slots (TITLE_LIMIT < NULL_SLOT).
uint sun_leaf_slot(uint word)
{
    return min(word & 0x07FFFFFFu, TITLE_LIMIT);
}

// One 16-bit vertex number from a cluster's vertex list at byte `at` in `geom_buf`.
uint sun_leaf_vertex(ByteAddressBuffer geom_buf, uint geom_shift, uint at)
{
    uint w = geom_buf.Load(sun_leaf_off(geom_shift, at & 2147483644u));
    return (0u != (at & 2u)) ? (w >> 16u) : (w & 65535u);
}

// Vertex UV at byte `at` in `uv_buf`: two floats (Load2), or two snorm16 values clamped >= -1
// multiplied by `snorm_scale = scale * (1.0f / 32767.0f)`.
float2 sun_leaf_uv(ByteAddressBuffer uv_buf, uint uv_shift, uint at, bool floats, float snorm_scale)
{
    uint off = sun_leaf_off(uv_shift, at);
    if (floats)
    {
        return asfloat(uv_buf.Load2(off));
    }
    uint w = uv_buf.Load(off);
    int x = max(int(w << 16u) >> 16, -32767);
    int y = max(int(w) >> 16, -32767);
    return float2(float(x), float(y)) * snorm_scale;
}

// Whether a candidate on the second or third path (R[r] +4 bit 5 clear) commits.
// `whole`: console's R[r] & 7 == 3 decision when no alpha test runs.
bool sun_alpha_commits(bool whole, uint records, uint at, uint primitive, float2 bary, SamplerState s)
{
    uint rec_shift = sun_leaf_shift(records);
    ByteAddressBuffer rec_buf = sun_leaf_raw(records);

    // Load R[r] +0 (kinds) and +4 (flags / swapped bit 6) in one 64-bit load.
    uint2 rec0 = rec_buf.Load2(sun_leaf_off(rec_shift, at));
    uint kinds = rec0.x;

    // Early-exit on `kinds` before touching `threshold` at +84 (different cache line).
    if (0u != (245760u & kinds))
    {
        return whole;
    }
    if (!whole && ((0u != (512u & kinds)) || (!sun_cand_front && (0u == (256u & kinds)))))
    {
        return false;
    }

    float threshold = asfloat(rec_buf.Load(sun_leaf_off(rec_shift, at + 84u)));
    if (!(0.0f < threshold))
    {
        return whole;
    }

    bool swapped = 0u != (64u & rec0.y);
    uint2 rec_slots = rec_buf.Load2(sun_leaf_off(rec_shift, at + 12u));
    uint geometry = sun_leaf_slot(rec_slots.x);
    uint uvs = sun_leaf_slot(rec_slots.y);

    // Triangle vertex numbers from geometry buffer R[r] +12 (single t253 shift + single handle).
    uint geom_shift = sun_leaf_shift(geometry);
    ByteAddressBuffer geom_buf = sun_leaf_raw(NonUniformResourceIndex(geometry));
    uint2 head = geom_buf.Load2(geom_shift);
    uint words = ((head.x << 4u) & 2097136u) | 12u;
    uint p = geom_buf.Load(sun_leaf_off(geom_shift, (primitive << 2u) + words));
    uint cluster = 12u + (32752u & (p >> 17u));
    uint2 cl = geom_buf.Load2(sun_leaf_off(geom_shift, cluster));
    uint list = (words + (head.y << 2u)) + ((((cl.x << 2u) & 65536u) | (65535u & cl.y)) << 1u);
    uint corner0 = sun_leaf_vertex(geom_buf, geom_shift, list + (254u & (p << 1u)));
    uint corner1 = sun_leaf_vertex(geom_buf, geom_shift, list + (254u & (p >> 6u)));
    uint corner2 = sun_leaf_vertex(geom_buf, geom_shift, list + (254u & (p >> 13u)));

    // Vertex UVs from UV buffer R[r] +16 (single t253 shift + single handle).
    uint uv_shift = sun_leaf_shift(uvs);
    ByteAddressBuffer uv_buf = sun_leaf_raw(NonUniformResourceIndex(uvs));
    uint stream = uv_buf.Load(sun_leaf_off(uv_shift, 12u));
    bool floats = 2u == (15u & stream);
    uint stride = 60u & (stream >> 3u);
    uint first = 33554428u & (stream >> 7u);
    float snorm_scale = floats ? 0.0f : (asfloat(uv_buf.Load(sun_leaf_off(uv_shift, 124u))) * (1.0f / 32767.0f));
    uint c0 = swapped ? corner2 : corner0;
    uint c2 = swapped ? corner0 : corner2;
    float2 uv0 = sun_leaf_uv(uv_buf, uv_shift, (c0 * stride) + first, floats, snorm_scale);
    float2 uv1 = sun_leaf_uv(uv_buf, uv_shift, (corner1 * stride) + first, floats, snorm_scale);
    float2 uv2 = sun_leaf_uv(uv_buf, uv_shift, (c2 * stride) + first, floats, snorm_scale);

    // Barycentric UV interpolation, scale/offset fit (Load4 at +68..+80), repeat wrap, alpha test.
    float w0 = (1.0f - bary.x) - bary.y;
    float2 uv = mad(bary.y, uv2, mad(bary.x, uv1, w0 * uv0));
    float4 fit = asfloat(rec_buf.Load4(sun_leaf_off(rec_shift, at + 68u)));
    float2 tuv = mad(fit.xy, uv, fit.zw);
    uint image = sun_leaf_slot(rec_buf.Load(sun_leaf_off(rec_shift, at + 52u)));
    float alpha = sun_leaf_tex(NonUniformResourceIndex(image)).SampleLevel(s, frac(tuv), 0.0f).w;
    return alpha >= threshold;
}

bool sun_leaf_alpha(uint records, uint at, uint primitive, float2 bary, SamplerState s)
{
    return sun_alpha_commits(true, records, at, primitive, bary, s);
}

#endif
