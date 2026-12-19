//! `LARP_U6_R12_WAVE_SKIP` (subpass of `LARP_U6_R12_SHADER_OPT`, default ON):
//! Recover structured fast-skip branches around expensive private lighting,
//! shadow, and material dependency cones feeding one or more `Select` ops.
//!
//! Adapted and hardened from @frizzynero / Vodka v0.7.7 `opt/guarded.rs`, upgraded
//! with U6's proven `UniformAnalysis` and non-contiguous same-predicate `Select`
//! grouping (capturing interleaved RGB `select` + `fadd` cones such as `8bbcbda6`).
//!
//! Supports:
//! - Statically wave-uniform predicates (`ua.is_wave_at(cond, b)`): emits direct
//!   `CondBr(cond, ...)` and merges via `Phi([(chosen, arm), (bypass, b)])`.
//! - Spatially coherent per-lane predicates in compute/mesh shaders
//!   (`!self.pixel && (ctx.is_compute || ctx.is_mesh)`): emits
//!   `dx.op.waveAnyTrue(113, vote_pred)` so an entire wave skips heavy texture/buffer/ALU
//!   evaluation when no active lane needs it, while keeping exact per-lane
//!   `Select(cond, t, f)` inside `arm` for mixed waves (0 ULP exact!).
//! - Natural-loop interior blocks (including self-loops `b -> b`), retargeting
//!   successor PHIs cleanly from `b` to `join`.
//!
//! Safety invariants:
//! - NEVER emits dynamic `waveAnyTrue` in pixel shaders (helper-lane safety).
//! - Only pure ALU/math intrinsics and explicit-LOD read-only resource loads
//!   move into the gated arm.
//! - Implicit-LOD `Sample`/`SampleBias`/`SampleCmp`, screen-space derivatives
//!   (`dx.op.unary.f32` opcodes `83..=86`), quad ops, wave ops, UAV/memory stores,
//!   atomics, barriers, and `discard` are never moved and act as hard collection fences.

use super::r12_opt;
use super::*;

/// Weighted cost thresholds for hoisting a private dependency cone into a branch.
const UNIFORM_MIN_COST: u32 = 16;
const UNIFORM_MIN_PURE_INSTS: usize = 10;
const WAVE_SKIP_MIN_COST: u32 = 24;
const WAVE_SKIP_MIN_PURE_INSTS: usize = 18;
const MAX_GROUP_SELECTS: usize = 16;
const MAX_GROUP_WINDOW: usize = 32;
const MAX_SCAN_BACK: usize = 192;
const MAX_GATES_PER_SHADER: usize = 16;
const MAX_BLOCKS_FOR_GATING: usize = 2048;

struct Gate {
    condition: V,
    take_true: bool,
    /// True when `condition` is per-lane and requires `dx.op.waveAnyTrue` + in-arm `Select`.
    dynamic_uniform: bool,
    /// Index in `body` of the last grouped `Select` (`split_pos = last_pos + 1`).
    last_pos: usize,
    /// Grouped `Select` instruction IDs (in original `body` order).
    selects: Vec<u32>,
    /// Private dependency cone instruction IDs to move into `arm` (in original `body` order).
    moved: Vec<u32>,
    /// Intervening instructions between `first_pos..=last_pos` that transitively depend on
    /// `selects` and therefore move to the start of `join` (right after the join PHIs).
    after_join: Vec<u32>,
}

#[derive(Clone, Copy)]
struct ConeStats {
    cost: u32,
    tex_ops: u32,
    mem_ops: u32,
    insts: usize,
}

