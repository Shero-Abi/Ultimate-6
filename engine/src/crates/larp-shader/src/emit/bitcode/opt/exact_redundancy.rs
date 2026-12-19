//! `LARP_U6_EXACT_REDUNDANCY` (default ON; `=0` disables):
//! Bit-exact (`0` ULP, zero speculation, register-pressure-safe) elimination of
//! redundant GPU work in generated DXIL modules across compute, lighting, and
//! graphics shaders (Wave32 and Wave64):
//!
//! 1. **Zero-speculation strictly-anticipated CSE & SRV hoisting** (`pass_exact_antic_cse`):
//!    hoists identical pure IR chains (CBV loads, extracts, descriptor handles,
//!    comparisons, selects, arithmetic) and explicit-coordinate SRV reads to the
//!    deepest dominating block `T` where every path leaving `T` executes a covered
//!    occurrence inside `dom(T)` before exiting, looping back, discarding, or
//!    returning. Never hoists into loops, respects `depth <= 8` (peak live delta
//!    `-1..+1` across game hotspots), preserves AMD `#1723` (`heap_index_kinds`),
//!    and never speculates.
//! 2. **Domain-aware fixpoint `DOM_LOADS` memory regions** (`exact_memory_regions`):
//!    separates Buffer SRV and Texture SRV write domains (LDS `addrspace(3)` ops,
//!    shader output stores, and cross-domain stores do not clobber unrelated SRV
//!    domains) and propagates unbroken memory regions across write-free loops via
//!    a monotone fixpoint.
//! 3. **Non-trapping IEEE-754 `fdiv` hoisting in `LICM`** (`opt.rs`):
//!    fixes `can_hoist` treating floating-point `Op::Bin(Bin::SDiv, ..)` as
//!    trapping integer `SDiv`, classifying loop-invariant float division as
//!    expensive SFU work.
//! 4. **Zero-net-live-in guaranteed loop heap-handle hoisting** (`d2.rs`):
//!    in crowded loops skipped by `deschoist_loops`, still hoists guaranteed
//!    uniform `createHandleFromHeap` (+ optional sole-use `annotateHandle`) pairs
//!    whose index is a single-use loop live-in (`-1` index, `+1` handle -> `0`
//!    net live-in / UR increase).

use std::sync::atomic::{AtomicU64, Ordering};

use super::*;

/// Cumulative process-wide runtime proof counters for `LARP_U6_EXACT_REDUNDANCY`.
#[derive(Debug, Clone, Copy, Default, PartialEq, Eq)]
pub struct ExactRedundancyStats {
    pub shaders_seen: u64,
    pub shaders_changed: u64,
    pub antic_pure_eliminated: u64,
    pub antic_srv_eliminated: u64,
    pub dom_srv_eliminated: u64,
    pub licm_fdiv_hoisted: u64,
    pub zero_net_handles_hoisted: u64,
    pub unif_handles_deduped: u64,
}

static SHADERS_SEEN: AtomicU64 = AtomicU64::new(0);
static SHADERS_CHANGED: AtomicU64 = AtomicU64::new(0);
static ANTIC_PURE_ELIMINATED: AtomicU64 = AtomicU64::new(0);
static ANTIC_SRV_ELIMINATED: AtomicU64 = AtomicU64::new(0);
static DOM_SRV_ELIMINATED: AtomicU64 = AtomicU64::new(0);
static LICM_FDIV_HOISTED: AtomicU64 = AtomicU64::new(0);
static ZERO_NET_HANDLES_HOISTED: AtomicU64 = AtomicU64::new(0);
static UNIF_HANDLES_DEDUPED: AtomicU64 = AtomicU64::new(0);

/// Returns cumulative runtime counters across all shaders translated in this process.
pub fn exact_redundancy_stats() -> ExactRedundancyStats {
    ExactRedundancyStats {
        shaders_seen: SHADERS_SEEN.load(Ordering::Relaxed),
        shaders_changed: SHADERS_CHANGED.load(Ordering::Relaxed),
        antic_pure_eliminated: ANTIC_PURE_ELIMINATED.load(Ordering::Relaxed),
        antic_srv_eliminated: ANTIC_SRV_ELIMINATED.load(Ordering::Relaxed),
        dom_srv_eliminated: DOM_SRV_ELIMINATED.load(Ordering::Relaxed),
        licm_fdiv_hoisted: LICM_FDIV_HOISTED.load(Ordering::Relaxed),
        zero_net_handles_hoisted: ZERO_NET_HANDLES_HOISTED.load(Ordering::Relaxed),
        unif_handles_deduped: UNIF_HANDLES_DEDUPED.load(Ordering::Relaxed),
    }
}

pub(super) fn record_shader_seen() {
    SHADERS_SEEN.fetch_add(1, Ordering::Relaxed);
}

pub(super) fn record_shader_changed() {
    SHADERS_CHANGED.fetch_add(1, Ordering::Relaxed);
}

pub(super) fn record_dom_srv() {
    DOM_SRV_ELIMINATED.fetch_add(1, Ordering::Relaxed);
}

pub(super) fn record_licm_fdiv() {
    LICM_FDIV_HOISTED.fetch_add(1, Ordering::Relaxed);
}

pub(in crate::emit::bitcode) fn record_zero_net_handle() {
    ZERO_NET_HANDLES_HOISTED.fetch_add(1, Ordering::Relaxed);
}

/// Separate monotone-fixpoint memory regions for Buffer SRV and Texture SRV reads.
pub(super) struct ExactMemoryRegions {
    pub(super) buf_entry: Vec<usize>,
    pub(super) buf_exit: Vec<usize>,
    pub(super) tex_entry: Vec<usize>,
    pub(super) tex_exit: Vec<usize>,
}

/// Maximum dominator-tree depth distance across which `pass_exact_antic_cse` hoists.
/// Keeps peak live values within `-1..+1` across all heavy compute shaders.
const MAX_ANTIC_DEPTH_DELTA: usize = 8;
/// Maximum rounds of anticipated hoisting to propagate dependent chains.
const MAX_ANTIC_ROUNDS: usize = 8;
/// Maximum distinct duplicated uniform clamped heap-handle chains hoisted to LCA per shader.
/// Keeps uniform-register live count bounded on all architectures (Turing/Ampere/Ada/Blackwell/RDNA/Xe).
const MAX_UNIF_DUP_HANDLES: usize = 24;
/// Tighter cap under Blackwell's 64-UR ceiling (`cliff_cap`).
const MAX_UNIF_DUP_HANDLES_CLIFF: usize = 12;
/// Maximum instructions in one hoisted pure uniform handle-decode slice.
const MAX_UNIF_HANDLE_SLICE: usize = 24;

#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash, PartialOrd, Ord)]
enum CanonArg {
    Vn(u32),
    Raw(V),
}

#[derive(Debug, Clone, PartialEq, Eq, Hash)]
enum CanonOp {
    Extract(CanonArg, u32),
    Bin(Bin, Ty, CanonArg, CanonArg),
    Cast(u8, Ty, CanonArg),
    Cmp(u8, CanonArg, CanonArg),
    Select(Ty, CanonArg, CanonArg, CanonArg),
    Call(u32, Vec<CanonArg>),
}

fn dom_lca(tree: &Tree, depth: &[usize], mut a: usize, mut b: usize) -> usize {
    while a != b {
        if depth[a] > depth[b] {
            a = tree.idom[a];
        } else if depth[b] > depth[a] {
            b = tree.idom[b];
        } else {
            a = tree.idom[a];
            b = tree.idom[b];
        }
    }
    a
}

#[derive(Debug, Clone, PartialEq, Eq, Hash)]
enum AnticKey {
    Pure(Key),
    BufRead(usize, u32, Vec<V>),
    TexRead(usize, u32, Vec<V>),
}

struct AnticGroup {
    key: AnticKey,
    occs: Vec<(usize, u32, usize)>,
}

fn is_sorted_subset(sub: &[usize], sup: &[usize]) -> bool {
    let mut j = 0usize;
    for &x in sub {
        while j < sup.len() && sup[j] < x {
            j += 1;
        }
        if j >= sup.len() || sup[j] != x {
            return false;
        }
        j += 1;
    }
    true
}

impl Module {
    fn is_lds_ptr_ty(&self, p: V) -> bool {
        matches!(
            self.types.get(self.type_of(p).0 as usize),
            Some(TypeDef::Ptr(_, 3))
        )
    }

    /// True if instruction `i` can mutate or synchronize buffer UAV/SRV memory.
    /// LDS (`addrspace(3)`), output-only stores, and `textureStore*` do not alias
    /// buffer SRVs (consistent with `stores_to_buffers`).
    pub(super) fn writes_buffer_domain(&self, effects: &[Effect], i: u32) -> bool {
        if self.class(effects, i) != Effect::Writes {
            return false;
        }
        match &self.insts[i as usize].op {
            Op::Store(p, _) | Op::AtomicRmw(_, p, _) | Op::CmpXchg(p, _, _) => {
                !self.is_lds_ptr_ty(*p)
            }
            Op::Call(f, _) => {
                let Some(func) = self.funcs.get(*f as usize) else {
                    return true;
                };
                match write_kind(func) {
                    WriteKind::OutputOnly => false,
                    WriteKind::Barrier | WriteKind::All => true,
                    WriteKind::ResourceMemory => {
                        let short = func.name.strip_prefix("dx.op.").unwrap_or(&func.name);
                        !short.starts_with("textureStore")
                    }
                }
            }
            _ => true,
        }
    }

    /// True if instruction `i` can mutate or synchronize texture UAV/SRV memory.
    /// LDS (`addrspace(3)`), output-only stores, and `bufferStore*`/`rawBufferStore*`
    /// do not alias texture SRVs (consistent with `stores_to_textures`).
    pub(super) fn writes_texture_domain(&self, effects: &[Effect], i: u32) -> bool {
        if self.class(effects, i) != Effect::Writes {
            return false;
        }
        match &self.insts[i as usize].op {
            Op::Store(p, _) | Op::AtomicRmw(_, p, _) | Op::CmpXchg(p, _, _) => {
                !self.is_lds_ptr_ty(*p)
            }
            Op::Call(f, _) => {
                let Some(func) = self.funcs.get(*f as usize) else {
                    return true;
                };
                match write_kind(func) {
                    WriteKind::OutputOnly => false,
                    WriteKind::Barrier | WriteKind::All => true,
                    WriteKind::ResourceMemory => {
                        let short = func.name.strip_prefix("dx.op.").unwrap_or(&func.name);
                        short.starts_with("textureStore") || short.starts_with("atomic")
                    }
                }
            }
            _ => true,
        }
    }

    /// True if `i` is an explicit-coordinate SRV buffer read (`rawBufferLoad.*` or `bufferLoad.*`).
    pub(super) fn is_buffer_srv_read(&self, i: u32) -> bool {
        let Op::Call(f, args) = &self.insts[i as usize].op else {
            return false;
        };
        let Some(func) = self.funcs.get(*f as usize) else {
            return false;
        };
        let short = func.name.strip_prefix("dx.op.").unwrap_or(&func.name);
        (short.starts_with("rawBufferLoad.") || short.starts_with("bufferLoad."))
            && args.get(1).is_some_and(|&h| self.is_annotated_srv(h))
    }

