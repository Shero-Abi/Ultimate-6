//! `LARP_U6_R12_SHADER_OPT` (U6 R12 Ultra; default ON, `=0` disables all R12 subpasses):
//! Bit-exact (`0` ULP, NaN/Inf/signed-zero safe, zero speculation, zero race risk)
//! DXIL/LLVM-IR compiler optimizations targeting high-hit hotspots across compute,
//! lighting, shadow, and graphics shaders:
//!
//! 1. **`LARP_U6_R12_MED3_FOLD`** (`pass_r12_med3_fold`):
//!    Collapses post-lowering GCN `v_med3_f32` constant clamps
//!    `FMax(FMin(x, lo), FMin(FMax(x, lo), hi))` (`lo <= hi`) to `FMin(FMax(x, lo), hi)`,
//!    dual `FMin(FMax(x, hi), FMax(FMin(x, hi), lo))` to `FMax(FMin(x, hi), lo)`,
//!    post-saturate forms, redundant `Saturate` bounds/idempotence, cross-bound constant
//!    collapses, and exact `FMin(FMax(x, +0.0), 1.0)` -> `Saturate(x)`.
//! 2. **`LARP_U6_R12_CBUF_FUSE`** (`pass_r12_fuse_cbuffer_rows`):
//!    Cross-block dominating fusion of `dx.op.cbufferLoadLegacy.*` on row-aligned
//!    computed addresses `(base + const_off) >> 4` (`low_bits_zero(base, 4)`) plus
//!    constant dword-lane folding of `((base + const_off) >> 2) & 3` / `Ubfe(2, 2, ...)`.
//! 3. **`LARP_U6_R12_NARROW_RAW`** (`pass_r12_narrow_raw_loads`):
//!    Shrinks trailing unused lanes of `dx.op.rawBufferLoad.*` masks (`0xF -> 0x7/0x3/0x1`)
//!    without shifting base byte offsets (preserving RTX 50 PR #142 invariance).
//! 4. **`LARP_U6_R12_IDIOMS`** (`pass_r12_idioms`):
//!    - Exact bitfield extract folding (`(x >> off) & ((1<<w)-1)` and `(x << l) >> r` -> `Ubfe`/`Ibfe`),
//!    - Shift-roundtrip mask folding (`(x >> k) << k` -> `x & !((1<<k)-1)`),
//!    - Quad-lane shuffle lowering (`waveReadLaneAt` with `lane ^ {1,2,3}` or `(lane & ~3) | k`
//!      -> `quadOp`/`quadReadLaneAt` on PS/CS/MS stages, or direct `x` if wave-uniform),
//!    - Wave32 same-block ballot-to-vote (`waveAnyTrue`/`waveAllTrue`) and first-active-lane
//!      (`waveReadLaneFirst`) folding (guarded by same-block & no-intervening-discard check),
//!    - Boolean `select`/`br` negation canonicalization (`br (xor c, true)`, `select (xor c, true)`,
//!      `br (select c, !a, true)` -> `br (and c, a)` flipped, exposing `and`/`or` to `FACTS`/`FLM3`),
//!    - Wave-uniform `createHandleFromHeap` `nonUniformIndex` clearing via `UniformAnalysis`,
//!    - Safe `BARRIER_UAV_GROUP` tightening in `d2::pass_barrier` when no local UAV write reaches
//!      the barrier (always preserving `BARRIER_UAV_GLOBAL` for cross-group UAV reads).
//! 5. **`LARP_U6_R12_WAVE_SKIP`** (`opt/guarded.rs::guard_material_work`):
//!    Structured uniform and compute `dx.op.waveAnyTrue` fast-skip branches around expensive
//!    private lighting/shadow/material dependency cones feeding contiguous or nearby
//!    same-predicate `Select` groups (never dynamic `waveAnyTrue` in pixel shaders).

use std::sync::atomic::{AtomicU64, Ordering};

use super::*;

/// Cumulative process-wide runtime proof counters for `LARP_U6_R12_SHADER_OPT`.
#[derive(Debug, Clone, Copy, Default, PartialEq, Eq)]
pub struct R12ShaderOptStats {
    pub shaders_seen: u64,
    pub shaders_changed: u64,
    pub med3_folded: u64,
    pub saturates_folded: u64,
    pub cbuf_rows_fused: u64,
    pub cbuf_lanes_folded: u64,
    pub raw_loads_narrowed: u64,
    pub bitfields_folded: u64,
    pub shift_masks_folded: u64,
    pub quad_lanes_folded: u64,
    pub first_lane_folded: u64,
    pub ballots_folded: u64,
    pub bool_branches_folded: u64,
    pub uniform_handles_cleared: u64,
    pub uav_group_fences_stripped: u64,
    pub wave_skip_uniform_gates: u64,
    pub wave_skip_dynamic_gates: u64,
    pub wave_skip_insts_gated: u64,
}

static SHADERS_SEEN: AtomicU64 = AtomicU64::new(0);
static SHADERS_CHANGED: AtomicU64 = AtomicU64::new(0);
static MED3_FOLDED: AtomicU64 = AtomicU64::new(0);
static SATURATES_FOLDED: AtomicU64 = AtomicU64::new(0);
static CBUF_ROWS_FUSED: AtomicU64 = AtomicU64::new(0);
static CBUF_LANES_FOLDED: AtomicU64 = AtomicU64::new(0);
static RAW_LOADS_NARROWED: AtomicU64 = AtomicU64::new(0);
static BITFIELDS_FOLDED: AtomicU64 = AtomicU64::new(0);
static SHIFT_MASKS_FOLDED: AtomicU64 = AtomicU64::new(0);
static QUAD_LANES_FOLDED: AtomicU64 = AtomicU64::new(0);
static FIRST_LANE_FOLDED: AtomicU64 = AtomicU64::new(0);
static BALLOTS_FOLDED: AtomicU64 = AtomicU64::new(0);
static BOOL_BRANCHES_FOLDED: AtomicU64 = AtomicU64::new(0);
static UNIFORM_HANDLES_CLEARED: AtomicU64 = AtomicU64::new(0);
static UAV_GROUP_FENCES_STRIPPED: AtomicU64 = AtomicU64::new(0);
static WAVE_SKIP_UNIFORM_GATES: AtomicU64 = AtomicU64::new(0);
static WAVE_SKIP_DYNAMIC_GATES: AtomicU64 = AtomicU64::new(0);
static WAVE_SKIP_INSTS_GATED: AtomicU64 = AtomicU64::new(0);

/// Returns cumulative runtime counters across all shaders translated in this process.
pub fn r12_shader_opt_stats() -> R12ShaderOptStats {
    R12ShaderOptStats {
        shaders_seen: SHADERS_SEEN.load(Ordering::Relaxed),
        shaders_changed: SHADERS_CHANGED.load(Ordering::Relaxed),
        med3_folded: MED3_FOLDED.load(Ordering::Relaxed),
        saturates_folded: SATURATES_FOLDED.load(Ordering::Relaxed),
        cbuf_rows_fused: CBUF_ROWS_FUSED.load(Ordering::Relaxed),
        cbuf_lanes_folded: CBUF_LANES_FOLDED.load(Ordering::Relaxed),
        raw_loads_narrowed: RAW_LOADS_NARROWED.load(Ordering::Relaxed),
        bitfields_folded: BITFIELDS_FOLDED.load(Ordering::Relaxed),
        shift_masks_folded: SHIFT_MASKS_FOLDED.load(Ordering::Relaxed),
        quad_lanes_folded: QUAD_LANES_FOLDED.load(Ordering::Relaxed),
        first_lane_folded: FIRST_LANE_FOLDED.load(Ordering::Relaxed),
        ballots_folded: BALLOTS_FOLDED.load(Ordering::Relaxed),
        bool_branches_folded: BOOL_BRANCHES_FOLDED.load(Ordering::Relaxed),
        uniform_handles_cleared: UNIFORM_HANDLES_CLEARED.load(Ordering::Relaxed),
        uav_group_fences_stripped: UAV_GROUP_FENCES_STRIPPED.load(Ordering::Relaxed),
        wave_skip_uniform_gates: WAVE_SKIP_UNIFORM_GATES.load(Ordering::Relaxed),
        wave_skip_dynamic_gates: WAVE_SKIP_DYNAMIC_GATES.load(Ordering::Relaxed),
        wave_skip_insts_gated: WAVE_SKIP_INSTS_GATED.load(Ordering::Relaxed),
    }
}

pub(super) fn record_shader_seen() {
    SHADERS_SEEN.fetch_add(1, Ordering::Relaxed);
}

pub(super) fn record_shader_changed() {
    SHADERS_CHANGED.fetch_add(1, Ordering::Relaxed);
}

pub(in crate::emit::bitcode) fn record_uav_group_fence_stripped() {
    UAV_GROUP_FENCES_STRIPPED.fetch_add(1, Ordering::Relaxed);
}

pub(super) fn record_wave_skip_gate(dynamic_uniform: bool, insts_gated: usize) {
    if dynamic_uniform {
        WAVE_SKIP_DYNAMIC_GATES.fetch_add(1, Ordering::Relaxed);
    } else {
        WAVE_SKIP_UNIFORM_GATES.fetch_add(1, Ordering::Relaxed);
    }
    WAVE_SKIP_INSTS_GATED.fetch_add(insts_gated as u64, Ordering::Relaxed);
}

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
enum QuadLanePat {
    /// `dx.op.quadReadLaneAt(122, x, k)` (`k in 0..=3`).
    Lane(u32),
    /// `dx.op.quadOp(123, x, op)` (`0 = AcrossX`, `1 = AcrossY`, `2 = AcrossDiagonal`).
    Across(u8),
}

#[inline]
fn same_signed_zero_safe(k1: f32, k2: f32) -> bool {
    !(k1 == 0.0 && k2 == 0.0 && k1.to_bits() != k2.to_bits())
}

#[inline]
fn bit_mask(width: u32) -> u64 {
    if width >= 64 {
        u64::MAX
    } else {
        (1u64 << width) - 1
    }
}

