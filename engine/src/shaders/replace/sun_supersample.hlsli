// sun_supersample.hlsli: optional 4-ray sun shadow supersampling for the twenty RTShadowTrace32HQ /
// RTShadowTrace32TemporalHQ replacement programs.
//
// Compiled in two variants by apps/larp/build.rs:
// - `sun-alpha/` (LARP_SUN_SUPERSAMPLE undefined): 1 ray per pixel with optimized sun leaf alpha;
//   sun_ss_mix(own) returns `own` directly with zero extra registers, ballots, or RayQuerys.
// - `sun-4ray/` (-DLARP_SUN_SUPERSAMPLE): 4 rays per pixel (pixel's own ray + 3 donor directions
//   from the next active wave lanes), averaged in sun_ss_mix().
//
// Needs, from the file that includes it: view_heap_layout.hlsli (NULL_SLOT), `table_lists`
// (t252 space1), `view_shifts` (t253 space1), and sun_leaf_alpha.hlsli before it (sun_leaf_raw).

#ifndef LARP_SUN_SUPERSAMPLE_INCLUDED
#define LARP_SUN_SUPERSAMPLE_INCLUDED

#ifdef LARP_SUN_SUPERSAMPLE

// Extra rays traced in the current group: count and lit hits.
static uint sun_ss_count = 0u;
static uint sun_ss_lit = 0u;

void sun_ss_reset()
{
    sun_ss_count = 0u;
    sun_ss_lit = 0u;
}

void sun_ss_add(bool lit)
{
    sun_ss_count = sun_ss_count + 1u;
    sun_ss_lit = sun_ss_lit + (lit ? 1u : 0u);
}

float sun_ss_mix(float own)
{
    float v = (own + float(sun_ss_lit)) / float(1u + sun_ss_count);
    sun_ss_reset();
    return v;
}

// The lane the k-th extra ray (k from 1) borrows its direction from: the k-th active lane
// after this one in `lanes` (modulo this lane's 32-lane sub-group), skipping this lane.
uint sun_ss_donor(uint4 lanes, uint k)
{
    uint lane = WaveGetLaneIndex();
    uint word = (lane < 32u) ? lanes.x : ((lane < 64u) ? lanes.y : ((lane < 96u) ? lanes.z : lanes.w));
    uint me = lane & 31u;
    uint after = (31u == me) ? 0u : (word >> (me + 1u));
    uint before = word & ((1u << me) - 1u);
    uint c_after = countbits(after);
    uint others = c_after + countbits(before);
    if (0u == others)
    {
        return lane;
    }
    uint j = (k - 1u) % others;
    uint pick;
    if (j < c_after)
    {
        uint m = after;
        for (uint i = 0u; i < j; i++)
        {
            m = m & (m - 1u);
        }
        pick = me + 1u + firstbitlow(m);
    }
    else
    {
        uint m = before;
        for (uint i = c_after; i < j; i++)
        {
            m = m & (m - 1u);
        }
        pick = firstbitlow(m);
    }
    return (lane & ~31u) | pick;
}

float3 sun_ss_direction(float3 direction, uint4 lanes, uint k)
{
    return WaveReadLaneAt(direction, sun_ss_donor(lanes, k));
}

// Whether a near hit on a back face nearer than 0.4 continues past the triangle (record bit 13).
bool sun_ss_continues(uint list, uint geometry, uint contribution)
{
    uint slot = table_lists.Load<uint>(list & ~3u);
    uint shift = sun_leaf_shift(slot);
    uint at = ((geometry & 0x00FFFFFFu) + (16383u & contribution)) * 116u;
    uint word = sun_leaf_raw(min(slot, NULL_SLOT)).Load(sun_leaf_off(shift, at));
    return 0u != (word & 8192u);
}

#else

void sun_ss_reset() {}
void sun_ss_add(bool lit) {}
float sun_ss_mix(float own) { return own; }

#endif

#endif
