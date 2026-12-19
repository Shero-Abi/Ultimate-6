// 6697dff15287e544, compute: volumetric froxel light-march (VOL_TILE_STRIDE = 16u).
#include "view_heap_layout.hlsli"

#define VOL_TILE_STRIDE 16u
#include "volumetric_froxel_march.hlsli"