    /// Monotone fixpoint memory regions for a single write domain.
    ///
    /// Per block `b`, `entry[b]` starts at `None` (unvisited), moves to `Some(r)` when
    /// all currently visited predecessors agree on region `r`, and absorbs permanently
    /// into `Some(b)` on any predecessor disagreement. Thus write-free loops preserve
    /// their preheader's region while any write in a loop body, latch, or header splits
    /// the header's entry region on the back-edge iteration.
    fn compute_domain_regions<F>(
        &self,
        tree: &Tree,
        effects: &[Effect],
        mut is_write: F,
    ) -> (Vec<usize>, Vec<usize>)
    where
        F: FnMut(u32) -> bool,
    {
        let n = self.blocks.len();
        let mut last_write: Vec<Option<usize>> = vec![None; n];
        for &b in &tree.order {
            last_write[b] = self.blocks[b]
                .body
                .iter()
                .rev()
                .find(|&&i| self.class(effects, i) == Effect::Writes && is_write(i))
                .map(|&i| n + i as usize);
        }
        let mut entry: Vec<Option<usize>> = vec![None; n];
        let mut exit: Vec<Option<usize>> = vec![None; n];
        if n > 0 {
            entry[0] = Some(0);
            exit[0] = Some(last_write[0].unwrap_or(0));
        }
        let max_iters = n.saturating_mul(2).clamp(16, 4096);
        let mut converged = false;
        for _ in 0..max_iters {
            let mut changed = false;
            for &b in &tree.order {
                let new_e = if b == 0 {
                    Some(0)
                } else if entry[b] == Some(b) {
                    Some(b)
                } else {
                    let mut chosen: Option<usize> = None;
                    let mut conflict = false;
                    for &p in &tree.preds[b] {
                        if let Some(pe) = exit[p] {
                            match chosen {
                                None => chosen = Some(pe),
                                Some(c) if c == pe => {}
                                Some(_) => {
                                    conflict = true;
                                    break;
                                }
                            }
                        }
                    }
                    if conflict { Some(b) } else { chosen }
                };
                if new_e != entry[b] {
                    entry[b] = new_e;
                    changed = true;
                }
                let new_x = new_e.map(|e| last_write[b].unwrap_or(e));
                if new_x != exit[b] {
                    exit[b] = new_x;
                    changed = true;
                }
            }
            if !changed {
                converged = true;
                break;
            }
        }
        let mut final_entry: Vec<usize> = (0..n).collect();
        let mut final_exit: Vec<usize> = (0..n).collect();
        if converged {
            for &b in &tree.order {
                let e = entry[b].unwrap_or(b);
                final_entry[b] = e;
                final_exit[b] = exit[b].unwrap_or(last_write[b].unwrap_or(e));
            }
        } else {
            for &b in &tree.order {
                final_entry[b] = b;
                final_exit[b] = last_write[b].unwrap_or(b);
            }
        }
        (final_entry, final_exit)
    }

    pub(super) fn exact_memory_regions(
        &self,
        tree: &Tree,
        effects: &[Effect],
    ) -> ExactMemoryRegions {
        let (buf_entry, buf_exit) =
            self.compute_domain_regions(tree, effects, |i| self.writes_buffer_domain(effects, i));
        let (tex_entry, tex_exit) =
            self.compute_domain_regions(tree, effects, |i| self.writes_texture_domain(effects, i));
        ExactMemoryRegions {
            buf_entry,
            buf_exit,
            tex_entry,
            tex_exit,
        }
    }

    /// Returns whether `i` is eligible for zero-speculation anticipated CSE and its key.
    fn antic_key(
        &self,
        effects: &[Effect],
        global_uni: &[bool],
        passes: u32,
        buf_reg: usize,
        tex_reg: usize,
        i: u32,
    ) -> Option<(AnticKey, usize)> {
        let inst = &self.insts[i as usize];
        if self.types[inst.ty.0 as usize] == TypeDef::Void {
            return None;
        }
        let is_u = |v: V| match v {
            V::Const(_) | V::Global(_) | V::Func(_) => true,
            V::Inst(u) => global_uni[u as usize],
        };
        let cls = self.class(effects, i);
        if cls == Effect::Pure {
            match &inst.op {
                Op::Bin(Bin::UDiv | Bin::URem, _, rhs, _) => {
                    if !self.int_k(*rhs).is_some_and(|(_, k)| k != 0) {
                        return None;
                    }
                }
                Op::Bin(Bin::SDiv, _, rhs, _) => {
                    let is_float = self.int_bits(inst.ty).is_none();
                    if !is_float
                        && !self
                            .int_k(*rhs)
                            .is_some_and(|(bits, k)| k != 0 && signed(bits, k) != -1)
                    {
                        return None;
                    }
                }
                Op::Bin(..)
                | Op::Cast(..)
                | Op::Cmp(..)
                | Op::Select(..)
                | Op::Extract(..)
                | Op::Gep(..) => {}
                Op::Call(f, args) => {
                    let func = self.funcs.get(*f as usize)?;
                    let name = func.name.as_str();
                    let short = name.strip_prefix("dx.op.").unwrap_or(name);
                    if short.starts_with("deriv")
                        || short.starts_with("quad")
                        || (short.starts_with("wave") && short != "waveGetLaneIndex")
                    {
                        return None;
                    }
                    if name == "dx.op.createHandleFromHeap" {
                        let non_uniform = !args
                            .get(3)
                            .is_some_and(|&nu| self.int_k(nu) == Some((1, 0)));
                        let idx_uniform = args.get(1).is_some_and(|&idx| is_u(idx));
                        if non_uniform || !idx_uniform {
                            return None;
                        }
                    } else if name == "dx.op.createHandleFromBinding" {
                        let non_uniform = !args
                            .get(3)
                            .is_some_and(|&nu| self.int_k(nu) == Some((1, 0)));
                        let idx_uniform = args.get(2).is_none_or(|&idx| is_u(idx));
                        if non_uniform || !idx_uniform {
                            return None;
                        }
                    }
                }
                // Never hoist `Op::Load`, `Op::Phi`, or write ops.
                _ => return None,
            }
            return self.key(i).map(|k| (AnticKey::Pure(k), 0));
        }

        if cls == Effect::Reads && (passes & DOM_LOADS != 0) {
            if let Some((f, args, _)) = self.raw_srv_load(i) {
                return Some((AnticKey::BufRead(buf_reg, f, args.to_vec()), buf_reg));
            }
            if self.is_explicit_resource_read(i)
                && let Op::Call(f, args) = &inst.op
            {
                if self.is_buffer_srv_read(i) {
                    return Some((AnticKey::BufRead(buf_reg, *f, args.clone()), buf_reg));
                }
                return Some((AnticKey::TexRead(tex_reg, *f, args.clone()), tex_reg));
            }
        }
        None
    }

    /// Proves zero-speculation strict anticipation within `dom(target)`:
    /// every path leaving `target` stays inside `dom(target)`, never loops back
    /// to `target`, never traverses a `blocked` (`dx.op.discard`) block, never
    /// reaches a `Ret`, and reaches `cov_blks` in finitely many steps (no cycle
    /// inside `dom(target) \ cov_blks` can evade `cov_blks`).
    fn strictly_anticipated_in_dom(
        &self,
        tree: &Tree,
        blocked: &[bool],
        target: usize,
        cov_blks: &HashSet<usize>,
    ) -> bool {
        if blocked[target] {
            return false;
        }
        let succs_t = successors(self.blocks[target].term);
        if succs_t.is_empty() {
            return false;
        }
        let mut visited_set: HashSet<usize> = HashSet::default();
        let mut visited_list: Vec<usize> = Vec::new();
        let mut stack: Vec<usize> = Vec::new();
        for &s in succs_t.iter() {
            if s == target || !tree.dominates(target, s) {
                return false;
            }
            if !cov_blks.contains(&s) {
                if blocked[s] {
                    return false;
                }
                if visited_set.insert(s) {
                    visited_list.push(s);
                    stack.push(s);
                }
            }
        }
        while let Some(u) = stack.pop() {
            let su = successors(self.blocks[u].term);
            if su.is_empty() {
                return false;
            }
            for &v in su.iter() {
                if v == target || !tree.dominates(target, v) {
                    return false;
                }
                if !cov_blks.contains(&v) {
                    if blocked[v] {
                        return false;
                    }
                    if visited_set.insert(v) {
                        visited_list.push(v);
                        stack.push(v);
                    }
                }
            }
        }
        if !visited_list.is_empty() {
            // Reverse least fixed point. Only a newly covered successor can make a
            // predecessor ready. A cycle without a covered exit must stay rejected.
            let mut reaches_cov = cov_blks.clone();
            stack.extend(cov_blks.iter().copied());
            while let Some(done) = stack.pop() {
                for &pred in &tree.preds[done] {
                    if visited_set.contains(&pred) && !reaches_cov.contains(&pred)
                        && successors(self.blocks[pred].term).iter().all(|s| reaches_cov.contains(s))
                    {
                        reaches_cov.insert(pred);
                        stack.push(pred);
                    }
                }
            }
            if !visited_list.iter().all(|u| reaches_cov.contains(u)) {
                return false;
            }
        }
        true
    }

    /// Whether `idx` is provably clamped to a non-negative in-bounds heap index
    /// (constant, `UMin` against a constant, small `And` mask, or `Select` of clamped values),
    /// making LCA hoisting of `createHandleFromHeap(idx, _, false)` 100% safe on untaken paths.
    fn is_clamped_heap_idx(&self, idx: V, depth: u32) -> bool {
        if self.int_k(idx).is_some() {
            return true;
        }
        let Some(next) = depth.checked_sub(1) else {
            return false;
        };
        let V::Inst(id) = idx else { return false };
        match &self.insts[id as usize].op {
            Op::Call(f, args) => {
                self.funcs.get(*f as usize).is_some_and(|func| {
                    func.name.starts_with("dx.op.binary.")
                        && args.len() == 3
                        && self.int_k(args[0]).is_some_and(|(_, c)| c == 40)
                        && (self.int_k(args[1]).is_some() || self.int_k(args[2]).is_some())
                })
            }
            Op::Select(_, t, f) => {
                self.is_clamped_heap_idx(*t, next) && self.is_clamped_heap_idx(*f, next)
            }
            Op::Bin(Bin::And, a, b, _) => {
                let small_mask = |v: V| self.int_k(v).is_some_and(|(_, k)| k <= 0x00FF_FFFF);
                small_mask(*a) || small_mask(*b)
            }
            _ => false,
        }
    }

