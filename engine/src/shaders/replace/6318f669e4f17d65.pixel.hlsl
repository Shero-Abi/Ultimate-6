// 6318f669e4f17d65, pixel: fullscreen tonemap/post-process pass with vertex 7affbd5bbaa830f3 (1.068 ms top PS).
// U6 R14 universal SM 6.6 deep optimization (all NVIDIA RTX 20/30/40/50 & SM 6.6 GPUs).
#include "u6_gfx_common.hlsli"

cbuffer UserData : register(b0, space0) { uint4 ud[1]; };
LARP_FLAT_TABLE(1)
LARP_FLAT_TABLE(0)
SamplerState imm_s2 : register(s0, space0); // title sampler t2
SamplerState imm_s3 : register(s1, space0); // title sampler t3
SamplerState imm_s0 : register(s2, space0); // title sampler t0
ByteAddressBuffer t_shifts : register(t253, space1);

float u6_med3_f32(float a, float b, float c)
{
    float mn = min(a, b);
    bool anyNan = or(or((asuint(a) & 0x7FFFFFFFu) > 0x7F800000u,
                        (asuint(b) & 0x7FFFFFFFu) > 0x7F800000u),
                     (asuint(c) & 0x7FFFFFFFu) > 0x7F800000u);
    return select(anyNan, min(mn, c), max(mn, min(max(a, b), c)));
}

float u6_eval_vignette(ByteAddressBuffer h17, uint base18, float u, float v, float strength)
{
    float4 p592 = h17.Load<float4>(base18 + 592u);
    float4 p624 = h17.Load<float4>(base18 + 624u);
    float4 p640 = h17.Load<float4>(base18 + 640u);
    float du = u - p592.x;
    float dv = v - p592.y;
    float ry = p592.w * mad(p624.w, dv, p624.z * du);
    float rx = p592.z * mad(p624.y, dv, p624.x * du);
    float d = max(0.0f, p640.w * mad(rx, rx, mad(ry, ry, -p640.x)));
    float falloff = select(1.0f > d,
        1.0f - exp2(-10.0f * d),
        0.99805f + select(0.0f < (-1.0f + d), exp2(10.0f * (-2.0f + d)), 0.0f));
    return strength * falloff;
}

float u6_eval_lut1d_ch(float v, float4 bounds, float2 slopes, float2 scaleOff, Texture1D<float4> lut)
{
    bool lo = (bounds.x > v);
    bool hi = (bounds.y < v);
    if (or(hi, lo))
    {
        return select(lo, mad(slopes.x, v - bounds.x, bounds.z), mad(slopes.y, v - bounds.y, bounds.w));
    }
    return lut.SampleLevel(imm_s3, mad(scaleOff.x, v, scaleOff.y), 0.0f).x;
}

