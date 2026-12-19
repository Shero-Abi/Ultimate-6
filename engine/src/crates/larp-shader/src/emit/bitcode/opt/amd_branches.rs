//! Radeon driver branch workaround: plain branch conditions. Adapted from iceboerg00/larp-amd
//! 5414ec2 and LeagueRaINi's larp-amd #1026 via VGLALALA/vodka-rdna 6b35050 and 1d86ea3, applied
//! across all AMD shaders by silverspell03's Vodka #3969 (Vodka v0.8.0 `6c80430`, `b58628c`).
//!
//! AMD RDNA (`amdxc64.dll`) can miscompile `br i1 (xor i1 c, true)` (the shadow classifier lost
//! direct light on an RX 7800 XT; black terrain and stretched ground geometry in the terrain
//! tessellation chunk-eval compute permutations). The rewrite branches on `c` with the two
//! destinations exchanged: the same edges, the same phi predecessors, the same program. It runs
//! only on an AMD host ([`crate::emit::host_is_amd`], part of the shader cache's host key):
//! NVIDIA, Intel and WARP translations stay byte for byte as they were.
//!
//! `Skinning` keeps its per-program scope ([`AmdBranches::for_shader`], `dd24ff46af3ae6ee`):
//! the repeated count test behind its record search is folded ([`Module::fold_ped_search`],
//! hodenbaer #1489 `44b30536` via Vodka v0.7.7, kept by v0.8.0 `6c80430`).

use super::{Module, Op, Term, V, dominates, pred};

/// Which Radeon workaround a translation takes (Vodka v0.8.0 `6c80430`).
#[derive(Clone, Copy, PartialEq, Eq, Debug)]
pub(super) enum AmdBranches {
    Off,
    Plain,
    Skinning,
}

impl AmdBranches {
    pub(super) fn for_shader(amd: bool, hash: u64) -> Self {
        match (amd, hash) {
            (true, SKINNING) => Self::Skinning,
            // AMD RDNA (`amdxc64.dll`) can miscompile `br i1 (xor i1 c, true)` across the shadow
            // classifier and terrain tessellation chunk-eval compute permutations: plain negated
            // branch conditions for all AMD shaders, NVIDIA and WARP untouched.
            (true, _) => Self::Plain,
            (false, _) => Self::Off,
        }
    }
}

/// The ped skinning program whose repeated count test RDNA 3 takes the wrong way.
const SKINNING: u64 = 0xdd24_ff46_af3a_e6ee;

/// The nearest block that dominates both `a` and `b` in `tree` (both reached).
fn common_dominator(tree: &super::Tree, mut a: usize, mut b: usize) -> usize {
    while a != b {
        while tree.rpo[a] > tree.rpo[b] {
            a = tree.idom[a];
        }
        while tree.rpo[b] > tree.rpo[a] {
            b = tree.idom[b];
        }
    }
    a
}

impl Module {
    /// Strips every negation (`xor i1 c, true`) from the conditions of the module's conditional
    /// branches by exchanging the branch's destinations once per negation. Whether one changed.
    pub(super) fn branch_on_plain_conditions(&mut self) -> bool {
        let mut changed = false;
        for b in 0..self.blocks.len() {
            let Some(Term::CondBr(mut c, mut t, mut f)) = self.blocks[b].term else {
                continue;
            };
            if t == f {
                continue;
            }
            // Unreachable blocks can contain cyclic definitions.
            for _ in 0..64 {
                let Some(inner) = self.bool_not(c) else { break };
                c = inner;
                std::mem::swap(&mut t, &mut f);
                changed = true;
            }
            self.blocks[b].term = Some(Term::CondBr(c, t, f));
        }
        changed
    }