impl Module {
    /// Declares a `dx.op.*` function together with its function pointer type (`ptr(sig)`),
    /// matching DXIL bitcode serializer requirements.
    pub(super) fn declare_dx_op(&mut self, name: &str, ret: Ty, params: Vec<Ty>, attr: Attr) -> u32 {
        let sig = self.func_ty(ret, params);
        self.ptr(sig);
        let V::Func(f) = self.function(name, sig, Some(attr), false) else {
            unreachable!()
        };
        f
    }

    #[inline]
    pub(super) fn inst_op(&self, v: V) -> Option<&Op> {
        let V::Inst(id) = v else { return None };
        self.insts.get(id as usize).map(|inst| &inst.op)
    }

    #[inline]
    fn dx_call_args(&self, v: V, name: &str) -> Option<&[V]> {
        let Op::Call(f, args) = self.inst_op(v)? else {
            return None;
        };
        (self.funcs[*f as usize].name == name).then_some(args.as_slice())
    }

    #[inline]
    fn dx_unary_arg(&self, v: V, name: &str, opcode: u64) -> Option<V> {
        let &[op, x] = self.dx_call_args(v, name)? else {
            return None;
        };
        (self.int_k(op) == Some((32, opcode))).then_some(x)
    }

    #[inline]
    fn dx_binary_f32_args(&self, v: V, op_code: u64) -> Option<(V, V)> {
        let &[op, a, b] = self.dx_call_args(v, "dx.op.binary.f32")? else {
            return None;
        };
        (self.int_k(op) == Some((32, op_code))).then_some((a, b))
    }

    #[inline]
    fn bool_not_operand(&self, v: V) -> Option<V> {
        let Op::Bin(Bin::Xor, a, b, _) = *self.inst_op(v)? else {
            return None;
        };
        if self.int_k(b) == Some((1, 1)) {
            Some(a)
        } else if self.int_k(a) == Some((1, 1)) {
            Some(b)
        } else {
            None
        }
    }

    /// Rewrites all SSA operands (phis, body instructions, and `CondBr` terminators)
    /// according to `repl` and removes replaced instructions from block bodies.
    pub(super) fn apply_r12_replacements(&mut self, repl: &[Option<V>]) {
        for blk in &mut self.blocks {
            blk.body.retain(|&id| repl[id as usize].is_none());
            if let Some(Term::CondBr(c, t, f)) = blk.term {
                blk.term = Some(Term::CondBr(resolve(repl, c), t, f));
            }
        }
        let (blocks, insts) = (&self.blocks, &mut self.insts);
        for blk in blocks {
            for &id in blk.phis.iter().chain(&blk.body) {
                map_operands(&mut insts[id as usize].op, |v| resolve(repl, v));
            }
        }
    }

    /// Subpass 1 (`LARP_U6_R12_MED3_FOLD`): exact post-lowering `v_med3_f32` constant
    /// clamp folding, post-saturate collapse, redundant `Saturate` cleanup, inverted
    /// cross-bound constant collapse, and exact `FMin(FMax(x, +0.0), 1.0) -> Saturate(x)`.
    pub(super) fn pass_r12_med3_fold(&mut self) -> bool {
        self.pass_r12_med3_fold_with_tree(None)
    }

    pub(super) fn pass_r12_med3_fold_with_tree(&mut self, cached_tree: Option<&Tree>) -> bool {
        if self.blocks.is_empty()
            || (!self.func_ids.contains_key("dx.op.binary.f32")
                && !self.func_ids.contains_key("dx.op.unary.f32"))
        {
            return false;
        }
        let owned_tree;
        let tree = match cached_tree {
            Some(t) => t,
            None => {
                owned_tree = self.dominator_tree();
                &owned_tree
            }
        };
        let mut repl: Vec<Option<V>> = vec![None; self.insts.len()];
        let mut any_in_place = false;
        let mut any_repl = false;
        let mut med3_hits = 0u64;
        let mut sat_hits = 0u64;

        for &b in &tree.order {
            let body_len = self.blocks[b].body.len();
            for pos in 0..body_len {
                let i = self.blocks[b].body[pos];
                // First resolve operands if earlier instructions in this pass folded.
                if any_repl {
                    map_operands(&mut self.insts[i as usize].op, |v| resolve(&repl, v));
                }

                // 1) `Saturate(Saturate(x)) -> Saturate(x)`
                if let Some(sx) = self.dx_unary_arg(V::Inst(i), "dx.op.unary.f32", 7)
                    && self.dx_unary_arg(sx, "dx.op.unary.f32", 7).is_some()
                {
                    repl[i as usize] = Some(sx);
                    any_repl = true;
                    sat_hits += 1;
                    continue;
                }

                // 2) `dx.op.binary.f32` `FMax` (35) / `FMin` (36)
                let Some((op_code, a, b_val)) = (match &self.insts[i as usize].op {
                    Op::Call(f, args) if self.funcs[*f as usize].name == "dx.op.binary.f32" => {
                        match args.as_slice() {
                            &[op_v, a, b_val] => match self.int_k(op_v) {
                                Some((32, op_code @ (35 | 36))) => Some((op_code, a, b_val)),
                                _ => None,
                            },
                            _ => None,
                        }
                    }
                    _ => None,
                }) else {
                    continue;
                };
                let other_code = if op_code == 35 { 36 } else { 35 };

                // 2a) GCN `v_med3_f32(x, lo, hi)` with finite constant bounds `lo <= hi`:
                // `FMax(FMin(x, lo), FMin(FMax(x, lo), hi))` -> `FMin(FMax(x, lo), hi)`
                // `FMin(FMax(x, hi), FMax(FMin(x, hi), lo))` -> `FMax(FMin(x, hi), lo)`
                let mut folded_to = None;
                for (clamp_side, inner_side) in [(b_val, a), (a, b_val)] {
                    if let Some((ca, cb)) = self.dx_binary_f32_args(clamp_side, other_code)
                        && let Some((pa, pb)) = self.dx_binary_f32_args(inner_side, other_code)
                    {
                        for (mx_v, k2_v) in [(ca, cb), (cb, ca)] {
                            if let Some(k2) = self.float_k(k2_v)
                                && k2.is_finite()
                                && let Some((ma, mb)) = self.dx_binary_f32_args(mx_v, op_code)
                            {
                                for (x1, k1_v) in [(ma, mb), (mb, ma)] {
                                    if let Some(k1) = self.float_k(k1_v)
                                        && k1.is_finite()
                                        && ((op_code == 35 && k1 <= k2) || (op_code == 36 && k1 >= k2))
                                    {
                                        let matches_p = [(pa, pb), (pb, pa)].into_iter().any(|(px, pk)| {
                                            px == x1
                                                && self.float_k(pk).is_some_and(|kp| {
                                                    kp == k1 && same_signed_zero_safe(kp, k1)
                                                })
                                        });
                                        if matches_p {
                                            folded_to = Some((clamp_side, true));
                                            break;
                                        }
                                    }
                                }
                            }
                            if folded_to.is_some() {
                                break;
                            }
                        }
                    }
                    if folded_to.is_some() {
                        break;
                    }
                }
                if let Some((target, _)) = folded_to {
                    repl[i as usize] = Some(target);
                    any_repl = true;
                    med3_hits += 1;
                    continue;
                }

                // 2b) Post-saturate form of `v_med3_f32(x, 0.0, 1.0)`:
                // `FMax(FMin(x, k<=0.0), Saturate(x)) -> Saturate(x)`
                // `FMin(FMax(x, k>=1.0), Saturate(x)) -> Saturate(x)`
                for (sat_side, inner_side) in [(b_val, a), (a, b_val)] {
                    if let Some(sx) = self.dx_unary_arg(sat_side, "dx.op.unary.f32", 7)
                        && let Some((pa, pb)) = self.dx_binary_f32_args(inner_side, other_code)
                    {
                        let matches_bound = [(pa, pb), (pb, pa)].into_iter().any(|(px, pk)| {
                            px == sx
                                && self.float_k(pk).is_some_and(|k| {
                                    k.is_finite()
                                        && ((op_code == 35 && k <= 0.0) || (op_code == 36 && k >= 1.0))
                                })
                        });
                        if matches_bound {
                            folded_to = Some((sat_side, true));
                            break;
                        }
                    }
                }
                if let Some((target, _)) = folded_to {
                    repl[i as usize] = Some(target);
                    any_repl = true;
                    med3_hits += 1;
                    continue;
                }

                // 2c) Redundant bound on already-saturated value (`Saturate(x)` is in `[+0.0, 1.0]`, never NaN):
                let mut sat_const = None;
                for (sat_side, kv) in [(a, b_val), (b_val, a)] {
                    if self.dx_unary_arg(sat_side, "dx.op.unary.f32", 7).is_some()
                        && let Some(k) = self.float_k(kv)
                        && k.is_finite()
                    {
                        if (op_code == 35 && k <= 0.0) || (op_code == 36 && k >= 1.0) {
                            folded_to = Some((sat_side, false));
                            break;
                        } else if op_code == 35 && k >= 1.0 {
                            sat_const = Some(k.to_bits());
                            break;
                        } else if op_code == 36 && k <= 0.0 && k.to_bits() != (-0.0f32).to_bits() {
                            sat_const = Some(k.to_bits());
                            break;
                        }
                    }
                }
                if let Some((target, _)) = folded_to {
                    repl[i as usize] = Some(target);
                    any_repl = true;
                    sat_hits += 1;
                    continue;
                }
                if let Some(bits) = sat_const {
                    let kv = self.f32(bits);
                    repl[i as usize] = Some(kv);
                    any_repl = true;
                    sat_hits += 1;
                    continue;
                }

                // 2d) Cross-bound constant collapse & exact `FMin(FMax(x, +0.0), 1.0) -> Saturate(x)`
                let mut cross_const = None;
                let mut sat_src = None;
                for (inner, k2_v) in [(a, b_val), (b_val, a)] {
                    if let Some(k2) = self.float_k(k2_v)
                        && k2.is_finite()
                        && let Some((ia, ib)) = self.dx_binary_f32_args(inner, other_code)
                    {
                        for (x1, k1_v) in [(ia, ib), (ib, ia)] {
                            if let Some(k1) = self.float_k(k1_v)
                                && k1.is_finite()
                                && same_signed_zero_safe(k1, k2)
                            {
                                if (op_code == 36 && k2 <= k1) || (op_code == 35 && k2 >= k1) {
                                    cross_const = Some(k2.to_bits());
                                    break;
                                }
                                if op_code == 36
                                    && k2 == 1.0
                                    && k1.to_bits() == 0.0f32.to_bits()
                                {
                                    sat_src = Some(x1);
                                    break;
                                }
                            }
                        }
                    }
                    if cross_const.is_some() || sat_src.is_some() {
                        break;
                    }
                }
                if let Some(bits) = cross_const {
                    let kv = self.f32(bits);
                    repl[i as usize] = Some(kv);
                    any_repl = true;
                    med3_hits += 1;
                    continue;
                }
                if let Some(x1) = sat_src {
                    let i32t = self.int(32);
                    let f32t = self.float();
                    let f = self.declare_dx_op("dx.op.unary.f32", f32t, vec![i32t, f32t], Attr::ReadNone);
                    let op7 = self.i32(7);
                    self.insts[i as usize].op = Op::Call(f, vec![op7, x1]);
                    any_in_place = true;
                    sat_hits += 1;
                }
            }
        }

        if any_repl {
            self.apply_r12_replacements(&repl);
        }
        if med3_hits > 0 {
            MED3_FOLDED.fetch_add(med3_hits, Ordering::Relaxed);
        }
        if sat_hits > 0 {
            SATURATES_FOLDED.fetch_add(sat_hits, Ordering::Relaxed);
        }
        if any_repl || any_in_place {
            self.r12_changed = true;
            true
        } else {
            false
        }
    }

