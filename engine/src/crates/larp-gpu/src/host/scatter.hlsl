// R8-16k: the fed heap's copies of one copy batch as one scatter (host/scatter.rs).
//
// One group of 64 threads per table entry; an entry is three dwords: the
// source dword index (in the upload buffer bound at t0), the destination
// dword index (in the fed heap buffer at u0) and the dword count (at most
// ENTRY_DWORDS, cut so on the CPU). Every byte of the entry's range is
// written once with the source's bytes, no other byte: the CPU sends only
// copies whose offsets and lengths are multiples of 4, and the entries of
// one dispatch never share a dword (one layer of the plan: disjoint).
//
// Structured buffers of dwords through root descriptors, as the layer's
// other shaders (card compare) are written; `first` is the dispatch's first
// entry in the table, `count` its entries; groups run on X and then Y.

cbuffer Batch : register(b0) {
    uint first;
    uint count;
};
StructuredBuffer<uint> src : register(t0);
StructuredBuffer<uint> table : register(t1);
RWStructuredBuffer<uint> dst : register(u0);

[numthreads(64, 1, 1)]
void main(uint3 group : SV_GroupID, uint t : SV_GroupIndex) {
    uint e = group.x + group.y * 65535u;
    if (e >= count) {
        return;
    }
    uint at = (first + e) * 3u;
    uint s = table[at];
    uint d = table[at + 1u];
    uint n = table[at + 2u];
    [loop]
    for (uint i = t; i < n; i += 64u) {
        dst[d + i] = src[s + i];
    }
}