impl Module {
    /// Structured uniform and compute `dx.op.waveAnyTrue` fast-skip gating around
    /// expensive private `Select` dependency cones (`LARP_U6_R12_WAVE_SKIP`).
    pub(super) fn pass_r12_guard_material_work(&mut self, ctx: &OptContext) -> bool {
        if self.blocks.is_empty() || self.blocks.len() > MAX_BLOCKS_FOR_GATING {
            return false;
        }
        // `dx.op.waveAnyTrue` excludes pixel helper lanes; allow dynamic wave skip
        // ONLY on compute/mesh stages where there are no pixel helper lanes.
        let allow_wave_skip = !self.pixel && (ctx.is_compute || ctx.is_mesh);
        let ua = self.uniform_analysis(Scope::of_context(ctx));
        let effects = self.effects();

        let mut uses = vec![0usize; self.insts.len()];
        for block in &self.blocks {
            for &id in block.phis.iter().chain(&block.body) {
                for_each_operand(&self.insts[id as usize].op, |v| {
                    if let V::Inst(i) = v {
                        uses[i as usize] += 1;
                    }
                });
            }
            if let Some(Term::CondBr(V::Inst(i), ..)) = block.term {
                uses[i as usize] += 1;
            }
        }

        let mut remaining = MAX_GATES_PER_SHADER;
        let orig_blocks = self.blocks.len();
        let mut any_changed = false;

        for b in 0..orig_blocks {
            if remaining == 0 {
                break;
            }
            if self.blocks[b].term.is_none() {
                continue;
            }
            let body = &self.blocks[b].body;
            let mut best: Option<(u32, Gate)> = None;
            let mut visited_sel = vec![false; body.len()];

            for start in 0..body.len() {
                if visited_sel[start] {
                    continue;
                }
                let Op::Select(cond @ V::Inst(_), _, _) = self.insts[body[start] as usize].op else {
                    continue;
                };
                if !self.scalar_gate_type(body[start]) {
                    continue;
                }
                let is_uniform = ua.is_wave_at(cond, b);
                if !is_uniform && !allow_wave_skip {
                    continue;
                }
                let dynamic_uniform = !is_uniform;

                // Collect a group of same-`cond` selects within `MAX_GROUP_WINDOW`,
                // stopping at any hard fence and tracking intervening instructions
                // that transitively depend on the grouped selects (`after_join`).
                let mut group_positions = vec![start];
                let mut selects = vec![body[start]];
                let mut after_join_set: HashSet<u32> = HashSet::default();
                after_join_set.insert(body[start]);
                let mut after_join_list: Vec<u32> = Vec::new();
                let limit = body.len().min(start + MAX_GROUP_WINDOW);
                for pos in (start + 1)..limit {
                    if selects.len() >= MAX_GROUP_SELECTS {
                        break;
                    }
                    let id = body[pos];
                    if self.safe_speculative_op(id, &effects).is_none() {
                        // Never extend a select group across a hard fence.
                        break;
                    }
                    let mut uses_after = false;
                    for_each_operand(&self.insts[id as usize].op, |v| {
                        if let V::Inst(src) = v
                            && after_join_set.contains(&src)
                        {
                            uses_after = true;
                        }
                    });
                    if !uses_after
                        && self.scalar_gate_type(id)
                        && matches!(self.insts[id as usize].op, Op::Select(c, ..) if c == cond)
                    {
                        group_positions.push(pos);
                        selects.push(id);
                        after_join_set.insert(id);
                    } else if uses_after {
                        after_join_set.insert(id);
                        after_join_list.push(id);
                    }
                }
                let last_pos = *group_positions.last().unwrap();
                // Trim trailing `after_join_list` entries that appeared after `last_pos`
                // (those stay naturally in `body[last_pos + 1..]`).
                let last_id_pos: HashMap<u32, usize> = body[start..=last_pos]
                    .iter()
                    .enumerate()
                    .map(|(off, &id)| (id, start + off))
                    .collect();
                after_join_list.retain(|id| last_id_pos.contains_key(id));
                let after_join_trimmed: HashSet<u32> = after_join_list
                    .iter()
                    .copied()
                    .chain(selects.iter().copied())
                    .collect();
                for &pos in &group_positions {
                    visited_sel[pos] = true;
                }

                for take_true in [true, false] {
                    if let Some((moved, stats)) = self.private_material_arm(
                        body,
                        last_pos,
                        &selects,
                        &after_join_trimmed,
                        take_true,
                        dynamic_uniform,
                        &uses,
                        &effects,
                    ) {
                        if best.as_ref().is_none_or(|(c, _)| stats.cost > *c) {
                            best = Some((
                                stats.cost,
                                Gate {
                                    condition: cond,
                                    take_true,
                                    dynamic_uniform,
                                    last_pos,
                                    selects: selects.clone(),
                                    moved,
                                    after_join: after_join_list.clone(),
                                },
                            ));
                        }
                    }
                }
            }

            if let Some((_, gate)) = best {
                let dynamic = gate.dynamic_uniform;
                let moved_count = gate.moved.len();
                self.split_material_arm(b, gate, &mut uses);
                r12_opt::record_wave_skip_gate(dynamic, moved_count);
                self.r12_changed = true;
                any_changed = true;
                remaining -= 1;
            }
        }
        any_changed
    }