    /// Returns true if the lowest `bits` bits of 32-bit integer value `v` are provably 0.
    fn r12_low_bits_zero(&self, v: V, bits: u32, depth: u32) -> bool {
        if bits == 0 {
            return true;
        }
        if let Some((32, k)) = self.int_k(v) {
            return if bits >= 32 {
                (k as u32) == 0
            } else {
                (k & bit_mask(bits)) == 0
            };
        }
        if depth == 0 || bits >= 32 {
            return false;
        }
        let Some(op) = self.inst_op(v) else {
            return false;
        };
        match op {
            Op::Bin(Bin::Shl, x, sh, _) => {
                if let Some((32, s)) = self.int_k(*sh)
                    && s < 32
                {
                    let s = s as u32;
                    s >= bits || self.r12_low_bits_zero(*x, bits - s, depth - 1)
                } else {
                    false
                }
            }
            Op::Bin(Bin::And | Bin::Mul, a, b, _) => {
                self.r12_low_bits_zero(*a, bits, depth - 1) || self.r12_low_bits_zero(*b, bits, depth - 1)
            }
            Op::Bin(Bin::Add | Bin::Sub | Bin::Or | Bin::Xor, a, b, _) => {
                self.r12_low_bits_zero(*a, bits, depth - 1) && self.r12_low_bits_zero(*b, bits, depth - 1)
            }
            Op::Select(_, t, f) => {
                self.r12_low_bits_zero(*t, bits, depth - 1) && self.r12_low_bits_zero(*f, bits, depth - 1)
            }
            Op::Call(f, args) if self.funcs[*f as usize].name == "dx.op.binary.i32" => {
                if let &[op_v, a, b] = args.as_slice()
                    && matches!(self.int_k(op_v), Some((32, 37..=40)))
                {
                    self.r12_low_bits_zero(a, bits, depth - 1) && self.r12_low_bits_zero(b, bits, depth - 1)
                } else {
                    false
                }
            }
            _ => false,
        }
    }

    fn split_wrapping_sum(&self, at: V, depth: u32, terms: &mut Vec<V>, offset: &mut u32) {
        if let Some((32, k)) = self.int_k(at) {
            *offset = offset.wrapping_add(k as u32);
            return;
        }
        if depth != 0 {
            match self.inst_op(at) {
                Some(&Op::Bin(Bin::Add, a, b, _)) => {
                    self.split_wrapping_sum(a, depth - 1, terms, offset);
                    self.split_wrapping_sum(b, depth - 1, terms, offset);
                    return;
                }
                Some(&Op::Bin(Bin::Or, a, b, _)) => {
                    for (base, literal) in [(a, b), (b, a)] {
                        if let Some((32, k)) = self.int_k(literal) {
                            let k32 = k as u32;
                            let low_needed = u32::BITS - k32.leading_zeros();
                            if low_needed == 0 || self.r12_low_bits_zero(base, low_needed, 6) {
                                *offset = offset.wrapping_add(k32);
                                self.split_wrapping_sum(base, depth - 1, terms, offset);
                                return;
                            }
                        }
                    }
                }
                _ => {}
            }
        }
        terms.push(at);
    }

    fn row_aligned_address(&self, at: V) -> Option<(Vec<V>, u32)> {
        let mut terms = Vec::new();
        let mut offset = 0u32;
        self.split_wrapping_sum(at, 6, &mut terms, &mut offset);
        if terms.is_empty() || !terms.iter().all(|&t| self.r12_low_bits_zero(t, 4, 6)) {
            return None;
        }
        terms.sort_unstable();
        Some((terms, offset))
    }

    /// Subpass 2 (`LARP_U6_R12_CBUF_FUSE`): cross-block dominating deduplication of
    /// `dx.op.cbufferLoadLegacy.*` on row-aligned computed addresses `(base + off) >> 4`
    /// plus constant dword-lane extraction `((base + off) >> 2) & 3` / `Ubfe(2, 2, ...)`.
    #[allow(dead_code)]
    pub(super) fn pass_r12_fuse_cbuffer_rows(&mut self) -> bool {
        self.pass_r12_fuse_cbuffer_rows_with_tree(None)
    }

    pub(super) fn pass_r12_fuse_cbuffer_rows_with_tree(&mut self, cached_tree: Option<&Tree>) -> bool {
        if self.blocks.is_empty() {
            return false;
        }
        let is_row_read: Vec<bool> = self
            .funcs
            .iter()
            .map(|f| f.name.starts_with("dx.op.cbufferLoadLegacy."))
            .collect();
        if !is_row_read.iter().any(|&r| r) {
            return false;
        }
        let owned_tree;
        let tree = match cached_tree {
            Some(t) => t,
            None => {
                owned_tree = self.dominator_tree();
                &owned_tree
            }
        };
        let mut repl: Vec<Option<V>> = vec![None; self.insts.len()];
        let mut seen: HashMap<(u32, V, Vec<V>, u32), Vec<(u32, usize)>> = HashMap::default();
        let mut dwords: Vec<(u32, u32)> = Vec::new();
        let mut fused_rows = 0u64;

        for &b in &tree.order {
            for &i in &self.blocks[b].body {
                match &self.insts[i as usize].op {
                    Op::Call(f, args) if self.funcs[*f as usize].name == "dx.op.tertiary.i32" => {
                        if let &[opcode, width, by, at] = args.as_slice()
                            && self.int_k(opcode) == Some((32, 52))
                            && self.int_k(width) == Some((32, 2))
                            && self.int_k(by) == Some((32, 2))
                            && let Some((_, offset)) = self.row_aligned_address(at)
                        {
                            dwords.push((i, (offset >> 2) & 3));
                        }
                    }
                    Op::Call(f, args) if is_row_read[*f as usize] => {
                        let &[_, handle, row] = args.as_slice() else {
                            continue;
                        };
                        let at = match self.inst_op(row) {
                            Some(&Op::Bin(Bin::LShr, at, by, _))
                                if self.int_k(by) == Some((32, 4)) =>
                            {
                                at
                            }
                            Some(Op::Call(g, a))
                                if self.funcs[*g as usize].name == "dx.op.tertiary.i32"
                                    && a.len() == 4
                                    && self.int_k(a[0]) == Some((32, 52))
                                    && self.int_k(a[1]) == Some((32, 28))
                                    && self.int_k(a[2]) == Some((32, 4)) =>
                            {
                                a[3]
                            }
                            _ => continue,
                        };
                        let Some((terms, offset)) = self.row_aligned_address(at) else {
                            continue;
                        };
                        let reads = seen.entry((*f, handle, terms, offset >> 4)).or_default();
                        let earlier = reads
                            .iter()
                            .find(|&&(_, at_blk)| at_blk == b || tree.dominates(at_blk, b));
                        match earlier {
                            Some(&(first, _)) => {
                                repl[i as usize] = Some(V::Inst(first));
                                fused_rows += 1;
                            }
                            None => reads.push((i, b)),
                        }
                    }
                    &Op::Bin(Bin::And, x, y, _) => {
                        let (shifted, mask_v) =
                            if self.int_k(y).is_some() { (x, y) } else { (y, x) };
                        if self.int_k(mask_v) != Some((32, 3)) {
                            continue;
                        }
                        let Some(&Op::Bin(Bin::LShr, at, by, _)) = self.inst_op(shifted) else {
                            continue;
                        };
                        if self.int_k(by) != Some((32, 2)) {
                            continue;
                        }
                        if let Some((_, offset)) = self.row_aligned_address(at) {
                            dwords.push((i, (offset >> 2) & 3));
                        }
                    }
                    _ => {}
                }
            }
        }
        let folded_lanes = dwords.len() as u64;
        for (i, dword) in dwords {
            repl[i as usize] = Some(self.i32(dword));
        }
        if fused_rows == 0 && folded_lanes == 0 {
            return false;
        }
        self.apply_r12_replacements(&repl);
        CBUF_ROWS_FUSED.fetch_add(fused_rows, Ordering::Relaxed);
        CBUF_LANES_FOLDED.fetch_add(folded_lanes, Ordering::Relaxed);
        self.r12_changed = true;
        true
    }