    /// Deduplicates identical wave-uniform, clamped `createHandleFromHeap(..., false)` +
    /// `annotateHandle` descriptor-decode chains across sibling (non-dominating) blocks by
    /// hoisting one canonical slice to their nearest common dominator (LCA).
    ///
    /// Preserves:
    /// - Pixel SGPR occupancy (`!self.pixel`, matching R10 `fd58300`).
    /// - Uniform register ceilings (`MAX_UNIF_DUP_HANDLES`, tighter under `cliff_cap`).
    /// - AMD `#1723` (`heap_index_kinds`) separation.
    /// - Zero poison on untaken branches (clears `nuw`/`nsw` flags on moved integer `Bin` ops).
    /// - Zero OOB heap indexing (requires `is_clamped_heap_idx` and `nonUniform == false`).
    fn pass_hoist_uniform_dup_handles(&mut self, passes: u32) -> bool {
        if self.pixel || self.blocks.len() < 3 || self.insts.is_empty() || (passes & (REUSE | HOIST) != (REUSE | HOIST)) {
            return false;
        }
        let tree = self.dominator_tree();
        if tree.order.len() < 3 {
            return false;
        }
        let n = self.blocks.len();
        let effects = self.effects();
        let global_uni = self.wave_uniform_set();
        let mut index_kinds = self.heap_index_kinds();

        let mut depth = vec![0usize; n];
        for &b in tree.order.iter().skip(1) {
            depth[b] = depth[tree.idom[b]] + 1;
        }

        let loops = self.natural_loops(&tree);
        let mut block_loops: Vec<Vec<usize>> = vec![Vec::new(); n];
        for (li, lp) in loops.iter().enumerate() {
            for &b in &tree.order {
                if lp.in_loop[b] {
                    block_loops[b].push(li);
                }
            }
        }

        let mut def_block = vec![usize::MAX; self.insts.len()];
        let mut blocked = vec![false; n];
        let mut vn = vec![0u32; self.insts.len()];
        let mut intern: HashMap<CanonOp, u32> = HashMap::default();
        let mut next_vn = 1u32;
        // Grouped by canonical VN of `annotateHandle`: list of `(block, ann_id, chfh_id)`.
        let mut ann_groups: HashMap<u32, Vec<(usize, u32, u32)>> = HashMap::default();

        for &b in &tree.order {
            for &p in &self.blocks[b].phis {
                def_block[p as usize] = b;
            }
            let mut saw_discard = false;
            for &id in &self.blocks[b].body {
                def_block[id as usize] = b;
                let inst = &self.insts[id as usize];
                if let Op::Call(f, _) = &inst.op
                    && self
                        .funcs
                        .get(*f as usize)
                        .is_some_and(|func| func.name == "dx.op.discard")
                {
                    blocked[b] = true;
                    saw_discard = true;
                }
                if saw_discard || !global_uni[id as usize] {
                    continue;
                }
                if matches!(self.types.get(inst.ty.0 as usize), Some(TypeDef::Void) | None) {
                    continue;
                }
                let arg_of = |v: V, vn: &[u32]| -> CanonArg {
                    match v {
                        V::Inst(u) if vn[u as usize] != 0 => CanonArg::Vn(vn[u as usize]),
                        other => CanonArg::Raw(other),
                    }
                };
                let canon_op: Option<(CanonOp, Option<u32>)> = match &inst.op {
                    Op::Extract(agg, field) => Some((CanonOp::Extract(arg_of(*agg, &vn), *field), None)),
                    Op::Bin(
                        op @ (Bin::Add
                        | Bin::Sub
                        | Bin::Mul
                        | Bin::And
                        | Bin::Or
                        | Bin::Xor
                        | Bin::Shl
                        | Bin::LShr
                        | Bin::AShr),
                        a,
                        b_op,
                        _,
                    ) if self.int_bits(inst.ty).is_some() => {
                        let (mut aa, mut bb) = (arg_of(*a, &vn), arg_of(*b_op, &vn));
                        if matches!(op, Bin::Add | Bin::Mul | Bin::And | Bin::Or | Bin::Xor) && aa > bb {
                            std::mem::swap(&mut aa, &mut bb);
                        }
                        Some((CanonOp::Bin(*op, inst.ty, aa, bb), None))
                    }
                    Op::Cast(c @ (Cast::Bitcast | Cast::ZExt | Cast::SExt | Cast::Trunc), v) => {
                        Some((CanonOp::Cast(*c as u8, inst.ty, arg_of(*v, &vn)), None))
                    }
                    Op::Cmp(p, a, b_op) if self.int_bits(self.type_of(*a)).is_some() => {
                        let (mut aa, mut bb) = (arg_of(*a, &vn), arg_of(*b_op, &vn));
                        if matches!(*p, pred::EQ | pred::NE) && aa > bb {
                            std::mem::swap(&mut aa, &mut bb);
                        }
                        Some((CanonOp::Cmp(*p, aa, bb), None))
                    }
                    Op::Select(c, t, f) => {
                        Some((CanonOp::Select(inst.ty, arg_of(*c, &vn), arg_of(*t, &vn), arg_of(*f, &vn)), None))
                    }
                    Op::Call(f, args) if effects[*f as usize] == Effect::Pure => {
                        let name = self.funcs.get(*f as usize).map_or("", |func| func.name.as_str());
                        if name.starts_with("dx.op.binary.")
                            && args.len() == 3
                            && self.int_k(args[0]).is_some_and(|(_, c)| matches!(c, 39 | 40))
                        {
                            let (mut aa, mut bb) = (arg_of(args[1], &vn), arg_of(args[2], &vn));
                            if aa > bb {
                                std::mem::swap(&mut aa, &mut bb);
                            }
                            Some((CanonOp::Call(*f, vec![arg_of(args[0], &vn), aa, bb]), None))
                        } else if name == "dx.op.createHandleFromHeap"
                            && args.len() == 4
                            && self.int_k(args[0]).is_some_and(|(_, c)| c == 218)
                            && self.int_k(args[3]).is_some_and(|(_, nu)| nu == 0)
                            && self.is_clamped_heap_idx(args[1], 4)
                        {
                            let cargs = args.iter().map(|&v| arg_of(v, &vn)).collect();
                            Some((CanonOp::Call(*f, cargs), None))
                        } else if name == "dx.op.annotateHandle"
                            && args.len() == 3
                            && self.int_k(args[0]).is_some_and(|(_, c)| c == 216)
                            && let V::Inst(ch_id) = args[1]
                            && vn[ch_id as usize] != 0
                            && let Op::Call(cf, _) = &self.insts[ch_id as usize].op
                            && self
                                .funcs
                                .get(*cf as usize)
                                .is_some_and(|func| func.name == "dx.op.createHandleFromHeap")
                        {
                            let cargs = args.iter().map(|&v| arg_of(v, &vn)).collect();
                            Some((CanonOp::Call(*f, cargs), Some(ch_id)))
                        } else {
                            None
                        }
                    }
                    _ => None,
                };
                if let Some((cop, ann_chfh)) = canon_op {
                    let vnum = *intern.entry(cop).or_insert_with(|| {
                        let cur = next_vn;
                        next_vn += 1;
                        cur
                    });
                    vn[id as usize] = vnum;
                    if let Some(ch_id) = ann_chfh {
                        ann_groups.entry(vnum).or_default().push((b, id, ch_id));
                    }
                }
            }
        }

        let mut ranked: Vec<(u32, Vec<(usize, u32, u32)>)> = ann_groups
            .into_iter()
            .filter(|(_, occs)| occs.len() >= 2)
            .collect();
        if ranked.is_empty() {
            return false;
        }
        // Prioritize highest multiplicity first; tie-break deterministically by first inst id.
        ranked.sort_by_key(|(_, occs)| (std::cmp::Reverse(occs.len()), occs[0].1));

        let cap = if self.cliff_cap.is_some() {
            MAX_UNIF_DUP_HANDLES_CLIFF
        } else {
            MAX_UNIF_DUP_HANDLES
        };
        let mut move_out = vec![false; self.insts.len()];
        let mut repl: Vec<Option<V>> = vec![None; self.insts.len()];
        let mut hoist_to: Vec<Vec<u32>> = vec![Vec::new(); n];
        let mut hoisted_groups = 0usize;
        let mut deduped_count = 0u64;

        for (_, occs) in ranked {
            if hoisted_groups >= cap {
                break;
            }
            // Filter compatible AMD `#1723` index kinds and non-consumed occurrences.
            let mut covered: Vec<(usize, u32, u32)> = Vec::new();
            let mut ann_kind = 0u8;
            let mut ch_kind = 0u8;
            for &(b, ann_id, ch_id) in &occs {
                if repl[ann_id as usize].is_some() || blocked[b] {
                    continue;
                }
                let ak = index_kinds[ann_id as usize];
                let ck = index_kinds[ch_id as usize];
                if (ann_kind != 0 && ak != 0 && ann_kind != ak)
                    || (ch_kind != 0 && ck != 0 && ch_kind != ck)
                {
                    continue;
                }
                ann_kind |= ak;
                ch_kind |= ck;
                covered.push((b, ann_id, ch_id));
            }
            if covered.len() < 2 {
                continue;
            }
            let first_b = covered[0].0;
            if covered.iter().all(|&(b, _, _)| b == first_b) {
                continue;
            }
            let mut lca = first_b;
            for &(b, _, _) in &covered[1..] {
                lca = dom_lca(&tree, &depth, lca, b);
            }
            if blocked[lca] {
                continue;
            }
            if !covered
                .iter()
                .all(|&(b, _, _)| is_sorted_subset(&block_loops[lca], &block_loops[b]))
            {
                continue;
            }

            // Pick a representative (prefer one already in `lca`, otherwise the first).
            let rep_idx = covered
                .iter()
                .position(|&(b, _, _)| b == lca)
                .unwrap_or(0);
            let (_, rep_ann, rep_ch) = covered[rep_idx];

            // Collect transitive pure uniform slice of `rep_ann` that does not yet dominate `lca`.
            let mut slice: Vec<u32> = Vec::new();
            let mut visited: HashSet<u32> = HashSet::default();
            let mut ok = true;
            #[allow(clippy::too_many_arguments)]
            fn collect_slice(
                m: &Module,
                tree: &Tree,
                lca: usize,
                u: u32,
                vn: &[u32],
                def_block: &[usize],
                blocked: &[bool],
                repl: &[Option<V>],
                visited: &mut HashSet<u32>,
                slice: &mut Vec<u32>,
                ok: &mut bool,
            ) {
                if !*ok || !visited.insert(u) {
                    return;
                }
                let db = def_block[u as usize];
                if db == usize::MAX || repl[u as usize].is_some() {
                    *ok = false;
                    return;
                }
                if tree.dominates(db, lca) {
                    return;
                }
                if vn[u as usize] == 0
                    || blocked[db]
                    || !tree.dominates(lca, db)
                    || slice.len() >= MAX_UNIF_HANDLE_SLICE
                {
                    *ok = false;
                    return;
                }
                for_each_operand(&m.insts[u as usize].op, |v| {
                    if let V::Inst(op_id) = v {
                        collect_slice(
                            m, tree, lca, op_id, vn, def_block, blocked, repl, visited, slice, ok,
                        );
                    }
                });
                if *ok {
                    if slice.len() >= MAX_UNIF_HANDLE_SLICE {
                        *ok = false;
                    } else {
                        slice.push(u);
                    }
                }
            }
            collect_slice(
                self,
                &tree,
                lca,
                rep_ann,
                &vn,
                &def_block,
                &blocked,
                &repl,
                &mut visited,
                &mut slice,
                &mut ok,
            );
            if !ok {
                continue;
            }
            // Ensure no moved instruction is already pending replacement.
            if slice.iter().any(|&u| repl[u as usize].is_some()) {
                continue;
            }

            for &u in &slice {
                move_out[u as usize] = true;
                def_block[u as usize] = lca;
                hoist_to[lca].push(u);
                // Moving an integer Bin across a branch must drop `nuw`/`nsw` to avoid poison.
                if let Op::Bin(_, _, _, flags) = &mut self.insts[u as usize].op {
                    *flags = 0;
                }
            }
            index_kinds[rep_ann as usize] |= ann_kind;
            index_kinds[rep_ch as usize] |= ch_kind;

            for (idx_i, &(_, other_ann, other_ch)) in covered.iter().enumerate() {
                if idx_i == rep_idx {
                    continue;
                }
                repl[other_ann as usize] = Some(V::Inst(rep_ann));
                if other_ch != rep_ch && !move_out[other_ch as usize] && repl[other_ch as usize].is_none() {
                    repl[other_ch as usize] = Some(V::Inst(rep_ch));
                }
            }
            hoisted_groups += 1;
            deduped_count += (covered.len() - 1) as u64;
        }

        if deduped_count == 0 {
            return false;
        }

        for &b in &tree.order {
            self.blocks[b]
                .body
                .retain(|&id| !move_out[id as usize] && repl[id as usize].is_none());
            if !hoist_to[b].is_empty() {
                self.blocks[b].body.extend(hoist_to[b].iter().copied());
            }
        }
        for blk in &mut self.blocks {
            for &id in blk.phis.iter().chain(&blk.body) {
                map_operands(&mut self.insts[id as usize].op, |v| resolve(&repl, v));
            }
            if let Some(Term::CondBr(c, t, f)) = blk.term {
                blk.term = Some(Term::CondBr(resolve(&repl, c), t, f));
            }
        }
        UNIF_HANDLES_DEDUPED.fetch_add(deduped_count, Ordering::Relaxed);
        self.exact_redundancy_changed = true;
        true
    }