    #[inline]
    fn scalar_gate_type(&self, id: u32) -> bool {
        matches!(
            self.types[self.insts[id as usize].ty.0 as usize],
            TypeDef::Int(32) | TypeDef::Int(1) | TypeDef::Float
        )
    }

    /// Returns `(cost, is_tex, is_mem)` if `id` is a side-effect-free,
    /// derivative-free, wave-independent operation safe to move into a
    /// guarded branch arm. Returns `None` for any disallowed operation.
    fn safe_speculative_op(&self, id: u32, effects: &[Effect]) -> Option<(u32, bool, bool)> {
        if matches!(self.class(effects, id), Effect::Writes | Effect::Lanes) {
            return None;
        }
        match &self.insts[id as usize].op {
            Op::Bin(Bin::SDiv | Bin::UDiv | Bin::URem, ..) => Some((2, false, false)),
            Op::Bin(..) | Op::Cast(..) | Op::Cmp(..) | Op::Extract(..) | Op::Select(..) => {
                Some((1, false, false))
            }
            Op::Call(f, args) => {
                let name = self.funcs[*f as usize].name.as_str();
                if name.starts_with("dx.op.textureLoad.")
                    || name.starts_with("dx.op.sampleLevel.")
                    || name.starts_with("dx.op.sampleCmpLevelZero.")
                    || name.starts_with("dx.op.textureGather.")
                    || name.starts_with("dx.op.textureGatherCmp.")
                {
                    return Some((10, true, true));
                }
                if name.starts_with("dx.op.rawBufferLoad.") || name.starts_with("dx.op.bufferLoad.")
                {
                    return Some((4, false, true));
                }
                if name.starts_with("dx.op.cbufferLoadLegacy.")
                    || name.starts_with("dx.op.cbufferLoad.")
                {
                    return Some((2, false, true));
                }
                if matches!(
                    name,
                    "dx.op.createHandleFromBinding"
                        | "dx.op.createHandleFromHeap"
                        | "dx.op.annotateHandle"
                        | "dx.op.getDimensions"
                ) {
                    return Some((1, false, false));
                }
                if matches!(
                    name,
                    "dx.op.dot2.f32"
                        | "dx.op.dot3.f32"
                        | "dx.op.dot4.f32"
                        | "dx.op.tertiary.f32"
                ) {
                    return Some((2, false, false));
                }
                if name == "dx.op.unary.f32" {
                    let code = args.first().and_then(|&v| self.int_k(v)).map(|(_, k)| k);
                    // DXIL unary.f32 opcodes 83..=86 are screen-space derivatives
                    // (DerivCoarseX/Y, DerivFineX/Y); never move across control flow.
                    if matches!(code, Some(83..=86)) {
                        return None;
                    }
                    let cost = if matches!(code, Some(12..=25)) { 2 } else { 1 };
                    return Some((cost, false, false));
                }
                if matches!(
                    name,
                    "dx.op.binary.f32"
                        | "dx.op.unary.i32"
                        | "dx.op.binary.i32"
                        | "dx.op.tertiary.i32"
                        | "dx.op.unaryBits.i32"
                        | "dx.op.isSpecialFloat.f32"
                        | "dx.op.legacyF16ToF32"
                        | "dx.op.legacyF32ToF16"
                        | "dx.op.makeDouble"
                        | "dx.op.splitDouble"
                ) {
                    return Some((1, false, false));
                }
                None
            }
            _ => None,
        }
    }