    /// Subpass 3 (`LARP_U6_R12_NARROW_RAW`): shrinks trailing unused component lanes
    /// on `dx.op.rawBufferLoad.*` masks (`0xF -> 0x7/0x3/0x1`) without shifting the base
    /// byte offset (strictly preserving RTX 50 PR #142 alignment/floor semantics).
    pub(super) fn pass_r12_narrow_raw_loads(&mut self) -> bool {
        if self.blocks.is_empty() {
            return false;
        }
        let is_raw_load: Vec<bool> = self
            .funcs
            .iter()
            .map(|f| f.name.starts_with("dx.op.rawBufferLoad."))
            .collect();
        if !is_raw_load.iter().any(|&r| r) {
            return false;
        }
        let reached = self.reached();
        // Bitmask of extracted lanes 0..=3; `0xFF` means a non-extract or status (lane 4) use.
        let mut used_lanes = vec![0u8; self.insts.len()];
        for (b, blk) in self.blocks.iter().enumerate() {
            if !reached[b] {
                continue;
            }
            for &p in &blk.phis {
                for_each_operand(&self.insts[p as usize].op, |v| {
                    if let V::Inst(src) = v {
                        used_lanes[src as usize] = 0xFF;
                    }
                });
            }
            for &id in &blk.body {
                if let Op::Extract(V::Inst(src), lane) = self.insts[id as usize].op {
                    if lane <= 3 {
                        if used_lanes[src as usize] != 0xFF {
                            used_lanes[src as usize] |= 1u8 << lane;
                        }
                    } else {
                        used_lanes[src as usize] = 0xFF;
                    }
                    continue;
                }
                for_each_operand(&self.insts[id as usize].op, |v| {
                    if let V::Inst(src) = v {
                        used_lanes[src as usize] = 0xFF;
                    }
                });
            }
            if let Some(Term::CondBr(V::Inst(src), _, _)) = blk.term {
                used_lanes[src as usize] = 0xFF;
            }
        }

        let mut updates: Vec<(u32, u8)> = Vec::new();
        for (b, blk) in self.blocks.iter().enumerate() {
            if !reached[b] {
                continue;
            }
            for &id in &blk.body {
                let lanes = used_lanes[id as usize];
                if lanes == 0 || lanes == 0xFF {
                    continue;
                }
                let Op::Call(f, args) = &self.insts[id as usize].op else {
                    continue;
                };
                if !is_raw_load[*f as usize]
                    || args.len() != 6
                    || self.int_k(args[0]) != Some((32, 139))
                {
                    continue;
                }
                let Some((8, orig_mask)) = self.int_k(args[4]) else {
                    continue;
                };
                let orig_w = match orig_mask {
                    1 => 1u32,
                    3 => 2,
                    7 => 3,
                    15 => 4,
                    _ => continue,
                };
                let max_lane = 31 - u32::from(lanes).leading_zeros();
                if max_lane + 1 < orig_w {
                    let new_mask = ((1u32 << (max_lane + 1)) - 1) as u8;
                    updates.push((id, new_mask));
                }
            }
        }
        if updates.is_empty() {
            return false;
        }
        let narrowed = updates.len() as u64;
        for (id, new_mask) in updates {
            let mask_v = self.i8(new_mask);
            if let Op::Call(_, ref mut args) = self.insts[id as usize].op {
                args[4] = mask_v;
            }
        }
        RAW_LOADS_NARROWED.fetch_add(narrowed, Ordering::Relaxed);
        self.r12_changed = true;
        true
    }

    fn match_bitfield_extract(&self, i: u32) -> Option<(u32, u32, Option<u32>, V, V)> {
        if self.int_bits(self.insts[i as usize].ty) != Some(32) {
            return None;
        }
        let shift_imm = |v: V| match self.int_k(v) {
            Some((32, n @ 0..=31)) => Some(n as u32),
            _ => None,
        };
        match self.insts[i as usize].op {
            Op::Bin(Bin::And, a, b, _) => {
                let (x, bits) = self
                    .int_k(b)
                    .map(|bits| (a, bits))
                    .or_else(|| self.int_k(a).map(|bits| (b, bits)))?;
                let (32, bits) = bits else { return None };
                let width = bits.trailing_ones();
                if !(1..=31).contains(&width) || bit_mask(width) != bits {
                    return None;
                }
                let &Op::Bin(Bin::LShr, value, offset, _) = self.inst_op(x)? else {
                    return None;
                };
                if self.int_k(offset) == Some((32, 0)) || self.int_k(value).is_some() {
                    return None;
                }
                // Unlike a plain shift, Ubfe takes its offset modulo 32.
                (self.u32_upper_bound(offset, 6) <= 31)
                    .then_some((52, width, None, offset, value))
            }
            Op::Bin(right @ (Bin::LShr | Bin::AShr), x, r, _) => {
                let &Op::Bin(Bin::Shl, value, l, _) = self.inst_op(x)? else {
                    return None;
                };
                if self.int_k(value).is_some() {
                    return None;
                }
                let (l, r) = (shift_imm(l)?, shift_imm(r)?);
                if l == 0 || r < l {
                    return None;
                }
                // For LShr with r == l, `x & mask` is already a 1-op And handled by `fold`.
                if right == Bin::LShr && r == l {
                    return None;
                }
                let opcode = if right == Bin::AShr { 51 } else { 52 };
                Some((opcode, 32 - r, Some(r - l), V::Const(0), value))
            }
            _ => None,
        }
    }

    fn match_quad_lane_pattern(&self, lane: V) -> Option<QuadLanePat> {
        let is_lane_idx = |v: V| -> bool {
            self.dx_call_args(v, "dx.op.waveGetLaneIndex")
                .is_some_and(|a| a.first().and_then(|&op| self.int_k(op)) == Some((32, 111)))
        };
        let is_quad_base = |v: V| -> bool {
            let Some(&Op::Bin(Bin::And, a, b, _)) = self.inst_op(v) else {
                return false;
            };
            let ok_mask = |v: V| {
                self.int_k(v).is_some_and(|(bits, k)| {
                    bits == 32 && matches!(k as u32, 0xFFFF_FFFC | 60 | 28)
                })
            };
            (is_lane_idx(a) && ok_mask(b)) || (is_lane_idx(b) && ok_mask(a))
        };
        if is_quad_base(lane) {
            return Some(QuadLanePat::Lane(0));
        }
        let ubfe_quad_pat = |v: V| -> Option<QuadLanePat> {
            let &[op, w, off, src] = self.dx_call_args(v, "dx.op.tertiary.i32")? else {
                return None;
            };
            if self.int_k(op) != Some((32, 52)) || self.int_k(w) != Some((32, 2)) {
                return None;
            }
            let (_, mask_val) = self.int_k(src)?;
            let is_quad_shift = match self.inst_op(off)? {
                Op::Bin(Bin::Shl, x, s, _) if self.int_k(*s) == Some((32, 1)) => {
                    matches!(
                        self.inst_op(*x),
                        Some(&Op::Bin(Bin::And, p, q, _))
                            if (is_lane_idx(p) && self.int_k(q) == Some((32, 3)))
                                || (is_lane_idx(q) && self.int_k(p) == Some((32, 3)))
                    )
                }
                Op::Bin(Bin::And, x, y, _) => {
                    let is_lane_shl1 = |z: V| {
                        matches!(
                            self.inst_op(z),
                            Some(&Op::Bin(Bin::Shl, p, s, _))
                                if is_lane_idx(p) && self.int_k(s) == Some((32, 1))
                        )
                    };
                    (is_lane_shl1(*x) && self.int_k(*y) == Some((32, 6)))
                        || (is_lane_shl1(*y) && self.int_k(*x) == Some((32, 6)))
                }
                _ => false,
            };
            if !is_quad_shift {
                return None;
            }
            match mask_val & 0xFF {
                177 => Some(QuadLanePat::Across(0)),
                78 => Some(QuadLanePat::Across(1)),
                27 => Some(QuadLanePat::Across(2)),
                0 => Some(QuadLanePat::Lane(0)),
                85 => Some(QuadLanePat::Lane(1)),
                170 => Some(QuadLanePat::Lane(2)),
                255 => Some(QuadLanePat::Lane(3)),
                _ => None,
            }
        };
        match self.inst_op(lane)? {
            Op::Bin(Bin::Or | Bin::Add, a, b, _) => {
                for (base, other) in [(*a, *b), (*b, *a)] {
                    if is_quad_base(base) {
                        if let Some((32, k)) = self.int_k(other)
                            && k <= 3
                        {
                            return Some(QuadLanePat::Lane(k as u32));
                        }
                        if let Some(pat) = ubfe_quad_pat(other) {
                            return Some(pat);
                        }
                    }
                }
                None
            }
            Op::Bin(Bin::Xor, a, b, _) => {
                let k = if is_lane_idx(*a) {
                    self.int_k(*b).and_then(|(bits, k)| (bits == 32).then_some(k))
                } else if is_lane_idx(*b) {
                    self.int_k(*a).and_then(|(bits, k)| (bits == 32).then_some(k))
                } else {
                    None
                }?;
                match k {
                    1 => Some(QuadLanePat::Across(0)),
                    2 => Some(QuadLanePat::Across(1)),
                    3 => Some(QuadLanePat::Across(2)),
                    _ => None,
                }
            }
            _ => None,
        }
    }

