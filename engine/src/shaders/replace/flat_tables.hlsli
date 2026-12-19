#ifndef LARP_FLAT_TABLES_INCLUDED
#define LARP_FLAT_TABLES_INCLUDED

// The descriptor tables of a vertex, pixel or mesh stage as U6 translates them (W11-FLAT-TABLE-ULDC,
// larp-shader emit/lower.rs `load_flat_table_slot`): the table at root parameter <slot> is a constant
// view at b<slot> space3 holding the table's list of host view slots, dword k the slot of the
// descriptor at byte 32 k of the table, read with cbufferLoadLegacy (row k >> 2, component k & 3).
// The host binds it at the start of the words the table's list holds in t252, or at a copy of them
// (larp-gpu draw.rs `table_lists`, `flat_vas`): the same word format, a constant view in the heap view
// with the top bit set (its bytes at w << 4), the raw view shifts stripped for a replacement that
// does not list packed shifts (t253 has them), null slots past the table.
//
// The host fills the list up to the entries the translation reads (HostShader::flat_tables, the
// `reach` of draw.rs), not past them: a replacement reads only entries the translation of its program
// reads, at constant byte offsets. The declared size is the translation's (64 KiB).

#define LARP_FLAT_TABLE(slot) \
    cbuffer FlatTable##slot : register(b##slot, space3) { uint4 flat_table_##slot[4096]; }

// The list word of the descriptor at byte `byte_off` of the table at root parameter `slot`.
#define LARP_FLAT_WORD(slot, byte_off) (flat_table_##slot[(byte_off) >> 7u][((byte_off) >> 5u) & 3u])

#endif