    #[allow(clippy::too_many_arguments)]
    fn private_material_arm(
        &self,
        body: &[u32],
        last_pos: usize,
        selects: &[u32],
        after_join_and_selects: &HashSet<u32>,
        take_true: bool,
        dynamic_uniform: bool,
        uses: &[usize],
        effects: &[Effect],
    ) -> Option<(Vec<u32>, ConeStats)> {
        let mut needed: HashMap<u32, usize> = HashMap::default();
        for &id in selects {
            let Op::Select(_, t, f) = self.insts[id as usize].op else {
                return None;
            };
            // All results become parallel PHIs at the join. No select in this group may
            // consume another select in the group or any `after_join` instruction.
            if [t, f]
                .iter()
                .any(|v| matches!(v, V::Inst(i) if after_join_and_selects.contains(i)))
            {
                return None;
            }
            let chosen = if take_true { t } else { f };
            if let V::Inst(src) = chosen {
                *needed.entry(src).or_default() += 1;
            }
        }
        if needed.is_empty() {
            return None;
        }
        let mut moved = Vec::new();
        let mut cost = 0u32;
        let mut tex_ops = 0u32;
        let mut mem_ops = 0u32;
        for &id in body[..=last_pos].iter().rev().take(MAX_SCAN_BACK) {
            if after_join_and_selects.contains(&id) {
                continue;
            }
            let Some((op_cost, is_tex, is_mem)) = self.safe_speculative_op(id, effects) else {
                // Hard fence: never move loads or expressions across stores,
                // barriers, wave ops, derivatives, or unknown calls.
                break;
            };
            // Only move instructions whose EVERY user in the entire function is
            // already inside this private arm (external uses pin the def in `b`).
            if needed.get(&id) != Some(&uses[id as usize]) {
                continue;
            }
            moved.push(id);
            cost = cost.saturating_add(op_cost);
            tex_ops += u32::from(is_tex);
            mem_ops += u32::from(is_mem);
            for_each_operand(&self.insts[id as usize].op, |v| {
                if let V::Inst(src) = v {
                    *needed.entry(src).or_default() += 1;
                }
            });
        }
        let stats = ConeStats {
            cost,
            tex_ops,
            mem_ops,
            insts: moved.len(),
        };
        let worthwhile = if dynamic_uniform {
            stats.cost >= WAVE_SKIP_MIN_COST
                && (stats.tex_ops >= 1
                    || stats.mem_ops >= 3
                    || stats.insts >= WAVE_SKIP_MIN_PURE_INSTS)
        } else {
            stats.cost >= UNIFORM_MIN_COST
                && (stats.mem_ops >= 1 || stats.insts >= UNIFORM_MIN_PURE_INSTS)
        };
        if !worthwhile {
            return None;
        }
        moved.reverse();
        Some((moved, stats))
    }