    fn is_same_epoch_first_active_lane_wave32(
        &self,
        lane: V,
        cur_block: usize,
        cur_epoch: u32,
        def_block: &[usize],
        inst_epoch: &[u32],
    ) -> bool {
        let is_local_ballot_true_lo = |v: V| -> bool {
            let Some(&Op::Extract(ballot, 0)) = self.inst_op(v) else {
                return false;
            };
            let V::Inst(bid) = ballot else {
                return false;
            };
            if def_block[bid as usize] != cur_block || inst_epoch[bid as usize] != cur_epoch {
                return false;
            }
            let Some(&[op, cond]) = self.dx_call_args(ballot, "dx.op.waveActiveBallot") else {
                return false;
            };
            self.int_k(op) == Some((32, 116)) && self.int_k(cond) == Some((1, 1))
        };
        let is_firstbit_lo_of_true_ballot = |v: V| -> Option<V> {
            let lo = self.dx_unary_arg(v, "dx.op.unaryBits.i32", 32)?;
            is_local_ballot_true_lo(lo).then_some(lo)
        };
        if is_firstbit_lo_of_true_ballot(lane).is_some() {
            return true;
        }
        if let Some(&Op::Select(cond, a, b)) = self.inst_op(lane) {
            if let Some(lo) = is_firstbit_lo_of_true_ballot(a)
                && let Some(&Op::Cmp(pred::NE, ca, cb)) = self.inst_op(cond)
                && ((ca == lo && self.int_k(cb) == Some((32, 0)))
                    || (cb == lo && self.int_k(ca) == Some((32, 0))))
            {
                return true;
            }
            if let Some(lo) = is_firstbit_lo_of_true_ballot(b)
                && let Some(&Op::Cmp(pred::EQ, ca, cb)) = self.inst_op(cond)
                && ((ca == lo && self.int_k(cb) == Some((32, 0)))
                    || (cb == lo && self.int_k(ca) == Some((32, 0))))
            {
                return true;
            }
        }
        false
    }

    /// Subpass 4 (`LARP_U6_R12_IDIOMS`): exact bitfield extract, shift-roundtrip mask,
    /// quad-lane shuffle lowering, Wave32 same-block ballot/first-lane folding, boolean
    /// branch/select negation canonicalization, and `UniformAnalysis`-proven heap-handle
    /// `nonUniformIndex` clearing.
    #[allow(dead_code)]
    pub(super) fn pass_r12_idioms(&mut self, ctx: &OptContext) -> bool {
        self.pass_r12_idioms_with_tree(ctx, None)
    }