    /// Zero-speculation strictly-anticipated pure-IR & SRV-read hoisting pass.
    pub(super) fn pass_exact_antic_cse(&mut self, passes: u32) -> bool {
        if self.blocks.len() < 3 || self.insts.is_empty() || (passes & REUSE == 0) {
            return false;
        }
        let mut any_changed = self.pass_hoist_uniform_dup_handles(passes);
        for _ in 0..MAX_ANTIC_ROUNDS {
            let tree = self.dominator_tree();
            if tree.order.len() < 3 {
                break;
            }
            let n = self.blocks.len();
            let effects = self.effects();
            let global_uni = self.wave_uniform_set();
            let mut index_kinds = self.heap_index_kinds();
            let mem = (passes & DOM_LOADS != 0).then(|| self.exact_memory_regions(&tree, &effects));

            let mut depth = vec![0usize; n];
            for &b in tree.order.iter().skip(1) {
                depth[b] = depth[tree.idom[b]] + 1;
            }

            let loops = self.natural_loops(&tree);
            let mut block_loops: Vec<Vec<usize>> = vec![Vec::new(); n];
            for (li, lp) in loops.iter().enumerate() {
                for &b in &tree.order {
                    if lp.in_loop[b] {
                        block_loops[b].push(li);
                    }
                }
            }

            let mut def_block = vec![usize::MAX; self.insts.len()];
            let mut blocked = vec![false; n];
            let mut key_to_group: HashMap<AnticKey, usize> = HashMap::default();
            let mut groups: Vec<AnticGroup> = Vec::new();

            for &b in &tree.order {
                for &p in &self.blocks[b].phis {
                    def_block[p as usize] = b;
                }
                let mut buf_reg = mem.as_ref().map_or(0, |m| m.buf_entry[b]);
                let mut tex_reg = mem.as_ref().map_or(0, |m| m.tex_entry[b]);
                let mut saw_discard = false;
                for &id in &self.blocks[b].body {
                    def_block[id as usize] = b;
                    if let Op::Call(f, _) = &self.insts[id as usize].op
                        && self
                            .funcs
                            .get(*f as usize)
                            .is_some_and(|func| func.name == "dx.op.discard")
                    {
                        blocked[b] = true;
                        saw_discard = true;
                    }
                    if !saw_discard
                        && let Some((akey, reg)) =
                            self.antic_key(&effects, &global_uni, passes, buf_reg, tex_reg, id)
                    {
                        if let Some(&gi) = key_to_group.get(&akey) {
                            groups[gi].occs.push((b, id, reg));
                        } else {
                            let gi = groups.len();
                            key_to_group.insert(akey.clone(), gi);
                            groups.push(AnticGroup {
                                key: akey,
                                occs: vec![(b, id, reg)],
                            });
                        }
                    }
                    if mem.is_some() && self.class(&effects, id) == Effect::Writes {
                        if self.writes_buffer_domain(&effects, id) {
                            buf_reg = n + id as usize;
                        }
                        if self.writes_texture_domain(&effects, id) {
                            tex_reg = n + id as usize;
                        }
                    }
                }
            }

            let mut move_out = vec![false; self.insts.len()];
            let mut consumed = vec![false; self.insts.len()];
            let mut repl: Vec<Option<V>> = vec![None; self.insts.len()];
            let mut hoist_to: Vec<Vec<u32>> = vec![Vec::new(); n];
            let mut round_changed = false;
            let mut round_antic_pure = 0u64;
            let mut round_antic_srv = 0u64;

            // Occurrences are collected only in reachable blocks. Reuse scratch
            // storage and avoid clearing or scanning the whole CFG per expression.
            let mut seen = vec![0usize; n];
            let mut work = Vec::new();
            let mut candidates = Vec::new();
            for (index, group) in groups.iter().enumerate() {
                let stamp = index + 1;
                if group.occs.len() < 2 {
                    continue;
                }
                let first_b = group.occs[0].0;
                if group.occs.iter().all(|&(b, _, _)| b == first_b) {
                    continue;
                }
                let is_srv = !matches!(group.key, AnticKey::Pure(_));

                // Least-fixed-point backward anticipation over blocks to prune targets.
                candidates.clear();
                for &(b, _, _) in &group.occs {
                    if seen[b] != stamp {
                        seen[b] = stamp;
                        work.push(b);
                    }
                }
                while let Some(u) = work.pop() {
                    for &p in &tree.preds[u] {
                        if seen[p] == stamp || blocked[p] {
                            continue;
                        }
                        let sp = successors(self.blocks[p].term);
                        if !sp.is_empty() && sp.iter().all(|&s| seen[s] == stamp) {
                            seen[p] = stamp;
                            work.push(p);
                            candidates.push(p);
                        }
                    }
                }
                // Restore the exact previous tie order regardless of worklist order.
                if candidates.is_empty() {
                    continue;
                }
                candidates.sort_by_key(|&b| (std::cmp::Reverse(depth[b]), b));

                for &target in &candidates {
                    let target_exit_reg = match (&group.key, &mem) {
                        (AnticKey::BufRead(..), Some(m)) => Some(m.buf_exit[target]),
                        (AnticKey::TexRead(..), Some(m)) => Some(m.tex_exit[target]),
                        _ => None,
                    };

                    let mut covered: Vec<(usize, u32)> = Vec::new();
                    let mut cov_blks: HashSet<usize> = HashSet::default();
                    let mut rep_kind = 0u8;

                    for &(occ_b, occ_id, occ_reg) in &group.occs {
                        if consumed[occ_id as usize] || !tree.dominates(target, occ_b) {
                            continue;
                        }
                        if depth[occ_b].saturating_sub(depth[target]) > MAX_ANTIC_DEPTH_DELTA {
                            continue;
                        }
                        if !is_sorted_subset(&block_loops[target], &block_loops[occ_b]) {
                            continue;
                        }
                        if let Some(exp_reg) = target_exit_reg
                            && occ_reg != exp_reg
                        {
                            continue;
                        }
                        let k = index_kinds[occ_id as usize];
                        if rep_kind != 0 && k != 0 && rep_kind != k {
                            continue;
                        }
                        rep_kind |= k;
                        covered.push((occ_b, occ_id));
                        cov_blks.insert(occ_b);
                    }

                    if covered.len() < 2 || cov_blks.len() < 2 {
                        continue;
                    }
                    let rep = covered[0].1;

                    // Mirror R10 fd58300 pixel SGPR guard for heap handles.
                    if self.pixel
                        && matches!(
                            &self.insts[rep as usize].op,
                            Op::Call(f, _)
                                if self.funcs.get(*f as usize).is_some_and(|func| matches!(
                                    func.name.as_str(),
                                    "dx.op.createHandleFromHeap" | "dx.op.annotateHandle"
                                ))
                        )
                    {
                        let max_delta = covered
                            .iter()
                            .map(|&(b, _)| depth[b].saturating_sub(depth[target]))
                            .max()
                            .unwrap_or(0);
                        if target == 0 || max_delta > 2 {
                            continue;
                        }
                    }

                    // Every SSA operand of `rep` must already dominate `target` and stay put this round.
                    let mut ready = true;
                    for_each_operand(&self.insts[rep as usize].op, |v| {
                        if let V::Inst(op) = v {
                            let db = def_block[op as usize];
                            if db == usize::MAX
                                || !tree.dominates(db, target)
                                || move_out[op as usize]
                                || repl[op as usize].is_some()
                            {
                                ready = false;
                            }
                        }
                    });
                    if !ready {
                        continue;
                    }

                    if !self.strictly_anticipated_in_dom(&tree, &blocked, target, &cov_blks) {
                        continue;
                    }

                    move_out[rep as usize] = true;
                    consumed[rep as usize] = true;
                    hoist_to[target].push(rep);
                    index_kinds[rep as usize] |= rep_kind;
                    for &(_, other) in &covered[1..] {
                        repl[other as usize] = Some(V::Inst(rep));
                        consumed[other as usize] = true;
                    }
                    let elim = (covered.len() - 1) as u64;
                    if is_srv {
                        round_antic_srv += elim;
                    } else {
                        round_antic_pure += elim;
                    }
                    round_changed = true;
                }
            }

            if !round_changed {
                break;
            }
            any_changed = true;
            for &b in &tree.order {
                self.blocks[b]
                    .body
                    .retain(|&id| !move_out[id as usize] && repl[id as usize].is_none());
                if !hoist_to[b].is_empty() {
                    self.blocks[b].body.extend(hoist_to[b].iter().copied());
                }
            }
            for blk in &mut self.blocks {
                for &id in blk.phis.iter().chain(&blk.body) {
                    map_operands(&mut self.insts[id as usize].op, |v| resolve(&repl, v));
                }
                if let Some(Term::CondBr(c, t, f)) = blk.term {
                    blk.term = Some(Term::CondBr(resolve(&repl, c), t, f));
                }
            }
            if round_antic_pure > 0 {
                ANTIC_PURE_ELIMINATED.fetch_add(round_antic_pure, Ordering::Relaxed);
            }
            if round_antic_srv > 0 {
                ANTIC_SRV_ELIMINATED.fetch_add(round_antic_srv, Ordering::Relaxed);
            }
            self.exact_redundancy_changed = true;
        }
        any_changed
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    fn base_module() -> (Module, usize) {
        let mut m = Module::default();
        let void = m.void();
        let main_ty = m.func_ty(void, vec![]);
        m.ptr(main_ty);
        m.function("main", main_ty, None, true);
        let entry = m.new_block();
        (m, entry)
    }

    fn count_calls(m: &Module, prefix: &str) -> usize {
        m.blocks
            .iter()
            .flat_map(|b| &b.body)
            .filter(|&&id| {
                matches!(
                    &m.insts[id as usize].op,
                    Op::Call(f, _) if m.funcs[*f as usize].name.starts_with(prefix)
                )
            })
            .count()
    }

    fn count_bins(m: &Module, op: Bin) -> usize {
        m.blocks
            .iter()
            .flat_map(|b| &b.body)
            .filter(|&&id| matches!(m.insts[id as usize].op, Op::Bin(k, ..) if k == op))
            .count()
    }

    fn declare_srv_helpers(m: &mut Module) -> (V, V, V, V, V, V, V) {
        let i32t = m.int(32);
        let i8t = m.int(8);
        let i1t = m.int(1);
        let f32t = m.float();
        let void = m.void();
        let i8p = m.ptr(i8t);
        let handle_ty = m.named_struct("dx.types.Handle", vec![i8p]);
        let props_ty = m.named_struct("dx.types.ResourceProperties", vec![i32t, i32t]);
        let res_ret = m.named_struct("dx.types.ResRet.f32", vec![f32t, f32t, f32t, f32t, i32t]);

        let ch_ty = m.func_ty(handle_ty, vec![i32t, i32t, i1t, i1t]);
        m.ptr(ch_ty);
        let ch_fn = m.function(
            "dx.op.createHandleFromHeap",
            ch_ty,
            Some(Attr::ReadNone),
            false,
        );
        let ann_ty = m.func_ty(handle_ty, vec![i32t, handle_ty, props_ty]);
        m.ptr(ann_ty);
        let ann_fn = m.function("dx.op.annotateHandle", ann_ty, Some(Attr::ReadNone), false);
        let load_ty = m.func_ty(res_ret, vec![i32t, handle_ty, i32t, i32t, i8t, i32t]);
        m.ptr(load_ty);
        let load_fn = m.function(
            "dx.op.rawBufferLoad.f32",
            load_ty,
            Some(Attr::ReadOnly),
            false,
        );
        let store_ty = m.func_ty(
            void,
            vec![i32t, handle_ty, i32t, i32t, f32t, f32t, f32t, f32t, i8t, i32t],
        );
        m.ptr(store_ty);
        let store_fn = m.function(
            "dx.op.rawBufferStore.f32",
            store_ty,
            Some(Attr::NoUnwind),
            false,
        );
        let tex_store_ty = m.func_ty(
            void,
            vec![i32t, handle_ty, i32t, i32t, i32t, f32t, f32t, f32t, f32t, i8t],
        );
        m.ptr(tex_store_ty);
        let tex_store_fn = m.function(
            "dx.op.textureStore.f32",
            tex_store_ty,
            Some(Attr::NoUnwind),
            false,
        );
        let barrier_ty = m.func_ty(void, vec![i32t, i32t]);
        m.ptr(barrier_ty);
        let barrier_fn = m.function(
            "dx.op.barrier",
            barrier_ty,
            Some(Attr::NoDuplicate),
            false,
        );
        let out_ty = m.func_ty(void, vec![i32t, i32t, i32t, i8t, f32t]);
        m.ptr(out_ty);
        let out_fn = m.function(
            "dx.op.storeOutput.f32",
            out_ty,
            Some(Attr::NoUnwind),
            false,
        );
        (ch_fn, ann_fn, load_fn, store_fn, tex_store_fn, barrier_fn, out_fn)
    }

    #[test]
    fn exact_antic_cse_hoists_pure_and_cbv_diamond_without_speculation() {
        let (mut m, entry) = base_module();
        let i32t = m.int(32);
        let i8t = m.int(8);
        let i1t = m.int(1);
        let f32t = m.float();
        let void = m.void();
        let i8p = m.ptr(i8t);
        let handle_ty = m.named_struct("dx.types.Handle", vec![i8p]);
        let cb_ret = m.named_struct("dx.types.CBufRet.f32", vec![f32t, f32t, f32t, f32t]);

        let gid_ty = m.func_ty(i32t, vec![i32t, i32t]);
        m.ptr(gid_ty);
        let gid_fn = m.function("dx.op.groupId.i32", gid_ty, Some(Attr::ReadNone), false);
        let ch_ty = m.func_ty(handle_ty, vec![i32t, i32t, i1t, i1t]);
        m.ptr(ch_ty);
        let ch_fn = m.function(
            "dx.op.createHandleFromHeap",
            ch_ty,
            Some(Attr::ReadNone),
            false,
        );
        let cb_ty = m.func_ty(cb_ret, vec![i32t, handle_ty, i32t]);
        m.ptr(cb_ty);
        let cb_fn = m.function(
            "dx.op.cbufferLoadLegacy.f32",
            cb_ty,
            Some(Attr::ReadOnly),
            false,
        );
        let out_ty = m.func_ty(void, vec![i32t, i32t, i32t, i8t, f32t]);
        m.ptr(out_ty);
        let out_fn = m.function(
            "dx.op.storeOutput.f32",
            out_ty,
            Some(Attr::NoUnwind),
            false,
        );

        let (zero, one, two) = (m.i32(0), m.i32(1), m.i32(2));
        let (op94, op218, op59, op5) = (m.i32(94), m.i32(218), m.i32(59), m.i32(5));
        let (no, c0, c1) = (m.bool(false), m.i8(0), m.i8(1));
        let gid = m.call(entry, gid_fn, vec![op94, zero]);
        let cond = m.cmp(entry, pred::EQ, gid, zero);
        let h = m.call(entry, ch_fn, vec![op218, zero, no, no]);

        let left = m.new_block();
        let right = m.new_block();
        let join = m.new_block();
        m.terminate(entry, Term::CondBr(cond, left, right));

        // Identical CBV load + extract + fadd chain in both diamond arms, plus distinct
        // outputs so `fold_simple_diamonds` keeps the diamond CFG intact.
        let cb_l = m.call(left, cb_fn, vec![op59, h, two]);
        let xl = m.extract(left, cb_l, 0);
        let yl = m.extract(left, cb_l, 1);
        let sum_l = m.bin(left, Bin::Add, xl, yl);
        m.call(left, out_fn, vec![op5, zero, zero, c0, sum_l]);
        m.terminate(left, Term::Br(join));

        let cb_r = m.call(right, cb_fn, vec![op59, h, two]);
        let xr = m.extract(right, cb_r, 0);
        let yr = m.extract(right, cb_r, 1);
        let sum_r = m.bin(right, Bin::Add, xr, yr);
        m.call(right, out_fn, vec![op5, one, zero, c1, sum_r]);
        m.terminate(right, Term::Br(join));

        m.terminate(join, Term::Ret);

        let before = exact_redundancy_stats();
        crate::emit::with_u6_exact_redundancy(true, || {
            m.optimise(REUSE | HOIST | DEAD);
        });
        assert_eq!(m.verify(), Ok(()));
        assert_eq!(count_calls(&m, "dx.op.cbufferLoadLegacy."), 1);
        assert_eq!(count_bins(&m, Bin::Add), 1);
        assert!(m.blocks[entry].body.iter().any(|&id| {
            matches!(
                &m.insts[id as usize].op,
                Op::Call(f, _) if m.funcs[*f as usize].name.starts_with("dx.op.cbufferLoadLegacy.")
            )
        }));
        let after = exact_redundancy_stats();
        assert!(after.antic_pure_eliminated > before.antic_pure_eliminated);
        m.write();
    }

    #[test]
    fn exact_antic_cse_never_speculates_partial_path() {
        let (mut m, entry) = base_module();
        let i32t = m.int(32);
        let i8t = m.int(8);
        let void = m.void();
        let tid_ty = m.func_ty(i32t, vec![i32t, i32t]);
        m.ptr(tid_ty);
        let tid_fn = m.function("dx.op.threadId.i32", tid_ty, Some(Attr::ReadNone), false);
        let out_ty = m.func_ty(void, vec![i32t, i32t, i32t, i8t, i32t]);
        m.ptr(out_ty);
        let out_fn = m.function(
            "dx.op.storeOutput.i32",
            out_ty,
            Some(Attr::NoUnwind),
            false,
        );

        let (zero, one, seven) = (m.i32(0), m.i32(1), m.i32(7));
        let (op93, op5, c0, c1) = (m.i32(93), m.i32(5), m.i8(0), m.i8(1));
        let tx = m.call(entry, tid_fn, vec![op93, zero]);
        let ty = m.call(entry, tid_fn, vec![op93, one]);
        let cond1 = m.cmp(entry, pred::EQ, tx, zero);

        let arm_a = m.new_block();
        let arm_b = m.new_block();
        let a1 = m.new_block();
        let a2 = m.new_block();
        let exit = m.new_block();

        m.terminate(entry, Term::CondBr(cond1, arm_a, arm_b));
        let cond2 = m.cmp(arm_a, pred::EQ, ty, zero);
        m.terminate(arm_a, Term::CondBr(cond2, a1, a2));

        // Both a1 and a2 compute `tx + 7`, but arm_b NEVER computes it.
        // Must hoist to `arm_a` (strictly anticipated), NEVER to `entry`.
        let s1 = m.bin(a1, Bin::Add, tx, seven);
        m.call(a1, out_fn, vec![op5, zero, zero, c0, s1]);
        m.terminate(a1, Term::Br(exit));

        let s2 = m.bin(a2, Bin::Add, tx, seven);
        m.call(a2, out_fn, vec![op5, one, zero, c1, s2]);
        m.terminate(a2, Term::Br(exit));

        m.terminate(arm_b, Term::Br(exit));
        m.terminate(exit, Term::Ret);

        crate::emit::with_u6_exact_redundancy(true, || {
            m.optimise(REUSE | HOIST | DEAD);
        });
        assert_eq!(m.verify(), Ok(()));
        assert_eq!(count_bins(&m, Bin::Add), 1);
        assert!(
            m.blocks[arm_a]
                .body
                .iter()
                .any(|&id| matches!(m.insts[id as usize].op, Op::Bin(Bin::Add, ..)))
        );
        assert!(
            !m.blocks[entry]
                .body
                .iter()
                .any(|&id| matches!(m.insts[id as usize].op, Op::Bin(Bin::Add, ..)))
        );
        m.write();
    }

    #[test]
    fn exact_antic_cse_blocks_discard_and_never_hoists_into_loop() {
        // Case A: `dx.op.discard` before an occurrence blocks hoisting past the discard.
        {
            let (mut m, entry) = base_module();
            let i32t = m.int(32);
            let i8t = m.int(8);
            let i1t = m.int(1);
            let void = m.void();
            let tid_ty = m.func_ty(i32t, vec![i32t, i32t]);
            m.ptr(tid_ty);
            let tid_fn = m.function("dx.op.threadId.i32", tid_ty, Some(Attr::ReadNone), false);
            let disc_ty = m.func_ty(void, vec![i32t, i1t]);
            m.ptr(disc_ty);
            let disc_fn = m.function("dx.op.discard", disc_ty, Some(Attr::NoUnwind), false);
            let out_ty = m.func_ty(void, vec![i32t, i32t, i32t, i8t, i32t]);
            m.ptr(out_ty);
            let out_fn = m.function(
                "dx.op.storeOutput.i32",
                out_ty,
                Some(Attr::NoUnwind),
                false,
            );

            let (zero, one, five) = (m.i32(0), m.i32(1), m.i32(5));
            let (op93, op82, op5, c0, c1) = (m.i32(93), m.i32(82), m.i32(5), m.i8(0), m.i8(1));
            let tx = m.call(entry, tid_fn, vec![op93, zero]);
            let cond = m.cmp(entry, pred::EQ, tx, zero);

            let left = m.new_block();
            let right = m.new_block();
            let join = m.new_block();
            m.terminate(entry, Term::CondBr(cond, left, right));

            m.call(left, disc_fn, vec![op82, cond]);
            let s1 = m.bin(left, Bin::Add, tx, five);
            m.call(left, out_fn, vec![op5, zero, zero, c0, s1]);
            m.terminate(left, Term::Br(join));

            let s2 = m.bin(right, Bin::Add, tx, five);
            m.call(right, out_fn, vec![op5, one, zero, c1, s2]);
            m.terminate(right, Term::Br(join));
            m.terminate(join, Term::Ret);

            crate::emit::with_u6_exact_redundancy(true, || {
                m.optimise(REUSE | HOIST | DEAD);
            });
            assert_eq!(m.verify(), Ok(()));
            assert_eq!(count_bins(&m, Bin::Add), 2);
            m.write();
        }

        // Case B: occurrences strictly outside a loop are never hoisted into the loop header.
        {
            let (mut m, pre) = base_module();
            let i32t = m.int(32);
            let i8t = m.int(8);
            let void = m.void();
            let tid_ty = m.func_ty(i32t, vec![i32t, i32t]);
            m.ptr(tid_ty);
            let tid_fn = m.function("dx.op.threadId.i32", tid_ty, Some(Attr::ReadNone), false);
            let out_ty = m.func_ty(void, vec![i32t, i32t, i32t, i8t, i32t]);
            m.ptr(out_ty);
            let out_fn = m.function(
                "dx.op.storeOutput.i32",
                out_ty,
                Some(Attr::NoUnwind),
                false,
            );

            let (zero, one, nine) = (m.i32(0), m.i32(1), m.i32(9));
            let (op93, op5, c0, c1) = (m.i32(93), m.i32(5), m.i8(0), m.i8(1));
            let tx = m.call(pre, tid_fn, vec![op93, zero]);

            let head = m.new_block();
            let after = m.new_block();
            let e1 = m.new_block();
            let e2 = m.new_block();
            let ret = m.new_block();
            m.terminate(pre, Term::Br(head));

            let iv = m.phi(head, i32t);
            let next = m.bin(head, Bin::Add, iv, one);
            m.set_phi(iv, vec![(zero, pre), (next, head)]);
            let cont = m.cmp(head, pred::IULT, next, nine);
            m.terminate(head, Term::CondBr(cont, head, after));

            let pick = m.cmp(after, pred::EQ, tx, zero);
            m.terminate(after, Term::CondBr(pick, e1, e2));

            let a1 = m.bin(e1, Bin::Mul, tx, nine);
            m.call(e1, out_fn, vec![op5, zero, zero, c0, a1]);
            m.terminate(e1, Term::Br(ret));

            let a2 = m.bin(e2, Bin::Mul, tx, nine);
            m.call(e2, out_fn, vec![op5, one, zero, c1, a2]);
            m.terminate(e2, Term::Br(ret));
            m.terminate(ret, Term::Ret);

            crate::emit::with_u6_exact_redundancy(true, || {
                m.optimise(REUSE | HOIST | DEAD);
            });
            assert_eq!(m.verify(), Ok(()));
            assert_eq!(count_bins(&m, Bin::Mul), 1);
            assert!(
                m.blocks[after]
                    .body
                    .iter()
                    .any(|&id| matches!(m.insts[id as usize].op, Op::Bin(Bin::Mul, ..))),
                "must hoist to post-loop `after`, not into loop header"
            );
            assert!(
                !m.blocks[head]
                    .body
                    .iter()
                    .any(|&id| matches!(m.insts[id as usize].op, Op::Bin(Bin::Mul, ..)))
            );
            m.write();
        }
    }

    #[test]
    fn exact_antic_cse_preserves_amd_1723_heap_index_kinds() {
        let (mut m, entry) = base_module();
        let i32t = m.int(32);
        let i8t = m.int(8);
        let i1t = m.int(1);
        let void = m.void();
        let i8p = m.ptr(i8t);
        let handle_ty = m.named_struct("dx.types.Handle", vec![i8p]);

        let gid_ty = m.func_ty(i32t, vec![i32t, i32t]);
        m.ptr(gid_ty);
        let gid_fn = m.function("dx.op.groupId.i32", gid_ty, Some(Attr::ReadNone), false);
        let ch_ty = m.func_ty(handle_ty, vec![i32t, i32t, i1t, i1t]);
        m.ptr(ch_ty);
        let ch_fn = m.function(
            "dx.op.createHandleFromHeap",
            ch_ty,
            Some(Attr::ReadNone),
            false,
        );
        let sink_ty = m.func_ty(void, vec![i32t, handle_ty]);
        m.ptr(sink_ty);
        let sink_fn = m.function("dx.op.testSink", sink_ty, Some(Attr::NoUnwind), false);

        let (zero, four, op94, op218, no, yes) = (
            m.i32(0),
            m.i32(4),
            m.i32(94),
            m.i32(218),
            m.bool(false),
            m.bool(true),
        );
        let gid = m.call(entry, gid_fn, vec![op94, zero]);
        let cond = m.cmp(entry, pred::EQ, gid, zero);
        let left = m.new_block();
        let right = m.new_block();
        let join = m.new_block();
        m.terminate(entry, Term::CondBr(cond, left, right));

        let idx_u = m.bin(left, Bin::Add, gid, four);
        let hu = m.call(left, ch_fn, vec![op218, idx_u, no, no]);
        m.call(left, sink_fn, vec![zero, hu]);
        m.terminate(left, Term::Br(join));

        let idx_nu = m.bin(right, Bin::Add, gid, four);
        let hnu = m.call(right, ch_fn, vec![op218, idx_nu, no, yes]);
        m.call(right, sink_fn, vec![zero, hnu]);
        m.terminate(right, Term::Br(join));
        m.terminate(join, Term::Ret);

        crate::emit::with_u6_exact_redundancy(true, || {
            m.optimise(REUSE | HOIST | DEAD);
        });
        assert_eq!(m.verify(), Ok(()));
        assert_eq!(
            count_bins(&m, Bin::Add),
            2,
            "uniform and non-uniform heap indices must stay distinct (#1723)"
        );
        m.write();
    }

    #[test]
    fn exact_dom_loads_handles_write_free_loops_disjoint_domains_and_header_writes() {
        #[derive(Clone, Copy)]
        enum LoopBodyWrite {
            LdsAndTextureOnly,
            BufferStoreInHeader,
            BarrierInHeader,
        }

        for (mode, exact_on, expect_reused) in [
            (LoopBodyWrite::LdsAndTextureOnly, true, true),
            (LoopBodyWrite::LdsAndTextureOnly, false, false),
            (LoopBodyWrite::BufferStoreInHeader, true, false),
            (LoopBodyWrite::BarrierInHeader, true, false),
        ] {
            let (mut m, pre) = base_module();
            let (ch_fn, ann_fn, load_fn, store_fn, tex_store_fn, barrier_fn, out_fn) =
                declare_srv_helpers(&mut m);
            let i32t = m.int(32);
            let f32t = m.float();
            let props_ty = m.named_struct("dx.types.ResourceProperties", vec![i32t, i32t]);
            let arr = m.array(16, f32t);
            let lds = m.global("lds", arr, 3);

            let (zero, one, four, limit) = (m.i32(0), m.i32(1), m.i32(4), m.i32(8));
            let (op218, op216, op139, op140, op67, op80, op5) = (
                m.i32(218),
                m.i32(216),
                m.i32(139),
                m.i32(140),
                m.i32(67),
                m.i32(80),
                m.i32(5),
            );
            let (no, mask1, c0) = (m.bool(false), m.i8(1), m.i8(0));
            let fzero = m.f32(0.0f32.to_bits());
            let k_srv = m.i32(11);
            let k_uav_buf = m.i32(0x100b);
            let k_uav_tex = m.i32(0x1002);
            let barrier_mode = m.i32(9);
            let srv_props = m.aggregate(props_ty, &[k_srv, zero]);
            let uav_buf_props = m.aggregate(props_ty, &[k_uav_buf, zero]);
            let uav_tex_props = m.aggregate(props_ty, &[k_uav_tex, zero]);

            let h_raw = m.call(pre, ch_fn, vec![op218, zero, no, no]);
            let h_srv = m.call(pre, ann_fn, vec![op216, h_raw, srv_props]);
            let h_uav_raw = m.call(pre, ch_fn, vec![op218, one, no, no]);
            let h_uav_buf = m.call(pre, ann_fn, vec![op216, h_uav_raw, uav_buf_props]);
            let h_uav_tex = m.call(pre, ann_fn, vec![op216, h_uav_raw, uav_tex_props]);

            let first = m.call(pre, load_fn, vec![op139, h_srv, zero, zero, mask1, four]);
            let first_x = m.extract(pre, first, 0);

            let head = m.new_block();
            let exit = m.new_block();
            m.terminate(pre, Term::Br(head));

            let iv = m.phi(head, i32t);
            let second = m.call(head, load_fn, vec![op139, h_srv, zero, zero, mask1, four]);
            let second_x = m.extract(head, second, 0);
            let sum = m.bin(head, Bin::Add, first_x, second_x);
            m.call(head, out_fn, vec![op5, zero, zero, c0, sum]);

            // Write happens AFTER `second` in the loop header, so on iteration 2 a
            // same-domain write MUST invalidate `first` -> `second` reuse.
            match mode {
                LoopBodyWrite::LdsAndTextureOnly => {
                    let ptr = m.element(head, lds, zero);
                    m.store(head, ptr, sum);
                    m.call(
                        head,
                        tex_store_fn,
                        vec![op67, h_uav_tex, zero, zero, zero, sum, fzero, fzero, fzero, mask1],
                    );
                }
                LoopBodyWrite::BufferStoreInHeader => {
                    m.call(
                        head,
                        store_fn,
                        vec![op140, h_uav_buf, zero, zero, sum, fzero, fzero, fzero, mask1, four],
                    );
                }
                LoopBodyWrite::BarrierInHeader => {
                    m.call(head, barrier_fn, vec![op80, barrier_mode]);
                }
            }

            let next = m.bin(head, Bin::Add, iv, one);
            m.set_phi(iv, vec![(zero, pre), (next, head)]);
            let cont = m.cmp(head, pred::IULT, next, limit);
            m.terminate(head, Term::CondBr(cont, head, exit));
            m.terminate(exit, Term::Ret);

            let before = exact_redundancy_stats();
            crate::emit::with_u6_exact_redundancy(exact_on, || {
                m.optimise(DOM_LOADS);
            });
            assert_eq!(m.verify(), Ok(()));
            let expected_loads = if expect_reused { 1 } else { 2 };
            assert_eq!(count_calls(&m, "dx.op.rawBufferLoad."), expected_loads);
            if expect_reused {
                let after = exact_redundancy_stats();
                assert!(after.dom_srv_eliminated > before.dom_srv_eliminated);
            }
            m.write();
        }
    }

    #[test]
    fn exact_antic_cse_hoists_anticipated_srv_load_unless_intervening_write() {
        for (write_before_load, exact_on, expect_hoisted) in [
            (false, true, true),
            (false, false, false),
            (true, true, false),
        ] {
            let (mut m, entry) = base_module();
            let (ch_fn, ann_fn, load_fn, store_fn, _, _, out_fn) = declare_srv_helpers(&mut m);
            let i32t = m.int(32);
            let props_ty = m.named_struct("dx.types.ResourceProperties", vec![i32t, i32t]);
            let tid_ty = m.func_ty(i32t, vec![i32t, i32t]);
            m.ptr(tid_ty);
            let tid_fn = m.function("dx.op.threadId.i32", tid_ty, Some(Attr::ReadNone), false);

            let (zero, one, four) = (m.i32(0), m.i32(1), m.i32(4));
            let (op93, op218, op216, op139, op140, op5) = (
                m.i32(93),
                m.i32(218),
                m.i32(216),
                m.i32(139),
                m.i32(140),
                m.i32(5),
            );
            let (no, mask1, c0, c1) = (m.bool(false), m.i8(1), m.i8(0), m.i8(1));
            let fzero = m.f32(0.0f32.to_bits());
            let k_srv = m.i32(11);
            let k_uav = m.i32(0x100b);
            let srv_props = m.aggregate(props_ty, &[k_srv, zero]);
            let uav_props = m.aggregate(props_ty, &[k_uav, zero]);

            let tx = m.call(entry, tid_fn, vec![op93, zero]);
            let cond = m.cmp(entry, pred::EQ, tx, zero);
            let h_raw = m.call(entry, ch_fn, vec![op218, zero, no, no]);
            let h_srv = m.call(entry, ann_fn, vec![op216, h_raw, srv_props]);
            let h_uav_raw = m.call(entry, ch_fn, vec![op218, one, no, no]);
            let h_uav = m.call(entry, ann_fn, vec![op216, h_uav_raw, uav_props]);

            let left = m.new_block();
            let right = m.new_block();
            let join = m.new_block();
            m.terminate(entry, Term::CondBr(cond, left, right));

            if write_before_load {
                m.call(
                    left,
                    store_fn,
                    vec![op140, h_uav, zero, zero, fzero, fzero, fzero, fzero, mask1, four],
                );
            }
            let ld_l = m.call(left, load_fn, vec![op139, h_srv, zero, zero, mask1, four]);
            let xl = m.extract(left, ld_l, 0);
            m.call(left, out_fn, vec![op5, zero, zero, c0, xl]);
            m.terminate(left, Term::Br(join));

            let ld_r = m.call(right, load_fn, vec![op139, h_srv, zero, zero, mask1, four]);
            let xr = m.extract(right, ld_r, 0);
            m.call(right, out_fn, vec![op5, one, zero, c1, xr]);
            m.terminate(right, Term::Br(join));

            // Keep a buffer store in `join` so `FIXED` cannot treat buffer reads as pure.
            m.call(
                join,
                store_fn,
                vec![op140, h_uav, four, zero, fzero, fzero, fzero, fzero, mask1, four],
            );
            m.terminate(join, Term::Ret);

            let before = exact_redundancy_stats();
            crate::emit::with_u6_exact_redundancy(exact_on, || {
                m.optimise(REUSE | HOIST | DOM_LOADS | DEAD);
            });
            assert_eq!(m.verify(), Ok(()));
            assert_eq!(
                count_calls(&m, "dx.op.rawBufferLoad."),
                if expect_hoisted { 1 } else { 2 }
            );
            if expect_hoisted {
                let after = exact_redundancy_stats();
                assert!(after.antic_srv_eliminated > before.antic_srv_eliminated);
            }
            m.write();
        }
    }

    #[test]
    fn exact_licm_hoists_float_fdiv_but_keeps_trapping_int_sdiv() {
        for exact_on in [true, false] {
            let (mut m, pre) = base_module();
            let i32t = m.int(32);
            let i8t = m.int(8);
            let f32t = m.float();
            let void = m.void();

            let tid_ty = m.func_ty(i32t, vec![i32t, i32t]);
            m.ptr(tid_ty);
            let tid_fn = m.function("dx.op.threadId.i32", tid_ty, Some(Attr::ReadNone), false);
            let out_f_ty = m.func_ty(void, vec![i32t, i32t, i32t, i8t, f32t]);
            m.ptr(out_f_ty);
            let out_f = m.function(
                "dx.op.storeOutput.f32",
                out_f_ty,
                Some(Attr::NoUnwind),
                false,
            );
            let out_i_ty = m.func_ty(void, vec![i32t, i32t, i32t, i8t, i32t]);
            m.ptr(out_i_ty);
            let out_i = m.function(
                "dx.op.storeOutput.i32",
                out_i_ty,
                Some(Attr::NoUnwind),
                false,
            );

            let (zero, one, limit, op93, op5, c0) =
                (m.i32(0), m.i32(1), m.i32(8), m.i32(93), m.i32(5), m.i8(0));
            let ix = m.call(pre, tid_fn, vec![op93, zero]);
            let iy = m.call(pre, tid_fn, vec![op93, one]);
            let fx = m.cast(pre, Cast::Bitcast, ix, f32t);
            let fy = m.cast(pre, Cast::Bitcast, iy, f32t);

            let head = m.new_block();
            let exit = m.new_block();
            m.terminate(pre, Term::Br(head));

            let iv = m.phi(head, i32t);
            // Loop-invariant IEEE-754 float division (non-trapping) and dynamic int SDiv (trapping).
            let V::Inst(fdiv_id) = m.bin(head, Bin::SDiv, fx, fy) else {
                unreachable!()
            };
            let V::Inst(idiv_id) = m.bin(head, Bin::SDiv, ix, iy) else {
                unreachable!()
            };
            m.call(head, out_f, vec![op5, zero, zero, c0, V::Inst(fdiv_id)]);
            m.call(head, out_i, vec![op5, one, zero, c0, V::Inst(idiv_id)]);
            let next = m.bin(head, Bin::Add, iv, one);
            m.set_phi(iv, vec![(zero, pre), (next, head)]);
            let cont = m.cmp(head, pred::IULT, next, limit);
            m.terminate(head, Term::CondBr(cont, head, exit));
            m.terminate(exit, Term::Ret);

            let before = exact_redundancy_stats();
            crate::emit::with_u6_exact_redundancy(exact_on, || {
                m.optimise(LICM);
            });
            assert_eq!(m.verify(), Ok(()));
            assert_eq!(
                m.blocks[pre].body.contains(&fdiv_id),
                exact_on,
                "float fdiv must hoist iff exact_redundancy is enabled"
            );
            assert!(
                m.blocks[head].body.contains(&idiv_id),
                "dynamic integer SDiv must never hoist"
            );
            if exact_on {
                let after = exact_redundancy_stats();
                assert!(after.licm_fdiv_hoisted > before.licm_fdiv_hoisted);
            }
            m.write();
        }
    }

    #[test]
    fn exact_zero_net_deschoist_hoists_only_single_use_uniform_handles_in_crowded_mega_loop() {
        for exact_on in [true, false] {
            let (mut m, pre) = base_module();
            let i32t = m.int(32);
            let i8t = m.int(8);
            let i1t = m.int(1);
            let i8p = m.ptr(i8t);
            let handle_ty = m.named_struct("dx.types.Handle", vec![i8p]);
            let props_ty = m.named_struct("dx.types.ResourceProperties", vec![i32t, i32t]);

            let fty = m.func_ty(i32t, vec![i32t, i32t]);
            m.ptr(fty);
            let pure = m.function("dx.op.pure.i32", fty, Some(Attr::ReadNone), false);
            let gid_fn = m.function("dx.op.groupId.i32", fty, Some(Attr::ReadNone), false);
            let reads = m.function("dx.op.bufferLoad.i32", fty, Some(Attr::ReadOnly), false);
            let ch_ty = m.func_ty(handle_ty, vec![i32t, i32t, i1t, i1t]);
            m.ptr(ch_ty);
            let ch_fn = m.function(
                "dx.op.createHandleFromHeap",
                ch_ty,
                Some(Attr::ReadNone),
                false,
            );
            let ann_ty = m.func_ty(handle_ty, vec![i32t, handle_ty, props_ty]);
            m.ptr(ann_ty);
            let ann_fn = m.function("dx.op.annotateHandle", ann_ty, Some(Attr::ReadNone), false);
            let use_h_ty = m.func_ty(i32t, vec![i32t, handle_ty]);
            m.ptr(use_h_ty);
            let use_h = m.function("dx.op.useHandle.i32", use_h_ty, Some(Attr::ReadNone), false);

            let (zero, one, two, three, limit) =
                (m.i32(0), m.i32(1), m.i32(2), m.i32(3), m.i32(4));
            let (op94, op218, op216, no, yes) =
                (m.i32(94), m.i32(218), m.i32(216), m.bool(false), m.bool(true));
            let k_srv = m.i32(11);
            let srv_props = m.aggregate(props_ty, &[k_srv, zero]);

            let gid = m.call(pre, gid_fn, vec![op94, zero]);
            // Three wave-uniform indices defined in `pre`.
            let idx_single = m.bin(pre, Bin::Add, gid, one);
            let idx_multi = m.bin(pre, Bin::Add, gid, two);
            let idx_nu = m.bin(pre, Bin::Add, gid, three);
            // 32 additional live-ins to trigger the crowded mega-loop restraint (>= 28 live-ins).
            let live: Vec<V> = (0..32)
                .map(|k| {
                    let k = m.i32(k);
                    m.call(pre, reads, vec![gid, k])
                })
                .collect();

            let head = m.new_block();
            let exit = m.new_block();
            m.terminate(pre, Term::Br(head));

            let iv = m.phi(head, i32t);
            let acc = m.phi(head, i32t);

            // Eligible: sole-use uniform index + sole-use annotateHandle (0 net live-in).
            let V::Inst(h_good) = m.call(head, ch_fn, vec![op218, idx_single, no, no]) else {
                unreachable!()
            };
            let V::Inst(ann_good) =
                m.call(head, ann_fn, vec![op216, V::Inst(h_good), srv_props])
            else {
                unreachable!()
            };
            // Ineligible: `idx_multi` has a second use inside the loop (+1 net live-in).
            let V::Inst(h_multi) = m.call(head, ch_fn, vec![op218, idx_multi, no, no]) else {
                unreachable!()
            };
            // Ineligible: nonUniform = true.
            let V::Inst(h_nu) = m.call(head, ch_fn, vec![op218, idx_nu, no, yes]) else {
                unreachable!()
            };

            let u1 = m.call(head, use_h, vec![zero, V::Inst(ann_good)]);
            let u2 = m.call(head, use_h, vec![zero, V::Inst(h_multi)]);
            let u3 = m.call(head, use_h, vec![zero, V::Inst(h_nu)]);
            let mut t = m.call(head, pure, vec![acc, u1]);
            t = m.call(head, pure, vec![t, u2]);
            t = m.call(head, pure, vec![t, u3]);
            // Extra use of `idx_multi` keeps it live in the loop.
            t = m.call(head, pure, vec![t, idx_multi]);
            for v in live {
                t = m.call(head, pure, vec![t, v]);
            }
            for _ in 0..MEGA_LOOP_INSTS {
                t = m.bin(head, Bin::Xor, t, iv);
            }
            let next = m.bin(head, Bin::Add, iv, one);
            m.set_phi(iv, vec![(zero, pre), (next, head)]);
            m.set_phi(acc, vec![(zero, pre), (t, head)]);
            let cont = m.cmp(head, pred::IULT, next, limit);
            m.terminate(head, Term::CondBr(cont, head, exit));
            m.terminate(exit, Term::Ret);

            let ctx = OptContext {
                is_compute: true,
                is_mesh: false,
                threads: Some([64, 1, 1]),
                wave_size: Some(32),
                host_wave: 32,
                title_lds_dwords: 0,
                total_lds_dwords: 0,
            };
            let before = exact_redundancy_stats();
            crate::emit::with_u6_exact_redundancy(exact_on, || {
                crate::emit::with_w32_pressure_hoist(true, || {
                    m.optimise_with(DESCHOIST, &ctx);
                });
            });
            assert_eq!(m.verify(), Ok(()));
            assert_eq!(m.blocks[pre].body.contains(&h_good), exact_on);
            assert_eq!(m.blocks[pre].body.contains(&ann_good), exact_on);
            assert!(
                !m.blocks[pre].body.contains(&h_multi),
                "multi-use index handle must not hoist (+1 net live-in)"
            );
            assert!(
                !m.blocks[pre].body.contains(&h_nu),
                "non-uniform handle must not hoist"
            );
            if exact_on {
                let after = exact_redundancy_stats();
                assert!(after.zero_net_handles_hoisted > before.zero_net_handles_hoisted);
            }
            m.write();
        }
    }

    #[test]
    fn hoist_uniform_dup_handles_merges_sibling_clamped_handles_to_lca() {
        let (mut m, entry) = base_module();
        let i32t = m.int(32);
        let i8t = m.int(8);
        let i1t = m.int(1);
        let void = m.void();
        let i8p = m.ptr(i8t);
        let hty = m.named_struct("dx.types.Handle", vec![i8p]);
        let cbuf_ret = m.named_struct("dx.types.CBufRet.i32", vec![i32t, i32t, i32t, i32t]);
        let props_ty = m.named_struct("dx.types.ResourceProperties", vec![i32t, i32t]);

        let cb_h_ty = m.func_ty(hty, vec![i32t, i32t, i32t, i1t]);
        m.ptr(cb_h_ty);
        let cb_h_fn = m.function("dx.op.createHandleFromBinding", cb_h_ty, Some(Attr::ReadNone), false);
        let cb_ld_ty = m.func_ty(cbuf_ret, vec![i32t, hty, i32t]);
        m.ptr(cb_ld_ty);
        let cb_ld_fn = m.function("dx.op.cbufferLoadLegacy.i32", cb_ld_ty, Some(Attr::ReadOnly), false);
        let umin_ty = m.func_ty(i32t, vec![i32t, i32t, i32t]);
        m.ptr(umin_ty);
        let umin_fn = m.function("dx.op.binary.i32", umin_ty, Some(Attr::ReadNone), false);
        let ch_ty = m.func_ty(hty, vec![i32t, i32t, i1t, i1t]);
        m.ptr(ch_ty);
        let ch_fn = m.function("dx.op.createHandleFromHeap", ch_ty, Some(Attr::ReadNone), false);
        let ann_ty = m.func_ty(hty, vec![i32t, hty, props_ty]);
        m.ptr(ann_ty);
        let ann_fn = m.function("dx.op.annotateHandle", ann_ty, Some(Attr::ReadNone), false);
        let use_ty = m.func_ty(i32t, vec![i32t, hty]);
        m.ptr(use_ty);
        let use_fn = m.function("dx.op.testUseHandle", use_ty, Some(Attr::ReadOnly), false);
        let tid_ty = m.func_ty(i32t, vec![i32t, i32t]);
        m.ptr(tid_ty);
        let tid_fn = m.function("dx.op.threadIdInGroup.i32", tid_ty, Some(Attr::ReadNone), false);
        let out_ty = m.func_ty(void, vec![i32t, i32t]);
        m.ptr(out_ty);
        let out_fn = m.function("dx.op.testOut", out_ty, Some(Attr::NoUnwind), false);

        let op217 = m.i32(217);
        let op59 = m.i32(59);
        let op40 = m.i32(40);
        let op218 = m.i32(218);
        let op216 = m.i32(216);
        let op95 = m.i32(95);
        let zero = m.i32(0);
        let one = m.i32(1);
        let mask = m.i32(0x1FFF_FFFF);
        let limit = m.i32(999_999);
        let no = m.bool(false);
        let k11 = m.i32(11);
        let k0 = m.i32(0);
        let props = m.aggregate(props_ty, &[k11, k0]);

        let cbh = m.call(entry, cb_h_fn, vec![op217, zero, zero, no]);
        let cbv = m.call(entry, cb_ld_fn, vec![op59, cbh, zero]);
        let tid = m.call(entry, tid_fn, vec![op95, zero]);
        let cond1 = m.cmp(entry, pred::EQ, tid, zero);

        let b1 = m.new_block();
        let b2 = m.new_block();
        let b3 = m.new_block();
        let merge = m.new_block();
        m.terminate(entry, Term::CondBr(cond1, b1, b2));

        // Branch 1: descriptor decode + clamped uniform handle.
        let e1 = m.extract(b1, cbv, 0);
        let m1 = m.bin(b1, Bin::And, e1, mask);
        let a1 = m.bin_flags(b1, Bin::Add, m1, one, crate::emit::bitcode::bin_flags::OBO_NUW);
        let c1 = m.call(b1, umin_fn, vec![op40, a1, limit]);
        let h1 = m.call(b1, ch_fn, vec![op218, c1, no, no]);
        let ann1 = m.call(b1, ann_fn, vec![op216, h1, props]);
        let u1 = m.call(b1, use_fn, vec![zero, ann1]);
        m.terminate(b1, Term::Br(merge));

        // Branch 2 splits into b3 (uses same handle) and merge (does NOT use handle — non-anticipated!).
        let cond2 = m.cmp(b2, pred::EQ, tid, one);
        m.terminate(b2, Term::CondBr(cond2, b3, merge));

        let e2 = m.extract(b3, cbv, 0);
        let m2 = m.bin(b3, Bin::And, e2, mask);
        let a2 = m.bin_flags(b3, Bin::Add, m2, one, crate::emit::bitcode::bin_flags::OBO_NUW);
        let c2 = m.call(b3, umin_fn, vec![op40, a2, limit]);
        let h2 = m.call(b3, ch_fn, vec![op218, c2, no, no]);
        let ann2 = m.call(b3, ann_fn, vec![op216, h2, props]);
        let u2 = m.call(b3, use_fn, vec![zero, ann2]);
        m.terminate(b3, Term::Br(merge));

        let res = m.phi(merge, i32t);
        m.set_phi(res, vec![(u1, b1), (zero, b2), (u2, b3)]);
        m.call(merge, out_fn, vec![zero, res]);
        m.terminate(merge, Term::Ret);

        let before = exact_redundancy_stats();
        let changed = m.pass_exact_antic_cse(REUSE | HOIST);
        assert!(changed, "sibling uniform clamped handles must hoist to LCA");
        assert_eq!(m.verify(), Ok(()));
        // The representative is the first in dominator traversal order, not
        // necessarily the first instruction allocated by this fixture.
        let mut moved = 0;
        for (ann, add) in [(ann1, a1), (ann2, a2)] {
            let (V::Inst(ann_id), V::Inst(add_id)) = (ann, add) else { panic!() };
            assert!(!m.blocks[b1].body.contains(&ann_id) && !m.blocks[b3].body.contains(&ann_id));
            if m.blocks[entry].body.contains(&ann_id) {
                moved += 1;
                assert!(m.blocks[entry].body.contains(&add_id));
                assert!(matches!(m.insts[add_id as usize].op, Op::Bin(Bin::Add, _, _, 0)));
            }
        }
        assert_eq!(moved, 1, "exactly one handle hoisted to LCA");
        let after = exact_redundancy_stats();
        assert!(after.unif_handles_deduped > before.unif_handles_deduped);
        m.write();
    }

    #[test]
    fn hoist_uniform_dup_handles_skips_nonuniform_unclamped_and_pixel() {
        for case in 0..3u8 {
            let (mut m, entry) = base_module();
            if case == 2 {
                m.pixel = true;
            }
            let i32t = m.int(32);
            let i8t = m.int(8);
            let i1t = m.int(1);
            let void = m.void();
            let i8p = m.ptr(i8t);
            let hty = m.named_struct("dx.types.Handle", vec![i8p]);
            let cbuf_ret = m.named_struct("dx.types.CBufRet.i32", vec![i32t, i32t, i32t, i32t]);
            let props_ty = m.named_struct("dx.types.ResourceProperties", vec![i32t, i32t]);

            let cb_h_ty = m.func_ty(hty, vec![i32t, i32t, i32t, i1t]);
            m.ptr(cb_h_ty);
            let cb_h_fn = m.function("dx.op.createHandleFromBinding", cb_h_ty, Some(Attr::ReadNone), false);
            let cb_ld_ty = m.func_ty(cbuf_ret, vec![i32t, hty, i32t]);
            m.ptr(cb_ld_ty);
            let cb_ld_fn = m.function("dx.op.cbufferLoadLegacy.i32", cb_ld_ty, Some(Attr::ReadOnly), false);
            let umin_ty = m.func_ty(i32t, vec![i32t, i32t, i32t]);
            m.ptr(umin_ty);
            let umin_fn = m.function("dx.op.binary.i32", umin_ty, Some(Attr::ReadNone), false);
            let ch_ty = m.func_ty(hty, vec![i32t, i32t, i1t, i1t]);
            m.ptr(ch_ty);
            let ch_fn = m.function("dx.op.createHandleFromHeap", ch_ty, Some(Attr::ReadNone), false);
            let ann_ty = m.func_ty(hty, vec![i32t, hty, props_ty]);
            m.ptr(ann_ty);
            let ann_fn = m.function("dx.op.annotateHandle", ann_ty, Some(Attr::ReadNone), false);
            let use_ty = m.func_ty(i32t, vec![i32t, hty]);
            m.ptr(use_ty);
            let use_fn = m.function("dx.op.testUseHandle", use_ty, Some(Attr::ReadOnly), false);
            let tid_ty = m.func_ty(i32t, vec![i32t, i32t]);
            m.ptr(tid_ty);
            let tid_fn = m.function("dx.op.threadIdInGroup.i32", tid_ty, Some(Attr::ReadNone), false);
            let out_ty = m.func_ty(void, vec![i32t, i32t]);
            m.ptr(out_ty);
            let out_fn = m.function("dx.op.testOut", out_ty, Some(Attr::NoUnwind), false);

            let op217 = m.i32(217);
            let op59 = m.i32(59);
            let op40 = m.i32(40);
            let op218 = m.i32(218);
            let op216 = m.i32(216);
            let op95 = m.i32(95);
            let zero = m.i32(0);
            let one = m.i32(1);
            let limit = m.i32(999_999);
            let no = m.bool(false);
            let nu_flag = m.bool(case == 0);
            let k11 = m.i32(11);
            let k0 = m.i32(0);
            let props = m.aggregate(props_ty, &[k11, k0]);

            let cbh = m.call(entry, cb_h_fn, vec![op217, zero, zero, no]);
            let cbv = m.call(entry, cb_ld_fn, vec![op59, cbh, zero]);
            let tid = m.call(entry, tid_fn, vec![op95, zero]);
            let cond1 = m.cmp(entry, pred::EQ, tid, zero);

            let b1 = m.new_block();
            let b2 = m.new_block();
            let b3 = m.new_block();
            let merge = m.new_block();
            m.terminate(entry, Term::CondBr(cond1, b1, b2));

            let e1 = m.extract(b1, cbv, 0);
            let idx1 = if case == 1 { e1 } else { m.call(b1, umin_fn, vec![op40, e1, limit]) };
            let h1 = m.call(b1, ch_fn, vec![op218, idx1, no, nu_flag]);
            let ann1 = m.call(b1, ann_fn, vec![op216, h1, props]);
            let u1 = m.call(b1, use_fn, vec![zero, ann1]);
            m.terminate(b1, Term::Br(merge));

            let cond2 = m.cmp(b2, pred::EQ, tid, one);
            m.terminate(b2, Term::CondBr(cond2, b3, merge));

            let e2 = m.extract(b3, cbv, 0);
            let idx2 = if case == 1 { e2 } else { m.call(b3, umin_fn, vec![op40, e2, limit]) };
            let h2 = m.call(b3, ch_fn, vec![op218, idx2, no, nu_flag]);
            let ann2 = m.call(b3, ann_fn, vec![op216, h2, props]);
            let u2 = m.call(b3, use_fn, vec![zero, ann2]);
            m.terminate(b3, Term::Br(merge));

            let res = m.phi(merge, i32t);
            m.set_phi(res, vec![(u1, b1), (zero, b2), (u2, b3)]);
            m.call(merge, out_fn, vec![zero, res]);
            m.terminate(merge, Term::Ret);

            assert!(
                !m.pass_hoist_uniform_dup_handles(REUSE | HOIST),
                "case {case} (0=nonUniform, 1=unclamped, 2=pixel) must not hoist"
            );
            assert_eq!(m.verify(), Ok(()));
        }
    }
}