    // Adapted from hodenbaer's #1489 (44b30536) via Vodka v0.7.7/v0.8.1. Keep the AMD and shader gates.
    /// RDNA 3 can take the wrong side of a repeated count test after a record search
    /// (LeagueRaINi, larp-amd#1026, VGLALALA, vodka#1162). A record other than -1 proves the first
    /// search ran, so on that side the count is known not to be 0: only the repeated branch is
    /// folded to that known value (the same program; its edges stay, `simplify_cfg` then drops the
    /// dead one). Keeping the skip edge into the join matters: otherwise REUSE can share a handle
    /// from inside the divergent search loop with code after it, losing lanes on some compilers.
    pub(super) fn fold_ped_search(&mut self) -> bool {
        if self.blocks.is_empty() {
            return false;
        }
        let tree = self.dominator_tree();
        let compare = |test: V, k: u32| {
            let V::Inst(i) = test else { return None };
            let Op::Cmp(op, a, b) = self.insts[i as usize].op else {
                return None;
            };
            if !matches!(op, pred::EQ | pred::NE) {
                return None;
            }
            let constant = Some((32, u64::from(k)));
            if self.int_k(a) == constant {
                Some((b, op == pred::EQ))
            } else if self.int_k(b) == constant {
                Some((a, op == pred::EQ))
            } else {
                None
            }
        };
        for &join in &tree.order {
            let Some(Term::CondBr(test, yes, no)) = self.blocks[join].term else {
                continue;
            };
            let Some((V::Inst(phi), equal)) = compare(test, u32::MAX) else {
                continue;
            };
            let found = if equal { no } else { yes };
            if yes == no || found == 0 || tree.preds[found][..] != [join] || !self.blocks[join].phis.contains(&phi) {
                continue;
            }
            let Op::Phi(incoming) = &self.insts[phi as usize].op else {
                continue;
            };
            let missing = |v| self.int_k(v) == Some((32, u64::from(u32::MAX)));
            if !incoming.iter().any(|&(v, _)| missing(v))
                || incoming.len() != tree.preds[join].len()
                || incoming.iter().any(|&(_, from)| !tree.preds[join].contains(&from))
                || tree.preds[join].iter().any(|p| !incoming.iter().any(|(_, from)| from == p))
            {
                continue;
            }
            // Every incoming edge that could give a record must be on the non-empty side of the
            // same count test. Search its dominators.
            let Some(mut arm) = incoming
                .iter()
                .filter_map(|&(v, from)| (!missing(v)).then_some(from))
                .reduce(|a, b| common_dominator(&tree, a, b))
            else {
                continue;
            };
            while arm != 0 {
                if let [first] = tree.preds[arm][..]
                    && dominates(&tree.idom, first, join)
                    && !dominates(&tree.idom, arm, join)
                    && let Some(Term::CondBr(c, t, f)) = self.blocks[first].term
                    && t != f
                    && let Some((V::Inst(_), empty)) = compare(c, 0)
                    && arm == (if empty { f } else { t })
                    && let Some((again, t, f)) = tree.order.iter().find_map(|&b| match self.blocks[b].term {
                        Some(Term::CondBr(test, t, f)) if test == c && t != f && dominates(&tree.idom, found, b) => {
                            Some((b, t, f))
                        }
                        _ => None,
                    })
                {
                    let known = self.bool(!empty);
                    self.blocks[again].term = Some(Term::CondBr(known, t, f));
                    return true;
                }
                arm = tree.idom[arm];
            }
        }
        false
    }
}

#[cfg(test)]
mod tests {
    use super::super::super::{Attr, Bin, V};
    use super::*;

    /// The shape of dd24ff46af3ae6ee's two record searches, cut down (Vodka v0.8.1's test):
    /// `count == 0` skips the first search with "not found" (-1), the join of that with what it
    /// found is asked whether it is -1, and the "found" side tests `count == 0` again (or, without
    /// `second_on_same_test`, another value). Returns the module, the repeated test's block and
    /// the count test.
    fn searches(second_on_same_test: bool) -> (Module, usize, V) {
        let mut m = Module::default();
        let i32t = m.int(32);
        let tid_ty = m.func_ty(i32t, vec![i32t, i32t]);
        let tid_fn = m.function("dx.op.threadId.i32", tid_ty, Some(Attr::ReadNone), false);
        let [entry, skip, search, join, body, skip2, work, exit] = [(); 8].map(|_| m.new_block());
        let (op_tid, zero, one, seven, none) = (m.i32(93), m.i32(0), m.i32(1), m.i32(7), m.i32(u32::MAX));
        let count = m.call(entry, tid_fn, vec![op_tid, zero]);
        let empty = m.cmp(entry, crate::emit::bitcode::pred::EQ, count, zero);
        m.terminate(entry, Term::CondBr(empty, skip, search));
        m.terminate(skip, Term::Br(join));
        let found = m.bin(search, Bin::Add, count, one);
        m.terminate(search, Term::Br(join));
        let record = m.phi(join, i32t);
        m.set_phi(record, vec![(none, skip), (found, search)]);
        let some = m.cmp(join, crate::emit::bitcode::pred::NE, none, record);
        m.terminate(join, Term::CondBr(some, body, exit));
        let again = if second_on_same_test { empty } else { m.cmp(body, crate::emit::bitcode::pred::EQ, count, seven) };
        m.bin(body, Bin::Add, record, one);
        m.terminate(body, Term::CondBr(again, skip2, work));
        m.terminate(skip2, Term::Br(exit));
        m.terminate(work, Term::Br(exit));
        m.terminate(exit, Term::Ret);
        (m, body, empty)
    }