    pub(super) fn pass_r12_idioms_with_tree(&mut self, ctx: &OptContext, cached_tree: Option<&Tree>) -> bool {
        if self.blocks.is_empty() {
            return false;
        }
        let owned_tree;
        let tree = match cached_tree {
            Some(t) => t,
            None => {
                owned_tree = self.dominator_tree();
                &owned_tree
            }
        };
        let mw = crate::emit::lower::host_max_wave();
        let wave32 = mw > 0 && mw <= 32;
        let quad_stage_ok = self.pixel || ctx.is_compute || ctx.is_mesh;
        let heap_fn = self.func_ids.get("dx.op.createHandleFromHeap").copied();
        let wrl_i32_fn = self.func_ids.get("dx.op.waveReadLaneAt.i32").copied();
        let wrl_f32_fn = self.func_ids.get("dx.op.waveReadLaneAt.f32").copied();
        let discard_fn = self.func_ids.get("dx.op.discard").copied();

        let n_insts = self.insts.len();
        let mut def_block = vec![usize::MAX; n_insts];
        let mut inst_epoch = vec![0u32; n_insts];
        let mut use_count = vec![0u32; n_insts];
        let mut needs_ua = false;
        for &b in &tree.order {
            for &p in &self.blocks[b].phis {
                def_block[p as usize] = b;
                for_each_operand(&self.insts[p as usize].op, |v| {
                    if let V::Inst(src) = v {
                        use_count[src as usize] = use_count[src as usize].saturating_add(1);
                    }
                });
            }
            let mut epoch = 0u32;
            for &id in &self.blocks[b].body {
                def_block[id as usize] = b;
                inst_epoch[id as usize] = epoch;
                if let Op::Call(f, args) = &self.insts[id as usize].op {
                    if Some(*f) == discard_fn {
                        epoch = epoch.wrapping_add(1);
                    } else if !needs_ua {
                        if Some(*f) == wrl_i32_fn || Some(*f) == wrl_f32_fn {
                            needs_ua = true;
                        } else if Some(*f) == heap_fn
                            && args.len() == 4
                            && self.int_k(args[0]) == Some((32, 218))
                            && self.int_k(args[3]) == Some((1, 1))
                        {
                            needs_ua = true;
                        }
                    }
                }
                for_each_operand(&self.insts[id as usize].op, |v| {
                    if let V::Inst(src) = v {
                        use_count[src as usize] = use_count[src as usize].saturating_add(1);
                    }
                });
            }
            if let Some(Term::CondBr(V::Inst(c), ..)) = self.blocks[b].term {
                use_count[c as usize] = use_count[c as usize].saturating_add(1);
            }
        }
        let ua = needs_ua.then(|| self.uniform_analysis(Scope::of_context(ctx)));

        let mut repl: Vec<Option<V>> = vec![None; n_insts];
        let mut any_repl = false;
        let mut any_in_place = false;
        let mut bitfields = 0u64;
        let mut shift_masks = 0u64;
        let mut quad_lanes = 0u64;
        let mut first_lanes = 0u64;
        let mut ballots = 0u64;
        let mut bool_branches = 0u64;
        let mut unif_handles = 0u64;

        for &b in &tree.order {
            let body_len = self.blocks[b].body.len();
            for pos in 0..body_len {
                let i = self.blocks[b].body[pos];
                if any_repl {
                    map_operands(&mut self.insts[i as usize].op, |v| resolve(&repl, v));
                }
                let epoch = inst_epoch[i as usize];

                // 1) Clear `nonUniformIndex = true -> false` on wave-uniform `createHandleFromHeap`.
                if let Op::Call(f, args) = &self.insts[i as usize].op
                    && Some(*f) == heap_fn
                    && args.len() == 4
                    && self.int_k(args[0]) == Some((32, 218))
                    && self.int_k(args[3]) == Some((1, 1))
                    && ua.as_ref().is_some_and(|u| u.is_wave_at(args[1], b))
                {
                    let bfalse = self.bool(false);
                    if let Op::Call(_, ref mut mut_args) = self.insts[i as usize].op {
                        mut_args[3] = bfalse;
                    }
                    any_in_place = true;
                    unif_handles += 1;
                    continue;
                }

                // 2) Bitfield extract: `(x >> off) & ((1<<w)-1)` and `(x << l) >> r` -> `Ubfe`/`Ibfe`.
                if let Some((opcode, width, imm_off, dyn_off, value)) = self.match_bitfield_extract(i)
                {
                    let i32t = self.int(32);
                    let f = self.declare_dx_op(
                        "dx.op.tertiary.i32",
                        i32t,
                        vec![i32t; 4],
                        Attr::ReadNone,
                    );
                    let code = self.i32(opcode);
                    let w_v = self.i32(width);
                    let off_v = match imm_off {
                        Some(o) => self.i32(o),
                        None => dyn_off,
                    };
                    self.insts[i as usize].op = Op::Call(f, vec![code, w_v, off_v, value]);
                    any_in_place = true;
                    bitfields += 1;
                    continue;
                }

                // 3) Shift-roundtrip mask: `(x >> k) << k` (`1 <= k <= 31`) -> `x & !((1<<k)-1)`.
                if let Op::Bin(Bin::Shl, x, k, _) = self.insts[i as usize].op
                    && self.int_bits(self.insts[i as usize].ty) == Some(32)
                    && let Some((32, s @ 1..=31)) = self.int_k(k)
                    && let Some(&Op::Bin(Bin::LShr | Bin::AShr, val, k2, _)) = self.inst_op(x)
                    && self.int_k(k2) == Some((32, s))
                {
                    let mask_v = self.i32(!((1u32 << s) - 1));
                    self.insts[i as usize].op = Op::Bin(Bin::And, val, mask_v, 0);
                    any_in_place = true;
                    shift_masks += 1;
                    continue;
                }

                // 4) `select (xor c, true), t, f` -> `select c, f, t`.
                if let Op::Select(cond, t, f) = self.insts[i as usize].op
                    && let Some(inner) = self.bool_not_operand(cond)
                {
                    self.insts[i as usize].op = Op::Select(inner, f, t);
                    any_in_place = true;
                    bool_branches += 1;
                    continue;
                }

                // 5) Constant `waveAnyTrue` / `waveAllTrue` folding.
                if let Some(&[op, cond]) = self.dx_call_args(V::Inst(i), "dx.op.waveAnyTrue")
                    && self.int_k(op) == Some((32, 113))
                    && let Some((1, k)) = self.int_k(cond)
                {
                    repl[i as usize] = Some(self.bool(k != 0));
                    any_repl = true;
                    ballots += 1;
                    continue;
                }
                if let Some(&[op, cond]) = self.dx_call_args(V::Inst(i), "dx.op.waveAllTrue")
                    && self.int_k(op) == Some((32, 114))
                    && let Some((1, k)) = self.int_k(cond)
                {
                    repl[i as usize] = Some(self.bool(k != 0));
                    any_repl = true;
                    ballots += 1;
                    continue;
                }

                // 6) Wave32 same-block, same-discard-epoch `waveActiveBallot` zero-comparison -> `waveAnyTrue`/`waveAllTrue`.
                if wave32
                    && let Op::Cmp(p @ (pred::NE | pred::EQ), a, b_val) = self.insts[i as usize].op
                {
                    let ballot_word = if self.int_k(b_val) == Some((32, 0)) {
                        Some(a)
                    } else if self.int_k(a) == Some((32, 0)) {
                        Some(b_val)
                    } else {
                        None
                    };
                    if let Some(word) = ballot_word
                        && let Some(&Op::Extract(ballot, 0)) = self.inst_op(word)
                        && let V::Inst(bid) = ballot
                        && def_block[bid as usize] == b
                        && inst_epoch[bid as usize] == epoch
                        && let Some(&[op, cond]) = self.dx_call_args(ballot, "dx.op.waveActiveBallot")
                        && self.int_k(op) == Some((32, 116))
                    {
                        let i1t = self.int(1);
                        let i32t = self.int(32);
                        if p == pred::NE {
                            let f = self.declare_dx_op(
                                "dx.op.waveAnyTrue",
                                i1t,
                                vec![i32t, i1t],
                                Attr::NoUnwind,
                            );
                            let code = self.i32(113);
                            self.insts[i as usize].op = Op::Call(f, vec![code, cond]);
                            any_in_place = true;
                            ballots += 1;
                            continue;
                        } else if let Some(inner) = self.bool_not_operand(cond) {
                            let f = self.declare_dx_op(
                                "dx.op.waveAllTrue",
                                i1t,
                                vec![i32t, i1t],
                                Attr::NoUnwind,
                            );
                            let code = self.i32(114);
                            self.insts[i as usize].op = Op::Call(f, vec![code, inner]);
                            any_in_place = true;
                            ballots += 1;
                            continue;
                        }
                    }
                }

                // 7) `waveReadLaneAt.{i32,f32}` -> uniform, `waveReadLaneFirst`, or `quadReadLaneAt`/`quadOp`.
                let wrl_kind = if let Some(&[opcode, x, lane]) =
                    self.dx_call_args(V::Inst(i), "dx.op.waveReadLaneAt.i32")
                    && self.int_k(opcode) == Some((32, 117))
                {
                    Some((false, x, lane))
                } else if let Some(&[opcode, x, lane]) =
                    self.dx_call_args(V::Inst(i), "dx.op.waveReadLaneAt.f32")
                    && self.int_k(opcode) == Some((32, 117))
                {
                    Some((true, x, lane))
                } else {
                    None
                };
                if let Some((is_f32, x, lane)) = wrl_kind {
                    if ua.as_ref().is_some_and(|u| u.is_wave_at(x, b)) {
                        repl[i as usize] = Some(x);
                        any_repl = true;
                        quad_lanes += 1;
                        continue;
                    }
                    let i32t = self.int(32);
                    let val_ty = if is_f32 { self.float() } else { i32t };
                    if wave32
                        && self.is_same_epoch_first_active_lane_wave32(
                            lane,
                            b,
                            epoch,
                            &def_block,
                            &inst_epoch,
                        )
                    {
                        let fname = if is_f32 {
                            "dx.op.waveReadLaneFirst.f32"
                        } else {
                            "dx.op.waveReadLaneFirst.i32"
                        };
                        let f = self.declare_dx_op(
                            fname,
                            val_ty,
                            vec![i32t, val_ty],
                            Attr::NoUnwind,
                        );
                        let code = self.i32(118);
                        self.insts[i as usize].op = Op::Call(f, vec![code, x]);
                        any_in_place = true;
                        first_lanes += 1;
                        continue;
                    }
                    if quad_stage_ok && let Some(qpat) = self.match_quad_lane_pattern(lane) {
                        match qpat {
                            QuadLanePat::Lane(k) => {
                                let fname = if is_f32 {
                                    "dx.op.quadReadLaneAt.f32"
                                } else {
                                    "dx.op.quadReadLaneAt.i32"
                                };
                                let f = self.declare_dx_op(
                                    fname,
                                    val_ty,
                                    vec![i32t, val_ty, i32t],
                                    Attr::NoUnwind,
                                );
                                let code = self.i32(122);
                                let kk = self.i32(k);
                                self.insts[i as usize].op = Op::Call(f, vec![code, x, kk]);
                            }
                            QuadLanePat::Across(op) => {
                                let i8t = self.int(8);
                                let fname = if is_f32 {
                                    "dx.op.quadOp.f32"
                                } else {
                                    "dx.op.quadOp.i32"
                                };
                                let f = self.declare_dx_op(
                                    fname,
                                    val_ty,
                                    vec![i32t, val_ty, i8t],
                                    Attr::NoUnwind,
                                );
                                let code = self.i32(123);
                                let kop = self.i8(op);
                                self.insts[i as usize].op = Op::Call(f, vec![code, x, kop]);
                            }
                        }
                        any_in_place = true;
                        quad_lanes += 1;
                    }
                }
            }

            // 8) Boolean branch canonicalization on `Term::CondBr`:
            if let Some(Term::CondBr(cond_raw, t_blk, f_blk)) = self.blocks[b].term {
                let cond = if any_repl { resolve(&repl, cond_raw) } else { cond_raw };
                if let Some(inner) = self.bool_not_operand(cond) {
                    self.blocks[b].term = Some(Term::CondBr(inner, f_blk, t_blk));
                    any_in_place = true;
                    bool_branches += 1;
                } else if let V::Inst(si) = cond
                    && use_count[si as usize] == 1
                    && let Op::Select(c, a, b_val) = self.insts[si as usize].op
                {
                    if self.int_k(b_val) == Some((1, 1))
                        && let Some(inner) = self.bool_not_operand(a)
                    {
                        // `select(c, !inner, true)` == `!(c && inner)`
                        self.insts[si as usize].op = Op::Bin(Bin::And, c, inner, 0);
                        self.blocks[b].term = Some(Term::CondBr(V::Inst(si), f_blk, t_blk));
                        any_in_place = true;
                        bool_branches += 1;
                    } else if self.int_k(a) == Some((1, 0))
                        && let Some(inner) = self.bool_not_operand(b_val)
                    {
                        // `select(c, false, !inner)` == `!(c || inner)`
                        self.insts[si as usize].op = Op::Bin(Bin::Or, c, inner, 0);
                        self.blocks[b].term = Some(Term::CondBr(V::Inst(si), f_blk, t_blk));
                        any_in_place = true;
                        bool_branches += 1;
                    }
                }
            }
        }

        if any_repl {
            self.apply_r12_replacements(&repl);
        }
        if bitfields > 0 {
            BITFIELDS_FOLDED.fetch_add(bitfields, Ordering::Relaxed);
        }
        if shift_masks > 0 {
            SHIFT_MASKS_FOLDED.fetch_add(shift_masks, Ordering::Relaxed);
        }
        if quad_lanes > 0 {
            QUAD_LANES_FOLDED.fetch_add(quad_lanes, Ordering::Relaxed);
        }
        if first_lanes > 0 {
            FIRST_LANE_FOLDED.fetch_add(first_lanes, Ordering::Relaxed);
        }
        if ballots > 0 {
            BALLOTS_FOLDED.fetch_add(ballots, Ordering::Relaxed);
        }
        if bool_branches > 0 {
            BOOL_BRANCHES_FOLDED.fetch_add(bool_branches, Ordering::Relaxed);
        }
        if unif_handles > 0 {
            UNIFORM_HANDLES_CLEARED.fetch_add(unif_handles, Ordering::Relaxed);
        }
        if any_repl || any_in_place {
            self.r12_changed = true;
            true
        } else {
            false
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::emit::shader::Shader;

    fn make_cs_ctx() -> OptContext {
        OptContext {
            is_compute: true,
            is_mesh: false,
            threads: Some([64, 1, 1]),
            wave_size: Some(32),
            host_wave: 32,
            title_lds_dwords: 0,
            total_lds_dwords: 0,
        }
    }

    fn store_out(s: &mut Shader, b: usize, uav: V, val: V) {
        let k0 = s.m.i32(0);
        let u = s.m.undef(s.t.i32);
        let m1 = s.m.i8(1);
        let al4 = s.m.i32(4);
        s.op(
            b,
            "rawBufferStore.i32",
            Attr::NoUnwind,
            s.t.void,
            140,
            &[uav, k0, u, val, val, val, val, m1, al4],
        );
    }

    fn heap_handle(s: &mut Shader, b: usize, idx: V, non_uniform: bool) -> V {
        let bf = s.m.bool(false);
        let nu = s.m.bool(non_uniform);
        s.op(b, "createHandleFromHeap", Attr::ReadNone, s.t.handle, 218, &[idx, bf, nu])
    }

    #[test]
    fn r12_med3_fold_collapses_clamps_and_saturates_with_nan_and_signed_zero_safety() {
        let mut s = Shader::new(false);
        let b = s.entry;
        let i32t = s.t.i32;
        let f32t = s.t.f32;
        let k0 = s.m.i32(0);
        let tid = s.op(b, "threadId.i32", Attr::ReadNone, i32t, 93, &[k0]);
        let x = s.m.cast(b, Cast::SiToFp, tid, f32t);
        let lo = s.m.f32((-1.0f32).to_bits());
        let hi = s.m.f32(1.0f32.to_bits());
        let p0 = s.m.f32(0.0f32.to_bits());
        let n0 = s.m.f32((-0.0f32).to_bits());

        // Pattern 1: GCN v_med3_f32(x, -1.0, 1.0): FMax(FMin(x, -1), FMin(FMax(x, -1), 1))
        let fmin_lo = s.op(b, "binary.f32", Attr::ReadNone, f32t, 36, &[x, lo]);
        let fmax_lo = s.op(b, "binary.f32", Attr::ReadNone, f32t, 35, &[x, lo]);
        let clamp = s.op(b, "binary.f32", Attr::ReadNone, f32t, 36, &[fmax_lo, hi]);
        let med3 = s.op(b, "binary.f32", Attr::ReadNone, f32t, 35, &[fmin_lo, clamp]);

        // Pattern 2: Exact [+0.0, 1.0] clamp -> Saturate(x), then post-saturate med3 -> Saturate(x)
        let fmax0 = s.op(b, "binary.f32", Attr::ReadNone, f32t, 35, &[x, p0]);
        let clamp01 = s.op(b, "binary.f32", Attr::ReadNone, f32t, 36, &[fmax0, hi]);
        let fmin0 = s.op(b, "binary.f32", Attr::ReadNone, f32t, 36, &[x, p0]);
        let post_sat = s.op(b, "binary.f32", Attr::ReadNone, f32t, 35, &[fmin0, clamp01]);

        // Pattern 3 (MUST NOT fold to Saturate): FMin(FMax(x, -0.0), 1.0) uses -0.0!
        let fmax_n0 = s.op(b, "binary.f32", Attr::ReadNone, f32t, 35, &[x, n0]);
        let clamp_n0 = s.op(b, "binary.f32", Attr::ReadNone, f32t, 36, &[fmax_n0, hi]);

        let sum1 = s.m.bin(b, Bin::Add, med3, post_sat);
        let sum2 = s.m.bin(b, Bin::Add, sum1, clamp_n0);
        let bits = s.m.cast(b, Cast::Bitcast, sum2, i32t);
        let uav = heap_handle(&mut s, b, k0, false);
        store_out(&mut s, b, uav, bits);
        s.m.terminate(b, Term::Ret);

        let before_stats = r12_shader_opt_stats();
        assert!(s.m.pass_r12_med3_fold());
        assert!(s.m.verify().is_ok());
        s.m.drop_dead();

        let after_stats = r12_shader_opt_stats();
        assert!(after_stats.med3_folded >= before_stats.med3_folded + 2);
        assert!(after_stats.saturates_folded >= before_stats.saturates_folded + 1);

        let mut fmin_fmax = 0usize;
        let mut sats = 0usize;
        for &id in &s.m.blocks[b].body {
            if let Op::Call(f, args) = &s.m.insts[id as usize].op {
                if s.m.funcs[*f as usize].name == "dx.op.binary.f32" {
                    fmin_fmax += 1;
                } else if s.m.funcs[*f as usize].name == "dx.op.unary.f32"
                    && s.m.int_k(args[0]) == Some((32, 7))
                {
                    sats += 1;
                }
            }
        }
        assert_eq!(sats, 1, "FMin(FMax(x, +0.0), 1.0) should fold to one Saturate");
        assert_eq!(fmin_fmax, 4, "2 ops for [-1,1] clamp + 2 ops for preserved -0.0 clamp");
    }

    #[test]
    fn r12_fuse_cbuffer_rows_merges_cross_block_aligned_rows_and_folds_lanes() {
        let mut s = Shader::new(false);
        let b0 = s.entry;
        let b1 = s.m.new_block();
        let i32t = s.t.i32;
        let k0 = s.m.i32(0);
        let k2 = s.m.i32(2);
        let k3 = s.m.i32(3);
        let k4 = s.m.i32(4);
        let k16 = s.m.i32(16);
        let k20 = s.m.i32(20);
        let k28 = s.m.i32(28);
        let bf = s.m.bool(false);
        let bind_u = s.m.undef(s.t.bind);
        let tid = s.op(b0, "threadId.i32", Attr::ReadNone, i32t, 93, &[k0]);
        let cb_h = s.op(b0, "createHandleFromBinding", Attr::ReadNone, s.t.handle, 217, &[bind_u, k0, bf]);
        let base = s.m.bin(b0, Bin::Shl, tid, k4);
        let at0 = s.m.bin(b0, Bin::Add, base, k16);
        let row0 = s.m.bin(b0, Bin::LShr, at0, k4);
        let ld0 = s.op(b0, "cbufferLoadLegacy.i32", Attr::ReadOnly, s.t.cbuf_ret, 59, &[cb_h, row0]);
        let w0 = s.m.extract(b0, ld0, 0);
        s.m.terminate(b0, Term::Br(b1));

        let at1 = s.m.bin(b1, Bin::Add, base, k20);
        let row1 = s.m.bin(b1, Bin::LShr, at1, k4);
        let ld1 = s.op(b1, "cbufferLoadLegacy.i32", Attr::ReadOnly, s.t.cbuf_ret, 59, &[cb_h, row1]);
        let w1 = s.m.extract(b1, ld1, 1);
        let at2 = s.m.bin(b1, Bin::Add, base, k28);
        let shr2 = s.m.bin(b1, Bin::LShr, at2, k2);
        let lane = s.m.bin(b1, Bin::And, shr2, k3);
        let sum = s.m.bin(b1, Bin::Add, w0, w1);
        let out = s.m.bin(b1, Bin::Add, sum, lane);
        let uav = heap_handle(&mut s, b1, k0, false);
        store_out(&mut s, b1, uav, out);
        s.m.terminate(b1, Term::Ret);

        assert!(s.m.pass_r12_fuse_cbuffer_rows());
        assert!(s.m.verify().is_ok());
        s.m.drop_dead();

        let cb_loads: usize = s
            .m
            .blocks
            .iter()
            .flat_map(|blk| &blk.body)
            .filter(|&&id| matches!(&s.m.insts[id as usize].op, Op::Call(f, _) if s.m.funcs[*f as usize].name == "dx.op.cbufferLoadLegacy.i32"))
            .count();
        assert_eq!(cb_loads, 1, "cross-block row-aligned cbufferLoadLegacy should fuse to 1");
        let V::Inst(out_id) = out else { panic!() };
        let Op::Bin(Bin::Add, _, lane_arg, _) = s.m.insts[out_id as usize].op else { panic!() };
        assert_eq!(s.m.int_k(lane_arg), Some((32, 3)), "aligned lane index should fold to 3");
    }

    #[test]
    fn r12_narrow_raw_loads_shrinks_trailing_lanes_without_shifting_offset() {
        let mut s = Shader::new(false);
        let b = s.entry;
        let i32t = s.t.i32;
        let k0 = s.m.i32(0);
        let k1 = s.m.i32(1);
        let off = s.m.i32(64);
        let u = s.m.undef(i32t);
        let m15 = s.m.i8(15);
        let al4 = s.m.i32(4);
        let srv = heap_handle(&mut s, b, k1, false);
        let ret_i32 = s.m.named_struct("dx.types.ResRet.i32", vec![i32t; 5]);
        let ld_narrow = s.op(b, "rawBufferLoad.i32", Attr::ReadOnly, ret_i32, 139, &[srv, off, u, m15, al4]);
        let e0 = s.m.extract(b, ld_narrow, 0);
        let ld_mid = s.op(b, "rawBufferLoad.i32", Attr::ReadOnly, ret_i32, 139, &[srv, off, u, m15, al4]);
        let e2 = s.m.extract(b, ld_mid, 2);
        let ld_status = s.op(b, "rawBufferLoad.i32", Attr::ReadOnly, ret_i32, 139, &[srv, off, u, m15, al4]);
        let e_st = s.m.extract(b, ld_status, 4);
        let sum = s.m.bin(b, Bin::Add, e0, e2);
        let out = s.m.bin(b, Bin::Add, sum, e_st);
        let uav = heap_handle(&mut s, b, k0, false);
        store_out(&mut s, b, uav, out);
        s.m.terminate(b, Term::Ret);

        assert!(s.m.pass_r12_narrow_raw_loads());
        assert!(s.m.verify().is_ok());
        let mask_and_off = |v: V| {
            let V::Inst(id) = v else { panic!() };
            let Op::Call(_, args) = &s.m.insts[id as usize].op else { panic!() };
            (s.m.int_k(args[4]), s.m.int_k(args[2]))
        };
        assert_eq!(mask_and_off(ld_narrow), (Some((8, 1)), Some((32, 64))));
        assert_eq!(mask_and_off(ld_mid), (Some((8, 7)), Some((32, 64))));
        assert_eq!(mask_and_off(ld_status), (Some((8, 15)), Some((32, 64))));
    }

    #[test]
    fn r12_idioms_folds_ubfe_shift_mask_quad_lane_bool_branch_and_respects_discard_epoch() {
        let mut s = Shader::new(false);
        let b0 = s.entry;
        let b1 = s.m.new_block();
        let b2 = s.m.new_block();
        let i32t = s.t.i32;
        let k0 = s.m.i32(0);
        let k1 = s.m.i32(1);
        let k2 = s.m.i32(2);
        let k5 = s.m.i32(5);
        let k6 = s.m.i32(6);
        let k12 = s.m.i32(12);
        let k4095 = s.m.i32(4095);
        let kqmask = s.m.i32(0xFFFF_FFFC);
        let btrue = s.m.bool(true);
        let tid = s.op(b0, "threadId.i32", Attr::ReadNone, i32t, 93, &[k0]);
        let gid = s.op(b0, "groupId.i32", Attr::ReadNone, i32t, 94, &[k0]);
        let lane = s.op(b0, "waveGetLaneIndex", Attr::ReadOnly, i32t, 111, &[]);

        let shr12 = s.m.bin(b0, Bin::LShr, tid, k12);
        let ubfe = s.m.bin(b0, Bin::And, shr12, k4095);

        let shr6 = s.m.bin(b0, Bin::LShr, tid, k6);
        let mask6 = s.m.bin(b0, Bin::Shl, shr6, k6);

        let qbase = s.m.bin(b0, Bin::And, lane, kqmask);
        let q2 = s.m.bin(b0, Bin::Or, qbase, k2);
        let qread = s.op(b0, "waveReadLaneAt.i32", Attr::NoUnwind, i32t, 117, &[tid, q2]);

        let qx = s.m.bin(b0, Bin::Xor, lane, k1);
        let qacross = s.op(b0, "waveReadLaneAt.i32", Attr::NoUnwind, i32t, 117, &[tid, qx]);

        let uidx = s.m.bin(b0, Bin::Add, gid, k5);
        let uav = heap_handle(&mut s, b0, uidx, true);

        let c0 = s.m.cmp(b0, pred::NE, ubfe, k0);
        let c1 = s.m.cmp(b0, pred::NE, mask6, k0);
        let not_c1 = s.m.bin(b0, Bin::Xor, c1, btrue);
        let br_cond = s.m.select(b0, c0, not_c1, btrue);
        s.m.terminate(b0, Term::CondBr(br_cond, b1, b2));

        let out = s.m.bin(b1, Bin::Add, qread, qacross);
        store_out(&mut s, b1, uav, out);
        s.m.terminate(b1, Term::Ret);
        s.m.terminate(b2, Term::Ret);

        let ctx = make_cs_ctx();
        assert!(s.m.pass_r12_idioms(&ctx));
        assert!(s.m.verify().is_ok());

        let V::Inst(ubfe_id) = ubfe else { panic!() };
        assert!(matches!(&s.m.insts[ubfe_id as usize].op, Op::Call(f, args) if s.m.funcs[*f as usize].name == "dx.op.tertiary.i32" && s.m.int_k(args[0]) == Some((32, 52)) && s.m.int_k(args[1]) == Some((32, 12)) && s.m.int_k(args[2]) == Some((32, 12))));

        let V::Inst(mask6_id) = mask6 else { panic!() };
        assert!(matches!(s.m.insts[mask6_id as usize].op, Op::Bin(Bin::And, v, m, _) if v == tid && s.m.int_k(m) == Some((32, 0xFFFF_FFC0))));

        let V::Inst(qread_id) = qread else { panic!() };
        assert!(matches!(&s.m.insts[qread_id as usize].op, Op::Call(f, args) if s.m.funcs[*f as usize].name == "dx.op.quadReadLaneAt.i32" && s.m.int_k(args[2]) == Some((32, 2))));

        let V::Inst(qacross_id) = qacross else { panic!() };
        assert!(matches!(&s.m.insts[qacross_id as usize].op, Op::Call(f, args) if s.m.funcs[*f as usize].name == "dx.op.quadOp.i32" && s.m.int_k(args[2]) == Some((8, 0))));

        let V::Inst(uav_id) = uav else { panic!() };
        assert!(matches!(&s.m.insts[uav_id as usize].op, Op::Call(_, args) if s.m.int_k(args[3]) == Some((1, 0))));

        let V::Inst(br_id) = br_cond else { panic!() };
        assert!(matches!(s.m.insts[br_id as usize].op, Op::Bin(Bin::And, a, b, _) if a == c0 && b == c1));
        assert!(matches!(s.m.blocks[b0].term, Some(Term::CondBr(c, t, f)) if c == br_cond && t == b2 && f == b1));
    }

    #[test]
    fn r12_idioms_does_not_fold_cross_block_or_post_discard_ballot_to_wave_any() {
        let was = crate::emit::lower::TEST_HOST_WAVE.replace(Some(32));
        let mut s = Shader::new(true);
        let b0 = s.entry;
        let b1 = s.m.new_block();
        let i32t = s.t.i32;
        let k0 = s.m.i32(0);
        let four = s.m.named_struct("dx.types.fouri32", vec![i32t; 4]);
        let tid = s.op(b0, "threadId.i32", Attr::ReadNone, i32t, 93, &[k0]);
        let pred0 = s.m.cmp(b0, pred::NE, tid, k0);
        let ballot = s.op(b0, "waveActiveBallot", Attr::NoUnwind, four, 116, &[pred0]);
        let lo = s.m.extract(b0, ballot, 0);
        s.op(b0, "discard", Attr::NoUnwind, s.t.void, 82, &[pred0]);
        let post_discard_cmp = s.m.cmp(b0, pred::NE, lo, k0);
        s.m.terminate(b0, Term::CondBr(post_discard_cmp, b1, b1));
        let cross_blk_cmp = s.m.cmp(b1, pred::NE, lo, k0);
        let out = s.m.cast(b1, Cast::ZExt, cross_blk_cmp, i32t);
        let uav = heap_handle(&mut s, b1, k0, false);
        store_out(&mut s, b1, uav, out);
        s.m.terminate(b1, Term::Ret);

        let ctx = OptContext::default();
        s.m.pass_r12_idioms(&ctx);
        crate::emit::lower::TEST_HOST_WAVE.set(was);
        assert!(s.m.verify().is_ok());

        for cmp in [post_discard_cmp, cross_blk_cmp] {
            let V::Inst(id) = cmp else { panic!() };
            assert!(matches!(s.m.insts[id as usize].op, Op::Cmp(pred::NE, ..)));
        }
    }

    #[test]
    fn r12_master_switch_off_disables_all_r12_subpasses() {
        crate::emit::with_u6_r12_shader_opt(false, || {
            let cfg = PassConfig::resolve(ALL);
            assert!(!cfg.r12_med3_fold);
            assert!(!cfg.r12_cbuf_fuse);
            assert!(!cfg.r12_narrow_raw);
            assert!(!cfg.r12_idioms);
            assert!(!cfg.r12_wave_skip);
        });
    }

    #[test]
    fn r12_barrier_strips_uav_group_fence_without_local_writes_while_keeping_global_for_uav_reads() {
        let mut s = Shader::new(false);
        let b = s.entry;
        let i32t = s.t.i32;
        let k0 = s.m.i32(0);
        let k15 = s.m.i32(15); // SYNC(1) | UAV_GLOBAL(2) | UAV_GROUP(4) | TGSM(8)
        let u = s.m.undef(i32t);
        let m1 = s.m.i8(1);
        let al4 = s.m.i32(4);
        // Barrier with no local UAV write, followed by a UAV rawBufferLoad (annotated UAV)
        let bar = s.op(b, "barrier", Attr::NoDuplicate, s.t.void, 80, &[k15]);
        let h_raw = heap_handle(&mut s, b, k0, false);
        let props_ty = s.t.props;
        let k_uav_raw = s.m.i32(11 | 0x1000); // RawBuffer + UAV bit
        let props = s.m.aggregate(props_ty, &[k_uav_raw, k0]);
        let uav = s.op(b, "annotateHandle", Attr::ReadNone, s.t.handle, 216, &[h_raw, props]);
        let ret_i32 = s.m.named_struct("dx.types.ResRet.i32", vec![i32t; 5]);
        let ld = s.op(b, "rawBufferLoad.i32", Attr::ReadOnly, ret_i32, 139, &[uav, k0, u, m1, al4]);
        let e0 = s.m.extract(b, ld, 0);
        // Use e0 in a ret-live op via a non-writing dummy (no UAV store in shader!)
        let _ = s.m.bin(b, Bin::Add, e0, k0);
        s.m.terminate(b, Term::Ret);

        let before = r12_shader_opt_stats().uav_group_fences_stripped;
        let ctx = make_cs_ctx();
        s.m.optimise_with(BARRIER | D2, &ctx);
        assert!(s.m.verify().is_ok());

        let V::Inst(bar_id) = bar else { panic!() };
        let Op::Call(_, args) = &s.m.insts[bar_id as usize].op else { panic!() };
        let mode = s.m.int_k(args[1]).unwrap().1;
        assert_eq!(mode & 4, 0, "BARRIER_UAV_GROUP (4) must be stripped when no local UAV write reaches barrier");
        assert_ne!(mode & 2, 0, "BARRIER_UAV_GLOBAL (2) must stay intact for cross-group UAV reads");
        assert!(r12_shader_opt_stats().uav_group_fences_stripped > before);
    }

    #[test]
    fn r12_real_game_fixtures_hit_and_translate_cleanly_ab() {
        let fixtures = [
            "tests/mesh-fp16-io/ms-flat-mixed16.bin",
            "tests/mesh-fp16-io/ms-fp16-pack2.bin",
            "tests/mesh-fp16-io/ps-flat-mixed16.bin",
            "tests/mesh-fp16-io/ps-fp16-pack2.bin",
            "tests/mesh-fp16-io/ps-unread-fp16.bin",
            "tests/mesh-fp16-io/vs-fp16-pack2.bin",
            "tests/rayquery-dead-lds/bounded_or_lds_cs.bin",
            "tests/rayquery-dead-lds/dead_lds_cs.bin",
            "tests/rayquery-dead-lds/sparse_lds_cs.bin",
            "tests/w6-f16-pack/f16_pack_rne.bin",
            "tests/w6-f16-pack/f16_pack_rtz.bin",
        ];
        let root = std::path::Path::new(env!("CARGO_MANIFEST_DIR"));
        let before = r12_shader_opt_stats();
        let mut validator = crate::emit::validator::Validator::load(None).ok();
        let mut total_off_bytes = 0usize;
        let mut total_on_bytes = 0usize;
        let mut validated = 0usize;
        for rel in fixtures {
            let raw = std::fs::read(root.join(rel)).expect("read real game shader fixture");
            let off = crate::emit::with_u6_r12_shader_opt(false, || crate::emit::translate(&raw))
                .unwrap_or_else(|e| panic!("{rel} (R12 off) failed: {e}"));
            let on = crate::emit::with_u6_r12_shader_opt(true, || crate::emit::translate(&raw))
                .unwrap_or_else(|e| panic!("{rel} (R12 on) failed: {e}"));
            total_off_bytes += off.dxil.len();
            total_on_bytes += on.dxil.len();
            assert_eq!(off.stage, on.stage, "{rel}: stage preserved");
            assert_eq!(off.root_cbvs, on.root_cbvs, "{rel}: root_cbvs preserved");
            assert_eq!(off.root_srvs, on.root_srvs, "{rel}: root_srvs preserved");
            assert_eq!(off.root_uavs, on.root_uavs, "{rel}: root_uavs preserved");
            if let Some(v) = validator.as_mut() {
                let mut dxil = on.dxil.clone();
                v.validate(&mut dxil)
                    .unwrap_or_else(|e| panic!("{rel}: DXIL validator rejected R12 output: {e}"));
                validated += 1;
            }
        }
        let after = r12_shader_opt_stats();
        let delta_seen = after.shaders_seen - before.shaders_seen;
        let delta_changed = after.shaders_changed - before.shaders_changed;
        let delta_med3 = after.med3_folded - before.med3_folded;
        let delta_sat = after.saturates_folded - before.saturates_folded;
        let delta_cbuf = after.cbuf_rows_fused - before.cbuf_rows_fused;
        let delta_lane = after.cbuf_lanes_folded - before.cbuf_lanes_folded;
        let delta_raw = after.raw_loads_narrowed - before.raw_loads_narrowed;
        let delta_bfe = after.bitfields_folded - before.bitfields_folded;
        let delta_sh = after.shift_masks_folded - before.shift_masks_folded;
        let delta_quad = after.quad_lanes_folded - before.quad_lanes_folded;
        let delta_br = after.bool_branches_folded - before.bool_branches_folded;
        let delta_nu = after.uniform_handles_cleared - before.uniform_handles_cleared;
        let delta_wg = (after.wave_skip_uniform_gates - before.wave_skip_uniform_gates)
            + (after.wave_skip_dynamic_gates - before.wave_skip_dynamic_gates);
        eprintln!(
            "R12 real-fixture A/B ({} fixtures, dxil_validated={validated}): off_dxil={total_off_bytes}B on_dxil={total_on_bytes}B seen={delta_seen} changed={delta_changed} med3={delta_med3} sat={delta_sat} cbuf={delta_cbuf} lane={delta_lane} raw={delta_raw} bfe={delta_bfe} sh={delta_sh} quad={delta_quad} br={delta_br} nu={delta_nu} wave_gates={delta_wg}",
            fixtures.len()
        );
        assert!(delta_seen >= fixtures.len() as u64);
        assert!(delta_changed > 0, "R12 passes must fire on real game fixtures");
    }
}