    fn split_material_arm(&mut self, b: usize, gate: Gate, uses: &mut Vec<usize>) {
        let arm = self.new_block();
        let join = self.new_block();
        let mut body = std::mem::take(&mut self.blocks[b].body);
        let tail = body.split_off(gate.last_pos + 1);

        let moved_set: HashSet<u32> = gate.moved.iter().copied().collect();
        let select_set: HashSet<u32> = gate.selects.iter().copied().collect();
        let after_set: HashSet<u32> = gate.after_join.iter().copied().collect();

        body.retain(|id| {
            !moved_set.contains(id) && !select_set.contains(id) && !after_set.contains(id)
        });
        self.blocks[b].body = body;
        self.blocks[arm].body = gate.moved;

        let mut join_body = gate.after_join;
        join_body.extend(tail);
        self.blocks[join].body = join_body;

        // Retarget outgoing edges of `b` (including self-loops `b -> b`) so PHIs
        // in successors receive incoming edges from `join`.
        let term = self.blocks[b].term.take();
        for &succ in successors(term).iter() {
            for &phi in &self.blocks[succ].phis {
                if let Op::Phi(ref mut incoming) = self.insts[phi as usize].op {
                    for (_, pred) in incoming {
                        if *pred == b {
                            *pred = join;
                        }
                    }
                }
            }
        }
        self.blocks[join].term = term;
        self.blocks[arm].term = Some(Term::Br(join));

        if gate.dynamic_uniform {
            // Emit `pred = take_true ? cond : !cond`, `any = waveAnyTrue(pred)`,
            // `CondBr(any, arm, join)`. Inside `arm`, keep exact per-lane
            // `Select(cond, t, f)` so inactive lanes in a mixed wave still
            // produce `bypass` identically.
            let i1_ty = self.int(1);
            let i32_ty = self.int(32);
            let vote_pred = if gate.take_true {
                gate.condition
            } else {
                let true_v = self.bool(true);
                let not_id = self.insts.len() as u32;
                self.insts.push(Inst {
                    ty: i1_ty,
                    op: Op::Bin(Bin::Xor, gate.condition, true_v, 0),
                });
                uses.push(1);
                if let V::Inst(ci) = gate.condition {
                    uses[ci as usize] += 1;
                }
                self.blocks[b].body.push(not_id);
                V::Inst(not_id)
            };
            let f_any = self.declare_dx_op(
                "dx.op.waveAnyTrue",
                i1_ty,
                vec![i32_ty, i1_ty],
                Attr::NoUnwind,
            );
            let op_any = self.i32(113);
            let any_id = self.insts.len() as u32;
            self.insts.push(Inst {
                ty: i1_ty,
                op: Op::Call(f_any, vec![op_any, vote_pred]),
            });
            uses.push(1);
            if gate.take_true
                && let V::Inst(ci) = gate.condition
            {
                uses[ci as usize] += 1;
            }
            self.blocks[b].body.push(any_id);
            self.blocks[b].term = Some(Term::CondBr(V::Inst(any_id), arm, join));

            for &id in &gate.selects {
                let ty = self.insts[id as usize].ty;
                let Op::Select(cond, t, f) = self.insts[id as usize].op else {
                    unreachable!()
                };
                let bypass = if gate.take_true { f } else { t };
                let arm_sel_id = self.insts.len() as u32;
                self.insts.push(Inst {
                    ty,
                    op: Op::Select(cond, t, f),
                });
                uses.push(1);
                // `bypass` now feeds both `arm_sel_id` and the join PHI (+1 use).
                if let V::Inst(bi) = bypass {
                    uses[bi as usize] += 1;
                }
                self.blocks[arm].body.push(arm_sel_id);
                self.insts[id as usize].op = Op::Phi(vec![(V::Inst(arm_sel_id), arm), (bypass, b)]);
                self.blocks[join].phis.push(id);
            }
        } else {
            let (t_blk, f_blk) = if gate.take_true {
                (arm, join)
            } else {
                (join, arm)
            };
            self.blocks[b].term = Some(Term::CondBr(gate.condition, t_blk, f_blk));
            if let V::Inst(ci) = gate.condition {
                uses[ci as usize] += 1;
            }

            for &id in &gate.selects {
                let Op::Select(cond, t, f) = self.insts[id as usize].op else {
                    unreachable!()
                };
                if let V::Inst(ci) = cond {
                    uses[ci as usize] = uses[ci as usize].saturating_sub(1);
                }
                let (taken, bypass) = if gate.take_true { (t, f) } else { (f, t) };
                self.insts[id as usize].op = Op::Phi(vec![(taken, arm), (bypass, b)]);
                self.blocks[join].phis.push(id);
            }
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::emit::shader::Shader;

    fn cs_ctx() -> OptContext {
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

    fn count_calls(m: &Module, name: &str) -> usize {
        m.blocks
            .iter()
            .flat_map(|blk| &blk.body)
            .filter(|&&id| matches!(&m.insts[id as usize].op, Op::Call(f, _) if m.funcs[*f as usize].name == name))
            .count()
    }

    fn heap_handle(s: &mut Shader, b: usize, idx: u32) -> V {
        let idx_v = s.m.i32(idx);
        let bf = s.m.bool(false);
        s.op(b, "createHandleFromHeap", Attr::ReadNone, s.t.handle, 218, &[idx_v, bf, bf])
    }

    fn tex_load(s: &mut Shader, b: usize, h: V, x: V, y: V) -> V {
        let k0 = s.m.i32(0);
        let u = s.m.undef(s.t.i32);
        s.op(b, "textureLoad.f32", Attr::ReadOnly, s.t.res_ret, 66, &[h, k0, x, y, u, u, u, u])
    }

    fn store_out(s: &mut Shader, b: usize, uav: V, val: V) {
        let k0 = s.m.i32(0);
        let u = s.m.undef(s.t.i32);
        let m1 = s.m.i8(1);
        let al4 = s.m.i32(4);
        s.op(b, "rawBufferStore.i32", Attr::NoUnwind, s.t.void, 140, &[uav, k0, u, val, val, val, val, m1, al4]);
    }

    #[test]
    fn r12_wave_skip_gates_interleaved_rgb_select_cone_in_compute() {
        let mut s = Shader::new(false);
        let b = s.entry;
        let i32t = s.t.i32;
        let k0 = s.m.i32(0);
        let k1 = s.m.i32(1);
        let tid = s.op(b, "threadId.i32", Attr::ReadNone, i32t, 93, &[k0]);
        let cond = s.m.cmp(b, pred::NE, tid, k0);
        let base_r = s.m.f32(1.0f32.to_bits());
        let base_g = s.m.f32(2.0f32.to_bits());
        let base_b = s.m.f32(3.0f32.to_bits());

        let tex_h = heap_handle(&mut s, b, 7);
        let t0 = tex_load(&mut s, b, tex_h, tid, k0);
        let t1 = tex_load(&mut s, b, tex_h, tid, k1);
        let r0 = s.m.extract(b, t0, 0);
        let g0 = s.m.extract(b, t0, 1);
        let b0 = s.m.extract(b, t0, 2);
        let r1 = s.m.extract(b, t1, 0);
        let g1 = s.m.extract(b, t1, 1);
        let b1 = s.m.extract(b, t1, 2);
        let rc = s.m.bin(b, Bin::Mul, r0, r1);
        let gc = s.m.bin(b, Bin::Mul, g0, g1);
        let bc = s.m.bin(b, Bin::Mul, b0, b1);

        let zero = s.m.f32(0.0f32.to_bits());
        let sel_r = s.m.select(b, cond, rc, zero);
        let add_r = s.m.bin(b, Bin::Add, base_r, sel_r);
        let sel_g = s.m.select(b, cond, gc, zero);
        let add_g = s.m.bin(b, Bin::Add, base_g, sel_g);
        let sel_b = s.m.select(b, cond, bc, zero);
        let add_b = s.m.bin(b, Bin::Add, base_b, sel_b);

        let sum = s.m.bin(b, Bin::Add, add_r, add_g);
        let tot = s.m.bin(b, Bin::Add, sum, add_b);
        let bits = s.m.cast(b, Cast::Bitcast, tot, i32t);
        let uav = heap_handle(&mut s, b, 0);
        store_out(&mut s, b, uav, bits);
        s.m.terminate(b, Term::Ret);

        let ctx = cs_ctx();
        assert!(s.m.pass_r12_guard_material_work(&ctx));
        assert!(s.m.verify().is_ok());
        assert_eq!(count_calls(&s.m, "dx.op.waveAnyTrue"), 1);
        assert_eq!(s.m.blocks.len(), 3, "entry split into entry + arm + join");
        assert!(s.m.usage().wave_ops, "WAVE_OPS usage flag must be detected");
        let tex_in_arm = s.m.blocks[1]
            .body
            .iter()
            .filter(|&&id| matches!(&s.m.insts[id as usize].op, Op::Call(f, _) if s.m.funcs[*f as usize].name == "dx.op.textureLoad.f32"))
            .count();
        assert_eq!(tex_in_arm, 2, "both textureLoads should move into guarded arm");
    }

    #[test]
    fn r12_wave_skip_uses_direct_branch_for_uniform_predicate_and_skips_dynamic_in_pixel() {
        let mut s = Shader::new(false);
        let b = s.entry;
        let i32t = s.t.i32;
        let k0 = s.m.i32(0);
        let k1 = s.m.i32(1);
        let f0 = s.m.f32(0.0f32.to_bits());
        let gid = s.op(b, "groupId.i32", Attr::ReadNone, i32t, 94, &[k0]);
        let tid = s.op(b, "threadId.i32", Attr::ReadNone, i32t, 93, &[k0]);
        let ucond = s.m.cmp(b, pred::NE, gid, k0);
        let tex_h = heap_handle(&mut s, b, 7);
        let t0 = tex_load(&mut s, b, tex_h, tid, k0);
        let t1 = tex_load(&mut s, b, tex_h, tid, k1);
        let r0 = s.m.extract(b, t0, 0);
        let r1 = s.m.extract(b, t1, 0);
        let prod = s.m.bin(b, Bin::Mul, r0, r1);
        let sel = s.m.select(b, ucond, prod, f0);
        let bits = s.m.cast(b, Cast::Bitcast, sel, i32t);
        let uav = heap_handle(&mut s, b, 0);
        store_out(&mut s, b, uav, bits);
        s.m.terminate(b, Term::Ret);

        assert!(s.m.pass_r12_guard_material_work(&cs_ctx()));
        assert!(s.m.verify().is_ok());
        assert_eq!(count_calls(&s.m, "dx.op.waveAnyTrue"), 0, "uniform predicate needs no waveAnyTrue");
        assert_eq!(s.m.blocks.len(), 3);

        let mut ps = Shader::new(true);
        let pb = ps.entry;
        let pi32 = ps.t.i32;
        let pk0 = ps.m.i32(0);
        let pk1 = ps.m.i32(1);
        let pf0 = ps.m.f32(0.0f32.to_bits());
        let ptid = ps.op(pb, "threadId.i32", Attr::ReadNone, pi32, 93, &[pk0]);
        let pcond = ps.m.cmp(pb, pred::NE, ptid, pk0);
        let ptex_h = heap_handle(&mut ps, pb, 7);
        let pt0 = tex_load(&mut ps, pb, ptex_h, ptid, pk0);
        let pt1 = tex_load(&mut ps, pb, ptex_h, ptid, pk1);
        let pr0 = ps.m.extract(pb, pt0, 0);
        let pr1 = ps.m.extract(pb, pt1, 0);
        let pprod = ps.m.bin(pb, Bin::Mul, pr0, pr1);
        let psel = ps.m.select(pb, pcond, pprod, pf0);
        let pbits = ps.m.cast(pb, Cast::Bitcast, psel, pi32);
        let puav = heap_handle(&mut ps, pb, 0);
        store_out(&mut ps, pb, puav, pbits);
        ps.m.terminate(pb, Term::Ret);

        assert!(!ps.m.pass_r12_guard_material_work(&OptContext::default()));
        assert_eq!(count_calls(&ps.m, "dx.op.waveAnyTrue"), 0, "pixel stage must never emit dynamic waveAnyTrue");
    }

    #[test]
    fn r12_wave_skip_respects_barrier_fence_and_preserves_self_loop_phis() {
        let mut s = Shader::new(false);
        let b = s.entry;
        let i32t = s.t.i32;
        let k0 = s.m.i32(0);
        let k1 = s.m.i32(1);
        let k9 = s.m.i32(9);
        let f0 = s.m.f32(0.0f32.to_bits());
        let tid = s.op(b, "threadId.i32", Attr::ReadNone, i32t, 93, &[k0]);
        let cond = s.m.cmp(b, pred::NE, tid, k0);
        let tex_h = heap_handle(&mut s, b, 7);
        let t0 = tex_load(&mut s, b, tex_h, tid, k0);
        let t1 = tex_load(&mut s, b, tex_h, tid, k1);
        s.op(b, "barrier", Attr::NoDuplicate, s.t.void, 80, &[k9]);
        let r0 = s.m.extract(b, t0, 0);
        let r1 = s.m.extract(b, t1, 0);
        let prod = s.m.bin(b, Bin::Mul, r0, r1);
        let sel = s.m.select(b, cond, prod, f0);
        let bits = s.m.cast(b, Cast::Bitcast, sel, i32t);
        let uav = heap_handle(&mut s, b, 0);
        store_out(&mut s, b, uav, bits);
        s.m.terminate(b, Term::Ret);
        assert!(!s.m.pass_r12_guard_material_work(&cs_ctx()), "barrier must fence textureLoads");

        let mut ls = Shader::new(false);
        let entry = ls.entry;
        let hdr = ls.m.new_block();
        let exit = ls.m.new_block();
        let li32 = ls.t.i32;
        let lf32 = ls.t.f32;
        let lk0 = ls.m.i32(0);
        let lk1 = ls.m.i32(1);
        let lk8 = ls.m.i32(8);
        let lf0 = ls.m.f32(0.0f32.to_bits());
        let ltid = ls.op(entry, "threadId.i32", Attr::ReadNone, li32, 93, &[lk0]);
        ls.m.terminate(entry, Term::Br(hdr));

        let iv = ls.m.phi(hdr, li32);
        let acc = ls.m.phi(hdr, lf32);
        let lcond = ls.m.cmp(hdr, pred::NE, ltid, iv);
        let ltex_h = heap_handle(&mut ls, hdr, 7);
        let lt0 = tex_load(&mut ls, hdr, ltex_h, ltid, iv);
        let lt1 = tex_load(&mut ls, hdr, ltex_h, ltid, iv);
        let lt2 = tex_load(&mut ls, hdr, ltex_h, ltid, iv);
        let lr0 = ls.m.extract(hdr, lt0, 0);
        let lr1 = ls.m.extract(hdr, lt1, 0);
        let lr2 = ls.m.extract(hdr, lt2, 0);
        let p01 = ls.m.bin(hdr, Bin::Mul, lr0, lr1);
        let p012 = ls.m.bin(hdr, Bin::Add, p01, lr2);
        let lsel = ls.m.select(hdr, lcond, p012, lf0);
        let next_acc = ls.m.bin(hdr, Bin::Add, acc, lsel);
        let next_iv = ls.m.bin(hdr, Bin::Add, iv, lk1);
        let more = ls.m.cmp(hdr, pred::IULT, next_iv, lk8);
        ls.m.terminate(hdr, Term::CondBr(more, hdr, exit));
        ls.m.set_phi(iv, vec![(lk0, entry), (next_iv, hdr)]);
        ls.m.set_phi(acc, vec![(lf0, entry), (next_acc, hdr)]);

        let lbits = ls.m.cast(exit, Cast::Bitcast, next_acc, li32);
        let luav = heap_handle(&mut ls, exit, 0);
        store_out(&mut ls, exit, luav, lbits);
        ls.m.terminate(exit, Term::Ret);

        assert!(ls.m.pass_r12_guard_material_work(&cs_ctx()));
        assert!(ls.m.verify().is_ok(), "self-loop PHI retargeting must verify cleanly");
        assert_eq!(count_calls(&ls.m, "dx.op.waveAnyTrue"), 1);
    }
}