    #[test]
    fn a_test_made_again_behind_a_not_found_join_is_folded() {
        let (mut m, body, empty) = searches(true);
        let Some(Term::CondBr(c, t, f)) = m.blocks[body].term else { unreachable!() };
        assert_eq!(c, empty);
        assert!(m.fold_ped_search());
        // the found side knows the count is not 0: the same edges, a constant false test
        let Some(Term::CondBr(k, t2, f2)) = m.blocks[body].term else { unreachable!() };
        assert_eq!((t2, f2), (t, f));
        assert_eq!(m.int_k(k), Some((1, 0)));
        // the first test and the skip into the join stay
        assert!(matches!(m.blocks[0].term, Some(Term::CondBr(v, ..)) if v == empty));
        assert!(!m.fold_ped_search());
    }

    #[test]
    fn a_not_found_join_without_a_test_made_again_is_left_alone() {
        let (mut m, body, _) = searches(false);
        let before = m.blocks[body].term;
        assert!(!m.fold_ped_search());
        assert_eq!(format!("{:?}", m.blocks[body].term), format!("{before:?}"));
    }

    #[test]
    fn workarounds_are_scoped_to_the_vendor_and_program() {
        use AmdBranches::{Off, Plain, Skinning};
        for (hash, expected) in
            [(0xdd24ff46af3ae6ee, Skinning), (0x9991e29feaa26e3e, Plain), (0xd4138679ab986ea5, Plain), (0, Plain)]
        {
            assert_eq!(AmdBranches::for_shader(true, hash), expected);
            assert_eq!(AmdBranches::for_shader(false, hash), Off);
        }
    }

    /// A module whose entry ends in `br (xor (xor .. (icmp) true) true)` to two returns.
    fn negated(negations: usize) -> (Module, V, usize, usize) {
        let mut m = Module::default();
        let i32t = m.int(32);
        let entry = m.new_block();
        let (t, f) = (m.new_block(), m.new_block());
        let zero = m.i32(0);
        let x = m.undef(i32t);
        let c = m.cmp(entry, crate::emit::bitcode::pred::EQ, x, zero);
        let yes = m.bool(true);
        let cond = (0..negations).fold(c, |v, _| m.bin(entry, Bin::Xor, v, yes));
        m.terminate(entry, Term::CondBr(cond, t, f));
        m.terminate(t, Term::Ret);
        m.terminate(f, Term::Ret);
        (m, c, t, f)
    }

    #[test]
    fn negations_become_exchanged_destinations() {
        for (negations, swapped) in [(0, false), (1, true), (2, false), (3, true)] {
            let (mut m, c, t, f) = negated(negations);
            assert_eq!(m.branch_on_plain_conditions(), negations > 0, "{negations}");
            let want = if swapped { (c, f, t) } else { (c, t, f) };
            assert!(
                matches!(m.blocks[0].term, Some(Term::CondBr(v, a, b)) if (v, a, b) == want),
                "{negations}"
            );
            // A second pass finds nothing to do.
            assert!(!m.branch_on_plain_conditions(), "{negations}");
        }
    }

    #[test]
    fn plain_branch_walk_stops_after_64_negations() {
        let (mut m, c, t, f) = negated(66);
        let Some(Term::CondBr(chain, ..)) = m.blocks[0].term else { unreachable!() };
        // The first 64 negations go in one walk; two are left for the next.
        assert!(m.branch_on_plain_conditions());
        let Some(Term::CondBr(left, a, b)) = m.blocks[0].term else { unreachable!() };
        assert_ne!(left, chain);
        assert_eq!((a, b), (t, f));
        assert!(m.branch_on_plain_conditions());
        assert!(matches!(m.blocks[0].term, Some(Term::CondBr(v, a, b)) if (v, a, b) == (c, t, f)));
    }

    #[test]
    fn a_branch_to_one_block_is_left_alone() {
        let (mut m, _, t, _) = negated(1);
        let Some(Term::CondBr(cond, ..)) = m.blocks[0].term else { unreachable!() };
        m.blocks[0].term = Some(Term::CondBr(cond, t, t));
        assert!(!m.branch_on_plain_conditions());
        assert!(matches!(m.blocks[0].term, Some(Term::CondBr(v, a, b)) if (v, a, b) == (cond, t, t)));
    }
}