void main(
    float4 in0 : SV_Position,
    linear float4 in1 : TEXCOORD0,
    linear float in2 : TEXCOORD1,
    out float4 out0 : SV_Target0)
{
    float _3 = in1.x;
    float _4 = in1.y;

    uint4 _8 = flat_table_1[10u];
    uint _9 = _8.z;
    uint _18 = u6_flat_cbv_base(_9);
    ByteAddressBuffer h17 = ResourceDescriptorHeap[u6_flat_slot(_9)];

    float3 _20 = h17.Load<float3>(_18 + 1300u);
    uint _22 = asuint(_20.x);

    uint4 _49 = flat_table_1[8u];
    float2 _52 = h17.Load<float2>(min(select(asint(_9) < 0, _9 << 4u, 0u), 0x7FFFFFC0u) + 8u);
    float _72 = 0.0f;
    if (_52.x != 0.0f)
    {
        Texture2D<float4> h63 = ResourceDescriptorHeap[u6_srv_slot(_49.x)];
        float _65 = h63.SampleLevel(imm_s2, float2(_3, _4), 0.0f).x;
        _72 = _52.x * (1.0f / ((_52.y + 1.0f) - _65));
    }

    uint4 _73 = flat_table_1[9u];
    Texture2D<float4> h78 = ResourceDescriptorHeap[u6_srv_slot(_73.z)];
    float3 _79 = h78.Sample(imm_s3, float2(_3, _4)).xyz;

    uint4 _107 = flat_table_1[2u];
    Texture2D<float4> h112 = ResourceDescriptorHeap[u6_srv_slot(_107.z)];
    float4 _113 = h112.SampleLevel(imm_s0, float2(_3, _4), 0.0f);
    float _121 = 1.0f - _113.w;

    uint4 _127 = flat_table_1[1u];
    Texture2D<float4> h132 = ResourceDescriptorHeap[u6_srv_slot(_127.x)];
    float3 _133 = h132.Load(int3(2, 0, 0)).xyz;
    float3 _223 = h132.Load(int3(3, 0, 0)).xyz;

    float _120 = h17.Load<float>(_18 + 800u);
    float4 _44 = h17.Load<float4>(_18 + 784u);

    // Vertical color-grade curve (freeing _84.._102 before loading _155.._173)
    float _329, _330, _331;
    {
        float4 _84 = h17.Load<float4>(_18 + 656u);
        float4 _90 = h17.Load<float4>(_18 + 672u);
        float4 _96 = h17.Load<float4>(_18 + 688u);
        float4 _102 = h17.Load<float4>(_18 + 704u);
        float4 _155 = h17.Load<float4>(_18 + 720u);

        float _142 = saturate(_84.w + saturate(_102.y * _4));
        float _144 = saturate(saturate(_102.x * saturate(_4 - _90.w)) - _96.w);
        float _149 = max(_120, mad(_102.z, _133.x, _84.x));
        float _150 = max(_120, mad(_102.z, _133.x, _84.y));
        float _151 = max(_120, mad(_102.z, _133.x, _84.z));
        float _179 = max(_120, mad(_102.w, _133.y, _90.x));
        float _178 = max(_120, mad(_102.w, _133.y, _90.y));
        float _180 = max(_120, mad(_102.w, _133.y, _90.z));
        float _184 = max(_120, mad(_155.x, _133.z, _96.x));
        float _185 = max(_120, mad(_155.x, _133.z, _96.y));
        float _186 = max(_120, mad(_155.x, _133.z, _96.z));
        float _196 = mad(_44.z, mad(_184 + _149, 0.5f, -_179), _179);
        float _197 = mad(_44.z, mad(_185 + _150, 0.5f, -_178), _178);
        float _198 = mad(_44.z, mad(_186 + _151, 0.5f, -_180), _180);
        float _202 = mad(_196 - _149, _142, _149);
        float _203 = mad(_197 - _150, _142, _150);
        float _204 = mad(_198 - _151, _142, _151);

        float yR = mad(mad(_184 - _196, _144, _196) - _202, _4, _202) * mad(_121, _79.x, _113.x);
        float yG = mad(mad(_185 - _197, _144, _197) - _203, _4, _203) * mad(_121, _79.y, _113.y);
        float yB = mad(mad(_186 - _198, _144, _198) - _204, _4, _204) * mad(_121, _79.z, _113.z);

        // Horizontal color-grade curve (all 7 redundant WaveReadLaneFirst + IsHelperLane eliminated: 100% uniform)
        float4 _161 = h17.Load<float4>(_18 + 736u);
        float4 _167 = h17.Load<float4>(_18 + 752u);
        float4 _173 = h17.Load<float4>(_18 + 768u);

        float _222 = saturate(saturate(_173.y * saturate(_3 - _167.x)) - _173.x);
        float _230 = saturate(_161.x + saturate(_173.z * _3));
        float _252 = max(_120, mad(_44.y, _223.z, _167.y));
        float _262 = max(_120, mad(_44.y, _223.z, _167.z));
        float _274 = max(_120, mad(_44.y, _223.z, _167.w));
        float _238 = max(_120, mad(_173.w, _223.x, _155.y));
        float _242 = max(_120, mad(_173.w, _223.x, _155.z));
        float _258 = max(_120, mad(_173.w, _223.x, _155.w));
        float _259 = max(_120, mad(_44.x, _223.y, _161.y));
        float _265 = max(_120, mad(_44.x, _223.y, _161.z));
        float _266 = max(_120, mad(_44.x, _223.y, _161.w));
        float _290 = mad(mad(_252 + _238, 0.5f, -_259), _44.w, _259);
        float _300 = mad(mad(_262 + _242, 0.5f, -_265), _44.w, _265);
        float _296 = mad(_44.w, mad(_274 + _258, 0.5f, -_266), _266);
        float _308 = mad(_290 - _238, _230, _238);
        float _315 = mad(_300 - _242, _230, _242);
        float _312 = mad(_296 - _258, _230, _258);

        _331 = yR * mad(mad(_252 - _290, _222, _290) - _308, _3, _308);
        _330 = yG * mad(mad(_262 - _300, _222, _300) - _315, _3, _315);
        _329 = yB * mad(mad(_274 - _296, _222, _296) - _312, _3, _312);
    }

    float2 _268 = h17.Load<float2>(_18 + 80u);
    float _410 = _331;
    float _412 = _330;
    float _411 = _329;
    if (asuint(_268.x) != 0u)
    {
        float _335 = h17.Load<float>(_18 + 620u);
        float _388 = 0.0f;
        if (_335 != 0.0f)
        {
            _388 = u6_eval_vignette(h17, _18, _3, _4, _335);
        }
        float _392 = saturate(mad(saturate(_388), _268.y, _268.x));
        Texture2D<float4> h397 = ResourceDescriptorHeap[u6_srv_slot(_73.x)];
        float3 _398 = h397.Sample(imm_s3, float2(_3, _4)).xyz;
        _410 = mad(_398.x - _331, _392, _331);
        _412 = mad(_398.y - _330, _392, _330);
        _411 = mad(_398.z - _329, _392, _329);
    }

    uint4 _415 = flat_table_0[1u];
    uint _416 = _415.x;
    ByteAddressBuffer h423 = ResourceDescriptorHeap[u6_flat_slot(_416)];
    float _429 = h423.Load<float>(u6_flat_raw_base(t_shifts, _416));
    float _431 = _429 * _410;
    float _430 = _429 * _412;
    float _432 = _429 * _411;
    float _435 = mad(0.0721f, _432, mad(0.2125f, _431, 0.7154f * _430));

    // Fused exposure-weight lookup + eliminated 2 redundant WaveReadLaneFirst + IsHelperLane
    bool _414 = (h17.Load(_18 + 1040u) != 0u);
    uint4 _436 = flat_table_1[0u];
    float2 expWeights;
    if (_414)
    {
        Buffer<float4> h446 = ResourceDescriptorHeap[u6_srv_slot(_436.x)];
        expWeights = h446.Load(0u).xy;
    }
    else
    {
        expWeights = h17.Load<float2>(_18 + 1000u);
    }
    float _466 = saturate(expWeights.x);
    float _469 = saturate(expWeights.y);
    float _781 = in1.z;
    if ((asuint(_469) | asuint(_466)) != 0u)
    {
        Texture2D<float4> h483 = ResourceDescriptorHeap[u6_srv_slot(_107.x)];
        float3 _484 = h483.Sample(imm_s3, float2(_3, _4)).xyz;
        float2 _489 = h17.Load<float2>(_18 + 1076u);
        float _499 = mad(0.0721f, _429 * _484.z, mad(0.2125f, _429 * _484.x, 0.7154f * (_429 * _484.y)));
        float _514 = u6_med3_f32(_499, _489.x, _489.y);

        float4 _543 = h17.Load<float4>(_18 + 1008u);
        float4 _614 = h17.Load<float4>(_18 + 1056u);
        float _615 = _614.x;
        float _617 = _614.y;
        float _619 = _614.z;
        float _620 = _614.w;

        float evAvg, evPix;
        if (_414)
        {
            // Single Load<float4> replaces 3 separate loads (Load(1024) + Load3(1028) + Load4(1024))
            // Single uniform branch replaces 2 separate if (c1024.w == 0) checks
            float4 c1024 = h17.Load<float4>(_18 + 1024u);
            float lAvg = log2(c1024.x * (1.0f / max(1e-06f, _514)));
            float lPix = log2(c1024.x * (1.0f / max(1e-06f, _435)));
            float corrAvg = c1024.z;
            float corrPix = c1024.z;
            if (asuint(c1024.w) == 0u)
            {
                Texture1D<float4> hLutExp = ResourceDescriptorHeap[u6_srv_slot(flat_table_1[3u].z)];
                float invSpan = 1.0f / (_543.y - _543.x);
                float tA = u6_med3_f32(lAvg, _543.x, _543.y) - _543.x;
                float sA = hLutExp.SampleLevel(imm_s3, select(tA == 0.0f, 0.0f, tA * invSpan), 0.0f).x;
                corrAvg = u6_med3_f32(sA, _543.z, _543.w);

                float tP = u6_med3_f32(lPix, _543.x, _543.y) - _543.x;
                float sP = hLutExp.SampleLevel(imm_s3, select(tP == 0.0f, 0.0f, tP * invSpan), 0.0f).x;
                corrPix = u6_med3_f32(sP, _543.z, _543.w);
            }
            evAvg = mad(c1024.y, corrAvg, lAvg);
            evPix = mad(c1024.y, corrPix, lPix);
        }
        else
        {
            // Single Load<float4> replaces 4 separate loads (Load3(900)+Load(912) loaded twice)
            float4 c900 = h17.Load<float4>(_18 + 900u);
            evAvg = mad(c900.x, 0.6931472f * log2(c900.z + _514), c900.y + mad(c900.w, _514, -10.0f));
            evPix = mad(c900.x, 0.6931472f * log2(c900.z + _435), c900.y + mad(c900.w, _435, -10.0f));
        }

        float _635 = u6_med3_f32(evAvg, _615, _617);
        float _647 = _619 + mad(_620 * abs(_635), asfloat(select(or(0.0f < _635, 0.0f > _635), 0x3F800000u | (0x80000000u & asuint(_635)), 0u)), _635);
        float _32 = in2;
        float _660 = mad(_466, u6_med3_f32(_647, _615, _617) - _32, _32);

        float _752 = u6_med3_f32(evPix, _615, _617);
        float _764 = _619 + mad(_620 * abs(_752), asfloat(select(or(0.0f < _752, 0.0f > _752), 0x3F800000u | (0x80000000u & asuint(_752)), 0u)), _752);
        _781 = exp2(mad(_469, u6_med3_f32(_764, _615, _617) - _660, _660));
    }

    float4 _783 = h17.Load<float4>(_18 + 608u);
    float _850 = _431;
    float _849 = _430;
    float _851 = _432;
    if (asuint(_783.w) != 0u)
    {
        float _837 = 0.0f;
        if (_783.w != 0.0f)
        {
            _837 = u6_eval_vignette(h17, _18, _3, _4, _783.w);
        }
        _850 = mad(mad(_783.x, _431, -_431), _837, _431);
        _849 = mad(mad(_783.y, _430, -_430), _837, _430);
        _851 = mad(mad(_783.z, _432, -_432), _837, _432);
    }

    // Blue-noise frame index & texture handle shared across bloom jitter and final dither
    uint _853 = _415.z;
    ByteAddressBuffer h985 = ResourceDescriptorHeap[u6_flat_slot(_853)];
    uint _frameSlice = h985.Load(u6_flat_raw_base(t_shifts, _853) + 1520u) & 31u;
    Texture2DArray<float4> hBlueNoise = ResourceDescriptorHeap[u6_srv_slot(flat_table_0[5u].y)];
    uint px = 63u & asuint((int)in0.x);
    uint py = 63u & asuint((int)in0.y);
    float _1703;

    bool _852 = (_22 != 0u);
    float _1412, _1413, _1414;
    if (_852)
    {
        float4 _920 = h17.Load<float4>(_18 + 960u);
        uint4 _924 = flat_table_1[7u];
        float _983 = 1.0f;
        if (asuint(_920.x) != 0u)
        {
            float4 _926 = h132.Load(int3(4, 0, 0));
            float _934 = h17.Load<float>(_18 + 976u);
            float _935 = log2(in1.z);
            float _937 = log2(1e-08f + _435);
            float _940 = log2(1e-08f + _926.y);
            float _944 = _935 + _937;
            Texture3D<float4> h953 = ResourceDescriptorHeap[u6_srv_slot(_73.y)];
            float2 _954 = h953.Sample(imm_s3, float3(_3, _4, mad(0.96875f * (_937 - _940), 1.0f / max(1e-08f, log2(1e-08f + _926.z) - _940), 0.015625f))).xy;
            Texture2D<float4> h961 = ResourceDescriptorHeap[u6_srv_slot(_924.y)];
            float _963 = h961.Sample(imm_s3, float2(_3, _4)).x;
            float _969 = select(0.001f > _954.y, _963, select(_954.x == 0.0f, 0.0f, _954.x * (1.0f / _954.y)));
            float _973 = mad(_934, _963 - _969, _969 + _935);
            float _974 = 2.473931f + _973;
            _983 = exp2(mad(select(0.0f < _974, _920.z, _920.y), _974, mad(_920.w, _944 - _973, -2.473931f - _944)));
        }

        float2 _992 = h17.Load<float2>(_18 + 64u);
        float3 _996 = h17.Load<float3>(_18 + 1312u);
        uint _1004 = _8.y;
        ByteAddressBuffer h1012 = ResourceDescriptorHeap[u6_flat_slot(_1004)];
        float2 _1015 = h1012.Load<float2>(u6_flat_cbv_base(_1004) + 64u);

        // Fetch blue noise once and reuse _1023 for final dither (_1703), saving a full-screen 2DArray texture fetch!
        float _1023 = hBlueNoise.Load(int4(px, py, _frameSlice, 0)).x;
        float _1025 = hBlueNoise.Load(int4(py, px, _frameSlice, 0)).x;
        _1703 = _1023;

        Texture2D<float4> h1037 = ResourceDescriptorHeap[u6_srv_slot(_73.w)];
        float3 _1038 = h1037.Sample(imm_s0, float2(mad(_1015.x * _992.y, mad(_1023, 2.0f, -1.0f), _3),
                                                    mad(_1015.y * _992.y, mad(_1025, 2.0f, -1.0f), _4))).xyz;
        float _5 = in1.z;
        float _1063 = max(0.0f, mad(_992.x, _429 * select(isfinite(_1038.x), min(max(_1038.x, 0.0f), 65504.0f), 0.0f), _983 * _850) * _5);
        float _1064 = max(0.0f, mad(_992.x, _429 * select(isfinite(_1038.y), min(max(_1038.y, 0.0f), 65504.0f), 0.0f), _983 * _849) * _5);
        float _1065 = max(0.0f, mad(_992.x, _429 * select(isfinite(_1038.z), min(max(_1038.z, 0.0f), 65504.0f), 0.0f), _983 * _851) * _5);

        float _1106 = _1063;
        float _1105 = _1064;
        float _1107f = _1065;
        if (asuint(_996.y) != 0u)
        {
            float _1067 = _996.x;
            if (_1067 == 0.0f)
            {
                _1106 = 0.0f;
                _1105 = 0.0f;
                _1107f = 0.0f;
            }
            else
            {
                float _1070 = _20.z;
                float _1071 = 1.0f / _1067;
                bool _1085 = (_1070 == 0.0f);
                _1106 = _1067 * exp2(select(_1085, 0.0f, _1070 * log2(select(_1063 == 0.0f, 0.0f, _1063 * _1071))));
                _1105 = _1067 * exp2(select(_1085, 0.0f, _1070 * log2(select(_1064 == 0.0f, 0.0f, _1064 * _1071))));
                _1107f = _1067 * exp2(select(_1085, 0.0f, _1070 * log2(select(_1065 == 0.0f, 0.0f, _1065 * _1071))));
            }
        }

        // Sunk from L123: _852 == true implies _22 != 0u, so _42 check directly reads h17.Load(_18 + 1280u) != 0u.
        float _1225 = _1106;
        float _1224 = _1105;
        float _1230 = _1107f;
        if (h17.Load(_18 + 1280u) != 0u)
        {
            float4 _1112 = h17.Load<float4>(_18 + 1328u);
            float2 _1118 = h17.Load<float2>(_18 + 1284u);
            float2 _1127 = h17.Load<float2>(_18 + 1344u);
            Texture1D<float4> hLut1D = ResourceDescriptorHeap[u6_srv_slot(flat_table_1[5u].z)];
            _1225 = u6_eval_lut1d_ch(_1106, _1112, _1127, _1118, hLut1D);
            _1224 = u6_eval_lut1d_ch(_1105, _1112, _1127, _1118, hLut1D);
            _1230 = u6_eval_lut1d_ch(_1107f, _1112, _1127, _1118, hLut1D);
        }

        Texture3D<float4> h1248 = ResourceDescriptorHeap[u6_srv_slot(flat_table_1[4u].z)];
        float3 _1249 = h1248.SampleLevel(imm_s3, float3(
            mad(0.06926408f, log2(0.003105052f + select(isfinite(_1225), _1225, 0.0f)), 0.5922053f),
            mad(0.06926408f, log2(0.003105052f + select(isfinite(_1224), _1224, 0.0f)), 0.5922053f),
            mad(0.06926408f, log2(0.003105052f + select(isfinite(_1230), _1230, 0.0f)), 0.5922053f)), 0.0f).xyz;

        uint _1253 = _436.w;
        uint _1264 = u6_flat_raw_base(t_shifts, _1253);
        ByteAddressBuffer h1260 = ResourceDescriptorHeap[u6_flat_slot(_1253)];
        float3 _1372 = _1249;
        if (asint(h1260.Load(_1264)) >= 1)
        {
            Texture3D<float4> h1278 = ResourceDescriptorHeap[u6_srv_slot(flat_table_1[6u].x)];
            float3 _1279 = h1278.SampleLevel(imm_s3, mad(0.969697f, _1249, 0.015151516f), 0.0f).xyz;
            float4 _1284 = h1260.Load<float4>(_1264 + 16u);
            float4 _1290 = h1260.Load<float4>(_1264 + 32u);
            float2 _1318 = h1260.Load<float2>(_1264 + 48u);
            Texture2D<float4> h1299 = ResourceDescriptorHeap[u6_srv_slot(_49.w)];
            float3 _1300 = h1299.Sample(imm_s3, float2(_3, _4)).xyz;

            float _1311 = -_1284.w;
            float _1324 = saturate(select(_1284.z > _72,
                saturate(select(_1284.y == 0.0f, 0.0f, (_72 - _1284.x) * _1284.y)),
                saturate(select(_1311 == 0.0f, 0.0f, _1311 * (_72 - _1284.z)) + 1.0f)) + _1290.x);
            float _1334 = mad(_1279.x - _1249.x, _1324, _1249.x);
            float _1333 = mad(_1279.y - _1249.y, _1324, _1249.y);
            float _1335 = mad(_1279.z - _1249.z, _1324, _1249.z);

            Texture3D<float4> h1350 = ResourceDescriptorHeap[u6_srv_slot(_127.z)];
            float3 _1351 = h1350.SampleLevel(imm_s3, float3(
                mad(0.969697f, _1334, 0.015151516f),
                mad(0.969697f, _1333, 0.015151516f),
                mad(0.969697f, _1335, 0.015151516f)), 0.0f).xyz;
            float _1340 = -_1318.x;
            float _1358 = saturate(select(_1290.w > _72,
                saturate(select(_1290.z == 0.0f, 0.0f, (_72 - _1290.y) * _1290.z)),
                saturate(select(_1340 == 0.0f, 0.0f, _1340 * (_72 - _1290.w)) + 1.0f)) + _1318.y);
            float _1360 = mad(0.0722f, _1300.z, mad(0.2126f, _1300.x, 0.7152f * _1300.y));
            _1372.x = mad((_1351.x - _1334) * _1358, _1360, _1334);
            _1372.y = mad((_1351.y - _1333) * _1358, _1360, _1333);
            _1372.z = mad((_1351.z - _1335) * _1358, _1360, _1335);
        }

        float _1378 = 1.0f / _996.z;
        float _1382 = _996.z - 1.0f;
        float _1386 = select(_1382 == 0.0f, 0.0f, _1382 * _1378);
        float _1388 = 0.5f * _1378;
        Texture3D<float4> h1406 = ResourceDescriptorHeap[u6_srv_slot(_924.w)];
        float3 _1407 = h1406.SampleLevel(imm_s3, float3(
            mad(_1386, mad(0.071428575f, log2(mad(0.18f, exp2(14.0f * (-0.4183773f + _1372.x)), 1e-07f)), 0.5950867f), _1388),
            mad(_1386, mad(0.071428575f, log2(mad(0.18f, exp2(14.0f * (-0.4183773f + _1372.y)), 1e-07f)), 0.5950867f), _1388),
            mad(_1386, mad(0.071428575f, log2(mad(0.18f, exp2(14.0f * (-0.4183773f + _1372.z)), 1e-07f)), 0.5950867f), _1388)), 0.0f).xyz;
        _1412 = _1407.x;
        _1413 = _1407.y;
        _1414 = _1407.z;
    }
    else
    {
        Buffer<float4> h873 = ResourceDescriptorHeap[u6_srv_slot(_436.y)];
        float3 _874 = h873.Load(0u).xyz;
        float4 _880 = h873.Load(1u);
        float _888 = max(0.0f, _850 * _781);
        float _887 = max(0.0f, _849 * _781);
        float _886 = max(0.0f, _851 * _781);
        float _904 = -_880.w;
        bool _908 = (_874.z == 0.0f);
        _1412 = saturate(select(_908, 0.0f, mad(mad(mad(_888, _874.x, _880.x), _888, _880.y), 1.0f / mad(mad(_888, _874.x, _874.y), _888, _880.z), _904) * _874.z));
        _1413 = saturate(select(_908, 0.0f, mad(mad(mad(_887, _874.x, _880.x), _887, _880.y), 1.0f / mad(mad(_887, _874.x, _874.y), _887, _880.z), _904) * _874.z));
        _1414 = saturate(select(_908, 0.0f, mad(mad(mad(_886, _874.x, _880.x), _886, _880.y), 1.0f / mad(mad(_886, _874.x, _874.y), _886, _880.z), _904) * _874.z));
        _1703 = hBlueNoise.Load(int4(63u & (uint)in0.x, 63u & (uint)in0.y, _frameSlice, 0)).x;
    }

    float4 _1416 = h17.Load<float4>(_18 + 544u);
    float _1536 = _1412;
    float _1537 = _1413;
    float _1538 = _1414;
    if (asuint(_1416.w) != 0u)
    {
        float4 _1425 = h17.Load<float4>(_18 + 528u);
        float4 _1431 = h17.Load<float4>(_18 + 560u);
        float4 _1437 = h17.Load<float4>(_18 + 576u);
        float _1441 = _3 - _1425.x;
        float _1442 = _4 - _1425.y;
        float _1447 = _1425.w * mad(_1431.w, _1442, _1431.z * _1441);
        float _1448 = _1425.z * mad(_1431.y, _1442, _1431.x * _1441);
        Texture1D<float4> h1458 = ResourceDescriptorHeap[u6_srv_slot(_127.y)];
        float _1462 = _1416.w * h1458.Sample(imm_s3, saturate(mad(_1448, _1448, mad(_1447, _1447, -_1437.x)) * _1437.w)).w;

        float _1439 = _1437.z;
        float _1481 = _1412, _1482 = _1413, _1483 = _1414;
        if (!(_1439 <= 1.0f))
        {
            _1481 = select(_1412 == 0.0f, 0.0f, _1412 * (1.0f / (_1439 + _1412)));
            _1482 = select(_1413 == 0.0f, 0.0f, _1413 * (1.0f / (_1439 + _1413)));
            _1483 = select(_1414 == 0.0f, 0.0f, _1414 * (1.0f / (_1439 + _1414)));
        }
        if (_1439 > 1.0f)
        {
            float _1508 = select((asuint(_1416.x) & 0x7FFFFFFFu) > 0x7F800000u, min(_1416.x, 0.0f), min(max(_1416.x, 0.0f), 0.5f));
            float _1509 = select((asuint(_1416.y) & 0x7FFFFFFFu) > 0x7F800000u, min(_1416.y, 0.0f), min(max(_1416.y, 0.0f), 0.5f));
            float _1510 = select((asuint(_1416.z) & 0x7FFFFFFFu) > 0x7F800000u, min(_1416.z, 0.0f), min(max(_1416.z, 0.0f), 0.5f));
            float _1514 = mad(_1508 - _1481, _1462, _1481);
            float _1515 = mad(_1509 - _1482, _1462, _1482);
            float _1516 = mad(_1510 - _1483, _1462, _1483);
            _1536 = (_1439 * _1514) * (1.0f / max(1e-06f, 1.0f - _1514));
            _1537 = (_1439 * _1515) * (1.0f / max(1e-06f, 1.0f - _1515));
            _1538 = (_1439 * _1516) * (1.0f / max(1e-06f, 1.0f - _1516));
        }
        else
        {
            _1536 = mad(_1416.x - _1481, _1462, _1481);
            _1537 = mad(_1416.y - _1482, _1462, _1482);
            _1538 = mad(_1416.z - _1483, _1462, _1483);
        }
    }

    uint _1539 = _8.x;
    uint _1544 = select(asint(_1539) < 0, _1539 << 4u, 0u);
    ByteAddressBuffer h1547 = ResourceDescriptorHeap[u6_flat_slot(_1539)];
    float _1586 = _1536;
    float _1587 = _1537;
    float _1588 = _1538;
    if (!_852)
    {
        // Coalesced Load(44) + Load3(48) -> single Load<float4>(44)
        float4 c44 = h1547.Load<float4>(min(_1544, 0x7FFF0000u) + 44u);
        bool _1564 = (c44.y == 0.0f);
        float _1575 = -c44.w;
        _1586 = select(0.0031308f > _1536, c44.x * _1536, mad(exp2(select(_1564, 0.0f, c44.y * log2(_1536))), c44.z, _1575));
        _1587 = select(0.0031308f > _1537, c44.x * _1537, mad(exp2(select(_1564, 0.0f, c44.y * log2(_1537))), c44.z, _1575));
        _1588 = select(0.0031308f > _1538, c44.x * _1538, mad(exp2(select(_1564, 0.0f, c44.y * log2(_1538))), c44.z, _1575));
    }

    float4 _1596 = h17.Load<float4>(_18 + 1104u);
    float2 _1602 = h17.Load<float2>(_18 + 1120u);
    float4 _1609 = h17.Load<float4>(_18 + 1152u);
    float _1619 = max(0.0f, mad(0.0642f, _1588, mad(0.6704f, _1587, 0.2654f * _1586)));
    float _1628 = saturate(mad(0.04f * (1.0f / (0.04f + _435)), _1602.x, _1602.y));
    float _1629 = _1596.w * (mad(mad(max(0.0f, mad(0.8504f, _1588, mad(0.1248f, _1587, 0.0248f * _1586))) + _1619,
                                     1.0f / max(0.01f, mad(0.1607f, _1588, mad(0.3244f, _1587, 0.5149f * _1586))), 1.0f),
                                 1.33f, -1.68f) * _1619);
    float _1636 = mad(mad(_1629, _1596.x, -_1586), _1628, _1586);
    float _1637 = mad(mad(_1629, _1596.y, -_1587), _1628, _1587);
    float _1638 = mad(mad(_1629, _1596.z, -_1588), _1628, _1588);

    float _1677 = _1636;
    float _1678 = _1637;
    float _1679 = _1638;
    if (asuint(_1609.w) != 0u)
    {
        float4 _1641 = h17.Load<float4>(_18 + 1168u);
        Texture2D<float4> h1664 = ResourceDescriptorHeap[u6_srv_slot(_49.y)];
        float3 _1665 = h1664.Sample(imm_s3, float2(
            mad(_1609.z * (-0.5f + _3), 1.0f / mad(_1641.z - _1641.w, _4, _1641.w), 0.5f - _1609.x),
            mad(_1609.z * (-0.5f + _4), 1.0f / mad(_1641.y - _1641.x, _3, _1641.x), 0.5f - _1609.y))).xyz;
        _1677 = mad(_1609.w, _1665.x - _1636, _1636);
        _1678 = mad(_1609.w, _1665.y - _1637, _1637);
        _1679 = mad(_1609.w, _1665.z - _1638, _1638);
    }

    bool _1707 = (h1547.Load(min(_1544, 0x7FFFFFC0u) + 12u) == 0u);
    float3 _1696 = h17.Load<float3>(_18 + 384u);
    float _1706 = mad(0.0721f, _1679, mad(0.2125f, _1677, 0.7154f * _1678));
    float _1708 = mad(_1703, 2.0f, -1.0f);
    if (_1707)
    {
        out0 = float4(
            saturate(mad(_1696.x, _1708, _1677)),
            saturate(mad(_1696.y, _1708, _1678)),
            saturate(mad(_1696.z, _1708, _1679)),
            saturate(_1706));
    }
    else
    {
        float _1720 = 1.0f - sqrt(1.0f - abs(_1708));
        float _1721 = asfloat(select(or(0.0f < _1708, 0.0f > _1708), 0x3F800000u | (0x80000000u & asuint(_1708)), 0u));
        float _1730 = select(min(abs(_1720), abs(_1721)) == 0.0f, 0.0f, _1720 * _1721);
        out0 = float4(
            mad(_1696.x, _1730, _1677),
            mad(_1696.y, _1730, _1678),
            mad(_1696.z, _1730, _1679),
            _1706);
    }
}
