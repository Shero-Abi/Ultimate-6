//! Adapted from dasidk/bandaid 0.0.3 (8bcbacfc), GPL-3.0-or-later.
//! Default U6 rule set is `ALL_RULES` (`0x3f`): six 100% mathematically proven, zero-artifact
//! rules (`UDIV | CLAMP | MASK | WATERFALL | BOUND | GUARDED_JOIN_READS`).
//! Experimental BandAid PC bits (`PC_JOIN_READS`, `PC_PLAIN_MUL`, `PC_NO_OFFSET_BOUND`) are
//! strictly opt-in via explicit numeric/hex bitmask in `LARP_SHADER_REVERT` for lab A/B only.
//!
//! The console compiler lowers operations the RDNA 2 instruction set does not have into sequences of
//! the instructions it does have. The lifter translates those sequences one instruction at a time, so the
//! host's compiler is handed the lowered form. Each rule here recognises one such lowering by its exact
//! shape (never by a shader's hash) and puts the operation it came from back, with the same result for
//! every input. A sequence that does not match exactly is left as it is.
//!
//! Rule 1, [`UDIV`]: 32-bit unsigned divide and remainder. LLVM's AMD GPU back end
//! (`AMDGPUCodeGenPrepare.cpp`, `expandDivRem32`) and Mesa's port of it (`nir_lower_idiv.c`,
//! `emit_udiv`, two refinement steps) lower `x / y` and `x % y` to
//!
//! ```text
//! z  = fptoui((2^32 - 512) * rcp(uitofp(y)))        0x4F7FFFFE
//! z += umulh(z, -y * z)
//! q  = umulh(x, z);  r = x - q * y
//! if (r >= y) { q += 1; r -= y }                     twice
//! ```
//!
//! For `y != 0` that is the exact quotient and remainder wherever the reciprocal is the float nearest
//! to the true `1 / uitofp(y)` or the one below it. (Not for any reciprocal within one unit in the
//! last place: with the float just above the true value, the estimate is too high for 34 divisors
//! between 24.6 and 104.8 million, where `uitofp` has rounded `y` down, and the quotient comes out
//! about double; `RECIPROCAL_ABOVE_FAILS` in the tests lists them. The lowering's own comment in
//! LLVM says its bound was checked on the hardware, so the console's reciprocal does not do that
//! there: its compiler emitted this for a divide, and a divide it is. That is the one thing this
//! rule takes from the compiler's side and not from a proof here.) So the divide the rule puts back
//! is what the console computes, on every host; the lifted sequence is that only on a host whose own
//! reciprocal is not the float above at those divisors. For `y == 0` the sequence still has a value
//! on the console (`rcp(0) = +inf`, the conversion saturates to `0xFFFFFFFF`, both steps are taken):
//! `q = x + 1`, or `2` where `x == 0`, and `r = x`. A host divide by zero has no defined value, so
//! unless `y` is a constant the rule keeps that case behind a select, and divides by `UMax(y, 1)`: a
//! divisor a host compiler cannot take for zero. (A `select(y == 0, 1, y)` there does not last: under
//! the outer select's `y != 0` arm the guarded-use pass rightly reads it as `y`, and the bare
//! `udiv x, y` it leaves lets a host compiler assume `y != 0` and drop the zero case. A desktop
//! driver's did: the device test gave `0 / 0 = 0xFFFFFFFF`.)

use super::*;

/// Rule 1: unsigned divide and remainder by reciprocal.
pub(crate) const UDIV: u32 = 1;
/// Rule 2: a median of three whose bounds turned out to be constants, back to a clamp.
pub(crate) const CLAMP: u32 = 2;
/// Rule 3: the 24-bit multiply's operand masks, where the operand is proven to fit.
pub(crate) const MASK: u32 = 4;
/// Rule 4: a waterfall loop (one group of lanes with the same value served per pass) back to one
/// access by each lane's own value.
pub(crate) const WATERFALL: u32 = 8;
/// Rule 5: the lifter's own upper bound on an offset or index (`UMin(x, K)`), where `x` is proven to be
/// within it. Not a console idiom: the lifter adds the bound so a wild console value cannot leave the
/// host's memory; where the value is proven small it does nothing.
pub(crate) const BOUND: u32 = 16;
/// Rule 6: mathematically proven raw-buffer SRV read coalescing. Joins neighbouring raw SRV loads
/// (`align == 4`, same write-free region/handle/func/address-sum, span <= 16 bytes, 4-byte aligned)
/// ONLY when u32 wrap-around is mathematically proven impossible without trusting inactive lanes.
pub(crate) const GUARDED_JOIN_READS: u32 = 32;
/// Default U6 rule set: 100% mathematically proven, zero visual/NaN/OOB/crash risk (`0x3f`).
pub(crate) const ALL_RULES: u32 = UDIV | CLAMP | MASK | WATERFALL | BOUND | GUARDED_JOIN_READS;

/// Strictly opt-in experimental BandAid PC bit (`0x0800_0000`, NEVER enabled by default or by
/// `"1"`/`"on"`/`"all"`/`"pc"`): joins neighbouring raw SRV reads without a wrap-around proof.
pub(crate) const PC_JOIN_READS: u32 = 0x0800_0000;
/// Strictly opt-in experimental BandAid PC bit (`0x1000_0000`, NEVER enabled by default or by
/// `"1"`/`"on"`/`"all"`/`"pc"`): plain IEEE fmul in place of console zero-guarded legacy mul
/// (`0 * inf` becomes NaN instead of 0).
pub(crate) const PC_PLAIN_MUL: u32 = 0x1000_0000;
/// Strictly opt-in experimental BandAid PC bit (`0x4000_0000`, NEVER enabled by default or by
/// `"1"`/`"on"`/`"all"`/`"pc"`): drops translator `UMin(offset, 2 GiB)` safety clamps without proof.
pub(crate) const PC_NO_OFFSET_BOUND: u32 = 0x4000_0000;
/// All strictly opt-in experimental PC bits (lab A/B only).
pub(crate) const PC_BITS: u32 = PC_JOIN_READS | PC_PLAIN_MUL | PC_NO_OFFSET_BOUND;

/// `(2^32 - 512)` as an `f32`: the scale of the reciprocal estimate.
const RCP_SCALE: u32 = 0x4F7F_FFFE;

/// Sites reverted in this process, by rule (for the translate tool's summary).
pub(crate) static UDIV_QUOTIENTS: std::sync::atomic::AtomicU32 = std::sync::atomic::AtomicU32::new(0);
pub(crate) static UDIV_REMAINDERS: std::sync::atomic::AtomicU32 = std::sync::atomic::AtomicU32::new(0);
/// Scalar divides left alone because lanes may not share the divisor (`WaveReadLaneFirst`).
pub(crate) static UDIV_LEFT_DIVISOR: std::sync::atomic::AtomicU32 = std::sync::atomic::AtomicU32::new(0);
pub(crate) static CLAMPS: std::sync::atomic::AtomicU32 = std::sync::atomic::AtomicU32::new(0);
/// Medians left alone because a bound is a zero (the order of -0 and +0 in a host's min and max is its own).
pub(crate) static CLAMPS_ZERO_BOUND: std::sync::atomic::AtomicU32 = std::sync::atomic::AtomicU32::new(0);
pub(crate) static MASKS: std::sync::atomic::AtomicU32 = std::sync::atomic::AtomicU32::new(0);
pub(crate) static MASKS_CONSTANT: std::sync::atomic::AtomicU32 = std::sync::atomic::AtomicU32::new(0);
pub(crate) static WATERFALLS: std::sync::atomic::AtomicU32 = std::sync::atomic::AtomicU32::new(0);
pub(crate) static BOUNDS: std::sync::atomic::AtomicU32 = std::sync::atomic::AtomicU32::new(0);
pub(crate) static WATERFALLS_MASKED: std::sync::atomic::AtomicU32 = std::sync::atomic::AtomicU32::new(0);
/// Raw SRV reads provably joined into another read ([`GUARDED_JOIN_READS`]).
pub(crate) static GUARDED_READS_JOINED: std::sync::atomic::AtomicU32 = std::sync::atomic::AtomicU32::new(0);
/// Offset bounds taken away without proof ([`PC_NO_OFFSET_BOUND`], opt-in lab A/B only).
pub(crate) static PC_BOUNDS_DROPPED: std::sync::atomic::AtomicU32 = std::sync::atomic::AtomicU32::new(0);
/// Reads joined without wrap proof ([`PC_JOIN_READS`], opt-in lab A/B only).
pub(crate) static PC_READS_JOINED: std::sync::atomic::AtomicU32 = std::sync::atomic::AtomicU32::new(0);

/// A waterfall loop over some of the lanes ([`Module::rv_masked_waterfall`]).
struct Masked {
    /// The pass's value, `select(any, WaveReadLaneAt(v, first lane to do), WaveReadLaneFirst(v))`.
    pass: u32,
    /// The per-lane value.
    v: V,
    /// The "still to do" phi and its value from before the loop: the lanes that take part.
    todo: (u32, V),
    /// The pass counter of the lifter's bound on the loop, where it is still there.
    counter: Option<u32>,
    exit: usize,
    /// The carried phis and their values from before the loop.
    carried: Vec<(u32, V)>,
    /// Each `select(served and to do, new, old)` of a carried value, and the value from before the loop.
    taken: Vec<(u32, V)>,
}
/// Waterfall loops left: their body does something a single pass could not repeat exactly.
pub(crate) static WATERFALLS_LEFT: std::sync::atomic::AtomicU32 = std::sync::atomic::AtomicU32::new(0);

thread_local! {
    /// Sites this thread reverted, every rule together (tests count a shader's own).
    pub(crate) static THREAD_SITES: std::cell::Cell<u32> = const { std::cell::Cell::new(0) };
}

fn count(counter: &std::sync::atomic::AtomicU32) {
    counter.fetch_add(1, std::sync::atomic::Ordering::Relaxed);
    THREAD_SITES.set(THREAD_SITES.get().saturating_add(1));
}

/// `dx.op.binary.f32` codes.
const FMAX: i64 = 35;
const FMIN: i64 = 36;
/// `dx.op.binary.i32` codes.
const UMAX: i64 = 39;
const UMIN: i64 = 40;

/// `dx.op` codes of [`Module::rv_lanes_agree`]: math of its operands alone (`FAbs` up to `Dot4`),
/// and the rest by name.
const MATH: std::ops::RangeInclusive<i64> = 6..=56;
const CREATE_HANDLE: i64 = 57;
const CBUFFER_LOAD_LEGACY: i64 = 59;
const BUFFER_LOAD: i64 = 68;
const GROUP_ID: i64 = 94;
const WAVE_READ_LANE_FIRST: i64 = 118;
const RAW_BUFFER_LOAD: i64 = 139;
const ANNOTATE_HANDLE: i64 = 216;
const CREATE_HANDLE_FROM_BINDING: i64 = 217;
const CREATE_HANDLE_FROM_HEAP: i64 = 218;
const IS_HELPER_LANE: i64 = 221;

/// How many instructions [`Module::rv_lanes_agree`] may visit before giving up conservatively.
const UNIFORM_VISITS: u32 = 1 << 14;

/// A tree of host minimums and maximums over one variable and constants.
#[derive(Clone, Debug)]
enum MinMax {
    /// The variable, as the float value the tree reads.
    X(V),
    K(f32),
    Min(Box<MinMax>, Box<MinMax>),
    Max(Box<MinMax>, Box<MinMax>),
}

/// The host's `FMin` / `FMax`: a NaN operand gives the other one, and -0 is below +0. (The last holds
/// on the hosts the lowerer trusts with a bare `FMax` / `FMin` of two zeros, `zeros_ordered`; on any
/// other host the rules here take no zero constant, and then two zeros never meet in these trees.)
fn host_min(a: f32, b: f32) -> f32 {
    if a.is_nan() {
        b
    } else if b.is_nan() || a < b || (a == b && a.is_sign_negative()) {
        a
    } else {
        b
    }
}

fn host_max(a: f32, b: f32) -> f32 {
    if a.is_nan() {
        b
    } else if b.is_nan() || a > b || (a == b && a.is_sign_positive()) {
        a
    } else {
        b
    }
}

/// Whether this host's `FMax` / `FMin` take -0 for less than +0, as the console's do: what the lowerer
/// goes by when it leaves its signed-zero fixup off (`Lower::max_min`).
fn zeros_ordered() -> bool {
    crate::emit::lower::host_float_bits() & 1 != 0 || crate::emit::lower::host_is_amd()
}

impl MinMax {
    fn at(&self, x: f32) -> f32 {
        match self {
            Self::X(_) => x,
            Self::K(k) => *k,
            Self::Min(a, b) => host_min(a.at(x), b.at(x)),
            Self::Max(a, b) => host_max(a.at(x), b.at(x)),
        }
    }

    fn constants(&self, into: &mut Vec<f32>) {
        match self {
            Self::X(_) => {}
            Self::K(k) => into.push(*k),
            Self::Min(a, b) | Self::Max(a, b) => {
                a.constants(into);
                b.constants(into);
            }
        }
    }

    fn variable(&self) -> Option<V> {
        match self {
            Self::X(v) => Some(*v),
            Self::K(_) => None,
            Self::Min(a, b) | Self::Max(a, b) => a.variable().or_else(|| b.variable()),
        }
    }
}

/// The float just above `k` (finite, nonzero `k`).
fn float_above(k: f32) -> f32 {
    let bits = k.to_bits();
    f32::from_bits(if k > 0.0 { bits + 1 } else { bits - 1 })
}

/// The float just below `k` (finite, nonzero `k`).
fn float_below(k: f32) -> f32 {
    let bits = k.to_bits();
    f32::from_bits(if k > 0.0 { bits - 1 } else { bits + 1 })
}

/// The pieces of one matched divide: numerator, denominator, the first quotient estimate, the first
/// remainder, and the first-lane read of the reciprocal estimate where the lowering has one.
#[derive(Clone, Copy, PartialEq, Eq)]
struct Div {
    x: V,
    y: V,
    q0: V,
    r0: V,
    read: Option<V>,
}

/// Which block each instruction is in, and the blocks of every loop: whether the lanes that run a
/// block together all ran another block in the same pass ([`Module::rv_lanes_agree`]).
struct Flow {
    block_of: Vec<u32>,
    loops: Vec<Vec<bool>>,
}

impl Flow {
    /// Whether every loop that holds instruction `i`'s block also holds block `at`: then the lanes
    /// that run `at` together ran `i` together, in one pass (a value made in a loop and read after
    /// it may be from another pass in each lane, where the lanes left the loop apart).
    fn same_pass(&self, i: u32, at: usize) -> bool {
        let b = self.block_of[i as usize];
        b != u32::MAX && self.loops.iter().all(|body| !body[b as usize] || body[at])
    }
}

impl Module {
    /// `v` behind any bitcast round trips (`bitcast(bitcast(u))` back to `u`'s own type).
    fn rv_plain(&self, mut v: V) -> V {
        loop {
            let V::Inst(i) = v else { return v };
            let Op::Cast(Cast::Bitcast, w) = self.insts[i as usize].op else { return v };
            let V::Inst(j) = w else { return v };
            let Op::Cast(Cast::Bitcast, u) = self.insts[j as usize].op else { return v };
            if self.type_of(u) != self.insts[i as usize].ty {
                return v;
            }
            v = u;
        }
    }

    fn rv_op(&self, v: V) -> Option<&Op> {
        match self.rv_plain(v) {
            V::Inst(i) => Some(&self.insts[i as usize].op),
            _ => None,
        }
    }

    fn rv_is_i32(&self, v: V) -> bool {
        matches!(self.types[self.type_of(v).0 as usize], TypeDef::Int(32))
    }

    fn rv_is_f32(&self, v: V) -> bool {
        matches!(self.types[self.type_of(v).0 as usize], TypeDef::Float)
    }

    /// The operands of an integer `op`, as written.
    fn rv_int_bin(&self, v: V, op: Bin) -> Option<(V, V)> {
        let v = self.rv_plain(v);
        match self.rv_op(v)? {
            &Op::Bin(o, a, b, _) if o == op && self.rv_is_i32(v) => Some((self.rv_plain(a), self.rv_plain(b))),
            _ => None,
        }
    }

    /// `a` where `v` is `a + 1` in either order.
    fn rv_plus_one(&self, v: V) -> Option<V> {
        let (a, b) = self.rv_int_bin(v, Bin::Add)?;
        match (self.int_value(a), self.int_value(b)) {
            (Some(1), None) => Some(b),
            (None, Some(1)) => Some(a),
            _ => None,
        }
    }

    /// The module's 32-bit integer constant `k`, where it has one.
    fn rv_existing_i32(&self, k: u32) -> Option<V> {
        let ty = self.ty_i32?;
        self.const_ids
            .get(&(ty, Const::Int(i64::from(k as i32))))
            .map(|&i| V::Const(i))
    }

    /// The operands of the unsigned high half of a 32 × 32-bit product: U6's `UMul`
    /// (`dx.op.binaryWithTwoOuts.i32`, opcode 42, element 0), or 64-bit
    /// `trunc(lshr(mul(zext a, zext b), 32))`.
    fn rv_umulh(&self, v: V) -> Option<(V, V)> {
        if let Some(&Op::Extract(pair, 0)) = self.rv_op(v)
            && let Some(Op::Call(f, args)) = self.rv_op(pair)
            && self.funcs.get(*f as usize).is_some_and(|func| func.name == "dx.op.binaryWithTwoOuts.i32")
            && args.len() == 3
            && self.int_value(args[0]) == Some(42)
        {
            return Some((self.rv_plain(args[1]), self.rv_plain(args[2])));
        }
        let v = self.rv_plain(v);
        let V::Inst(i) = v else { return None };
        let Op::Cast(Cast::Trunc, high) = self.insts[i as usize].op else { return None };
        if !self.rv_is_i32(v) {
            return None;
        }
        let V::Inst(h) = high else { return None };
        let Op::Bin(Bin::LShr, product, by, _) = self.insts[h as usize].op else { return None };
        if !matches!(self.types[self.insts[h as usize].ty.0 as usize], TypeDef::Int(64))
            || self.int_k(by) != Some((64, 32))
        {
            return None;
        }
        let V::Inst(p) = product else { return None };
        let Op::Bin(Bin::Mul, a, b, _) = self.insts[p as usize].op else { return None };
        let operand = |x: V| -> Option<V> {
            if let Some((64, k)) = self.int_k(x) {
                return u32::try_from(k).ok().and_then(|k| self.rv_existing_i32(k));
            }
            let V::Inst(xi) = x else { return None };
            let Op::Cast(Cast::ZExt, y) = self.insts[xi as usize].op else { return None };
            self.rv_is_i32(y).then(|| self.rv_plain(y))
        };
        Some((operand(a)?, operand(b)?))
    }

    fn rv_select(&self, v: V) -> Option<(V, V, V)> {
        match self.rv_op(v)? {
            &Op::Select(c, t, f) => Some((c, self.rv_plain(t), self.rv_plain(f))),
            _ => None,
        }
    }

    /// Whether `c` is `y <= r`, unsigned, in either spelling.
    fn rv_is_ule(&self, c: V, y: V, r: V) -> bool {
        let Some(&Op::Cmp(p, a, b)) = self.rv_op(c) else { return false };
        let (a, b) = (self.rv_plain(a), self.rv_plain(b));
        (p == pred::IULE && a == y && b == r) || (p == pred::IUGE && a == r && b == y)
    }

    /// `(y, read)` where `z` is the refined reciprocal estimate of `y`:
    /// `z0 + umulh(z0, -y * z0)` with `z0 = fptoui(RCP_SCALE * (1.0 / uitofp(y)))`, or with `z0`
    /// the first lane's of that (`read`, `v_readfirstlane_b32`: the scalar form of the divide
    /// works out the estimate in a vector register and reads it back). `-y` is `0 - y`, or `~w`
    /// where `y` is `w + 1`.
    fn rv_reciprocal(&self, z: V) -> Option<(V, Option<V>)> {
        let (a, b) = self.rv_int_bin(z, Bin::Add)?;
        [(a, b), (b, a)].into_iter().find_map(|(z0, h)| {
            let (e, read) = self.rv_first_lane(z0);
            let &Op::Cast(Cast::FpToUi, scaled) = self.rv_op(e)? else { return None };
            if !self.rv_is_i32(e) {
                return None;
            }
            // h = umulh(z0, t), t = -y * z0
            let (h0, h1) = self.rv_umulh(h)?;
            let t = if h0 == z0 {
                h1
            } else if h1 == z0 {
                h0
            } else {
                return None;
            };
            let (t0, t1) = self.rv_int_bin(t, Bin::Mul)?;
            let neg = if t0 == z0 {
                t1
            } else if t1 == z0 {
                t0
            } else {
                return None;
            };
            // scaled = RCP_SCALE * rcp, rcp = 1.0 / uitofp(y)
            let rcp = self.rv_unscaled(scaled)?;
            let f = self.rv_reciprocal_of(rcp)?;
            let &Op::Cast(Cast::UiToFp, of) = self.rv_op(f)? else { return None };
            let y = self.rv_plain(of);
            (self.rv_is_i32(y) && self.rv_negates(neg, y)).then_some((y, read))
        })
    }

    /// Whether `neg` is `-y`: `0 - y`, or `~w` where `y` is `w + 1` (the console compiler's form
    /// for a divisor it has as one more than another value; `~w = -w - 1`).
    fn rv_negates(&self, neg: V, y: V) -> bool {
        if let Some((zero, of)) = self.rv_int_bin(neg, Bin::Sub)
            && self.int_value(zero) == Some(0)
        {
            return of == y;
        }
        self.rv_bin_k(neg, Bin::Xor, u32::MAX)
            .is_some_and(|w| self.rv_bin_k(y, Bin::Add, 1) == Some(w))
    }

    /// `(v, None)`, or `(u, Some(read))` where `v` is the first lane's `u` as the lowering reads
    /// it: `read = WaveReadLaneFirst(u)`, or in a pixel program `select(IsHelperLane(), u, read)`
    /// (a helper lane keeps its own value, `Lower::helper_reads_own`).
    fn rv_first_lane(&self, v: V) -> (V, Option<V>) {
        let v = self.rv_plain(v);
        let read_of = |r: V| match self.rv_dx(r, "dx.op.waveReadLaneFirst.i32") {
            Some((WAVE_READ_LANE_FIRST, &[u])) => Some(self.rv_plain(u)),
            _ => None,
        };
        if let Some(u) = read_of(v) {
            return (u, Some(v));
        }
        if let Some((c, own, first)) = self.rv_select(v)
            && matches!(self.rv_dx(c, "dx.op.isHelperLane.i1"), Some((IS_HELPER_LANE, [])))
            && read_of(first) == Some(own)
        {
            return (own, Some(first));
        }
        (v, None)
    }

    /// `rcp` where `scaled` is `RCP_SCALE * rcp`, plain or as the lowering writes the console's
    /// legacy multiply (`v_mul_legacy_f32`, `Lower::legacy_mul`): `rcp == 0 ? +0 : RCP_SCALE * rcp`,
    /// the test of the constant folded away.
    fn rv_unscaled(&self, scaled: V) -> Option<V> {
        let scaled = self.rv_plain(scaled);
        if !self.rv_is_f32(scaled) {
            return None;
        }
        let product = |p: V| -> Option<V> {
            let &Op::Bin(Bin::Mul, s0, s1, _) = self.rv_op(p)? else { return None };
            let (s0, s1) = (self.rv_plain(s0), self.rv_plain(s1));
            match (self.float_bits(s0), self.float_bits(s1)) {
                (Some(RCP_SCALE), None) => Some(s1),
                (None, Some(RCP_SCALE)) => Some(s0),
                _ => None,
            }
        };
        if let Some(rcp) = product(scaled) {
            return Some(rcp);
        }
        let (c, zero, p) = self.rv_select(scaled)?;
        let rcp = product(p)?;
        let &Op::Cmp(pred::OEQ, a, b) = self.rv_op(c)? else { return None };
        let (a, b) = (self.rv_plain(a), self.rv_plain(b));
        let tested = match (self.float_bits(a), self.float_bits(b)) {
            (None, Some(0)) => a,
            (Some(0), None) => b,
            _ => return None,
        };
        (self.float_bits(zero) == Some(0) && tested == rcp).then_some(rcp)
    }

    /// `f` where `rcp` is the console's `1.0 / f`: what the lowerer marked as its correctly
    /// rounded form ([`Module::exact_rcps`]), the plain float divide, or `Lower::rcp_rounded`
    /// matched structurally ([`Module::rv_rounded`], active on every clean-up iteration).
    fn rv_reciprocal_of(&self, rcp: V) -> Option<V> {
        let rcp = self.rv_plain(rcp);
        if !self.rv_is_f32(rcp) {
            return None;
        }
        if let V::Inst(i) = rcp
            && let Some(&f) = self.exact_rcps.get(&i)
        {
            return Some(self.rv_plain(f));
        }
        self.rv_one_over(rcp).or_else(|| self.rv_rounded(rcp))
    }

    /// `f` where `r` is the float divide `1.0 / f`.
    fn rv_one_over(&self, r: V) -> Option<V> {
        // The float divide shares its code with `SDiv`.
        let &Op::Bin(Bin::SDiv, one, f, _) = self.rv_op(r)? else { return None };
        (self.rv_is_f32(r) && self.float_bits(self.rv_plain(one)) == Some(1.0f32.to_bits()))
            .then_some(self.rv_plain(f))
    }

    /// `a` where `v` is the 32-bit `op(a, k)`, or `op(k, a)` for an `op` that commutes.
    fn rv_bin_k(&self, v: V, op: Bin, k: u32) -> Option<V> {
        let (a, b) = self.rv_int_bin(v, op)?;
        let is_k = |x: V| self.int_k(x) == Some((32, u64::from(k)));
        if is_k(b) {
            Some(a)
        } else if is_k(a) && matches!(op, Bin::Add | Bin::Mul | Bin::And | Bin::Or | Bin::Xor) {
            Some(b)
        } else {
            None
        }
    }

    /// The other factor where `v` is the 32-bit product `of * b` or `b * of`.
    fn rv_other_factor(&self, v: V, of: V) -> Option<V> {
        let (a, b) = self.rv_int_bin(v, Bin::Mul)?;
        if a == of {
            Some(b)
        } else if b == of {
            Some(a)
        } else {
            None
        }
    }

    /// `f` where `rcp` is `Lower::rcp_rounded` of `f` and `r = 1.0 / f`, matched operation by
    /// operation (BandAid 0.0.4). Works on every opt iteration even after `exact_rcps` is cleared.
    fn rv_rounded(&self, rcp: V) -> Option<V> {
        let V::Inst(i) = rcp else { return None };
        let Op::Cast(Cast::Bitcast, s) = self.insts[i as usize].op else { return None };
        if !self.rv_is_i32(s) {
            return None;
        }
        let (normal, fixed, r0) = self.rv_select(s)?;
        let f = self.rv_one_over(self.rv_bits(r0))?;
        if !self.rv_is_i32(r0) {
            return None;
        }
        let is_ab = |v: V| self.rv_is_i32(v) && self.rv_bits(v) == f;
        let mantissa = |v: V| -> Option<V> {
            let low = self.rv_bin_k(v, Bin::Or, 0x80_0000)?;
            self.rv_bin_k(low, Bin::And, 0x7F_FFFF)
        };
        // normal: (ab >> 23 & 0xFF) - 1 <= 250, unsigned (`RCP_EXP_MAX - 1`)
        let &Op::Cmp(p, a, b) = self.rv_op(normal)? else { return None };
        let (a, b) = (self.rv_plain(a), self.rv_plain(b));
        let top = |v: V| self.int_k(v) == Some((32, 250));
        let e1 = match p {
            pred::IULE if top(b) => a,
            pred::IUGE if top(a) => b,
            _ => return None,
        };
        let e = self.rv_bin_k(e1, Bin::Sub, 1)?;
        let field = self.rv_bin_k(e, Bin::And, 0xFF)?;
        if !is_ab(self.rv_bin_k(field, Bin::LShr, 23)?) {
            return None;
        }
        // fixed = rb - (d2 > ma) + (d2 < 0 - ma), each test as `select(c, 1, 0)`
        let flag = |v: V| -> Option<V> {
            let (c, one, zero) = self.rv_select(v)?;
            (self.rv_is_i32(v)
                && self.int_k(one) == Some((32, 1))
                && self.int_k(zero) == Some((32, 0)))
            .then_some(c)
        };
        let above = |c: V| -> Option<(V, V)> {
            let &Op::Cmp(p, a, b) = self.rv_op(c)? else { return None };
            let (a, b) = (self.rv_plain(a), self.rv_plain(b));
            match p {
                pred::SGT => Some((a, b)),
                pred::SLT => Some((b, a)),
                _ => None,
            }
        };
        let (s0, s1) = self.rv_int_bin(fixed, Bin::Add)?;
        let (less, up) = [(s0, s1), (s1, s0)]
            .into_iter()
            .find(|&(less, up)| self.rv_int_bin(less, Bin::Sub).is_some() && flag(up).is_some())?;
        let (rb, down) = self.rv_int_bin(less, Bin::Sub)?;
        let (d2, ma) = above(flag(down)?)?;
        let (nma, d2_up) = above(flag(up)?)?;
        if d2_up != d2 {
            return None;
        }
        let (zero, nma_of) = self.rv_int_bin(nma, Bin::Sub)?;
        if self.int_k(zero) != Some((32, 0)) || nma_of != ma || !is_ab(mantissa(ma)?) {
            return None;
        }
        // d2 = (ma * m(rb)) << 1
        let product = self.rv_bin_k(d2, Bin::Shl, 1)?;
        if mantissa(self.rv_other_factor(product, ma)?)? != rb {
            return None;
        }
        // rb = r0 - fptosi(round_ne(sitofp(ma * m(r0)) * inv))
        let (from, off) = self.rv_int_bin(rb, Bin::Sub)?;
        if from != r0 {
            return None;
        }
        let &Op::Cast(Cast::FpToSi, rounded) = self.rv_op(off)? else { return None };
        let Some((26, &[scaled])) = self.rv_dx(self.rv_plain(rounded), "dx.op.unary.f32") else {
            return None;
        };
        let scaled = self.rv_plain(scaled);
        let V::Inst(si) = scaled else { return None };
        let Op::Bin(Bin::Mul, s0, s1, _) = self.insts[si as usize].op else { return None };
        let distance = |v: V| -> bool {
            let Some(&Op::Cast(Cast::SiToFp, d)) = self.rv_op(v) else { return false };
            self.rv_other_factor(d, ma)
                .and_then(mantissa)
                .is_some_and(|m| m == r0)
        };
        let (s0, s1) = (self.rv_plain(s0), self.rv_plain(s1));
        let inv = if distance(s0) {
            s1
        } else if distance(s1) {
            s0
        } else {
            return None;
        };
        // inv = (r0 & 0x7FFFFFFF) as f32 * (ab & 0x7F800000) as f32 * 2^-23
        let V::Inst(ii) = inv else { return None };
        let Op::Bin(Bin::Mul, i0, i1, _) = self.insts[ii as usize].op else { return None };
        let (i0, i1) = (self.rv_plain(i0), self.rv_plain(i1));
        let both = match (self.float_bits(i0), self.float_bits(i1)) {
            (None, Some(0x3400_0000)) => i0,
            (Some(0x3400_0000), None) => i1,
            _ => return None,
        };
        let V::Inst(bi) = both else { return None };
        let Op::Bin(Bin::Mul, b0, b1, _) = self.insts[bi as usize].op else { return None };
        let bits_of = |v: V, k: u32| -> Option<V> {
            let v = self.rv_plain(v);
            let V::Inst(vi) = v else { return None };
            let Op::Cast(Cast::Bitcast, w) = self.insts[vi as usize].op else { return None };
            self.rv_bin_k(w, Bin::And, k)
        };
        let factors = [b0, b1].map(|v| (bits_of(v, 0x7FFF_FFFF), bits_of(v, 0x7F80_0000)));
        let ok = |(abs, _): (Option<V>, Option<V>), (_, exp): (Option<V>, Option<V>)| {
            abs == Some(r0) && exp.is_some_and(is_ab)
        };
        let typed =
            [rcp, inv, both, scaled].iter().all(|&v| self.rv_is_f32(v)) && self.rv_is_i32(off);
        (typed && (ok(factors[0], factors[1]) || ok(factors[1], factors[0]))).then_some(f)
    }

    /// `(x, y, read)` where `q0` is the first quotient estimate `umulh(x, reciprocal(y))`.
    fn rv_estimate(&self, q0: V) -> Option<(V, V, Option<V>)> {
        let (a, b) = self.rv_umulh(q0)?;
        [(a, b), (b, a)]
            .into_iter()
            .find_map(|(x, z)| self.rv_reciprocal(z).map(|(y, read)| (x, y, read)))
            .filter(|&(x, ..)| self.rv_is_i32(x))
    }

    /// The divide whose first remainder `r0 = x - q0 * y` is `r0`.
    fn rv_first_remainder(&self, r0: V) -> Option<Div> {
        let r0 = self.rv_plain(r0);
        let (x, p) = self.rv_int_bin(r0, Bin::Sub)?;
        let (p0, p1) = self.rv_int_bin(p, Bin::Mul)?;
        [(p0, p1), (p1, p0)].into_iter().find_map(|(q0, y)| {
            let (ex, ey, read) = self.rv_estimate(q0)?;
            (ex == x && ey == y).then_some(Div { x, y, q0, r0, read })
        })
    }

    /// The divide whose remainder after one step, `r0 >= y ? r0 - y : r0`, is `r1`.
    fn rv_second_remainder(&self, r1: V) -> Option<Div> {
        let (c, taken, r0) = self.rv_select(r1)?;
        let d = self.rv_first_remainder(r0)?;
        (self.rv_int_bin(taken, Bin::Sub)? == (d.r0, d.y) && self.rv_is_ule(c, d.y, d.r0)).then_some(d)
    }

    /// The divide whose quotient after one step, `r0 >= y ? q0 + 1 : q0`, is `q1`.
    fn rv_second_quotient(&self, q1: V) -> Option<Div> {
        let (c, taken, q0) = self.rv_select(q1)?;
        if self.rv_plus_one(taken)? != q0 {
            return None;
        }
        let (x, y, read) = self.rv_estimate(q0)?;
        // The condition names the first remainder.
        let &Op::Cmp(p, a, b) = self.rv_op(c)? else { return None };
        let (a, b) = (self.rv_plain(a), self.rv_plain(b));
        let r0 = match p {
            pred::IULE if a == y => b,
            pred::IUGE if b == y => a,
            _ => return None,
        };
        let d = self.rv_first_remainder(r0)?;
        (d == Div { x, y, q0, r0: d.r0, read }).then_some(d)
    }

    /// The second step's condition `y <= r1`, with `r1` the remainder after the first step of `d`.
    fn rv_second_step(&self, c: V, d: Div) -> Option<V> {
        let &Op::Cmp(p, a, b) = self.rv_op(c)? else { return None };
        let (a, b) = (self.rv_plain(a), self.rv_plain(b));
        let r1 = match p {
            pred::IULE if a == d.y => b,
            pred::IUGE if b == d.y => a,
            _ => return None,
        };
        (self.rv_second_remainder(r1)? == d).then_some(r1)
    }

    /// `(divide, true)` where `v` is the final quotient of a reciprocal divide, `(divide, false)` where
    /// it is the final remainder.
    fn rv_divide(&self, v: V) -> Option<(Div, bool)> {
        let (c, taken, kept) = self.rv_select(v)?;
        if let Some(q1) = self.rv_plus_one(taken).filter(|&q1| q1 == kept) {
            let d = self.rv_second_quotient(q1)?;
            self.rv_second_step(c, d)?;
            return Some((d, true));
        }
        let d = self.rv_second_remainder(kept)?;
        let r1 = self.rv_second_step(c, d)?;
        (r1 == kept && self.rv_int_bin(taken, Bin::Sub)? == (r1, d.y)).then_some((d, false))
    }

    /// `v` behind every bitcast between 32-bit types: the value whose bits `v` has.
    fn rv_bits(&self, mut v: V) -> V {
        loop {
            let V::Inst(i) = v else { return v };
            let Op::Cast(Cast::Bitcast, u) = self.insts[i as usize].op else { return v };
            let both = [self.insts[i as usize].ty, self.type_of(u)]
                .iter()
                .all(|t| matches!(self.types[t.0 as usize], TypeDef::Int(32) | TypeDef::Float));
            if !both {
                return v;
            }
            v = u;
        }
    }

    /// The code and operands of a call of the `dx.op` function `name`.
    fn rv_dx(&self, v: V, name: &str) -> Option<(i64, &[V])> {
        let V::Inst(i) = v else { return None };
        let Op::Call(f, args) = &self.insts[i as usize].op else { return None };
        if self.funcs.get(*f as usize).is_none_or(|func| func.name != name) {
            return None;
        }
        Some((self.int_value(*args.first()?)?, &args[1..]))
    }

    /// The value whose bits `c` tests for a NaN: `(bits & 0x7FFFFFFF) > 0x7F800000`, or the host's
    /// `IsNaN`.
    fn rv_nan_test(&self, c: V) -> Option<V> {
        if let Some((8, [f])) = self.rv_dx(c, "dx.op.isSpecialFloat.f32") {
            return Some(self.rv_bits(*f));
        }
        let V::Inst(i) = c else { return None };
        let Op::Cmp(pred::IUGT, abs, inf) = self.insts[i as usize].op else { return None };
        if self.int_value(inf) != Some(0x7F80_0000) {
            return None;
        }
        let V::Inst(a) = abs else { return None };
        let Op::Bin(Bin::And, l, r, _) = self.insts[a as usize].op else { return None };
        match (self.int_value(l), self.int_value(r)) {
            (None, Some(0x7FFF_FFFF)) => Some(self.rv_bits(l)),
            (Some(0x7FFF_FFFF), None) => Some(self.rv_bits(r)),
            _ => None,
        }
    }

    /// `v` as a tree of host minimums and maximums over the value with the bits of `x` and constants
    /// that are not NaN, nor a zero unless `zeros`.
    fn rv_min_max(&self, v: V, x: V, depth: u8, zeros: bool) -> Option<MinMax> {
        if !self.rv_is_f32(v) {
            return None;
        }
        if let Some(bits) = self.float_bits(v) {
            let k = f32::from_bits(bits);
            return (!k.is_nan() && (zeros || k != 0.0)).then_some(MinMax::K(k));
        }
        if self.rv_bits(v) == x {
            return Some(MinMax::X(v));
        }
        let (code, [a, b]) = self.rv_dx(v, "dx.op.binary.f32")? else { return None };
        if depth == 0 || (code != FMIN && code != FMAX) {
            return None;
        }
        let (a, b) = (self.rv_min_max(*a, x, depth - 1, zeros)?, self.rv_min_max(*b, x, depth - 1, zeros)?);
        Some(if code == FMIN { MinMax::Min(Box::new(a), Box::new(b)) } else { MinMax::Max(Box::new(a), Box::new(b)) })
    }

    /// `(x, lo, hi)` where the select `v` is `clamp(x, lo, hi)` with a NaN `x` giving `lo`: its condition
    /// tests `x` for a NaN, both arms are min/max trees over `x` and constants, and the trees are shown to
    /// be that clamp. A tree of minimums and maximums of `x` and constants is, between two neighbouring
    /// constants, either `x` or one constant; so it equals the clamp everywhere once it equals it at every
    /// constant, at one value inside each gap and beyond the outermost constants. Zero constants are
    /// taken only on a host whose minimum and maximum order -0 below +0 ([`zeros_ordered`]), and then
    /// both zeros are among the values compared; on another host they are refused (`Err(true)`): it
    /// orders the two zeros as it likes, so two spellings of one clamp may differ in a zero's sign.
    fn rv_clamp(&self, v: V) -> Result<(V, f32, f32), bool> {
        let V::Inst(i) = v else { return Err(false) };
        let Op::Select(c, nan_arm, arm) = self.insts[i as usize].op else { return Err(false) };
        if !self.rv_is_f32(v) {
            return Err(false);
        }
        let x = self.rv_nan_test(c).ok_or(false)?;
        let zero_bound = |v: V| self.float_bits(v).is_some_and(|bits| bits & 0x7FFF_FFFF == 0);
        let zeros = zeros_ordered();
        let (Some(of_nan), Some(tree)) = (self.rv_min_max(nan_arm, x, 6, zeros), self.rv_min_max(arm, x, 6, zeros)) else {
            if zeros {
                return Err(false);
            }
            // Told apart for the count: a tree that only a zero constant keeps from matching.
            let mut zero = false;
            let mut work = [V::Const(0); 64];
            work[0] = nan_arm;
            work[1] = arm;
            let mut len = 2usize;
            let mut budget = 64u32;
            while len > 0 && budget > 0 {
                len -= 1;
                budget -= 1;
                let cur = work[len];
                zero |= zero_bound(cur);
                if let Some((FMIN | FMAX, [a, b])) = self.rv_dx(cur, "dx.op.binary.f32") {
                    if len + 2 <= work.len() {
                        work[len] = *a;
                        work[len + 1] = *b;
                        len += 2;
                    }
                }
            }
            return Err(zero);
        };
        let variable = tree.variable().ok_or(false)?;
        let (lo, hi) = (tree.at(f32::NEG_INFINITY), tree.at(f32::INFINITY));
        if !(lo.is_finite() && hi.is_finite() && lo <= hi) || of_nan.at(f32::NAN).to_bits() != lo.to_bits() {
            return Err(false);
        }
        let mut points = vec![
            f32::NEG_INFINITY, f32::INFINITY, f32::MAX, f32::MIN, 0.0, -0.0, f32::MIN_POSITIVE, -f32::MIN_POSITIVE,
            f32::from_bits(1), f32::from_bits(0x8000_0001), 1.0, -1.0,
        ];
        let mut constants = Vec::new();
        tree.constants(&mut constants);
        for k in constants {
            // The floats next to a zero are among the points already.
            if k.is_finite() && k != 0.0 {
                points.extend([k, float_above(k), float_below(k)]);
            }
        }
        let clamp = |x: f32| host_min(host_max(x, lo), hi);
        points
            .iter()
            .all(|&p| tree.at(p).to_bits() == clamp(p).to_bits())
            .then_some((variable, lo, hi))
            .ok_or(false)
    }

    /// Rule 2: `select(isnan(x), ..min/max.., ..min/max..)` that is a clamp becomes
    /// `FMin(FMax(x, lo), hi)`.
    #[allow(dead_code)]
    pub(super) fn revert_clamp(&mut self) -> bool {
        if self.blocks.is_empty() || !self.func_ids.contains_key("dx.op.binary.f32") {
            return false;
        }
        let reached = self.reached();
        self.revert_clamp_in(&reached)
    }

    pub(super) fn revert_clamp_in(&mut self, reached: &[bool]) -> bool {
        let Some(&binary) = self.func_ids.get("dx.op.binary.f32") else { return false };
        let Some(f32t) = self.ty_f32 else { return false };
        if self.blocks.is_empty() {
            return false;
        }
        let mut plans: Vec<(usize, usize, u32, V, f32, f32)> = Vec::new();
        for (b, block) in self.blocks.iter().enumerate() {
            if !reached[b] {
                continue;
            }
            for (pos, &i) in block.body.iter().enumerate() {
                let inst = &self.insts[i as usize];
                if inst.ty != f32t || !matches!(inst.op, Op::Select(..)) {
                    continue;
                }
                match self.rv_clamp(V::Inst(i)) {
                    Ok((x, lo, hi)) => plans.push((b, pos, i, x, lo, hi)),
                    Err(true) => {
                        CLAMPS_ZERO_BOUND.fetch_add(1, std::sync::atomic::Ordering::Relaxed);
                    }
                    Err(false) => {}
                }
            }
        }
        if plans.is_empty() {
            return false;
        }
        let (max, min) = (self.i32(FMAX as u32), self.i32(FMIN as u32));
        for &(b, mut pos, i, x, lo, hi) in plans.iter().rev() {
            debug_assert_eq!(self.blocks[b].body[pos], i);
            let (lo, hi) = (self.f32(lo.to_bits()), self.f32(hi.to_bits()));
            let raised = self.rv_insert(b, &mut pos, f32t, Op::Call(binary, vec![max, x, lo]));
            self.insts[i as usize].op = Op::Call(binary, vec![min, raised, hi]);
            count(&CLAMPS);
        }
        true
    }

    /// The most 32-bit integer `v` can be whatever the inputs and whichever lanes run: the tighter
    /// of [`Self::proven_most_whatever_lane`] and [`Self::unsigned_max`].
    fn rv_most(&self, v: V) -> Option<u32> {
        if !self.rv_is_i32(v) {
            return None;
        }
        let by_kind = self.proven_most_whatever_lane(v);
        let by_range = u32::try_from(self.unsigned_max(v, 32, 8))
            .ok()
            .filter(|&most| most != u32::MAX);
        match (by_kind, by_range) {
            (Some(a), Some(b)) => Some(a.min(b)),
            (a, b) => a.or(b),
        }
    }

    /// Rule 3: a mask of a value's low bits (`Ubfe(width, 0, x)`, `(x << n) >> n` logical or
    /// arithmetic, or `x & (2^w - 1)`) is `x` where `x` is proven to fit, and `Ubfe` of a
    /// constant becomes a plain `and`.
    #[allow(dead_code)]
    pub(super) fn revert_mask(&mut self) -> bool {
        if self.blocks.is_empty() {
            return false;
        }
        let reached = self.reached();
        self.revert_mask_in(&reached)
    }

    pub(super) fn revert_mask_in(&mut self, reached: &[bool]) -> bool {
        if self.blocks.is_empty() {
            return false;
        }
        let tertiary = self.func_ids.get("dx.op.tertiary.i32").copied();
        let mut plans: Vec<(u32, V, u32, bool)> = Vec::new();
        for (b, block) in self.blocks.iter().enumerate() {
            if !reached[b] {
                continue;
            }
            for &i in &block.body {
                if !self.rv_is_i32(V::Inst(i)) {
                    continue;
                }
                match &self.insts[i as usize].op {
                    Op::Call(f, args) if Some(*f) == tertiary => {
                        let &[op, width, offset, x] = args.as_slice() else { continue };
                        if self.int_value(op) != Some(52) {
                            continue;
                        }
                        let (Some(width @ 1..=31), Some(0)) =
                            (self.int_value(width), self.int_value(offset))
                        else {
                            continue;
                        };
                        let mask = (1u32 << width) - 1;
                        if self.int_value(x).is_some() {
                            plans.push((i, x, mask, true));
                        } else if self.rv_most(x).is_some_and(|most| most <= mask) {
                            plans.push((i, x, mask, false));
                        }
                    }
                    &Op::Bin(op @ (Bin::LShr | Bin::AShr), t, n, _) => {
                        let Some((32, n)) = self.int_k(n) else { continue };
                        if !(1..32).contains(&n) {
                            continue;
                        }
                        let V::Inst(ti) = t else { continue };
                        let Op::Bin(Bin::Shl, x, by, _) = self.insts[ti as usize].op else {
                            continue;
                        };
                        if self.int_k(by) != Some((32, n)) {
                            continue;
                        }
                        let fits = if op == Bin::LShr {
                            u32::MAX >> n
                        } else {
                            u32::MAX >> (n + 1)
                        };
                        if self.rv_most(x).is_some_and(|most| most <= fits) {
                            plans.push((i, x, fits, false));
                        }
                    }
                    &Op::Bin(Bin::And, a, b, _) => {
                        let (x, mask) = match (self.int_k(a), self.int_k(b)) {
                            (None, Some((32, m))) => (a, m),
                            (Some((32, m)), None) => (b, m),
                            _ => continue,
                        };
                        if mask == 0 || mask >= u64::from(u32::MAX) || mask & (mask + 1) != 0 {
                            continue;
                        }
                        if self.rv_most(x).is_some_and(|most| u64::from(most) <= mask) {
                            plans.push((i, x, mask as u32, false));
                        }
                    }
                    _ => {}
                }
            }
        }
        if plans.is_empty() {
            return false;
        }
        let zero = self.i32(0);
        for &(i, x, mask, constant) in &plans {
            let counter = if constant { &MASKS_CONSTANT } else { &MASKS };
            count(counter);
            self.insts[i as usize].op = if constant {
                let mask = self.i32(mask);
                Op::Bin(Bin::And, x, mask, 0)
            } else {
                Op::Bin(Bin::Or, x, zero, 0)
            };
        }
        true
    }

    /// Sound unsigned upper bound for a raw-buffer byte offset `v`, without trusting inactive lanes
    /// (`WaveReadLaneAt`). Extends [`Self::proven_most_whatever_lane`] with the host `SLOT_SHIFTS`
    /// (`t253`) table invariant (`<= 0x80`, covering raw shifts `0|4|8|12` and `SHIFT_STRUCTURE`).
    fn rv_offset_max(&self, v: V) -> Option<u32> {
        self.rv_offset_max_depth(v, 8)
    }

    fn rv_offset_max_depth(&self, v: V, depth: u8) -> Option<u32> {
        if let Some(most) = self.proven_most_whatever_lane(v) {
            return Some(most);
        }
        if self.is_slot_shifts_val(v) {
            return Some(0x80);
        }
        let next = depth.checked_sub(1)?;
        let V::Inst(i) = v else { return None };
        match &self.insts[i as usize].op {
            Op::Bin(Bin::Add, a, b, _) => {
                self.rv_offset_max_depth(*a, next)?.checked_add(self.rv_offset_max_depth(*b, next)?)
            }
            Op::Bin(Bin::Or, a, b, _) => {
                let ma = self.rv_offset_max_depth(*a, next)?;
                let mb = self.rv_offset_max_depth(*b, next)?;
                let pa = self
                    .int_k(*a)
                    .map_or_else(|| u32::MAX.checked_shr(ma.leading_zeros()).unwrap_or(0), |(_, k)| k as u32);
                let pb = self
                    .int_k(*b)
                    .map_or_else(|| u32::MAX.checked_shr(mb.leading_zeros()).unwrap_or(0), |(_, k)| k as u32);
                Some(pa | pb)
            }
            Op::Select(_, a, b) => {
                Some(self.rv_offset_max_depth(*a, next)?.max(self.rv_offset_max_depth(*b, next)?))
            }
            Op::Call(_, args) if args.len() == 3 && self.int_sum(args[0]) == Some(40) => {
                match (self.rv_offset_max_depth(args[1], next), self.rv_offset_max_depth(args[2], next)) {
                    (Some(x), Some(y)) => Some(x.min(y)),
                    (x, y) => x.or(y),
                }
            }
            _ => None,
        }
    }

    /// Upper bound for `v` using `proven_most_whatever_lane`, optional dominating branch-guard
    /// upper-bound `facts`, and (when `allow_slot_shifts`) the host `SLOT_SHIFTS` (`t253 <= 0x80`)
    /// invariant. Never trusts inactive lanes (`WaveReadLaneAt`).
    fn rv_bound_with_facts(
        &self,
        v: V,
        facts: &HashMap<V, u32>,
        allow_slot_shifts: bool,
        depth: u8,
    ) -> Option<u32> {
        let lower = |x: Option<u32>, y: Option<u32>| match (x, y) {
            (Some(x), Some(y)) => Some(x.min(y)),
            (x, y) => x.or(y),
        };
        if let Some((bits, k)) = self.int_k(v) {
            return (bits <= 32).then_some(k as u32);
        }
        let mut best = facts.get(&v).copied();
        if allow_slot_shifts && self.is_slot_shifts_val(v) {
            best = lower(best, Some(0x80));
        }
        let V::Inst(i) = v else {
            return best;
        };
        let Some(bits) = self.int_bits(self.insts[i as usize].ty) else {
            return best;
        };
        if bits == 0 || bits > 32 {
            return best;
        }
        let ty_max = if bits == 32 { u32::MAX } else { (1u32 << bits) - 1 };
        let Some(next) = depth.checked_sub(1) else {
            return lower(best, self.proven_most_whatever_lane(v));
        };
        let amount = |x: V| self.int_k(x).filter(|&(b, _)| b <= 32).map(|(_, k)| (k as u32) & 31);
        let computed = match &self.insts[i as usize].op {
            Op::Bin(Bin::Add, a, b, _) => {
                let ma = self.rv_bound_with_facts(*a, facts, allow_slot_shifts, next);
                let mb = self.rv_bound_with_facts(*b, facts, allow_slot_shifts, next);
                ma.zip(mb).and_then(|(x, y)| x.checked_add(y).filter(|&s| s <= ty_max))
            }
            Op::Bin(Bin::Sub, a, b, _) => {
                if self.int_k(*b).is_some_and(|(kb, k)| kb <= 32 && k == 0) {
                    self.rv_bound_with_facts(*a, facts, allow_slot_shifts, next)
                } else if let Some((kb, ka)) = self.int_k(*a)
                    && kb <= 32
                    && self
                        .rv_bound_with_facts(*b, facts, allow_slot_shifts, next)
                        .is_some_and(|mb| mb <= ka as u32)
                {
                    Some((ka as u32).min(ty_max))
                } else {
                    None
                }
            }
            Op::Bin(Bin::Mul, a, b, _) => {
                let ma = self.rv_bound_with_facts(*a, facts, allow_slot_shifts, next);
                let mb = self.rv_bound_with_facts(*b, facts, allow_slot_shifts, next);
                ma.zip(mb).and_then(|(x, y)| x.checked_mul(y).filter(|&p| p <= ty_max))
            }
            Op::Bin(Bin::Shl, a, b, _) => {
                let ma = self.rv_bound_with_facts(*a, facts, allow_slot_shifts, next);
                let by = amount(*b);
                ma.zip(by).and_then(|(m, sh)| {
                    (m.leading_zeros() >= sh)
                        .then(|| m << sh)
                        .filter(|&s| s <= ty_max)
                })
            }
            Op::Bin(Bin::LShr, a, b, _) => {
                let ma = self
                    .rv_bound_with_facts(*a, facts, allow_slot_shifts, next)
                    .unwrap_or(ty_max);
                Some(ma >> amount(*b).unwrap_or(0))
            }
            Op::Bin(Bin::AShr, a, b, _) => {
                let sign_bit = 1u32 << (bits - 1);
                self.rv_bound_with_facts(*a, facts, allow_slot_shifts, next)
                    .filter(|&ma| ma < sign_bit)
                    .map(|ma| ma >> amount(*b).unwrap_or(0))
            }
            Op::Bin(Bin::And, a, b, _) => lower(
                self.rv_bound_with_facts(*a, facts, allow_slot_shifts, next),
                self.rv_bound_with_facts(*b, facts, allow_slot_shifts, next),
            ),
            Op::Bin(Bin::Or | Bin::Xor, a, b, _) => {
                let ma = self.rv_bound_with_facts(*a, facts, allow_slot_shifts, next);
                let mb = self.rv_bound_with_facts(*b, facts, allow_slot_shifts, next);
                ma.zip(mb).map(|(x, y)| {
                    let pa = self
                        .int_k(*a)
                        .filter(|&(kb, _)| kb <= 32)
                        .map_or_else(|| u32::MAX.checked_shr(x.leading_zeros()).unwrap_or(0), |(_, k)| k as u32);
                    let pb = self
                        .int_k(*b)
                        .filter(|&(kb, _)| kb <= 32)
                        .map_or_else(|| u32::MAX.checked_shr(y.leading_zeros()).unwrap_or(0), |(_, k)| k as u32);
                    (pa | pb).min(ty_max)
                })
            }
            Op::Bin(Bin::UDiv, a, b, _) => {
                let by = self
                    .int_k(*b)
                    .filter(|&(kb, k)| kb <= 32 && k as u32 != 0)
                    .map(|(_, k)| k as u32);
                by.map(|d| {
                    self.rv_bound_with_facts(*a, facts, allow_slot_shifts, next)
                        .unwrap_or(ty_max)
                        / d
                })
            }
            Op::Bin(Bin::URem, a, b, _) => {
                let by = self
                    .int_k(*b)
                    .filter(|&(kb, k)| kb <= 32 && k as u32 != 0)
                    .map(|(_, k)| k as u32);
                by.and_then(|d| {
                    lower(
                        self.rv_bound_with_facts(*a, facts, allow_slot_shifts, next),
                        Some(d - 1),
                    )
                })
            }
            Op::Cast(Cast::Bitcast, a) => {
                self.rv_bound_with_facts(*a, facts, allow_slot_shifts, next)
            }
            Op::Cast(Cast::ZExt, a) => {
                let from_bits = self.int_bits(self.type_of(*a));
                let ma = self.rv_bound_with_facts(*a, facts, allow_slot_shifts, next);
                lower(ma, from_bits.filter(|&fb| fb < 32).map(|fb| (1u32 << fb) - 1))
            }
            Op::Cast(Cast::Trunc, a) if bits < 32 => {
                let ma = self.rv_bound_with_facts(*a, facts, allow_slot_shifts, next);
                Some(ma.map_or(ty_max, |m| m.min(ty_max)))
            }
            Op::Select(_, a, b) => {
                let ma = self.rv_bound_with_facts(*a, facts, allow_slot_shifts, next);
                let mb = self.rv_bound_with_facts(*b, facts, allow_slot_shifts, next);
                ma.zip(mb).map(|(x, y)| x.max(y).min(ty_max))
            }
            Op::Call(_, args) if !args.is_empty() => match (self.int_sum(args[0]), args.as_slice()) {
                (Some(37), [_, a, b]) if bits == 32 => {
                    let ma = self
                        .rv_bound_with_facts(*a, facts, allow_slot_shifts, next)
                        .filter(|&m| m <= 0x7FFF_FFFF);
                    let mb = self
                        .rv_bound_with_facts(*b, facts, allow_slot_shifts, next)
                        .filter(|&m| m <= 0x7FFF_FFFF);
                    match (ma, mb) {
                        (Some(x), Some(y)) => Some(x.max(y)),
                        (Some(_), None) | (None, Some(_)) => Some(0x7FFF_FFFF),
                        (None, None) => None,
                    }
                }
                (Some(38), [_, a, b]) if bits == 32 => {
                    let ma = self
                        .rv_bound_with_facts(*a, facts, allow_slot_shifts, next)
                        .filter(|&m| m <= 0x7FFF_FFFF);
                    let mb = self
                        .rv_bound_with_facts(*b, facts, allow_slot_shifts, next)
                        .filter(|&m| m <= 0x7FFF_FFFF);
                    ma.zip(mb).map(|(x, y)| x.min(y))
                }
                (Some(39), [_, a, b]) => {
                    let ma = self.rv_bound_with_facts(*a, facts, allow_slot_shifts, next);
                    let mb = self.rv_bound_with_facts(*b, facts, allow_slot_shifts, next);
                    ma.zip(mb).map(|(x, y)| x.max(y))
                }
                (Some(40), [_, a, b]) => lower(
                    self.rv_bound_with_facts(*a, facts, allow_slot_shifts, next),
                    self.rv_bound_with_facts(*b, facts, allow_slot_shifts, next),
                ),
                (Some(49), [_, a, b, c]) => {
                    let ma = self.rv_bound_with_facts(*a, facts, allow_slot_shifts, next);
                    let mb = self.rv_bound_with_facts(*b, facts, allow_slot_shifts, next);
                    let mc = self.rv_bound_with_facts(*c, facts, allow_slot_shifts, next);
                    ma.zip(mb)
                        .and_then(|(x, y)| x.checked_mul(y))
                        .zip(mc)
                        .and_then(|(p, z)| p.checked_add(z))
                }
                (Some(52), [_, width, offset, val]) => {
                    let wb = amount(*width).map(|w| u32::MAX.checked_shr(32 - w).unwrap_or(0));
                    let vb = self
                        .rv_bound_with_facts(*val, facts, allow_slot_shifts, next)
                        .map(|m| match amount(*offset) {
                            Some(off) => m >> off,
                            None => m,
                        });
                    lower(wb, vb)
                }
                // `WaveReadLaneFirst` (118) always reads an active lane; NEVER `WaveReadLaneAt` (117).
                (Some(118), [_, x]) => self.rv_bound_with_facts(*x, facts, allow_slot_shifts, next),
                _ => self.proven_most_whatever_lane(v),
            },
            _ => self.proven_most_whatever_lane(v),
        };
        lower(best, computed)
    }

    /// Collects provable unsigned upper-bound facts guaranteed on the single-predecessor branch
    /// edge `parent -> child` (where `parent` ends in `CondBr(cond, t, f)` and `t != f`).
    fn collect_edge_upper_facts(&self, cond: V, holds: bool, facts: &mut HashMap<V, u32>) {
        fn invert_icmp(p: u8) -> Option<u8> {
            match p {
                pred::EQ => Some(pred::NE),
                pred::NE => Some(pred::EQ),
                pred::IULT => Some(pred::IUGE),
                pred::IUGE => Some(pred::IULT),
                pred::IULE => Some(pred::IUGT),
                pred::IUGT => Some(pred::IULE),
                pred::SLT => Some(pred::SGE),
                pred::SGE => Some(pred::SLT),
                pred::SLE => Some(pred::SGT),
                pred::SGT => Some(pred::SLE),
                _ => None,
            }
        }
        fn gather_leaves(m: &Module, v: V, holds: bool, depth: u8, out: &mut Vec<(u8, V, V)>) {
            let Some(next) = depth.checked_sub(1) else { return };
            let V::Inst(i) = v else { return };
            match m.insts[i as usize].op {
                Op::Bin(Bin::And, a, b, _) if holds => {
                    gather_leaves(m, a, true, next, out);
                    gather_leaves(m, b, true, next, out);
                }
                Op::Bin(Bin::Or, a, b, _) if !holds => {
                    gather_leaves(m, a, false, next, out);
                    gather_leaves(m, b, false, next, out);
                }
                Op::Bin(Bin::Xor, a, b, _) => {
                    if m.int_k(a) == Some((1, 1)) {
                        gather_leaves(m, b, !holds, next, out);
                    } else if m.int_k(b) == Some((1, 1)) {
                        gather_leaves(m, a, !holds, next, out);
                    }
                }
                Op::Cmp(p, a, b) => {
                    if let Some(ep) = if holds { Some(p) } else { invert_icmp(p) } {
                        out.push((ep, a, b));
                    }
                }
                _ => {}
            }
        }
        let mut leaves = Vec::new();
        gather_leaves(self, cond, holds, 4, &mut leaves);
        if leaves.is_empty() {
            return;
        }
        let record = |m: &Module, facts: &mut HashMap<V, u32>, target: V, bound: u32| {
            if matches!(target, V::Inst(_))
                && m.int_bits(m.type_of(target)).is_some_and(|b| b > 0 && b <= 32)
            {
                facts
                    .entry(target)
                    .and_modify(|e| *e = (*e).min(bound))
                    .or_insert(bound);
            }
        };
        // Two passes handle `i < K && i >= 0` in either operand order.
        for _ in 0..2 {
            for &(p, lhs, rhs) in &leaves {
                let upper = |facts: &HashMap<V, u32>, v: V| -> Option<u32> {
                    self.rv_bound_with_facts(v, facts, false, 4)
                };
                match p {
                    pred::IULT => {
                        if let Some(m) = upper(facts, rhs) {
                            record(self, facts, lhs, m.saturating_sub(1));
                        }
                    }
                    pred::IULE => {
                        if let Some(m) = upper(facts, rhs) {
                            record(self, facts, lhs, m);
                        }
                    }
                    pred::IUGT => {
                        if let Some(m) = upper(facts, lhs) {
                            record(self, facts, rhs, m.saturating_sub(1));
                        }
                    }
                    pred::IUGE => {
                        if let Some(m) = upper(facts, lhs) {
                            record(self, facts, rhs, m);
                        }
                    }
                    pred::EQ => {
                        let mr = upper(facts, rhs);
                        let ml = upper(facts, lhs);
                        if let Some(m) = mr {
                            record(self, facts, lhs, m);
                        }
                        if let Some(m) = ml {
                            record(self, facts, rhs, m);
                        }
                    }
                    pred::SGE => {
                        if self.int_bits(self.type_of(lhs)) == Some(32) {
                            if self.int_k(rhs) == Some((32, 0)) {
                                record(self, facts, lhs, 0x7FFF_FFFF);
                            } else if let Some(ml) = upper(facts, lhs)
                                && ml <= 0x7FFF_FFFF
                                && let Some(mr) = upper(facts, rhs)
                                && mr <= 0x7FFF_FFFF
                            {
                                record(self, facts, rhs, ml);
                            }
                        }
                    }
                    pred::SGT => {
                        if self.int_bits(self.type_of(lhs)) == Some(32) {
                            if self.int_k(rhs) == Some((32, 0xFFFF_FFFF)) {
                                record(self, facts, lhs, 0x7FFF_FFFF);
                            } else if let Some(ml) = upper(facts, lhs)
                                && ml <= 0x7FFF_FFFF
                                && let Some(mr) = upper(facts, rhs)
                                && mr <= 0x7FFF_FFFF
                            {
                                record(self, facts, rhs, ml.saturating_sub(1));
                            }
                        }
                    }
                    pred::SLE => {
                        if self.int_bits(self.type_of(lhs)) == Some(32) {
                            if self.int_k(lhs) == Some((32, 0)) {
                                record(self, facts, rhs, 0x7FFF_FFFF);
                            } else if let Some(ml) = upper(facts, lhs)
                                && ml <= 0x7FFF_FFFF
                                && let Some(mr) = upper(facts, rhs)
                                && mr <= 0x7FFF_FFFF
                            {
                                record(self, facts, lhs, mr);
                            }
                        }
                    }
                    pred::SLT => {
                        if self.int_bits(self.type_of(lhs)) == Some(32) {
                            if self.int_k(lhs) == Some((32, 0xFFFF_FFFF)) {
                                record(self, facts, rhs, 0x7FFF_FFFF);
                            } else if let Some(ml) = upper(facts, lhs)
                                && ml <= 0x7FFF_FFFF
                                && let Some(mr) = upper(facts, rhs)
                                && mr <= 0x7FFF_FFFF
                            {
                                record(self, facts, lhs, mr.saturating_sub(1));
                            }
                        }
                    }
                    _ => {}
                }
            }
        }
    }

    /// Collects dominating single-predecessor branch upper-bound facts active at reachable block `b`.
    fn dom_upper_facts_for(&self, tree: &Tree, b: usize) -> HashMap<V, u32> {
        let mut chain = Vec::new();
        let mut cur = b;
        while cur != 0 {
            let p = tree.idom[cur];
            if p == usize::MAX || p == cur {
                break;
            }
            if tree.preds[cur].len() == 1 && tree.preds[cur][0] == p {
                chain.push((p, cur));
            }
            cur = p;
        }
        let mut facts = HashMap::default();
        for &(parent, child) in chain.iter().rev() {
            if let Some(Term::CondBr(cond, t, f)) = self.blocks[parent].term
                && t != f
            {
                if child == t {
                    self.collect_edge_upper_facts(cond, true, &mut facts);
                } else if child == f {
                    self.collect_edge_upper_facts(cond, false, &mut facts);
                }
            }
        }
        facts
    }

    /// Rule 5: `UMin(x, K)` is `x` where `x` is proven to be at most `K`.
    pub(super) fn revert_bound(&mut self) -> bool {
        self.revert_bound_with_tree(None)
    }

    pub(super) fn revert_bound_with_tree(&mut self, cached_tree: Option<&Tree>) -> bool {
        let Some(&binary) = self.func_ids.get("dx.op.binary.i32") else { return false };
        if self.blocks.is_empty() {
            return false;
        }
        let mut reached_buf = Vec::new();
        let reached: &[bool] = if let Some(t) = cached_tree {
            reached_buf.extend(t.rpo.iter().map(|&r| r != usize::MAX));
            &reached_buf
        } else {
            reached_buf = self.reached();
            &reached_buf
        };
        let mut plans: Vec<(u32, V)> = Vec::new();
        let mut pending: Vec<(usize, u32, V, u32)> = Vec::new();
        for (b, block) in self.blocks.iter().enumerate() {
            if !reached[b] {
                continue;
            }
            for &i in &block.body {
                let Op::Call(f, args) = &self.insts[i as usize].op else { continue };
                if *f != binary {
                    continue;
                }
                let &[op, l, r] = args.as_slice() else { continue };
                if self.int_value(op) != Some(UMIN) {
                    continue;
                }
                let (x, k) = match (self.int_value(l), self.int_value(r)) {
                    (None, Some(k)) => (l, k as u32),
                    (Some(k), None) => (r, k as u32),
                    _ => continue,
                };
                let proven = self.proven_most_whatever_lane(x).is_some_and(|most| most <= k)
                    || (k >= 0x07FF_FFFF && self.rv_offset_max(x).is_some_and(|most| most <= k));
                if proven {
                    plans.push((i, x));
                } else if self.blocks.len() > 1 {
                    pending.push((b, i, x, k));
                }
            }
        }
        if !pending.is_empty() {
            let owned_tree;
            let tree = match cached_tree {
                Some(t) => t,
                None => {
                    owned_tree = self.dominator_tree();
                    &owned_tree
                }
            };
            let mut cur_block = usize::MAX;
            let mut facts = HashMap::default();
            for (b, i, x, k) in pending {
                if b != cur_block {
                    cur_block = b;
                    facts = self.dom_upper_facts_for(tree, b);
                }
                if !facts.is_empty()
                    && self
                        .rv_bound_with_facts(x, &facts, k >= 0x07FF_FFFF, 8)
                        .is_some_and(|most| most <= k)
                {
                    plans.push((i, x));
                }
            }
        }
        if plans.is_empty() {
            return false;
        }
        let zero = self.i32(0);
        for &(i, x) in &plans {
            self.insts[i as usize].op = Op::Bin(Bin::Or, x, zero, 0);
            count(&BOUNDS);
        }
        true
    }

    /// [`PC_NO_OFFSET_BOUND`] (strictly opt-in lab A/B only): every `UMin(x, K)` with one of the
    /// translator's offset limits for `K` is `x`, proven or not.
    pub(super) fn pc_drop_offset_bounds(&mut self) -> bool {
        let Some(&binary) = self.func_ids.get("dx.op.binary.i32") else { return false };
        if self.blocks.is_empty() {
            return false;
        }
        let mut plans: Vec<(u32, V)> = Vec::new();
        for block in &self.blocks {
            for &i in &block.body {
                let Op::Call(f, args) = &self.insts[i as usize].op else { continue };
                if *f != binary {
                    continue;
                }
                let &[op, l, r] = args.as_slice() else { continue };
                if self.int_value(op) != Some(UMIN) {
                    continue;
                }
                let (x, k) = match (self.int_value(l), self.int_value(r)) {
                    (None, Some(k)) => (l, k as u32),
                    (Some(k), None) => (r, k as u32),
                    _ => continue,
                };
                if matches!(k, 0x7fff_ffc0 | 0x7fff_0000 | 0x07ff_ffff) {
                    plans.push((i, x));
                }
            }
        }
        if plans.is_empty() {
            return false;
        }
        let replace: HashMap<V, V> = plans.iter().map(|&(i, x)| (V::Inst(i), x)).collect();
        for _ in &plans {
            count(&PC_BOUNDS_DROPPED);
        }
        let resolve = |mut v: V| {
            for _ in 0..8 {
                match replace.get(&v) {
                    Some(&to) if to != v => v = to,
                    _ => break,
                }
            }
            v
        };
        for b in 0..self.blocks.len() {
            if let Some(Term::CondBr(c, t, f)) = self.blocks[b].term {
                self.blocks[b].term = Some(Term::CondBr(resolve(c), t, f));
            }
            for at in 0..self.blocks[b].phis.len() + self.blocks[b].body.len() {
                let phis = self.blocks[b].phis.len();
                let i = if at < phis { self.blocks[b].phis[at] } else { self.blocks[b].body[at - phis] };
                map_operands(&mut self.insts[i as usize].op, resolve);
            }
        }
        true
    }

    /// `v` as a sum: its non-constant terms into `terms`, the constants into `k`. Flattens `Add`
    /// and disjoint-low-bit `Or` (`x | c == x + c` when `even_low_bits(x) >= 32 - c.leading_zeros()`).
    fn pc_addr_sum(&self, v: V, depth: u8, terms: &mut Vec<V>, k: &mut u32) {
        if let Some((32, c)) = self.int_k(v) {
            *k = k.wrapping_add(c as u32);
            return;
        }
        if depth > 0
            && let V::Inst(i) = v
        {
            match self.insts[i as usize].op {
                Op::Bin(Bin::Add, a, b, _) => {
                    self.pc_addr_sum(a, depth - 1, terms, k);
                    self.pc_addr_sum(b, depth - 1, terms, k);
                    return;
                }
                Op::Bin(Bin::Or, a, b, _) => {
                    let split = match (self.int_k(a), self.int_k(b)) {
                        (None, Some((32, c))) => Some((a, c as u32)),
                        (Some((32, c)), None) => Some((b, c as u32)),
                        _ => None,
                    };
                    if let Some((x, c)) = split
                        && (c == 0 || self.even_low_bits(x, 6) >= 32 - c.leading_zeros())
                    {
                        self.pc_addr_sum(x, depth - 1, terms, k);
                        *k = k.wrapping_add(c);
                        return;
                    }
                }
                _ => {}
            }
        }
        terms.push(v);
    }

    /// Rule 6 ([`GUARDED_JOIN_READS`]): mathematically proven raw-buffer SRV read coalescing.
    pub(super) fn revert_join_reads(&mut self) -> bool {
        self.join_raw_reads(true)
    }

    /// [`PC_JOIN_READS`] (strictly opt-in lab A/B only): unproven raw-buffer SRV read coalescing.
    pub(super) fn pc_join_reads(&mut self) -> bool {
        self.join_raw_reads(false)
    }

    /// Coalesces neighbouring raw-buffer SRV loads (`align == 4`, `element == undef`,
    /// `rawBufferLoad.{f32,i32}`, same write-free block region / handle / func / address-sum,
    /// span <= 16 bytes, 4-byte aligned). When `guarded` is `true`, EVERY joined span must be
    /// mathematically proven non-wrapping in 32-bit unsigned arithmetic without trusting inactive
    /// lanes (`WaveReadLaneAt`).
    fn join_raw_reads(&mut self, guarded: bool) -> bool {
        if self.blocks.is_empty() {
            return false;
        }
        let has_raw_load = self.func_ids.contains_key("dx.op.rawBufferLoad.f32")
            || self.func_ids.contains_key("dx.op.rawBufferLoad.i32");
        if !has_raw_load {
            return false;
        }
        let reached = self.reached();
        let effects = self.effects();
        // Per instruction: 0 = unused, 1..=4 = highest extracted word+1 (only Extract(_, 0..=3)),
        // 0xFF = used whole or lane >= 4 (cannot renumber words).
        let mut max_word = vec![0u8; self.insts.len()];
        for block in &self.blocks {
            for &p in &block.phis {
                for_each_operand(&self.insts[p as usize].op, |v| {
                    if let V::Inst(src) = v {
                        max_word[src as usize] = 0xFF;
                    }
                });
            }
            for &i in &block.body {
                if let Op::Extract(V::Inst(src), w) = self.insts[i as usize].op {
                    let cur = &mut max_word[src as usize];
                    if w <= 3 {
                        if *cur != 0xFF {
                            *cur = (*cur).max(w as u8 + 1);
                        }
                    } else {
                        *cur = 0xFF;
                    }
                    continue;
                }
                for_each_operand(&self.insts[i as usize].op, |v| {
                    if let V::Inst(src) = v {
                        max_word[src as usize] = 0xFF;
                    }
                });
            }
            if let Some(Term::CondBr(V::Inst(c), ..)) = block.term {
                max_word[c as usize] = 0xFF;
            }
        }
        struct Read {
            pos: usize,
            inst: u32,
            k: i32,
            width: u32,
            addr: V,
        }
        let i32_ty = self.int(32);
        let counter = if guarded { &GUARDED_READS_JOINED } else { &PC_READS_JOINED };
        // (read, word) -> (joined read, word).
        let mut words_of: HashMap<(u32, u32), (u32, u32)> = HashMap::default();
        let mut dom_tree: Option<Tree> = None;
        for b in 0..self.blocks.len() {
            if !reached[b] || self.blocks[b].body.len() < 2 {
                continue;
            }
            let mut region = 0u32;
            let mut order: Vec<(u32, V, u32, Vec<V>)> = Vec::new();
            let mut groups: HashMap<(u32, V, u32, Vec<V>), Vec<Read>> = HashMap::default();
            for (pos, &i) in self.blocks[b].body.iter().enumerate() {
                if self.has_effect(&effects, i) {
                    region += 1;
                    continue;
                }
                let mw = max_word[i as usize];
                if mw == 0 || mw == 0xFF {
                    continue;
                }
                let Some((f, args, _)) = self.raw_srv_load(i) else { continue };
                if !matches!(
                    self.funcs[f as usize].name.as_str(),
                    "dx.op.rawBufferLoad.f32" | "dx.op.rawBufferLoad.i32"
                ) {
                    continue;
                }
                let &[opcode, handle, index, element, mask, align] = args else { continue };
                if self.int_k(opcode) != Some((32, 139))
                    || !matches!(element, V::Const(c) if matches!(self.consts[c as usize].1, Const::Undef))
                    || self.int_k(align) != Some((32, 4))
                {
                    continue;
                }
                let width = match self.int_k(mask) {
                    Some((8, 1)) => 1u32,
                    Some((8, 3)) => 2,
                    Some((8, 7)) => 3,
                    _ => continue,
                };
                if u32::from(mw) > width {
                    continue;
                }
                let (mut terms, mut k) = (Vec::new(), 0u32);
                self.pc_addr_sum(index, 6, &mut terms, &mut k);
                terms.sort_unstable();
                let key = (region, handle, f, terms);
                let read = Read { pos, inst: i, k: k as i32, width, addr: index };
                match groups.get_mut(&key) {
                    Some(list) => list.push(read),
                    None => {
                        order.push(key.clone());
                        groups.insert(key, vec![read]);
                    }
                }
            }
            if !groups.values().any(|list| list.len() >= 2) {
                continue;
            }
            let body_len = self.blocks[b].body.len();
            let mut removed = vec![false; body_len];
            let mut inserted: Vec<(usize, u32)> = Vec::new();
            let mut pos_in_block: Option<HashMap<u32, usize>> = None;
            let mut block_facts: Option<HashMap<V, u32>> = None;
            for key in order {
                let Some(mut reads) = groups.remove(&key) else { continue };
                if reads.len() < 2 {
                    continue;
                }
                let (_, _, _, ref terms) = key;
                let mut terms_sum_max: Option<u64> = if guarded {
                    terms.iter().try_fold(0u64, |acc, &t| {
                        let m = self.rv_offset_max(t)?;
                        acc.checked_add(u64::from(m))
                    })
                } else {
                    None
                };
                if guarded && terms_sum_max.is_none() && self.blocks.len() > 1 {
                    let facts = block_facts.get_or_insert_with(|| {
                        let tree = dom_tree.get_or_insert_with(|| self.dominator_tree());
                        self.dom_upper_facts_for(tree, b)
                    });
                    if !facts.is_empty() {
                        terms_sum_max = terms.iter().try_fold(0u64, |acc, &t| {
                            let m = self.rv_bound_with_facts(t, facts, true, 8)?;
                            acc.checked_add(u64::from(m))
                        });
                    }
                }
                let terms_tz: u32 = if guarded {
                    if terms.is_empty() {
                        32
                    } else {
                        terms.iter().map(|&t| self.even_low_bits(t, 8)).min().unwrap_or(0)
                    }
                } else {
                    0
                };
                reads.sort_by_key(|r| (r.k, std::cmp::Reverse(r.width), r.pos));
                let mut used = vec![false; reads.len()];
                for first in 0..reads.len() {
                    if used[first] {
                        continue;
                    }
                    let start = i64::from(reads[first].k);
                    let first_end = start + 4 * i64::from(reads[first].width);
                    let mut end = first_end;
                    let mut start_max = if guarded {
                        self.rv_offset_max(reads[first].addr)
                    } else {
                        None
                    };
                    if guarded && start_max.is_none() && self.blocks.len() > 1 {
                        let facts = block_facts.get_or_insert_with(|| {
                            let tree = dom_tree.get_or_insert_with(|| self.dominator_tree());
                            self.dom_upper_facts_for(tree, b)
                        });
                        if !facts.is_empty() {
                            start_max = self.rv_bound_with_facts(reads[first].addr, facts, true, 8);
                        }
                    }
                    let non_wrapping = |new_from: i64, new_end: i64| -> bool {
                        if !guarded {
                            return true;
                        }
                        if new_from == start && new_end <= first_end {
                            return true;
                        }
                        let bytes = (new_end - start) as u64;
                        if start_max.is_some_and(|m| u64::from(m) + bytes <= (1u64 << 32)) {
                            return true;
                        }
                        if start >= 0
                            && terms_sum_max.is_some_and(|sm| {
                                sm.checked_add(start as u64)
                                    .is_some_and(|m| m + bytes <= (1u64 << 32))
                            })
                        {
                            return true;
                        }
                        if terms_tz >= 32 {
                            u64::from(start as u32) + bytes <= (1u64 << 32)
                        } else if terms_tz >= 3 {
                            let align = 1u64 << terms_tz;
                            let rem = u64::from((start as u32) & ((1u32 << terms_tz) - 1));
                            rem + bytes <= align
                        } else {
                            false
                        }
                    };
                    let mut run = vec![first];
                    for next in first + 1..reads.len() {
                        if used[next] {
                            continue;
                        }
                        let from = i64::from(reads[next].k);
                        let to = from + 4 * i64::from(reads[next].width);
                        if from > end + 4 {
                            break;
                        }
                        if (from - start) % 4 != 0 || to - start > 16 {
                            continue;
                        }
                        let new_end = end.max(to);
                        if !non_wrapping(from, new_end) {
                            continue;
                        }
                        end = new_end;
                        run.push(next);
                    }
                    if run.len() < 2 {
                        continue;
                    }
                    let words = ((end - start) / 4) as u32;
                    let anchor = *run.iter().min_by_key(|&&r| reads[r].pos).expect("a run has reads");
                    let (anchor_inst, anchor_pos, anchor_k, anchor_addr) =
                        (reads[anchor].inst, reads[anchor].pos, i64::from(reads[anchor].k), reads[anchor].addr);
                    let addr = if anchor_k == start {
                        anchor_addr
                    } else {
                        let map = pos_in_block.get_or_insert_with(|| {
                            self.blocks[b]
                                .body
                                .iter()
                                .enumerate()
                                .map(|(p, &id)| (id, p))
                                .collect()
                        });
                        let dom_start = run.iter().find_map(|&r| {
                            if i64::from(reads[r].k) != start {
                                return None;
                            }
                            let a = reads[r].addr;
                            let ok = match a {
                                V::Inst(id) => map.get(&id).is_none_or(|&p| p < anchor_pos),
                                _ => true,
                            };
                            ok.then_some(a)
                        });
                        if let Some(a) = dom_start {
                            a
                        } else {
                            let back = self.i32((start - anchor_k) as i32 as u32);
                            let id = self.insts.len() as u32;
                            self.insts.push(Inst { ty: i32_ty, op: Op::Bin(Bin::Add, anchor_addr, back, 0) });
                            inserted.push((anchor_pos, id));
                            V::Inst(id)
                        }
                    };
                    let mask = self.i8(((1u32 << words) - 1) as u8);
                    if let Op::Call(_, args) = &mut self.insts[anchor_inst as usize].op {
                        args[2] = addr;
                        args[4] = mask;
                    }
                    for &r in &run {
                        used[r] = true;
                        let read = &reads[r];
                        let word0 = ((i64::from(read.k) - start) / 4) as u32;
                        if read.inst != anchor_inst {
                            removed[read.pos] = true;
                            count(counter);
                        }
                        for w in 0..read.width {
                            if read.inst != anchor_inst || word0 != 0 {
                                words_of.insert((read.inst, w), (anchor_inst, word0 + w));
                            }
                        }
                    }
                }
            }
            if inserted.is_empty() && !removed.iter().any(|&r| r) {
                continue;
            }
            inserted.sort_by_key(|&(pos, _)| pos);
            let old = std::mem::take(&mut self.blocks[b].body);
            let mut body = Vec::with_capacity(old.len() + inserted.len());
            let mut next = inserted.into_iter().peekable();
            for (pos, i) in old.into_iter().enumerate() {
                while let Some(&(at, id)) = next.peek()
                    && at == pos
                {
                    body.push(id);
                    next.next();
                }
                if !removed[pos] {
                    body.push(i);
                }
            }
            self.blocks[b].body = body;
        }
        if words_of.is_empty() {
            return false;
        }
        for inst in &mut self.insts {
            if let Op::Extract(V::Inst(src), w) = inst.op
                && let Some(&(to, word)) = words_of.get(&(src, w))
            {
                inst.op = Op::Extract(V::Inst(to), word);
            }
        }
        true
    }

    /// Whether instruction `i` computes the same from the same operands whenever and for whichever lanes
    /// it runs, and changes nothing: arithmetic, and reads through the `dx.op` calls that only read.
    /// Not group memory (another thread may write it between two passes), not anything that looks at
    /// other lanes.
    fn rv_repeatable(&self, i: u32) -> bool {
        match &self.insts[i as usize].op {
            Op::Bin(..) | Op::Cast(..) | Op::Cmp(..) | Op::Select(..) | Op::Extract(..) => true,
            Op::Call(f, args) => {
                let Some(func) = self.funcs.get(*f as usize) else { return false };
                // The derivatives (unary 83 to 86) are declared like arithmetic and read the neighbouring lanes.
                let derivative = func.name.starts_with("dx.op.unary.")
                    && !matches!(args.first().and_then(|&code| self.int_value(code)), Some(code) if !(83..=86).contains(&code));
                let lanes = func.name.starts_with("dx.op.wave") || func.name.starts_with("dx.op.quad");
                !derivative && !lanes && matches!(effect(func), Effect::Pure | Effect::Reads)
            }
            _ => false,
        }
    }

    /// The waterfall loop that is block `l`, if it is one that a single pass replaces exactly:
    /// `(first-lane read, value, exit block, carried values)`.
    ///
    /// The shape (AMD's `SIInsertWaterfall.cpp`, and upstream LLVM's loop for a per-lane operand of an
    /// instruction that wants it the same for the whole wave), as the lifter writes it: one block that
    /// loops to itself; `r = WaveReadLaneFirst(v)`; the lanes where `r == v` leave, the others go round
    /// again. Every value the loop carries is `select(r == v, new, old)`: a lane keeps what it came in
    /// with until its own pass. So for each lane the only pass that counts is the one it leaves in,
    /// where `r` is its own `v` and every carried value is still the one from before the loop. Running
    /// the body once with `r := v` gives every lane exactly those values, provided the body is
    /// [`Self::rv_repeatable`] (then a pass a lane does not leave in has no effect at all).
    ///
    /// A reverted waterfall over some lanes inside the body ([`Self::rv_guarded_reads`] with this
    /// loop's `r == v` for a guard) does not stand in the way: its `select(r == v, own, fallback)` is
    /// `own` in a lane's own pass, and that is all the one pass keeps of it.
    #[allow(clippy::type_complexity)]
    fn rv_waterfall(&self, l: usize, preds: &[Vec<usize>]) -> Result<(u32, V, usize, Vec<(V, V)>, Vec<u32>), bool> {
        let block = &self.blocks[l];
        let Some(Term::CondBr(V::Inst(c), exit, again)) = block.term else { return Err(false) };
        if again != l || exit == l || !block.body.contains(&c) {
            return Err(false);
        }
        let Op::Cmp(pred::EQ, a, b) = self.insts[c as usize].op else { return Err(false) };
        let first_lane = |r: V, v: V| -> Option<u32> {
            let V::Inst(ri) = r else { return None };
            let (118, [of]) = self.rv_dx(r, "dx.op.waveReadLaneFirst.i32")? else { return None };
            (*of == v && block.body.contains(&ri)).then_some(ri)
        };
        let Some((r, v)) = first_lane(a, b).map(|r| (r, b)).or_else(|| first_lane(b, a).map(|r| (r, a))) else {
            return Err(false);
        };
        // From here on it is a waterfall; what follows decides whether one pass replaces it.
        let inside = |x: V| matches!(x, V::Inst(i) if block.body.contains(&i) || block.phis.contains(&i));
        if self.pixel || inside(v) || preds[l].len() != 2 || !preds[l].contains(&l) {
            return Err(true);
        }
        let mut carried = Vec::new();
        for &p in &block.phis {
            let Op::Phi(incoming) = &self.insts[p as usize].op else { return Err(true) };
            let (mut before, mut back) = (None, None);
            for &(value, from) in incoming {
                if from == l {
                    back = Some(value);
                } else {
                    before = Some(value);
                }
            }
            let (Some(before), Some(back), 2) = (before, back, incoming.len()) else { return Err(true) };
            carried.push((V::Inst(p), before));
            if back == V::Inst(p) {
                continue;
            }
            // select(r == v, new, old): the lane's own pass gives `new`.
            let V::Inst(s) = back else { return Err(true) };
            match self.insts[s as usize].op {
                Op::Select(V::Inst(sc), new, old) if sc == c && old == V::Inst(p) && block.body.contains(&s) => {
                    carried.push((back, new));
                }
                _ => return Err(true),
            }
        }
        let Some((owns, fallbacks, _)) = self.rv_guarded_reads(l, None, |g| g == V::Inst(c)) else { return Err(true) };
        let repeatable = block.body.iter().all(|&i| i == r || fallbacks.contains(&i) || self.rv_repeatable(i));
        if repeatable && !fallbacks.contains(&r) { Ok((r, v, exit, carried, owns.into_iter().collect())) } else { Err(true) }
    }

    /// The instructions that make `any` "a lane where `of` holds is running" and `lane` "the lowest
    /// such lane" from `WaveActiveBallot(of)`, as the lifter writes them (`first_lane` in `lower.rs`):
    /// from the ballot's first word alone where the host's waves have at most 32 lanes (the second
    /// word is folded away then), else from its first two. `None` where they are not that.
    fn rv_lowest_lane(&self, any: V, lane: V, of: V) -> Option<Vec<u32>> {
        // Word `n` of the ballot: the extract and the ballot.
        let word = |w: V, n: u32| -> Option<[u32; 2]> {
            let V::Inst(wi) = w else { return None };
            let Op::Extract(ballot, k) = self.insts[wi as usize].op else { return None };
            let V::Inst(bi) = ballot else { return None };
            let over = matches!(self.rv_dx(ballot, "dx.op.waveActiveBallot"), Some((116, [x])) if *x == of);
            (k == n && over).then_some([wi, bi])
        };
        // The ballot word `c` tests for a lane: `word != 0`.
        let some_in = |c: V| -> Option<(u32, V)> {
            let V::Inst(ci) = c else { return None };
            match self.insts[ci as usize].op {
                Op::Cmp(pred::NE, w, zero) if self.int_value(zero) == Some(0) => Some((ci, w)),
                _ => None,
            }
        };
        let lowest_in = |x: V, w: V| -> Option<u32> {
            let V::Inst(xi) = x else { return None };
            matches!(self.rv_dx(x, "dx.op.unaryBits.i32"), Some((32, [y])) if *y == w).then_some(xi)
        };
        if let Some((any_i, lo)) = some_in(any) {
            let [word_i, ballot_i] = word(lo, 0)?;
            return Some(vec![any_i, word_i, ballot_i, lowest_in(lane, lo)?]);
        }
        let V::Inst(any_i) = any else { return None };
        let Op::Bin(Bin::Or, in_lo, in_hi, _) = self.insts[any_i as usize].op else { return None };
        let ((lo_i, lo), (hi_i, hi)) = (some_in(in_lo)?, some_in(in_hi)?);
        let V::Inst(lane_i) = lane else { return None };
        let Op::Select(c, low, high) = self.insts[lane_i as usize].op else { return None };
        let V::Inst(high_i) = high else { return None };
        let Op::Bin(Bin::Add, x, y, _) = self.insts[high_i as usize].op else { return None };
        let high_of = match (self.int_value(x), self.int_value(y)) {
            (Some(32), None) => y,
            (None, Some(32)) => x,
            _ => return None,
        };
        if c != in_lo {
            return None;
        }
        let ([w0, b0], [w1, b1]) = (word(lo, 0)?, word(hi, 1)?);
        Some(vec![any_i, lo_i, hi_i, lane_i, high_i, w0, b0, w1, b1, lowest_in(low, lo)?, lowest_in(high_of, hi)?])
    }

    /// `p` as "what `x` is in the lowest lane where `of` holds, and in the wave's first lane where it
    /// holds in none": `select(any, WaveReadLaneAt(x, select(any, lowest lane, _)), WaveReadLaneFirst(x))`.
    /// `(x, the instructions it is made of, p among them)`.
    fn rv_first_lane_read(&self, p: V, of: V) -> Option<(V, Vec<u32>)> {
        let V::Inst(pi) = p else { return None };
        let Op::Select(any, at, first) = self.insts[pi as usize].op else { return None };
        let (V::Inst(at_i), V::Inst(first_i)) = (at, first) else { return None };
        let (117, [read, lane]) = self.rv_dx(at, "dx.op.waveReadLaneAt.i32")? else { return None };
        let V::Inst(lane_i) = *lane else { return None };
        let Op::Select(lane_any, lane_first, _) = self.insts[lane_i as usize].op else { return None };
        let (118, [first_of]) = self.rv_dx(first, "dx.op.waveReadLaneFirst.i32")? else { return None };
        if read != first_of || lane_any != any {
            return None;
        }
        let mut made_of = self.rv_lowest_lane(any, lane_first, of)?;
        made_of.extend([pi, at_i, first_i, lane_i]);
        Some((*read, made_of))
    }

    /// What reverting a waterfall over some lanes leaves in block `l`, for the loop around it: each
    /// `select(guard, own, f)` with `f` the [`Self::rv_first_lane_read`] of a value over a guard
    /// `is_guard` accepts (a lane where the guard holds has its own value, another the one of the
    /// first lane where it holds). `(the selects, the instructions of their reads, the values read)`;
    /// `None` where an instruction of a read is used by anything but its read and its select's
    /// fallback arm. `form`: only reads made of this many instructions count (the form for waves of
    /// up to 32 lanes has fewer than the one for 64: a loop and a read inside it must not differ in
    /// which lanes their ballots see).
    #[allow(clippy::type_complexity)]
    fn rv_guarded_reads(
        &self,
        l: usize,
        form: Option<usize>,
        is_guard: impl Fn(V) -> bool,
    ) -> Option<(HashSet<u32>, HashSet<u32>, Vec<V>)> {
        let body = &self.blocks[l].body;
        let (mut selects, mut made_of, mut read) = (HashSet::default(), HashSet::default(), Vec::new());
        for &i in body {
            let Op::Select(guard, _, f) = self.insts[i as usize].op else { continue };
            if !is_guard(guard) {
                continue;
            }
            let Some((x, parts)) = self.rv_first_lane_read(f, guard) else { continue };
            if !parts.iter().all(|part| body.contains(part)) || form.is_some_and(|n| n != parts.len()) {
                continue;
            }
            selects.insert(i);
            made_of.extend(parts);
            read.push(x);
        }
        if made_of.is_empty() {
            return Some((selects, made_of, read));
        }
        let mut elsewhere = false;
        for block in &self.blocks {
            if let Some(Term::CondBr(V::Inst(c), ..)) = block.term {
                elsewhere |= made_of.contains(&c);
            }
            for &i in block.phis.iter().chain(&block.body) {
                if made_of.contains(&i) {
                    continue;
                }
                // A select of these reads its fallback in the third place only: its guard and its
                // own value are not made of a fallback.
                if selects.contains(&i) {
                    if let Op::Select(guard, own, _) = self.insts[i as usize].op {
                        elsewhere |= [guard, own].iter().any(|x| matches!(x, V::Inst(d) if made_of.contains(d)));
                    }
                    continue;
                }
                for_each_operand(&self.insts[i as usize].op, |x| {
                    elsewhere |= matches!(x, V::Inst(d) if made_of.contains(&d));
                });
            }
        }
        (!elsewhere).then_some((selects, made_of, read))
    }

    /// The conjuncts of `c`, a tree of `and`s in block `l` (at most six; more is `None`).
    fn rv_all_of(&self, c: V, l: usize) -> Option<Vec<V>> {
        let (mut parts, mut work) = (Vec::new(), vec![c]);
        while let Some(x) = work.pop() {
            if let V::Inst(i) = x
                && self.blocks[l].body.contains(&i)
                && let Op::Bin(Bin::And, a, b, _) = self.insts[i as usize].op
            {
                work.extend([a, b]);
                continue;
            }
            if !parts.contains(&x) {
                parts.push(x);
            }
            if parts.len() > 6 {
                return None;
            }
        }
        Some(parts)
    }

    /// The waterfall loop over some of the lanes that is block `l`, if a single pass replaces it exactly.
    ///
    /// The shape, as the lifter writes the console's loop inside a branch it has flattened: one block
    /// that loops to itself and carries `todo`, a lane's "still to do" (from before the loop: whether
    /// the lane takes part at all). A pass takes the value of the first lane still to do,
    /// `p = WaveReadLaneAt(v, FirstbitLo(WaveActiveBallot(todo)))` (`WaveReadLaneFirst(v)` when no lane
    /// is to do); the lanes to do whose `v` is `p` are served: each carried value becomes
    /// `select(p == v && todo, new, old)`; a lane goes round again while it was to do and was not served
    /// (and, where the lifter's bound is still there, the pass count is below it), and is then still to do.
    ///
    /// Why one pass is the same. A lane that does not take part leaves after its first pass with every
    /// carried value as it came in. A lane that takes part is served in exactly one pass, the one where
    /// `p` is its own `v` (the first lane to do always serves itself, so at least one lane leaves each
    /// pass and there are no more passes than lanes: the bound, 256 or more, is never reached), and
    /// until then its carried values are the ones from before the loop. So with a body that is
    /// [`Self::rv_repeatable`], each carried value after the loop is
    /// `select(takes part, new computed from the lane's own v, value from before)`.
    ///
    /// A lane that does not take part runs one pass, the first, and computes the body there from
    /// that pass's `p` (the value of the first lane that does take part; of the wave's first lane when
    /// none does). The one pass keeps exactly that: its value is
    /// `select(takes part, v, p of the first pass)`, where "p of the first pass" is the loop's own
    /// `p` with `todo` as it was before the loop. So every lane computes the body from the very value
    /// it computed it from in its last pass in the loop: whatever the body gives is the same for every
    /// lane (also where it is read after the loop), and no lane makes a descriptor from a value that
    /// no lane made one from before.
    fn rv_masked_waterfall(&self, l: usize, preds: &[Vec<usize>]) -> Result<Masked, bool> {
        let block = &self.blocks[l];
        let Some(Term::CondBr(cont, again, exit)) = block.term else { return Err(false) };
        if again != l || exit == l {
            return Err(false);
        }
        let in_body = |x: V| matches!(x, V::Inst(i) if block.body.contains(&i));
        let phi_of = |x: V| match x {
            V::Inst(i) if block.phis.contains(&i) => Some(i),
            _ => None,
        };
        let incoming = |p: u32| -> Option<(V, V)> {
            let Op::Phi(incoming) = &self.insts[p as usize].op else { return None };
            let before = incoming.iter().find(|&&(_, from)| from != l)?.0;
            let back = incoming.iter().find(|&&(_, from)| from == l)?.0;
            (incoming.len() == 2).then_some((before, back))
        };
        let Some(parts) = self.rv_all_of(cont, l) else { return Err(false) };
        // The lane's "still to do", and "the pass did not serve it".
        let mut todo = None;
        let mut served = None;
        let mut counter = None;
        for &part in &parts {
            let V::Inst(i) = part else { return Err(false) };
            if phi_of(part).is_some() {
                if todo.replace(i).is_some() {
                    return Err(false);
                }
                continue;
            }
            if !in_body(part) {
                return Err(false);
            }
            match self.insts[i as usize].op {
                // The lifter's bound: `count + 1 < K`.
                Op::Cmp(pred::IULT, next, k) => {
                    let (Some(k), Some(phi)) = (self.int_value(k), self.rv_plus_one(next).and_then(phi_of)) else {
                        return Err(false);
                    };
                    let Some((from, back)) = incoming(phi) else { return Err(false) };
                    if (k as u32) < 256 || self.int_value(from) != Some(0) || back != next || counter.replace(phi).is_some() {
                        return Err(false);
                    }
                }
                _ => {
                    if served.replace(part).is_some() {
                        return Err(false);
                    }
                }
            }
        }
        let (Some(todo), Some(not_served)) = (todo, served) else { return Err(false) };
        // not served: `select(served, !todo, true)` (with `todo` beside it that is `!served`), or `!served`.
        let is_true = |x: V| self.int_value(x).is_some_and(|k| k & 1 != 0);
        let not_of = |x: V| -> Option<V> {
            let V::Inst(i) = x else { return None };
            match self.insts[i as usize].op {
                Op::Bin(Bin::Xor, a, b, _) if is_true(b) => Some(a),
                Op::Bin(Bin::Xor, a, b, _) if is_true(a) => Some(b),
                _ => None,
            }
        };
        let V::Inst(ns) = not_served else { return Err(false) };
        let served = match self.insts[ns as usize].op {
            Op::Select(c, t, f) if is_true(f) && not_of(t) == Some(V::Inst(todo)) => c,
            _ => match not_of(not_served) {
                Some(c) => c,
                None => return Err(false),
            },
        };
        let V::Inst(served_i) = served else { return Err(false) };
        let Op::Cmp(pred::EQ, a, b) = self.insts[served_i as usize].op else { return Err(false) };
        // The pass's value and the per-lane value it is compared with.
        let pass_of = |p: V, v: V| -> Option<u32> {
            let V::Inst(pi) = p else { return None };
            let (x, _) = self.rv_first_lane_read(p, V::Inst(todo))?;
            (x == v && in_body(p)).then_some(pi)
        };
        let Some((pass, v)) = pass_of(a, b).map(|p| (p, b)).or_else(|| pass_of(b, a).map(|p| (p, a))) else {
            return Err(false);
        };
        // From here on it is such a waterfall; what follows decides whether one pass replaces it.
        let left = |_: u32| -> Result<Masked, bool> { Err(true) };
        let inside = |x: V| in_body(x) || phi_of(x).is_some();
        let Some((held, todo_back)) = incoming(todo) else { return left(1) };
        if self.pixel || inside(v) || inside(held) || preds[l].len() != 2 || !preds[l].contains(&l) {
            return left(2);
        }
        // todo after the pass: todo and not served.
        let both = |x: V, p: V, q: V| {
            self.rv_all_of(x, l).is_some_and(|parts| parts.len() == 2 && parts.contains(&p) && parts.contains(&q))
        };
        // (Or "not served" alone: a lane that goes round again was to do and was not served, and for
        // such a lane the two are the same, true. What the others carry round is never read: the
        // phi's value after the loop is the one of the lane's last pass.)
        if todo_back != not_served && !both(todo_back, V::Inst(todo), not_served) {
            return left(3);
        }
        let (mut carried, mut taken) = (Vec::new(), Vec::new());
        for &p in &block.phis {
            if p == todo || Some(p) == counter {
                continue;
            }
            let Some((before, back)) = incoming(p) else { return left(4) };
            carried.push((p, before));
            if back == V::Inst(p) {
                continue;
            }
            let V::Inst(s) = back else { return left(5) };
            match self.insts[s as usize].op {
                Op::Select(take, _, old) if old == V::Inst(p) && in_body(back) && both(take, served, V::Inst(todo)) => {
                    taken.push((s, before));
                }
                _ => return left(6),
            }
        }
        // The body: what steers the loop (everything computed from `todo`, the counter or the other
        // lanes) and what the pass computes for a lane. The second must not read the first, except
        // the carried selects their condition; `from_pass` is what differs with the pass's value.
        //
        // A reverted waterfall over some lanes inside the body, one that ran for the lanes this loop
        // serves in a pass (`guard`: served and to do), has left `select(guard, own, fallback)` with
        // `fallback` the value in the lowest lane of the guard's ballot. In a lane's last pass that
        // select is: `own` where the lane takes part (its own pass); else the fallback of the first
        // pass, read from the first lane that takes part (it serves itself in the first pass, so it
        // is the guard's lowest lane there). The one pass gives the same: there the guard holds in
        // every lane that takes part, the lowest of which is that same lane, and what is read from
        // it is its value of its own pass in both. So such a select is a value like any the pass
        // computes, though what it is made of looks at the lanes.
        let form = self.rv_first_lane_read(V::Inst(pass), V::Inst(todo)).map(|(_, parts)| parts.len());
        let Some((owns, fallbacks, reads)) = self.rv_guarded_reads(l, form, |g| both(g, served, V::Inst(todo))) else {
            return left(11);
        };
        if fallbacks.contains(&pass) {
            return left(12);
        }
        let mut steering: HashSet<u32> = [todo].into_iter().chain(counter).collect();
        let mut from_pass: HashSet<u32> = HashSet::default();
        for &i in &block.body {
            let op = &self.insts[i as usize].op;
            if i == pass {
                from_pass.insert(i);
                continue;
            }
            if fallbacks.contains(&i) {
                continue;
            }
            if owns.contains(&i) {
                let Op::Select(_, own, _) = *op else { return left(13) };
                if matches!(own, V::Inst(n) if steering.contains(&n)) {
                    return left(14);
                }
                continue;
            }
            if taken.iter().any(|&(s, _)| s == i) {
                let Op::Select(_, new, _) = *op else { return left(7) };
                if matches!(new, V::Inst(n) if steering.contains(&n)) {
                    return left(8);
                }
                continue;
            }
            let lanes = matches!(op, Op::Call(f, _) if self.funcs.get(*f as usize).is_some_and(|f| {
                matches!(f.name.as_str(), "dx.op.waveActiveBallot" | "dx.op.waveReadLaneAt.i32" | "dx.op.waveReadLaneFirst.i32")
            }));
            let (mut steers, mut passes) = (lanes, false);
            for_each_operand(op, |x| {
                if let V::Inst(d) = x {
                    steers |= steering.contains(&d);
                    passes |= from_pass.contains(&d);
                }
            });
            if !lanes && !self.rv_repeatable(i) {
                return left(9);
            }
            if steers {
                steering.insert(i);
            } else if passes {
                from_pass.insert(i);
            }
        }
        if reads.iter().any(|&x| matches!(x, V::Inst(d) if steering.contains(&d))) {
            return left(15);
        }
        // Nothing that steers the loop is read after the loop (the lanes' last passes differ there
        // in ways the one pass does not keep: the counter, the ballot of the lanes still to do).
        // `todo` itself is, in a lane's last pass, what it was before the loop for that lane.
        let _ = &from_pass;
        let stays: HashSet<u32> = steering.iter().copied().filter(|&i| i != todo).collect();
        let mut leaves = false;
        for (b, other) in self.blocks.iter().enumerate() {
            if b == l {
                continue;
            }
            if let Some(Term::CondBr(V::Inst(c), ..)) = other.term {
                leaves |= stays.contains(&c);
            }
            for &i in other.phis.iter().chain(&other.body) {
                for_each_operand(&self.insts[i as usize].op, |x| {
                    leaves |= matches!(x, V::Inst(d) if stays.contains(&d));
                });
            }
        }
        if leaves {
            return left(10);
        }
        Ok(Masked { pass, v, todo: (todo, held), counter, exit, carried, taken })
    }

    /// Rule 4: every waterfall loop [`Self::rv_waterfall`] or [`Self::rv_masked_waterfall`] accepts
    /// becomes its body, once, with each lane's own value; descriptors made in it are marked as
    /// differing between lanes.
    pub(super) fn revert_waterfall(&mut self) -> bool {
        if self.pixel
            || self.blocks.is_empty()
            || !self.func_ids.contains_key("dx.op.waveReadLaneFirst.i32")
        {
            return false;
        }
        // Only single-block self-loops can match `rv_waterfall` or `rv_masked_waterfall`.
        let has_self_loop = self.blocks.iter().enumerate().any(|(l, blk)| {
            matches!(blk.term, Some(Term::CondBr(_, t, f)) if (t == l) != (f == l))
        });
        if !has_self_loop {
            return false;
        }
        let reached = self.reached();
        let (_, preds, _) = self.analyze();
        let mut plans = Vec::new();
        let mut masked = Vec::new();
        for l in 0..self.blocks.len() {
            if !reached[l] {
                continue;
            }
            match self.rv_waterfall(l, &preds) {
                Ok(plan) => plans.push((l, plan)),
                Err(true) => {
                    WATERFALLS_LEFT.fetch_add(1, std::sync::atomic::Ordering::Relaxed);
                }
                Err(false) => match self.rv_masked_waterfall(l, &preds) {
                    Ok(plan) => masked.push((l, plan)),
                    Err(true) => {
                        WATERFALLS_LEFT.fetch_add(1, std::sync::atomic::Ordering::Relaxed);
                    }
                    Err(false) => {}
                },
            }
        }
        if plans.is_empty() && masked.is_empty() {
            return false;
        }
        let zero = self.i32(0);
        let differs = self.bool(true);
        let mut replace: HashMap<V, V> = HashMap::default();
        for (l, plan) in masked {
            // p of the first pass, then the pass's value itself: the lane's own where it takes part.
            let (ty, op) = (self.insts[plan.pass as usize].ty, self.insts[plan.pass as usize].op.clone());
            let mut at = self.blocks[l].body.iter().position(|&i| i == plan.pass).expect("the pass's value is in the block");
            let first_pass = self.rv_insert(l, &mut at, ty, op);
            self.insts[plan.pass as usize].op = Op::Select(plan.todo.1, plan.v, first_pass);
            for &(s, before) in &plan.taken {
                let Op::Select(_, new, _) = self.insts[s as usize].op else { unreachable!("a carried select") };
                self.insts[s as usize].op = Op::Select(plan.todo.1, new, before);
            }
            self.blocks[l].phis.clear();
            self.blocks[l].term = Some(Term::Br(plan.exit));
            replace.extend(plan.carried.iter().map(|&(p, before)| (V::Inst(p), before)));
            replace.insert(V::Inst(plan.todo.0), plan.todo.1);
            if let Some(counter) = plan.counter {
                replace.insert(V::Inst(counter), zero);
            }
            for at in 0..self.blocks[l].body.len() {
                let i = self.blocks[l].body[at] as usize;
                let heap = matches!(&self.insts[i].op, Op::Call(f, args)
                    if args.len() == 4 && self.funcs.get(*f as usize).is_some_and(|f| f.name == "dx.op.createHandleFromHeap"));
                if let (true, Op::Call(_, args)) = (heap, &mut self.insts[i].op) {
                    args[3] = differs;
                }
            }
            count(&WATERFALLS_MASKED);
        }
        for (l, (r, v, exit, carried, owns)) in plans {
            for own in owns {
                if let Op::Select(guard, value, _) = self.insts[own as usize].op {
                    self.insts[own as usize].op = Op::Select(guard, value, value);
                }
            }
            self.insts[r as usize].op = Op::Bin(Bin::Or, v, zero, 0);
            self.blocks[l].phis.clear();
            self.blocks[l].term = Some(Term::Br(exit));
            replace.extend(carried);
            for at in 0..self.blocks[l].body.len() {
                let i = self.blocks[l].body[at] as usize;
                let heap = matches!(&self.insts[i].op, Op::Call(f, args)
                    if args.len() == 4 && self.funcs.get(*f as usize).is_some_and(|f| f.name == "dx.op.createHandleFromHeap"));
                if let (true, Op::Call(_, args)) = (heap, &mut self.insts[i].op) {
                    args[3] = differs;
                }
            }
            count(&WATERFALLS);
        }
        // A carried value's replacement may itself be a carried value of the same or another loop.
        let resolve = |mut v: V| {
            for _ in 0..replace.len() {
                match replace.get(&v) {
                    Some(&to) if to != v => v = to,
                    _ => break,
                }
            }
            v
        };
        for b in 0..self.blocks.len() {
            if let Some(Term::CondBr(c, t, f)) = self.blocks[b].term {
                self.blocks[b].term = Some(Term::CondBr(resolve(c), t, f));
            }
            for at in 0..self.blocks[b].phis.len() + self.blocks[b].body.len() {
                let phis = self.blocks[b].phis.len();
                let i = if at < phis { self.blocks[b].phis[at] } else { self.blocks[b].body[at - phis] };
                map_operands(&mut self.insts[i as usize].op, resolve);
            }
        }
        true
    }

    /// Puts `ty op` before position `*pos` of `block` and moves `*pos` past it.
    fn rv_insert(&mut self, block: usize, pos: &mut usize, ty: Ty, op: Op) -> V {
        let id = self.insts.len() as u32;
        self.insts.push(Inst { ty, op });
        self.blocks[block].body.insert(*pos, id);
        *pos += 1;
        V::Inst(id)
    }

    /// The [`Flow`] of the module: a loop is the blocks of a back edge `b -> h` (`h` dominates `b`)
    /// that reach `b` without passing `h`, and `h`.
    fn rv_flow(&self, cached_tree: Option<&Tree>) -> Flow {
        let mut block_of = vec![u32::MAX; self.insts.len()];
        for (b, block) in self.blocks.iter().enumerate() {
            for &i in block.phis.iter().chain(&block.body) {
                block_of[i as usize] = b as u32;
            }
        }
        let owned_tree;
        let tree = match cached_tree {
            Some(t) => t,
            None => {
                owned_tree = self.dominator_tree();
                &owned_tree
            }
        };
        let n = self.blocks.len();
        let (mut enter, mut leave) = (vec![usize::MAX; n], vec![0; n]);
        let mut clock = 1;
        enter[0] = 0;
        let mut stack = vec![(0usize, 0usize)];
        while let Some(top) = stack.last_mut() {
            let (b, k) = *top;
            top.1 += 1;
            match tree.children[b].get(k) {
                Some(&c) => {
                    enter[c] = clock;
                    clock += 1;
                    stack.push((c, 0));
                }
                None => {
                    leave[b] = clock;
                    clock += 1;
                    stack.pop();
                }
            }
        }
        let dominates = |a: usize, b: usize| {
            enter[a] != usize::MAX
                && enter[b] != usize::MAX
                && enter[a] <= enter[b]
                && leave[b] <= leave[a]
        };
        let mut loops = Vec::new();
        for &b in &tree.order {
            for &h in successors(self.blocks[b].term).iter() {
                if !dominates(h, b) {
                    continue;
                }
                let mut body = vec![false; n];
                body[h] = true;
                let mut work = vec![b];
                while let Some(x) = work.pop() {
                    if !std::mem::replace(&mut body[x], true) {
                        work.extend(tree.preds[x].iter().copied());
                    }
                }
                loops.push(body);
            }
        }
        Flow { block_of, loops }
    }

    /// Whether every lane that runs block `at` together with others has the same `v` as they do:
    /// `v` is made of constants and of values that are the same in every such lane.
    fn rv_lanes_agree(&self, v: V, at: usize, flow: &Flow) -> bool {
        let mut seen = vec![false; self.insts.len()];
        let mut visits = 0u32;
        let mut work = vec![v];
        while let Some(v) = work.pop() {
            let i = match v {
                V::Const(_) => continue,
                V::Inst(i) => i,
                _ => return false,
            };
            if std::mem::replace(&mut seen[i as usize], true) {
                continue;
            }
            visits += 1;
            if visits > UNIFORM_VISITS {
                return false;
            }
            match &self.insts[i as usize].op {
                Op::Bin(_, a, b, _) | Op::Cmp(_, a, b) => work.extend([*a, *b]),
                Op::Cast(_, a) | Op::Extract(a, _) => work.push(*a),
                Op::Select(c, a, b) => work.extend([*c, *a, *b]),
                Op::Call(f, args) if self.funcs[*f as usize].name.starts_with("dx.op.") => {
                    let Some(code) = args.first().and_then(|&k| self.int_value(k)) else {
                        return false;
                    };
                    match code {
                        GROUP_ID => {}
                        WAVE_READ_LANE_FIRST if flow.same_pass(i, at) => {}
                        RAW_BUFFER_LOAD | BUFFER_LOAD if flow.same_pass(i, at) => {
                            work.extend_from_slice(&args[1..])
                        }
                        CREATE_HANDLE
                        | CBUFFER_LOAD_LEGACY
                        | ANNOTATE_HANDLE
                        | CREATE_HANDLE_FROM_BINDING
                        | CREATE_HANDLE_FROM_HEAP => work.extend_from_slice(&args[1..]),
                        code if MATH.contains(&code) => work.extend_from_slice(&args[1..]),
                        _ => return false,
                    }
                }
                _ => return false,
            }
        }
        true
    }

    /// Rule 1: every final quotient and remainder of a reciprocal divide becomes `udiv` / `urem`.
    pub(super) fn revert_udiv(&mut self) -> bool {
        if !self.has_udiv_prereqs() {
            return false;
        }
        let reached = self.reached();
        self.revert_udiv_in_with_tree(&reached, None)
    }

    pub(super) fn has_udiv_prereqs(&self) -> bool {
        !self.blocks.is_empty()
            && (self.func_ids.contains_key("dx.op.binaryWithTwoOuts.i32")
                || self.types.iter().any(|t| matches!(t, TypeDef::Int(64))))
            && self
                .ty_f32
                .is_some_and(|f32t| self.const_ids.contains_key(&(f32t, Const::Float(RCP_SCALE))))
    }

    #[allow(dead_code)]
    pub(super) fn revert_udiv_in(&mut self, reached: &[bool]) -> bool {
        self.revert_udiv_in_with_tree(reached, None)
    }

    pub(super) fn revert_udiv_in_with_tree(
        &mut self,
        reached: &[bool],
        cached_tree: Option<&Tree>,
    ) -> bool {
        if !self.has_udiv_prereqs() {
            return false;
        }
        let Some(i32t) = self.ty_i32 else { return false };
        let mut flow: Option<Flow> = None;
        let mut plans: Vec<(usize, usize, u32, Div, bool)> = Vec::new();
        for (b, block) in self.blocks.iter().enumerate() {
            if !reached[b] {
                continue;
            }
            for (pos, &i) in block.body.iter().enumerate() {
                let inst = &self.insts[i as usize];
                if inst.ty != i32t || !matches!(inst.op, Op::Select(..)) {
                    continue;
                }
                let Some((d, quotient)) = self.rv_divide(V::Inst(i)) else {
                    continue;
                };
                if self.int_value(d.y) == Some(0) {
                    continue;
                }
                // With the estimate read from the first lane, the sequence is the divide in the
                // lanes whose divisor is the first lane's: all of them, where they share it.
                if let Some(V::Inst(read)) = d.read {
                    let flow = flow.get_or_insert_with(|| self.rv_flow(cached_tree));
                    let at = flow.block_of[read as usize];
                    if at == u32::MAX || !self.rv_lanes_agree(d.y, at as usize, flow) {
                        UDIV_LEFT_DIVISOR.fetch_add(1, std::sync::atomic::Ordering::Relaxed);
                        continue;
                    }
                }
                plans.push((b, pos, i, d, quotient));
            }
        }
        if plans.is_empty() {
            return false;
        }
        let i1 = self.int(1);
        let (zero, one, two) = (self.i32(0), self.i32(1), self.i32(2));
        // UMax.
        let umax_ty = self.func_ty(i32t, vec![i32t; 3]);
        let V::Func(umax) = self.function("dx.op.binary.i32", umax_ty, Some(Attr::ReadNone), false) else {
            return false;
        };
        let umax_code = self.i32(UMAX as u32);
        for &(b, mut pos, i, d, quotient) in plans.iter().rev() {
            let op = if quotient { Bin::UDiv } else { Bin::URem };
            let counter = if quotient { &UDIV_QUOTIENTS } else { &UDIV_REMAINDERS };
            count(counter);
            if self.int_value(d.y).is_some() {
                self.insts[i as usize].op = Op::Bin(op, d.x, d.y, 0);
                continue;
            }
            debug_assert_eq!(self.blocks[b].body[pos], i);
            let by_zero = self.rv_insert(b, &mut pos, i1, Op::Cmp(pred::EQ, d.y, zero));
            let safe = self.rv_insert(b, &mut pos, i32t, Op::Call(umax, vec![umax_code, d.y, one]));
            let divided = self.rv_insert(b, &mut pos, i32t, Op::Bin(op, d.x, safe, 0));
            // The console's value for a zero divisor.
            let console = if quotient {
                let none = self.rv_insert(b, &mut pos, i1, Op::Cmp(pred::EQ, d.x, zero));
                let next = self.rv_insert(b, &mut pos, i32t, Op::Bin(Bin::Add, d.x, one, 0));
                self.rv_insert(b, &mut pos, i32t, Op::Select(none, two, next))
            } else {
                d.x
            };
            self.insts[i as usize].op = Op::Select(by_zero, console, divided);
        }
        true
    }
}

#[cfg(test)]
pub(super) mod tests {
    use super::*;

    /// Values of a module's pure instructions for given inputs: the "same results" half of the
    /// reverter's tests. Integers are their bits, floats their bits, a two-result call `high << 32 | low`.
    pub(crate) struct Eval<'a> {
        pub m: &'a Module,
        pub inputs: Vec<(V, u64)>,
        /// Which neighbour of the true `1.0 / x` a divide flagged `arcp` returns: 0 the nearest float,
        /// -1 the float just below the true value, 1 the float just above. A hardware reciprocal is
        /// within one unit in the last place of the true value, so it is one of these.
        pub rcp_ulps: i32,
        memo: HashMap<u32, u64>,
    }

    impl<'a> Eval<'a> {
        pub(crate) fn new(m: &'a Module, inputs: Vec<(V, u64)>, rcp_ulps: i32) -> Self {
            Self { m, inputs, rcp_ulps, memo: HashMap::default() }
        }

        fn ty(&self, v: V) -> &TypeDef {
            &self.m.types[self.m.type_of(v).0 as usize]
        }

        pub(crate) fn value(&mut self, v: V) -> u64 {
            if let Some(&(_, bits)) = self.inputs.iter().find(|&&(input, _)| input == v) {
                return bits;
            }
            let i = match v {
                V::Inst(i) => i,
                V::Const(_) => {
                    if let Some(k) = self.m.int_value(v) {
                        return match self.ty(v) {
                            TypeDef::Int(1) => (k & 1) as u64,
                            TypeDef::Int(64) => k as u64,
                            _ => u64::from(k as u32),
                        };
                    }
                    return u64::from(self.m.float_bits(v).expect("a constant the evaluator knows"));
                }
                _ => panic!("the evaluator has no value for {v:?}"),
            };
            if let Some(&bits) = self.memo.get(&i) {
                return bits;
            }
            let op = self.m.insts[i as usize].op.clone();
            let float = matches!(self.ty(v), TypeDef::Float);
            let bits = match op {
                Op::Bin(op, a, b, flags) if float => {
                    let (a, b) = (f32::from_bits(self.value(a) as u32), f32::from_bits(self.value(b) as u32));
                    let r = match op {
                        Bin::Add => a + b,
                        Bin::Sub => a - b,
                        Bin::Mul => a * b,
                        Bin::SDiv => a / b,
                        other => panic!("float {other:?}"),
                    };
                    let mut bits = r.to_bits();
                    let reciprocal = op == Bin::SDiv && flags & crate::emit::bitcode::fmf::ARCP != 0 && a == 1.0;
                    if reciprocal && self.rcp_ulps != 0 && r.is_normal() && b.is_normal() && b > 0.0 {
                        // The product of two floats is exact in a double: where the nearest float lies.
                        let above = f64::from(r) * f64::from(b) > 1.0;
                        let exact = f64::from(r) * f64::from(b) == 1.0;
                        if !exact && self.rcp_ulps < 0 && above {
                            bits -= 1;
                        } else if !exact && self.rcp_ulps > 0 && !above {
                            bits += 1;
                        }
                    }
                    u64::from(bits)
                }
                Op::Bin(op, a, b, _) => {
                    let width = match self.ty(v) {
                        TypeDef::Int(bits) => *bits,
                        _ => 32,
                    };
                    let (a, b) = (self.value(a), self.value(b));
                    let mask = |x: u64| if width >= 64 { x } else { x & ((1u64 << width) - 1) };
                    let signed = |x: u64| {
                        if width >= 64 {
                            x as i64
                        } else {
                            ((x << (64 - width)) as i64) >> (64 - width)
                        }
                    };
                    mask(match op {
                        Bin::Add => a.wrapping_add(b),
                        Bin::Sub => a.wrapping_sub(b),
                        Bin::Mul => a.wrapping_mul(b),
                        Bin::UDiv => a.checked_div(b).expect("a host divide by zero has no value"),
                        Bin::URem => a.checked_rem(b).expect("a host remainder by zero has no value"),
                        Bin::SDiv => signed(a).checked_div(signed(b)).expect("a host divide with no value") as u64,
                        Bin::Shl => a.wrapping_shl(b as u32),
                        Bin::LShr => a.wrapping_shr(b as u32),
                        Bin::AShr => (signed(a) >> (b as u32 & (width - 1))) as u64,
                        Bin::And => a & b,
                        Bin::Or => a | b,
                        Bin::Xor => a ^ b,
                    })
                }
                Op::Cast(cast, a) => {
                    let a = self.value(a);
                    match cast {
                        Cast::Bitcast | Cast::ZExt => a,
                        Cast::Trunc => match self.ty(v) {
                            TypeDef::Int(bits) if *bits < 64 => a & ((1u64 << bits) - 1),
                            _ => a,
                        },
                        Cast::SExt => u64::from(a as u32 as i32 as i64 as u32),
                        // As the console and D3D convert: saturating, NaN to 0.
                        Cast::FpToUi => u64::from(f32::from_bits(a as u32) as u32),
                        Cast::FpToSi => u64::from(f32::from_bits(a as u32) as i32 as u32),
                        Cast::UiToFp => u64::from((a as u32 as f32).to_bits()),
                        Cast::SiToFp => u64::from((a as u32 as i32 as f32).to_bits()),
                        other => panic!("cast {other:?}"),
                    }
                }
                Op::Cmp(p, a, b) => {
                    let float = matches!(self.ty(a), TypeDef::Float);
                    let (a, b) = (self.value(a) as u32, self.value(b) as u32);
                    let (fa, fb) = (f32::from_bits(a), f32::from_bits(b));
                    let (sa, sb) = (a as i32, b as i32);
                    let unordered = fa.is_nan() || fb.is_nan();
                    u64::from(match p {
                        pred::EQ => a == b,
                        pred::NE => a != b,
                        pred::IUGT => a > b,
                        pred::IUGE => a >= b,
                        pred::IULT => a < b,
                        pred::IULE => a <= b,
                        pred::SGT => sa > sb,
                        pred::SGE => sa >= sb,
                        pred::SLT => sa < sb,
                        pred::SLE => sa <= sb,
                        pred::OEQ if float => fa == fb,
                        pred::OGT if float => fa > fb,
                        pred::OGE if float => fa >= fb,
                        pred::OLT if float => fa < fb,
                        pred::OLE if float => fa <= fb,
                        pred::ORD if float => !unordered,
                        pred::UNO if float => unordered,
                        pred::UNE if float => unordered || fa != fb,
                        other => panic!("compare {other}"),
                    })
                }
                Op::Select(c, t, f) => {
                    if self.value(c) & 1 != 0 {
                        self.value(t)
                    } else {
                        self.value(f)
                    }
                }
                Op::Extract(pair, n) => {
                    let pair = self.value(pair);
                    if n == 0 { pair >> 32 } else { pair & 0xFFFF_FFFF }
                }
                Op::Call(f, args) => {
                    let name = self.m.funcs[f as usize].name.clone();
                    let opcode = self.m.int_value(args[0]).expect("a dx.op code");
                    match (name.as_str(), opcode) {
                        // UMul: {high, low}.
                        ("dx.op.binaryWithTwoOuts.i32", 42) => {
                            u64::from(self.value(args[1]) as u32) * u64::from(self.value(args[2]) as u32)
                        }
                        ("dx.op.binary.f32", FMAX | FMIN) => {
                            let (a, b) = (
                                f32::from_bits(self.value(args[1]) as u32),
                                f32::from_bits(self.value(args[2]) as u32),
                            );
                            u64::from(if opcode == FMAX { host_max(a, b) } else { host_min(a, b) }.to_bits())
                        }
                        ("dx.op.binary.i32", UMAX | UMIN) => {
                            let (a, b) = (self.value(args[1]) as u32, self.value(args[2]) as u32);
                            u64::from(if opcode == UMAX { a.max(b) } else { a.min(b) })
                        }
                        // Countbits.
                        ("dx.op.unaryBits.i32", 31) => u64::from((self.value(args[1]) as u32).count_ones()),
                        // FirstbitLo: the lowest set bit, -1 with none.
                        ("dx.op.unaryBits.i32", 32) => {
                            let x = self.value(args[1]) as u32;
                            u64::from(if x == 0 { u32::MAX } else { x.trailing_zeros() })
                        }
                        // Round_ne.
                        ("dx.op.unary.f32", 26) => u64::from(
                            f32::from_bits(self.value(args[1]) as u32)
                                .round_ties_even()
                                .to_bits(),
                        ),
                        // One lane: the first lane's value is its own.
                        ("dx.op.waveReadLaneFirst.i32", WAVE_READ_LANE_FIRST) => self.value(args[1]),
                        // A lane that is not a helper lane.
                        ("dx.op.isHelperLane.i1", IS_HELPER_LANE) => 0,
                        // IsNaN.
                        ("dx.op.isSpecialFloat.f32", 8) => u64::from(f32::from_bits(self.value(args[1]) as u32).is_nan()),
                        // Ubfe(width, offset, value).
                        ("dx.op.tertiary.i32", 52) => {
                            let (width, offset, value) =
                                (self.value(args[1]) as u32 & 31, self.value(args[2]) as u32 & 31, self.value(args[3]) as u32);
                            u64::from(if width == 0 { 0 } else { (value >> offset) & (u32::MAX >> (32 - width)) })
                        }
                        other => panic!("the evaluator has no {other:?}"),
                    }
                }
                other => panic!("the evaluator has no {other:?}"),
            };
            self.memo.insert(i, bits);
            bits
        }
    }

    /// A value the passes cannot see through: an input.
    pub(crate) fn input(m: &mut Module, block: usize, opcode: u32) -> V {
        let i32t = m.int(32);
        let ty = m.func_ty(i32t, vec![i32t, i32t]);
        let f = m.function("dx.op.threadId.i32", ty, Some(Attr::ReadNone), false);
        let (code, component) = (m.i32(93), m.i32(opcode));
        m.call(block, f, vec![code, component])
    }

    fn umulh(m: &mut Module, block: usize, a: V, b: V) -> V {
        let i32t = m.int(32);
        let pair = m.named_struct("dx.types.twoi32", vec![i32t; 2]);
        let ty = m.func_ty(pair, vec![i32t, i32t, i32t]);
        let f = m.function("dx.op.binaryWithTwoOuts.i32", ty, Some(Attr::ReadNone), false);
        let code = m.i32(42);
        let product = m.call(block, f, vec![code, a, b]);
        m.extract(block, product, 0)
    }

    /// The reciprocal divide as the lifter writes it: `(module, x, y, quotient, remainder)`.
    /// `y` is an input, or the constant `divisor`.
    pub(crate) fn lowered_divide(divisor: Option<u32>) -> (Module, V, V, V, V) {
        let mut m = Module::default();
        let b = m.new_block();
        let (f32t, i32t) = (m.float(), m.int(32));
        let x = input(&mut m, b, 0);
        let y = match divisor {
            Some(k) => m.i32(k),
            None => input(&mut m, b, 1),
        };
        let (zero, one) = (m.i32(0), m.i32(1));
        let fy = m.cast(b, Cast::UiToFp, y, f32t);
        let neg = m.bin(b, Bin::Sub, zero, y);
        let fone = m.f32(1.0f32.to_bits());
        let rcp = m.bin_fmf(b, Bin::SDiv, fone, fy, crate::emit::bitcode::fmf::ARCP);
        let scale = m.f32(RCP_SCALE);
        let scaled = m.bin(b, Bin::Mul, scale, rcp);
        let z0 = m.cast(b, Cast::FpToUi, scaled, i32t);
        let t = m.bin(b, Bin::Mul, neg, z0);
        let h = umulh(&mut m, b, z0, t);
        let z = m.bin(b, Bin::Add, z0, h);
        let q0 = umulh(&mut m, b, x, z);
        let p = m.bin(b, Bin::Mul, q0, y);
        let r0 = m.bin(b, Bin::Sub, x, p);
        let c1 = m.cmp(b, pred::IULE, y, r0);
        let s1 = m.bin(b, Bin::Sub, r0, y);
        let r1 = m.select(b, c1, s1, r0);
        let c2 = m.cmp(b, pred::IULE, y, r1);
        let s2 = m.bin(b, Bin::Sub, r1, y);
        let r2 = m.select(b, c2, s2, r1);
        let a1 = m.bin(b, Bin::Add, one, q0);
        let q1 = m.select(b, c1, a1, q0);
        let a2 = m.bin(b, Bin::Add, one, q1);
        let q2 = m.select(b, c2, a2, q1);
        m.terminate(b, Term::Ret);
        (m, x, y, q2, r2)
    }

    const EDGES: [u32; 34] = [
        0, 1, 2, 3, 4, 5, 7, 9, 10, 15, 16, 17, 100, 255, 256, 257, 1000, 0xFFFF, 0x1_0000, 0x1_0001,
        0xFF_FFFF, 0x100_0000, 0x100_0001, 0x7FFF_FFFE, 0x7FFF_FFFF, 0x8000_0000, 0x8000_0001, 0xFFFF_FE00,
        0xFFFF_FF00, 0xFFFF_FFFD, 0xFFFF_FFFE, 0xFFFF_FFFF, 0x5555_5555, 0xAAAA_AAAA,
    ];

    /// A small fixed generator, so a failure repeats.
    pub(crate) struct Rng(pub u64);
    impl Rng {
        pub(crate) fn next(&mut self) -> u32 {
            self.0 = self.0.wrapping_mul(6_364_136_223_846_793_005).wrapping_add(1_442_695_040_888_963_407);
            (self.0 >> 32) as u32
        }
        /// Values of every size: the top bits are cleared by a random amount.
        pub(crate) fn sized(&mut self) -> u32 {
            let shift = self.next() % 33;
            if shift == 32 { 0 } else { self.next() >> shift }
        }
    }

    fn pairs(random: usize) -> Vec<(u32, u32)> {
        let mut pairs: Vec<(u32, u32)> = EDGES.iter().flat_map(|&x| EDGES.iter().map(move |&y| (x, y))).collect();
        let mut rng = Rng(0x5EED_0001);
        for n in 0..random {
            let (x, y) = (rng.sized(), rng.sized());
            pairs.push((x, y));
            // Numerators just around a multiple of the divisor: where a quotient is easiest to miss by one.
            if n % 4 == 0 && y != 0 {
                let k = rng.sized() % (u32::MAX / y).max(1);
                for delta in [u32::MAX, 0, 1] {
                    pairs.push((k.wrapping_mul(y).wrapping_add(delta), y));
                }
            }
        }
        pairs
    }

    /// The console's value for a zero divisor, worked out by hand in the module comment.
    fn console(x: u32, y: u32) -> (u32, u32) {
        if y == 0 {
            (if x == 0 { 2 } else { x.wrapping_add(1) }, x)
        } else {
            (x / y, x % y)
        }
    }

    /// The divisors for which the lowered divide is wrong when the reciprocal is the float just above
    /// the true `1 / uitofp(y)` (found by going through every divisor `uitofp` rounds down far enough;
    /// with the nearest float or the one below, none fails).
    const RECIPROCAL_ABOVE_FAILS: [u32; 34] = [
        24683721, 24826401, 24970741, 25873297, 26030105, 26188825, 26349493, 27012373, 28443493, 29217465,
        29417585, 29620465, 30034737, 30246249, 30460761, 31814573, 33294321, 46182445, 49367441, 49367442,
        49941481, 49941482, 51746594, 52377650, 55778797, 58835169, 58835170, 60492498, 91382283, 99882961,
        99882962, 99882963, 99882964, 104755300,
    ];

    #[test]
    fn the_lowered_divide_is_the_exact_divide_with_a_reciprocal_that_is_the_nearest_float_or_the_one_below() {
        let (m, x, y, q, r) = lowered_divide(None);
        let mut all = pairs(60_000);
        for py in RECIPROCAL_ABOVE_FAILS {
            for px in [u32::MAX, py - 1, py, py.wrapping_mul(7), py.wrapping_mul(7) - 1, 0x8000_0000, 1] {
                all.push((px, py));
            }
        }
        for (px, py) in all {
            for ulps in [0, -1] {
                if py == 0 && ulps != 0 {
                    continue;
                }
                let mut e = Eval::new(&m, vec![(x, u64::from(px)), (y, u64::from(py))], ulps);
                assert_eq!(
                    (e.value(q) as u32, e.value(r) as u32),
                    console(px, py),
                    "{px:#x} / {py:#x}, reciprocal neighbour {ulps}"
                );
            }
        }
    }

    /// Where the claim ends: a reciprocal one float above the true value makes the lowered divide
    /// wrong for the listed divisors (so "within one unit in the last place" is not enough), and the
    /// reverted divide is right there whatever the reciprocal is, as it no longer uses one.
    #[test]
    fn with_a_reciprocal_one_float_above_the_lowered_divide_misses_34_divisors_and_the_reverted_one_none() {
        let (lowered, x, y, q, _) = lowered_divide(None);
        let (mut reverted, ..) = lowered_divide(None);
        assert!(reverted.revert_udiv());
        for py in RECIPROCAL_ABOVE_FAILS {
            let inputs = vec![(x, u64::from(u32::MAX)), (y, u64::from(py))];
            assert_ne!(Eval::new(&lowered, inputs.clone(), 1).value(q) as u32, u32::MAX / py, "{py}");
            assert_eq!(Eval::new(&reverted, inputs, 1).value(q) as u32, u32::MAX / py, "{py}");
        }
        // Elsewhere the float above does no harm.
        for (px, py) in pairs(20_000) {
            if py == 0 || RECIPROCAL_ABOVE_FAILS.contains(&py) || (py > 1 && (py - 1).is_power_of_two()) {
                continue;
            }
            let mut e = Eval::new(&lowered, vec![(x, u64::from(px)), (y, u64::from(py))], 1);
            assert_eq!(e.value(q) as u32, px / py, "{px:#x} / {py:#x}");
        }
    }

    #[test]
    fn a_reverted_divide_gives_the_same_bits_for_every_input() {
        let (before, x, y, q, r) = lowered_divide(None);
        let (mut after, ..) = lowered_divide(None);
        assert!(after.revert_udiv());
        assert!(after.well_formed().is_ok());
        let has = |m: &Module, wanted: Bin| {
            let live = |v: V, m: &Module| -> bool {
                // Reached from the results.
                let mut seen = vec![false; m.insts.len()];
                let mut work = vec![q, r];
                while let Some(o) = work.pop() {
                    let V::Inst(i) = o else { continue };
                    if std::mem::replace(&mut seen[i as usize], true) {
                        continue;
                    }
                    for_each_operand(&m.insts[i as usize].op, |o| work.push(o));
                }
                matches!(v, V::Inst(i) if seen[i as usize])
            };
            (0..m.insts.len() as u32)
                .any(|i| matches!(m.insts[i as usize].op, Op::Bin(op, ..) if op == wanted) && live(V::Inst(i), m))
        };
        assert!(has(&after, Bin::UDiv) && has(&after, Bin::URem));
        let fptoui = |m: &Module| {
            let mut seen = vec![false; m.insts.len()];
            let mut work = vec![q, r];
            let mut found = false;
            while let Some(v) = work.pop() {
                let V::Inst(i) = v else { continue };
                if std::mem::replace(&mut seen[i as usize], true) {
                    continue;
                }
                found |= matches!(m.insts[i as usize].op, Op::Cast(Cast::FpToUi, _));
                for_each_operand(&m.insts[i as usize].op, |o| work.push(o));
            }
            found
        };
        assert!(fptoui(&before) && !fptoui(&after), "the reciprocal is no longer used");
        for (px, py) in pairs(60_000) {
            let inputs = vec![(x, u64::from(px)), (y, u64::from(py))];
            let mut was = Eval::new(&before, inputs.clone(), 0);
            let mut is = Eval::new(&after, inputs, 0);
            assert_eq!((was.value(q), was.value(r)), (is.value(q), is.value(r)), "{px:#x} / {py:#x}");
        }
    }

    #[test]
    fn a_constant_divisor_reverts_without_the_zero_case_and_a_zero_constant_is_left() {
        for k in [1u32, 3, 7, 10, 0x8000_0000, 0xFFFF_FFFF] {
            let (before, x, _, q, r) = lowered_divide(Some(k));
            let (mut after, ..) = lowered_divide(Some(k));
            assert!(after.revert_udiv());
            assert!(matches!(after.insts[match q { V::Inst(i) => i as usize, _ => 0 }].op, Op::Bin(Bin::UDiv, ..)));
            let mut rng = Rng(u64::from(k));
            for px in EDGES.into_iter().chain((0..20_000).map(|_| rng.sized())) {
                let mut was = Eval::new(&before, vec![(x, u64::from(px))], 0);
                let mut is = Eval::new(&after, vec![(x, u64::from(px))], 0);
                assert_eq!((was.value(q), was.value(r)), (is.value(q), is.value(r)), "{px:#x} / {k:#x}");
            }
        }
        let (mut zero, ..) = lowered_divide(Some(0));
        assert!(!zero.revert_udiv());
    }

    fn call(m: &mut Module, block: usize, name: &str, ret: Ty, code: u32, args: &[V]) -> V {
        let i32t = m.int(32);
        let mut params = vec![i32t];
        params.extend(args.iter().map(|&a| m.type_of(a)));
        let ty = m.func_ty(ret, params);
        let f = m.function(name, ty, Some(Attr::ReadNone), false);
        let mut all = vec![m.i32(code)];
        all.extend_from_slice(args);
        m.call(block, f, all)
    }

    fn fmin(m: &mut Module, b: usize, x: V, y: V) -> V {
        let f32t = m.float();
        call(m, b, "dx.op.binary.f32", f32t, FMIN as u32, &[x, y])
    }

    fn fmax(m: &mut Module, b: usize, x: V, y: V) -> V {
        let f32t = m.float();
        call(m, b, "dx.op.binary.f32", f32t, FMAX as u32, &[x, y])
    }

    fn is_nan(m: &mut Module, b: usize, bits: V) -> V {
        let (mask, inf) = (m.i32(0x7FFF_FFFF), m.i32(0x7F80_0000));
        let abs = m.bin(b, Bin::And, bits, mask);
        m.cmp(b, pred::IUGT, abs, inf)
    }

    /// The median of three as the lowerer writes it, after its constants folded: `(module, x bits, result)`.
    /// `place` is where the variable sits among the three operands.
    fn median(k0: f32, k1: f32, place: u8) -> (Module, V, V) {
        let mut m = Module::default();
        let b = m.new_block();
        let f32t = m.float();
        let bits = input(&mut m, b, 0);
        let x = m.cast(b, Cast::Bitcast, bits, f32t);
        let (c0, c1) = (m.f32(k0.to_bits()), m.f32(k1.to_bits()));
        let nan = is_nan(&mut m, b, bits);
        let r = if place < 2 {
            // lo = FMin(x, k0), hi = FMax(x, k0), least = FMin(lo, k1)
            let (lo, hi) = if place == 0 {
                (fmin(&mut m, b, x, c0), fmax(&mut m, b, x, c0))
            } else {
                (fmin(&mut m, b, c0, x), fmax(&mut m, b, c0, x))
            };
            let t = fmin(&mut m, b, hi, c1);
            let med = fmax(&mut m, b, lo, t);
            let least = fmin(&mut m, b, lo, c1);
            m.select(b, nan, least, med)
        } else {
            // The two constants' own minimum and maximum are constants by now.
            let (lo, hi) = (m.f32(k0.min(k1).to_bits()), m.f32(k0.max(k1).to_bits()));
            let t = fmin(&mut m, b, hi, x);
            let med = fmax(&mut m, b, lo, t);
            let least = fmin(&mut m, b, lo, x);
            m.select(b, nan, least, med)
        };
        m.terminate(b, Term::Ret);
        (m, bits, r)
    }

    fn floats(around: &[f32]) -> Vec<u32> {
        let mut bits: Vec<u32> = vec![
            0, 0x8000_0000, 1, 0x8000_0001, 0x007F_FFFF, 0x0080_0000, 0x8080_0000, 0x3F80_0000, 0xBF80_0000,
            0x7F7F_FFFF, 0xFF7F_FFFF, 0x7F80_0000, 0xFF80_0000, 0x7FC0_0000, 0xFFC0_0000, 0x7F80_0001, 0x7FFF_FFFF,
            0xFFFF_FFFF, 0xFF80_0001,
        ];
        for k in around {
            let at = k.to_bits();
            bits.extend([at, at.wrapping_add(1), at.wrapping_sub(1), at ^ 0x8000_0000]);
        }
        let mut rng = Rng(0xC1A4);
        bits.extend((0..40_000).map(|_| rng.next()));
        bits
    }

    #[test]
    fn a_median_with_constant_bounds_is_the_clamp_bit_for_bit_also_for_a_nan() {
        let bounds = [(-1.0f32, 1.0f32), (1.0, -1.0), (0.5, 4.0), (-8.0, -0.25), (3.0, 3.0), (1e-30, 1e30)];
        for (k0, k1) in bounds {
            for place in 0..3 {
                let (before, bits, r) = median(k0, k1, place);
                let (mut after, ..) = median(k0, k1, place);
                assert!(after.revert_clamp(), "{k0} {k1} at {place}");
                assert!(after.well_formed().is_ok());
                let V::Inst(ri) = r else { unreachable!() };
                assert!(matches!(after.insts[ri as usize].op, Op::Call(..)), "the select is the minimum now");
                for x in floats(&[k0, k1]) {
                    let mut was = Eval::new(&before, vec![(bits, u64::from(x))], 0);
                    let mut is = Eval::new(&after, vec![(bits, u64::from(x))], 0);
                    assert_eq!(was.value(r), is.value(r), "{x:#x} in [{k0}, {k1}] at {place}");
                }
            }
        }
    }

    #[test]
    fn a_median_with_a_zero_bound_is_the_clamp_on_a_host_that_orders_the_zeros() {
        let before_bits = crate::emit::lower::set_test_host_float_bits(Some(1));
        for (k0, k1) in [(0.0f32, 1.0f32), (-1.0, 0.0), (-0.0, 2.0), (0.0, 0.0), (-0.0, 0.0), (0.0, -0.0), (1.0, 0.0)] {
            for place in 0..3 {
                let (before, bits, r) = median(k0, k1, place);
                let (mut after, ..) = median(k0, k1, place);
                // Two zero bounds may or may not be taken; whatever is taken must give the same bits.
                let reverted = after.revert_clamp();
                assert!(reverted || (k0 == 0.0 && k1 == 0.0), "{k0} {k1} at {place}");
                assert!(after.well_formed().is_ok());
                for x in floats(&[k0, k1, 1.0e-40]) {
                    let mut was = Eval::new(&before, vec![(bits, u64::from(x))], 0);
                    let mut is = Eval::new(&after, vec![(bits, u64::from(x))], 0);
                    assert_eq!(was.value(r), is.value(r), "{x:#x} in [{k0}, {k1}] at {place}");
                }
            }
        }
        crate::emit::lower::set_test_host_float_bits(before_bits);
    }

    #[test]
    fn a_median_with_a_zero_bound_or_another_shape_is_left() {
        for (k0, k1) in [(0.0f32, 1.0f32), (-1.0, 0.0), (-0.0, 2.0)] {
            for place in 0..3 {
                let (mut m, ..) = median(k0, k1, place);
                assert!(!m.revert_clamp(), "{k0} {k1} at {place}");
            }
        }
        // The NaN arm is the other bound: not the hardware's median.
        let (mut m, _, r) = median(-1.0, 1.0, 2);
        let V::Inst(ri) = r else { unreachable!() };
        let Op::Select(c, _, med) = m.insts[ri as usize].op.clone() else { unreachable!() };
        let one = m.f32(1.0f32.to_bits());
        m.insts[ri as usize].op = Op::Select(c, one, med);
        assert!(!m.revert_clamp());
        // The test is of another value than the one clamped.
        let (mut m, _, r) = median(-1.0, 1.0, 0);
        let V::Inst(ri) = r else { unreachable!() };
        let Op::Select(_, least, med) = m.insts[ri as usize].op.clone() else { unreachable!() };
        // Before the select, so the module stays well formed.
        let b = m.new_block();
        let other = input(&mut m, b, 1);
        let nan = is_nan(&mut m, b, other);
        m.insts[ri as usize].op = Op::Select(nan, least, med);
        assert!(!m.revert_clamp());
    }

    /// `(module, x, [a mask of a value that fits, of any value, of a field off bit 0, of a constant])`.
    fn masks() -> (Module, V, [V; 4]) {
        let mut m = Module::default();
        let b = m.new_block();
        let i32t = m.int(32);
        let x = input(&mut m, b, 0);
        let (k24, zero, low, eight) = (m.i32(24), m.i32(0), m.i32(0xFFFF), m.i32(8));
        let small = m.bin(b, Bin::And, x, low);
        let fits = call(&mut m, b, "dx.op.tertiary.i32", i32t, 52, &[k24, zero, small]);
        let wide = call(&mut m, b, "dx.op.tertiary.i32", i32t, 52, &[k24, zero, x]);
        let shifted = call(&mut m, b, "dx.op.tertiary.i32", i32t, 52, &[k24, eight, small]);
        let three = m.i32(0x0500_0003);
        let constant = call(&mut m, b, "dx.op.tertiary.i32", i32t, 52, &[k24, zero, three]);
        m.terminate(b, Term::Ret);
        (m, x, [fits, wide, shifted, constant])
    }

    #[test]
    fn a_mask_of_a_value_proven_to_fit_is_the_value_and_others_stay() {
        let (before, x, values) = masks();
        let (mut after, ..) = masks();
        assert!(after.revert_mask());
        assert!(after.well_formed().is_ok());
        let op = |v: V| match v {
            V::Inst(i) => after.insts[i as usize].op.clone(),
            _ => unreachable!(),
        };
        let [fits, wide, shifted, constant] = values;
        assert!(matches!(op(fits), Op::Bin(Bin::Or, ..)));
        assert!(matches!(op(wide), Op::Call(..)), "nothing is known of x");
        assert!(matches!(op(shifted), Op::Call(..)), "a field that does not start at bit 0");
        assert!(matches!(op(constant), Op::Bin(Bin::And, ..)));
        let mut rng = Rng(24);
        for px in EDGES.into_iter().chain((0..20_000).map(|_| rng.next())) {
            for v in values {
                let mut was = Eval::new(&before, vec![(x, u64::from(px))], 0);
                let mut is = Eval::new(&after, vec![(x, u64::from(px))], 0);
                assert_eq!(was.value(v), is.value(v), "{px:#x}");
            }
        }
    }

    /// A wave of lanes run through a module: every lane's last value of every instruction. Blocks are
    /// run lowest index first, all the lanes waiting at a block together (so a loop finishes before
    /// what follows it, as the hardware runs it). `WaveReadLaneFirst` is the value in the first of the
    /// lanes running the block, `WaveActiveBallot` a bit for each of them (its words as [`Eval`] takes
    /// a two-result call apart: element 0 lanes 0 to 31, element 1 lanes 32 to 63), `WaveReadLaneAt`
    /// the value in the lane asked for (0 where that lane is not running the block: such a read is
    /// one the code does not use).
    fn run_wave(m: &Module, inputs: &[(V, Vec<u64>)], lanes: usize) -> Vec<HashMap<u32, u64>> {
        let mut values: Vec<HashMap<u32, u64>> = vec![HashMap::default(); lanes];
        // (block, the block it came from)
        let mut at: Vec<Option<(usize, usize)>> = vec![Some((0, usize::MAX)); lanes];
        for _ in 0..10_000 {
            let Some(block) = at.iter().flatten().map(|&(b, _)| b).min() else { return values };
            let here: Vec<usize> = (0..lanes).filter(|&l| at[l].is_some_and(|(b, _)| b == block)).collect();
            let value = |values: &Vec<HashMap<u32, u64>>, lane: usize, v: V, skip: u32| -> u64 {
                let mut known: Vec<(V, u64)> = inputs.iter().map(|(v, per_lane)| (*v, per_lane[lane])).collect();
                known.extend(values[lane].iter().filter(|&(&i, _)| i != skip).map(|(&i, &bits)| (V::Inst(i), bits)));
                Eval::new(m, known, 0).value(v)
            };
            let phis: Vec<Vec<(u32, u64)>> = here
                .iter()
                .map(|&lane| {
                    let from = at[lane].expect("a lane here").1;
                    m.blocks[block]
                        .phis
                        .iter()
                        .map(|&p| {
                            let Op::Phi(incoming) = &m.insts[p as usize].op else { unreachable!() };
                            let &(v, _) = incoming.iter().find(|&&(_, b)| b == from).expect("an incoming value");
                            (p, value(&values, lane, v, u32::MAX))
                        })
                        .collect()
                })
                .collect();
            for (&lane, phis) in here.iter().zip(phis) {
                values[lane].extend(phis);
            }
            for &i in &m.blocks[block].body {
                let wave = match &m.insts[i as usize].op {
                    Op::Call(f, args) => Some((m.funcs[*f as usize].name.as_str(), args.as_slice())),
                    _ => None,
                };
                let results: Vec<u64> = match wave {
                    Some(("dx.op.waveReadLaneFirst.i32", args)) => {
                        let first = value(&values, here[0], args[1], i);
                        here.iter().map(|_| first).collect()
                    }
                    Some(("dx.op.waveActiveBallot", args)) => {
                        let mut mask = 0u64;
                        for &lane in &here {
                            mask |= (value(&values, lane, args[1], i) & 1) << lane;
                        }
                        here.iter().map(|_| (mask & 0xFFFF_FFFF) << 32 | mask >> 32).collect()
                    }
                    Some(("dx.op.waveReadLaneAt.i32", args)) => here
                        .iter()
                        .map(|&lane| {
                            let of = value(&values, lane, args[2], i) as u32 as usize;
                            if here.contains(&of) { value(&values, of, args[1], i) } else { 0 }
                        })
                        .collect(),
                    _ => here.iter().map(|&lane| value(&values, lane, V::Inst(i), i)).collect(),
                };
                for (&lane, bits) in here.iter().zip(results) {
                    values[lane].insert(i, bits);
                }
            }
            for &lane in &here {
                at[lane] = match m.blocks[block].term.expect("a terminator") {
                    Term::Ret => None,
                    Term::Br(to) => Some((to, block)),
                    Term::CondBr(c, t, f) => Some((if value(&values, lane, c, u32::MAX) & 1 != 0 { t } else { f }, block)),
                };
            }
        }
        panic!("the wave did not finish");
    }

    /// A waterfall loop as the lifter writes it: `(module, the per-lane value, a value from before the
    /// loop, [what the code after the loop reads])`. With `side` a carried value is not held by the
    /// select; with `lanes` the body counts the lanes running it.
    fn waterfall(side: bool, lanes: bool) -> (Module, V, V, Vec<V>) {
        let mut m = Module::default();
        let [pre, l, exit] = std::array::from_fn(|_| m.new_block());
        let i32t = m.int(32);
        let v = input(&mut m, pre, 0);
        let before = input(&mut m, pre, 1);
        let seven = m.i32(7);
        let started = m.bin(pre, Bin::Add, before, seven);
        m.terminate(pre, Term::Br(l));
        let (carried, other) = (m.phi(l, i32t), m.phi(l, i32t));
        let r = call(&mut m, l, "dx.op.waveReadLaneFirst.i32", i32t, 118, &[v]);
        let served = m.cmp(l, pred::EQ, r, v);
        // What the access computes from the first lane's value and what the loop carries.
        let (k, last, mask) = (m.i32(0x9E37_79B1), m.i32(4095), m.i32(0xFFFF));
        let hashed = m.bin(l, Bin::Mul, r, k);
        let offset = call(&mut m, l, "dx.op.binary.i32", i32t, UMIN as u32, &[hashed, last]);
        let mixed = m.bin(l, Bin::Xor, offset, carried);
        let mut read = m.bin(l, Bin::Add, mixed, other);
        if lanes {
            let yes = m.bool(true);
            read = call(&mut m, l, "dx.op.waveActiveOp.i32", i32t, 119, &[read, yes]);
        }
        let low = m.bin(l, Bin::And, read, mask);
        let next = m.select(l, served, read, carried);
        let next_other = if side { m.bin(l, Bin::Add, other, low) } else { m.select(l, served, low, other) };
        m.terminate(l, Term::CondBr(served, exit, l));
        m.set_phi(carried, vec![(started, pre), (next, l)]);
        m.set_phi(other, vec![(before, pre), (next_other, l)]);
        let sum = m.bin(exit, Bin::Add, next, next_other);
        let with_body = m.bin(exit, Bin::Xor, sum, offset);
        let with_r = m.bin(exit, Bin::Add, with_body, r);
        m.terminate(exit, Term::Ret);
        (m, v, before, vec![next, next_other, sum, with_body, with_r])
    }

    #[test]
    fn a_waterfall_loop_is_one_pass_with_each_lane_s_own_value() {
        let (before, v, start, _) = waterfall(false, false);
        let (mut after, ..) = waterfall(false, false);
        assert!(after.revert_waterfall());
        assert!(after.well_formed().is_ok());
        assert!(matches!(after.blocks[1].term, Some(Term::Br(2))), "the loop is gone");
        assert!(after.blocks[1].phis.is_empty());
        let mut rng = Rng(0xFA11);
        for round in 0..400 {
            let lanes = 1 + (rng.next() as usize) % 32;
            // Few distinct values (several lanes a pass), many, or all alike.
            let distinct = [1, 2, 3, 5, 64][round % 5];
            let per_lane = |rng: &mut Rng| (0..lanes).map(|_| u64::from(rng.next() % distinct * 0x0101_0101)).collect::<Vec<_>>();
            let inputs = vec![(v, per_lane(&mut rng)), (start, (0..lanes).map(|_| u64::from(rng.next())).collect())];
            let was = run_wave(&before, &inputs, lanes);
            let is = run_wave(&after, &inputs, lanes);
            for lane in 0..lanes {
                // The exit block's own instructions read the replaced values: compare those.
                for &i in &before.blocks[2].body {
                    assert_eq!(was[lane][&i], is[lane][&i], "round {round}, lane {lane} of {lanes}, instruction {i}");
                }
            }
        }
    }

    #[test]
    fn a_waterfall_that_changes_something_each_pass_or_counts_lanes_is_left() {
        let (mut m, ..) = waterfall(true, false);
        assert!(!m.revert_waterfall(), "a value that grows each pass");
        let (mut m, ..) = waterfall(false, true);
        assert!(!m.revert_waterfall(), "a body that looks at the other lanes");
        // A pixel shader's loop: helper lanes take part in a first-lane read.
        let (mut m, ..) = waterfall(false, false);
        m.set_pixel(true);
        assert!(!m.revert_waterfall());
    }

    /// A waterfall over some of the lanes, as the lifter writes it: `(module, [the per-lane value, a
    /// value from before the loop, the bit that says whether a lane takes part, the lane's index],
    /// the exit block)`. `wide`: the form for hosts with waves of up to 64 lanes. `fault`: 0 none;
    /// 1 the code after the loop reads what the pass computed (no fault: every lane computes it from
    /// the value it had in its last pass); 6 it reads what steers the loop; 2 a carried value grows each pass;
    /// 3 the body sums over the lanes; 4 no bound on the passes (the lifter's own strip has run);
    /// 5 "still to do" carried round as "not served" alone (what the lifter's clean-up leaves).
    fn masked_waterfall(wide: bool, fault: u32) -> (Module, [V; 4], usize) {
        let mut m = Module::default();
        let [pre, l, exit] = std::array::from_fn(|_| m.new_block());
        let (i32t, i1t) = (m.int(32), m.int(1));
        let v = input(&mut m, pre, 0);
        let before = input(&mut m, pre, 1);
        let part = input(&mut m, pre, 2);
        let me = input(&mut m, pre, 3);
        let (zero, one, seven) = (m.i32(0), m.i32(1), m.i32(7));
        let low = m.bin(pre, Bin::And, part, one);
        let held = m.cmp(pre, pred::NE, low, zero);
        let started = m.bin(pre, Bin::Add, before, seven);
        m.terminate(pre, Term::Br(l));
        let count = (fault != 4).then(|| m.phi(l, i32t));
        let (carried, other, todo) = (m.phi(l, i32t), m.phi(l, i32t), m.phi(l, i1t));
        let first = call(&mut m, l, "dx.op.waveReadLaneFirst.i32", i32t, 118, &[v]);
        let four = m.named_struct("dx.types.fouri32", vec![i32t; 4]);
        let ballot = call(&mut m, l, "dx.op.waveActiveBallot", four, 116, &[todo]);
        let lo = m.extract(l, ballot, 0);
        let lowest = call(&mut m, l, "dx.op.unaryBits.i32", i32t, 32, &[lo]);
        let in_lo = m.cmp(l, pred::NE, lo, zero);
        let (any, lane) = if wide {
            let hi = m.extract(l, ballot, 1);
            let lowest_hi = call(&mut m, l, "dx.op.unaryBits.i32", i32t, 32, &[hi]);
            let k32 = m.i32(32);
            let lowest_hi = m.bin(l, Bin::Add, lowest_hi, k32);
            let in_hi = m.cmp(l, pred::NE, hi, zero);
            (m.bin(l, Bin::Or, in_lo, in_hi), m.select(l, in_lo, lowest, lowest_hi))
        } else {
            (in_lo, lowest)
        };
        let lane = m.select(l, any, lane, me);
        let at = call(&mut m, l, "dx.op.waveReadLaneAt.i32", i32t, 117, &[v, lane]);
        let pass = m.select(l, any, at, first);
        let served = m.cmp(l, pred::EQ, pass, v);
        let take = m.bin(l, Bin::And, served, todo);
        // What the access computes from the pass's value and what the loop carries.
        let (k, last, mask, yes) = (m.i32(0x9E37_79B1), m.i32(4095), m.i32(0xFFFF), m.bool(true));
        let hashed = m.bin(l, Bin::Mul, pass, k);
        let offset = call(&mut m, l, "dx.op.binary.i32", i32t, UMIN as u32, &[hashed, last]);
        let mixed = m.bin(l, Bin::Xor, offset, carried);
        let mut read = m.bin(l, Bin::Add, mixed, other);
        if fault == 3 {
            read = call(&mut m, l, "dx.op.waveActiveOp.i32", i32t, 119, &[read, yes]);
        }
        let low = m.bin(l, Bin::And, read, mask);
        let next = m.select(l, take, read, carried);
        let next_other = if fault == 2 { m.bin(l, Bin::Add, other, low) } else { m.select(l, take, low, other) };
        let not_todo = m.bin(l, Bin::Xor, todo, yes);
        let not_served = m.select(l, served, not_todo, yes);
        let todo_next = m.bin(l, Bin::And, todo, not_served);
        let again = match count {
            Some(count) => {
                let count_next = m.bin(l, Bin::Add, count, one);
                let limit = m.i32(4096);
                let below = m.cmp(l, pred::IULT, count_next, limit);
                m.set_phi(count, vec![(zero, pre), (count_next, l)]);
                m.bin(l, Bin::And, todo_next, below)
            }
            None => todo_next,
        };
        m.terminate(l, Term::CondBr(again, l, exit));
        m.set_phi(carried, vec![(started, pre), (next, l)]);
        m.set_phi(other, vec![(before, pre), (next_other, l)]);
        m.set_phi(todo, vec![(held, pre), (if fault == 5 { not_served } else { todo_next }, l)]);
        let sum = m.bin(exit, Bin::Add, next, next_other);
        let with_old = m.bin(exit, Bin::Xor, sum, carried);
        let with_todo = m.select(exit, todo, with_old, sum);
        if fault == 1 {
            let read = m.bin(exit, Bin::Add, with_todo, offset);
            let with_pass = m.bin(exit, Bin::Xor, read, pass);
            m.select(exit, served, with_pass, read);
        }
        if fault == 6 {
            m.select(exit, take, sum, with_old);
        }
        m.terminate(exit, Term::Ret);
        (m, [v, before, part, me], exit)
    }

    #[test]
    fn a_waterfall_over_some_lanes_is_one_pass_with_each_lane_s_own_value() {
        for (wide, fault) in [(false, 0), (true, 0), (false, 4), (true, 4), (false, 5), (true, 5), (false, 1), (true, 1)] {
            let (before, inputs, exit) = masked_waterfall(wide, fault);
            let (mut after, ..) = masked_waterfall(wide, fault);
            assert!(after.revert_waterfall(), "wide {wide}, form {fault}");
            assert!(after.well_formed().is_ok());
            assert!(matches!(after.blocks[1].term, Some(Term::Br(2))), "the loop is gone");
            assert!(after.blocks[1].phis.is_empty());
            let most = if wide { 64 } else { 32 };
            let mut rng = Rng(0x5EED + u64::from(wide));
            for round in 0..300 {
                let lanes = 1 + (rng.next() as usize) % most;
                // Few distinct values (several lanes a pass), many, or all alike; all, some or no lanes take part.
                let distinct = [1, 2, 3, 5, 64][round % 5];
                let takes_part = [1, 2, 4, u32::MAX][(round / 5) % 4];
                let per_lane: [Vec<u64>; 4] = [
                    (0..lanes).map(|_| u64::from(rng.next() % distinct * 0x0101_0101)).collect(),
                    (0..lanes).map(|_| u64::from(rng.next())).collect(),
                    (0..lanes).map(|_| u64::from(takes_part != u32::MAX && rng.next() % takes_part == 0)).collect(),
                    (0..lanes as u64).collect(),
                ];
                let given: Vec<(V, Vec<u64>)> = inputs.into_iter().zip(per_lane).collect();
                let was = run_wave(&before, &given, lanes);
                let is = run_wave(&after, &given, lanes);
                for lane in 0..lanes {
                    for &i in &before.blocks[exit].body {
                        assert_eq!(was[lane][&i], is[lane][&i], "wide {wide}, round {round}, lane {lane} of {lanes}, instruction {i}");
                    }
                }
            }
        }
    }

    #[test]
    fn a_waterfall_over_some_lanes_whose_steering_is_read_afterwards_or_that_is_not_repeatable_is_left() {
        for fault in [2, 3, 6] {
            let (mut m, ..) = masked_waterfall(false, fault);
            assert!(!m.revert_waterfall(), "form {fault}");
        }
        let (mut m, ..) = masked_waterfall(false, 0);
        m.set_pixel(true);
        assert!(!m.revert_waterfall(), "a pixel shader's helper lanes");
    }

    /// "The lowest lane where `of` holds has `x`": the lifter's `first_lane`, for waves of up to 32
    /// lanes. `(the value, whether it is the lane's own x)`.
    fn first_lane_value(m: &mut Module, b: usize, x: V, of: V, me: V) -> (V, V) {
        let i32t = m.int(32);
        let zero = m.i32(0);
        let first = call(m, b, "dx.op.waveReadLaneFirst.i32", i32t, 118, &[x]);
        let four = m.named_struct("dx.types.fouri32", vec![i32t; 4]);
        let ballot = call(m, b, "dx.op.waveActiveBallot", four, 116, &[of]);
        let lo = m.extract(b, ballot, 0);
        let lowest = call(m, b, "dx.op.unaryBits.i32", i32t, 32, &[lo]);
        let any = m.cmp(b, pred::NE, lo, zero);
        let lane = m.select(b, any, lowest, me);
        let at = call(m, b, "dx.op.waveReadLaneAt.i32", i32t, 117, &[x, lane]);
        let pass = m.select(b, any, at, first);
        (pass, m.cmp(b, pred::EQ, pass, x))
    }

    /// A waterfall over some lanes (a texture's index) inside another waterfall (a sampler's index),
    /// as the lifter writes the pair; the outer one over all the lanes, or with `outer_some` over
    /// some as well. `(module, [the two per-lane values, a value from before, the bit that says
    /// whether a lane takes part, the lane's index], what the code after the loops computes)`.
    fn nested_waterfall(outer_some: bool) -> (Module, [V; 5], Vec<u32>) {
        let mut m = Module::default();
        let [pre, o, i, t, exit] = std::array::from_fn(|_| m.new_block());
        let (i32t, i1t) = (m.int(32), m.int(1));
        let inputs: [V; 5] = std::array::from_fn(|k| input(&mut m, pre, k as u32));
        let [v1, v2, before, part, me] = inputs;
        let (zero, one, seven, yes) = (m.i32(0), m.i32(1), m.i32(7), m.bool(true));
        let low = m.bin(pre, Bin::And, part, one);
        let held = m.cmp(pre, pred::NE, low, zero);
        let started = m.bin(pre, Bin::Add, before, seven);
        m.terminate(pre, Term::Br(o));
        // The outer loop's head: the sampler's pass.
        let carried_o = m.phi(o, i32t);
        let todo1 = outer_some.then(|| m.phi(o, i1t));
        let (pass1, served1) = match todo1 {
            Some(todo1) => first_lane_value(&mut m, o, v1, todo1, me),
            None => {
                let r = call(&mut m, o, "dx.op.waveReadLaneFirst.i32", i32t, 118, &[v1]);
                (r, m.cmp(o, pred::EQ, r, v1))
            }
        };
        let guard1 = match todo1 {
            Some(todo1) => m.bin(o, Bin::And, served1, todo1),
            None => served1,
        };
        let k1 = m.i32(0x85EB_CA6B);
        let sampler = m.bin(o, Bin::Mul, pass1, k1);
        m.terminate(o, Term::Br(i));
        // The inner loop: the texture's passes, for the lanes the outer pass serves.
        let (count, carried_i, todo2) = (m.phi(i, i32t), m.phi(i, i32t), m.phi(i, i1t));
        let (pass2, served2) = first_lane_value(&mut m, i, v2, todo2, me);
        let take2 = m.bin(i, Bin::And, served2, todo2);
        let (k2, last) = (m.i32(0x9E37_79B1), m.i32(4095));
        let hashed = m.bin(i, Bin::Mul, pass2, k2);
        let offset = call(&mut m, i, "dx.op.binary.i32", i32t, UMIN as u32, &[hashed, last]);
        let mixed = m.bin(i, Bin::Xor, offset, sampler);
        let read = m.bin(i, Bin::Add, mixed, carried_i);
        let next_i = m.select(i, take2, read, carried_i);
        let not_todo2 = m.bin(i, Bin::Xor, todo2, yes);
        let not_served2 = m.select(i, served2, not_todo2, yes);
        let again2 = m.bin(i, Bin::And, todo2, not_served2);
        let count_next = m.bin(i, Bin::Add, count, one);
        let limit = m.i32(4096);
        let below = m.cmp(i, pred::IULT, count_next, limit);
        let again2 = m.bin(i, Bin::And, again2, below);
        m.terminate(i, Term::CondBr(again2, i, t));
        m.set_phi(count, vec![(zero, o), (count_next, i)]);
        m.set_phi(carried_i, vec![(carried_o, o), (next_i, i)]);
        m.set_phi(todo2, vec![(guard1, o), (not_served2, i)]);
        // The outer loop's end.
        match todo1 {
            Some(todo1) => {
                let not_todo1 = m.bin(t, Bin::Xor, todo1, yes);
                let not_served1 = m.select(t, served1, not_todo1, yes);
                let again1 = m.bin(t, Bin::And, todo1, not_served1);
                m.terminate(t, Term::CondBr(again1, o, exit));
                m.set_phi(todo1, vec![(held, pre), (not_served1, t)]);
            }
            None => m.terminate(t, Term::CondBr(served1, exit, o)),
        }
        m.set_phi(carried_o, vec![(started, pre), (next_i, t)]);
        let sum = m.bin(exit, Bin::Add, next_i, one);
        let with_old = m.bin(exit, Bin::Xor, sum, carried_o);
        let with_pass = m.bin(exit, Bin::Add, with_old, pass2);
        m.terminate(exit, Term::Ret);
        let outs = [sum, with_old, with_pass].map(|v| match v {
            V::Inst(n) => n,
            _ => unreachable!(),
        });
        (m, inputs, outs.to_vec())
    }

    #[test]
    fn a_waterfall_inside_a_waterfall_is_one_pass_too() {
        for outer_some in [false, true] {
            let (before, inputs, outs) = nested_waterfall(outer_some);
            let (mut after, ..) = nested_waterfall(outer_some);
            assert!(after.revert_waterfall(), "the inner loop");
            assert!(after.well_formed().is_ok());
            // As the passes around the rule do: the straight blocks of the outer loop become one.
            for _ in 0..4 {
                after.simplify_cfg();
            }
            assert!(after.well_formed().is_ok());
            assert!(after.revert_waterfall(), "the outer loop (some lanes: {outer_some})");
            assert!(after.well_formed().is_ok());
            assert!(!after.blocks.iter().enumerate().any(|(b, block)| match block.term {
                Some(Term::CondBr(_, t, f)) => t == b || f == b,
                _ => false,
            }));
            let mut rng = Rng(0xC0FFEE + u64::from(outer_some));
            for round in 0..300 {
                let lanes = 1 + (rng.next() as usize) % 32;
                let distinct = [1, 2, 3, 5, 64][round % 5];
                let takes_part = [1, 2, 4, u32::MAX][(round / 5) % 4];
                let per_lane: [Vec<u64>; 5] = [
                    (0..lanes).map(|_| u64::from(rng.next() % distinct * 0x0101_0101)).collect(),
                    (0..lanes).map(|_| u64::from(rng.next() % (distinct + 1) * 0x0011_0011)).collect(),
                    (0..lanes).map(|_| u64::from(rng.next())).collect(),
                    (0..lanes).map(|_| u64::from(takes_part != u32::MAX && rng.next() % takes_part == 0)).collect(),
                    (0..lanes as u64).collect(),
                ];
                let given: Vec<(V, Vec<u64>)> = inputs.into_iter().zip(per_lane).collect();
                let was = run_wave(&before, &given, lanes);
                let is = run_wave(&after, &given, lanes);
                for lane in 0..lanes {
                    for i in &outs {
                        assert_eq!(was[lane][i], is[lane][i], "some {outer_some}, round {round}, lane {lane} of {lanes}, instruction {i}");
                    }
                }
            }
        }
    }

    /// What a reviewer found in the first version: `select(guard, f, f)` with `f` a first-lane read
    /// passed for "own value, else fallback". It is the first lane's value in every lane, in a lane's
    /// own pass too, so the loop around it must stay.
    #[test]
    fn a_waterfall_around_a_first_lane_read_that_is_also_the_own_value_is_left() {
        let mut m = Module::default();
        let [pre, l, exit] = std::array::from_fn(|_| m.new_block());
        let i32t = m.int(32);
        let v = input(&mut m, pre, 0);
        let x = input(&mut m, pre, 1);
        let me = input(&mut m, pre, 2);
        m.terminate(pre, Term::Br(l));
        let carried = m.phi(l, i32t);
        let r = call(&mut m, l, "dx.op.waveReadLaneFirst.i32", i32t, 118, &[v]);
        let served = m.cmp(l, pred::EQ, r, v);
        let (f, _) = first_lane_value(&mut m, l, x, served, me);
        let both = m.select(l, served, f, f);
        let read = m.bin(l, Bin::Add, both, r);
        let next = m.select(l, served, read, carried);
        m.terminate(l, Term::CondBr(served, exit, l));
        m.set_phi(carried, vec![(x, pre), (next, l)]);
        m.bin(exit, Bin::Add, next, v);
        m.terminate(exit, Term::Ret);
        assert!(!m.revert_waterfall());
    }

    #[test]
    fn safety_bound_does_not_inherit_the_range_of_an_inactive_lane() {
        let mut m = Module::default();
        let b = m.new_block();
        let i32t = m.int(32);
        let x = input(&mut m, b, 0);
        let mask = m.i32(0xff);
        let small = m.bin(b, Bin::And, x, mask);
        let lane = m.i32(63);
        let read = call(&mut m, b, "dx.op.waveReadLaneAt.i32", i32t, 117, &[small, lane]);
        let max = m.i32(65535);
        call(&mut m, b, "dx.op.binary.i32", i32t, UMIN as u32, &[read, max]);
        m.terminate(b, Term::Ret);
        assert!(m.proven_most_whatever_lane(read).is_none());
        assert!(!m.revert_bound());
    }

    #[test]
    fn a_bound_on_a_value_proven_within_it_is_the_value_and_a_tighter_one_stays() {
        let build = || {
            let mut m = Module::default();
            let b = m.new_block();
            let i32t = m.int(32);
            let x = input(&mut m, b, 0);
            let (low, wide, tight) = (m.i32(0xFFFF), m.i32(0x7FFF_FFC0), m.i32(0x7FFF));
            let small = m.bin(b, Bin::And, x, low);
            let loose = call(&mut m, b, "dx.op.binary.i32", i32t, UMIN as u32, &[small, wide]);
            let other_way = call(&mut m, b, "dx.op.binary.i32", i32t, UMIN as u32, &[wide, small]);
            let needed = call(&mut m, b, "dx.op.binary.i32", i32t, UMIN as u32, &[small, tight]);
            // A thread id is a small number to the range proof; its product with this is not.
            let k = m.i32(0x9E37_79B1);
            let any = m.bin(b, Bin::Mul, x, k);
            let unknown = call(&mut m, b, "dx.op.binary.i32", i32t, UMIN as u32, &[any, wide]);
            m.terminate(b, Term::Ret);
            (m, x, [loose, other_way, needed, unknown])
        };
        let (before, x, values) = build();
        let (mut after, ..) = build();
        assert!(after.revert_bound());
        assert!(after.well_formed().is_ok());
        let op = |v: V| match v {
            V::Inst(i) => after.insts[i as usize].op.clone(),
            _ => unreachable!(),
        };
        let [loose, other_way, needed, unknown] = values;
        assert!(matches!(op(loose), Op::Bin(Bin::Or, ..)) && matches!(op(other_way), Op::Bin(Bin::Or, ..)));
        assert!(matches!(op(needed), Op::Call(..)) && matches!(op(unknown), Op::Call(..)));
        let mut rng = Rng(5);
        for px in EDGES.into_iter().chain((0..20_000).map(|_| rng.next())) {
            for v in values {
                let mut was = Eval::new(&before, vec![(x, u64::from(px))], 0);
                let mut is = Eval::new(&after, vec![(x, u64::from(px))], 0);
                assert_eq!(was.value(v), is.value(v), "{px:#x}");
            }
        }
    }

    #[test]
    fn a_sequence_that_differs_in_one_place_is_left_alone() {

        // One refinement step only, another scale, a signed compare: none is the lowering.
        let (mut m, _, y, q, _) = lowered_divide(None);
        let V::Inst(qi) = q else { unreachable!() };
        let Op::Select(c2, a2, q1) = m.insts[qi as usize].op.clone() else { unreachable!() };
        let V::Inst(ci) = c2 else { unreachable!() };
        let Op::Cmp(_, a, b) = m.insts[ci as usize].op.clone() else { unreachable!() };
        assert_eq!(a, y);
        m.insts[ci as usize].op = Op::Cmp(pred::SLE, a, b);
        assert!(!m.revert_udiv(), "a signed compare is not the lowering's");
        m.insts[ci as usize].op = Op::Cmp(pred::IULE, a, b);
        m.insts[qi as usize].op = Op::Select(c2, q1, a2);
        assert!(m.rv_divide(q).is_none(), "the arms the other way round are not the lowering's");
        let (mut m, ..) = lowered_divide(None);
        let scale = m.f32(RCP_SCALE);
        let other = m.f32(RCP_SCALE + 1);
        for inst in &mut m.insts {
            if let Op::Bin(Bin::Mul, a, _, _) = &mut inst.op {
                if *a == scale {
                    *a = other;
                }
            }
        }
        assert!(!m.revert_udiv(), "another scale is not the lowering's");
    }

    /// Creates a raw SRV `rawBufferLoad.{f32,i32}` with `element = undef`, `align = 4`, returning
    /// `(load_inst_v, extracted_lanes)`.
    fn emit_raw_srv_load(
        s: &mut crate::emit::shader::Shader,
        b: usize,
        handle: V,
        addr: V,
        mask: u8,
        as_int: bool,
    ) -> (V, Vec<V>) {
        let u = s.m.undef(s.t.i32);
        let m = s.m.i8(mask);
        let al = s.m.i32(4);
        let (name, ret) = if as_int {
            let ret = s.m.named_struct("dx.types.ResRet.i32", vec![s.t.i32; 5]);
            ("rawBufferLoad.i32", ret)
        } else {
            ("rawBufferLoad.f32", s.t.res_ret)
        };
        let ld = s.dx_op(b, name, Attr::ReadOnly, ret, 139, &[handle, addr, u, m, al]);
        let width = match mask {
            1 => 1,
            3 => 2,
            7 => 3,
            15 => 4,
            _ => unreachable!(),
        };
        let lanes = (0..width).map(|w| s.m.extract(b, ld, w)).collect();
        (ld, lanes)
    }

    /// Raw SRV loads remaining in block `b`: `(mask, is_i32)` pairs.
    fn raw_srv_masks_in(m: &Module, b: usize) -> Vec<(u8, bool)> {
        let mut out = Vec::new();
        for &i in &m.blocks[b].body {
            if let Some((f, args, _)) = m.raw_srv_load(i)
                && let &[_, _, _, _, mask, _] = args
                && let Some((8, mk)) = m.int_k(mask)
            {
                let is_i32 = m.funcs[f as usize].name == "dx.op.rawBufferLoad.i32";
                out.push((mk as u8, is_i32));
            }
        }
        out
    }

    #[test]
    fn guarded_join_reads_merges_proven_non_wrapping_runs_and_produces_valid_dxil() {
        use crate::emit::shader::{SLOT_SHIFTS, Shader};
        let mut s = Shader::new(false);
        s.threads = Some([64, 1, 1]);
        let b = s.entry;
        let i32t = s.t.i32;
        let f32t = s.t.f32;
        let zero = s.m.i32(0);
        let one = s.m.i32(1);
        let tid0 = s.dx_op(b, "threadId.i32", Attr::ReadNone, i32t, 93, &[zero]);
        let tid1 = s.dx_op(b, "threadId.i32", Attr::ReadNone, i32t, 93, &[one]);
        let big_k = s.m.i32(0x9E37_79B1);
        let any0 = s.m.bin(b, Bin::Mul, tid0, big_k);
        let any1 = s.m.bin(b, Bin::Mul, tid1, big_k);
        let h_srv0 = s.root_srv_handle(0);
        let h_srv1 = s.root_srv_handle(1);
        let h_srv2 = s.root_srv_handle(2);
        let h_srv3 = s.root_srv_handle(3);
        let h_srv4 = s.root_srv_handle(4);
        let h_srv5 = s.root_srv_handle(5);
        let h_shifts = s.root_srv_handle(SLOT_SHIFTS);
        let h_uav = s.root_uav_handle(0);

        // 1. Clamped `UMin(any0, 0x7fff_ffc0)` + 0/4/8/12 -> 1 x v4 (mask 15).
        let clamp_max = s.m.i32(0x7FFF_FFC0);
        let clamped = s.dx_op(b, "binary.i32", Attr::ReadNone, i32t, UMIN as u32, &[any0, clamp_max]);
        let mut acc_f = s.m.f32(0);
        for d in [0u32, 4, 8, 12] {
            let off = if d == 0 {
                clamped
            } else {
                let kd = s.m.i32(d);
                s.m.bin(b, Bin::Add, clamped, kd)
            };
            let (_, lanes) = emit_raw_srv_load(&mut s, b, h_srv0, off, 1, false);
            acc_f = s.m.bin(b, Bin::Add, acc_f, lanes[0]);
        }

        // 2. `UMin(any0, 0x7fff_0000) + slot_shifts` + 0/4 -> 1 x v2 (mask 3).
        let reach = s.m.i32(0x7FFF_0000);
        let base_r = s.dx_op(b, "binary.i32", Attr::ReadNone, i32t, UMIN as u32, &[any0, reach]);
        let (_, shift_lanes) = emit_raw_srv_load(&mut s, b, h_shifts, zero, 1, false);
        let shift_i = s.m.cast(b, Cast::Bitcast, shift_lanes[0], i32t);
        let sh_base = s.m.bin(b, Bin::Add, base_r, shift_i);
        let k4 = s.m.i32(4);
        let sh_p4 = s.m.bin(b, Bin::Add, sh_base, k4);
        let (_, l2a) = emit_raw_srv_load(&mut s, b, h_srv1, sh_base, 1, false);
        let (_, l2b) = emit_raw_srv_load(&mut s, b, h_srv1, sh_p4, 1, false);
        acc_f = s.m.bin(b, Bin::Add, acc_f, l2a[0]);
        acc_f = s.m.bin(b, Bin::Add, acc_f, l2b[0]);

        // 3. 16B-aligned `(any0 << 4) + 0/4/8/12` -> 1 x v4; 8B-aligned `(any1 << 3) + 0/4/8/12` -> 2 x v2.
        let k3 = s.m.i32(3);
        let a16 = s.m.bin(b, Bin::Shl, any0, k4);
        for d in [0u32, 4, 8, 12] {
            let kd = s.m.i32(d);
            let off = s.m.bin(b, Bin::Add, a16, kd);
            let (_, lanes) = emit_raw_srv_load(&mut s, b, h_srv2, off, 1, false);
            acc_f = s.m.bin(b, Bin::Add, acc_f, lanes[0]);
        }
        let a8 = s.m.bin(b, Bin::Shl, any1, k3);
        for d in [0u32, 4, 8, 12] {
            let kd = s.m.i32(d);
            let off = s.m.bin(b, Bin::Add, a8, kd);
            let (_, lanes) = emit_raw_srv_load(&mut s, b, h_srv3, off, 1, false);
            acc_f = s.m.bin(b, Bin::Add, acc_f, lanes[0]);
        }

        // 4. Out-of-order commutative multi-term sums `(small0 + 8) + small1`, `small1 + small0`,
        // `(small0 + 4) + small1` (anchor is at +8, NOT at start!) -> 1 x v3 (mask 7).
        let m255 = s.m.i32(0xFF);
        let small0 = s.m.bin(b, Bin::And, any0, m255);
        let small1 = s.m.bin(b, Bin::And, any1, m255);
        let k8 = s.m.i32(8);
        let s0_p8 = s.m.bin(b, Bin::Add, small0, k8);
        let sum_8 = s.m.bin(b, Bin::Add, s0_p8, small1);
        let sum_0 = s.m.bin(b, Bin::Add, small1, small0);
        let s0_p4 = s.m.bin(b, Bin::Add, small0, k4);
        let sum_4 = s.m.bin(b, Bin::Add, s0_p4, small1);
        let (_, lc8) = emit_raw_srv_load(&mut s, b, h_srv4, sum_8, 1, false);
        let (_, lc0) = emit_raw_srv_load(&mut s, b, h_srv4, sum_0, 1, false);
        let (_, lc4) = emit_raw_srv_load(&mut s, b, h_srv4, sum_4, 1, false);
        acc_f = s.m.bin(b, Bin::Add, acc_f, lc8[0]);
        acc_f = s.m.bin(b, Bin::Add, acc_f, lc0[0]);
        acc_f = s.m.bin(b, Bin::Add, acc_f, lc4[0]);

        // 5. Gapped `.i32` loads at `small0 + 0` and `small0 + 8` -> 1 x v3 `.i32` (mask 7).
        let g8 = s.m.bin(b, Bin::Add, small0, k8);
        let (_, li0) = emit_raw_srv_load(&mut s, b, h_srv5, small0, 1, true);
        let (_, li8) = emit_raw_srv_load(&mut s, b, h_srv5, g8, 1, true);
        let sum_i = s.m.bin(b, Bin::Add, li0[0], li8[0]);
        let sum_if = s.m.cast(b, Cast::Bitcast, sum_i, f32t);
        acc_f = s.m.bin(b, Bin::Add, acc_f, sum_if);

        let u = s.m.undef(i32t);
        let m1 = s.m.i8(1);
        let al4 = s.m.i32(4);
        let out_i = s.m.cast(b, Cast::Bitcast, acc_f, i32t);
        s.dx_op(b, "rawBufferStore.i32", Attr::NoUnwind, s.t.void, 140, &[h_uav, zero, u, out_i, u, u, u, m1, al4]);
        s.m.terminate(b, Term::Ret);

        assert!(s.m.revert_join_reads(), "guarded join should coalesce all 5 proven groups");
        assert!(s.m.well_formed().is_ok(), "module must remain SSA well-formed");
        // Expect: 1x v4 (h_srv0), 1x v1 (h_shifts), 1x v2 (h_srv1), 1x v4 (h_srv2),
        // 2x v2 (h_srv3), 1x v3 (h_srv4), 1x v3 i32 (h_srv5).
        assert_eq!(
            raw_srv_masks_in(&s.m, b),
            vec![
                (15, false),
                (1, false),
                (3, false),
                (15, false),
                (3, false),
                (3, false),
                (7, false),
                (7, true),
            ]
        );
        // Check exact DXIL emission & dxil.dll validation when available.
        let mut dxil = s.finish();
        if let Some(path) = crate::emit::validator::Validator::default_path()
            && let Ok(mut v) = crate::emit::validator::Validator::load(Some(&path))
        {
            v.validate(&mut dxil).expect("joined DXIL must pass dxil.dll validation");
        }
    }

    #[test]
    fn guarded_join_reads_refuses_unbounded_wrapping_inactive_lane_and_effects() {
        use crate::emit::shader::Shader;
        let build_unbounded = || {
            let mut s = Shader::new(false);
            s.threads = Some([64, 1, 1]);
            let b = s.entry;
            let i32t = s.t.i32;
            let zero = s.m.i32(0);
            let tid = s.dx_op(b, "threadId.i32", Attr::ReadNone, i32t, 93, &[zero]);
            let big = s.m.i32(0x9E37_79B1);
            let any = s.m.bin(b, Bin::Mul, tid, big);
            let k4 = s.m.i32(4);
            let any_p4 = s.m.bin(b, Bin::Add, any, k4);
            let h = s.root_srv_handle(0);
            let uav = s.root_uav_handle(0);
            let (_, l0) = emit_raw_srv_load(&mut s, b, h, any, 1, false);
            let (_, l1) = emit_raw_srv_load(&mut s, b, h, any_p4, 1, false);
            let sum = s.m.bin(b, Bin::Add, l0[0], l1[0]);
            let out = s.m.cast(b, Cast::Bitcast, sum, i32t);
            let u = s.m.undef(i32t);
            let m1 = s.m.i8(1);
            s.dx_op(b, "rawBufferStore.i32", Attr::NoUnwind, s.t.void, 140, &[uav, zero, u, out, u, u, u, m1, k4]);
            s.m.terminate(b, Term::Ret);
            s
        };
        // Guarded refuses unbounded `any` and `any + 4`; opt-in `pc_join_reads` joins it.
        let mut guarded = build_unbounded();
        assert!(!guarded.m.revert_join_reads());
        assert_eq!(raw_srv_masks_in(&guarded.m, guarded.entry), vec![(1, false), (1, false)]);
        let mut pc = build_unbounded();
        assert!(pc.m.pc_join_reads());
        assert_eq!(raw_srv_masks_in(&pc.m, pc.entry), vec![(3, false)]);

        // Now verify wrapping constants, misaligned 16B straddle, WaveReadLaneAt, effect barrier,
        // and lane-4 status extract are all rejected by `revert_join_reads`.
        let mut s = Shader::new(false);
        s.threads = Some([64, 1, 1]);
        let b = s.entry;
        let i32t = s.t.i32;
        let zero = s.m.i32(0);
        let tid = s.dx_op(b, "threadId.i32", Attr::ReadNone, i32t, 93, &[zero]);
        let big = s.m.i32(0x9E37_79B1);
        let any = s.m.bin(b, Bin::Mul, tid, big);
        let h0 = s.root_srv_handle(0);
        let h1 = s.root_srv_handle(1);
        let h2 = s.root_srv_handle(2);
        let h3 = s.root_srv_handle(3);
        let h4 = s.root_srv_handle(4);
        let uav = s.root_uav_handle(0);
        let k4 = s.m.i32(4);
        let u = s.m.undef(i32t);
        let m1 = s.m.i8(1);

        // A: Wrapping constants `0xFFFF_FFF4` and `0x0000_0000` (signed -12 and 0).
        let near_end = s.m.i32(0xFFFF_FFF4);
        let (_, wa) = emit_raw_srv_load(&mut s, b, h0, near_end, 1, false);
        let (_, wb) = emit_raw_srv_load(&mut s, b, h0, zero, 1, false);

        // B: Misaligned 16B run `(any << 4) + 4, +8, +12, +16`:
        // +4/+8/+12 fit (`rem=4, 4+12<=16` -> v3), +16 MUST NOT join (`4+16>16` -> stays v1).
        let a16 = s.m.bin(b, Bin::Shl, any, k4);
        let mut acc = s.m.bin(b, Bin::Add, wa[0], wb[0]);
        for d in [4u32, 8, 12, 16] {
            let kd = s.m.i32(d);
            let off = s.m.bin(b, Bin::Add, a16, kd);
            let (_, l) = emit_raw_srv_load(&mut s, b, h1, off, 1, false);
            acc = s.m.bin(b, Bin::Add, acc, l[0]);
        }

        // C: `WaveReadLaneAt(any & 0xff, 63)` +0/+4 (inactive lane — NEVER trusted!).
        let m255 = s.m.i32(0xFF);
        let small = s.m.bin(b, Bin::And, any, m255);
        let lane63 = s.m.i32(63);
        let inactive = s.dx_op(b, "waveReadLaneAt.i32", Attr::ReadOnly, i32t, 117, &[small, lane63]);
        let in_p4 = s.m.bin(b, Bin::Add, inactive, k4);
        let (_, ic0) = emit_raw_srv_load(&mut s, b, h2, inactive, 1, false);
        let (_, ic1) = emit_raw_srv_load(&mut s, b, h2, in_p4, 1, false);
        acc = s.m.bin(b, Bin::Add, acc, ic0[0]);
        acc = s.m.bin(b, Bin::Add, acc, ic1[0]);

        // D: Intervening store breaks region between `small + 0` and `small + 4`.
        let sp4 = s.m.bin(b, Bin::Add, small, k4);
        let (_, rd0) = emit_raw_srv_load(&mut s, b, h3, small, 1, false);
        let st_v = s.m.cast(b, Cast::Bitcast, rd0[0], i32t);
        s.dx_op(b, "rawBufferStore.i32", Attr::NoUnwind, s.t.void, 140, &[uav, zero, u, st_v, u, u, u, m1, k4]);
        let (_, rd1) = emit_raw_srv_load(&mut s, b, h3, sp4, 1, false);
        acc = s.m.bin(b, Bin::Add, acc, rd1[0]);

        // E: Lane-4 status extract forbids coalescing.
        let (ld_st, re0) = emit_raw_srv_load(&mut s, b, h4, small, 1, false);
        let _status = s.m.extract(b, ld_st, 4);
        let (_, re1) = emit_raw_srv_load(&mut s, b, h4, sp4, 1, false);
        acc = s.m.bin(b, Bin::Add, acc, re0[0]);
        acc = s.m.bin(b, Bin::Add, acc, re1[0]);

        let out = s.m.cast(b, Cast::Bitcast, acc, i32t);
        s.dx_op(b, "rawBufferStore.i32", Attr::NoUnwind, s.t.void, 140, &[uav, k4, u, out, u, u, u, m1, k4]);
        s.m.terminate(b, Term::Ret);

        assert!(s.m.revert_join_reads()); // Only B's +4/+8/+12 should join!
        assert!(s.m.well_formed().is_ok());
        assert_eq!(
            raw_srv_masks_in(&s.m, b),
            vec![
                (1, false), (1, false), // A: refused
                (7, false), (1, false), // B: +4/+8/+12 joined, +16 refused
                (1, false), (1, false), // C: WaveReadLaneAt refused
                (1, false), (1, false), // D: intervening store refused
                (1, false), (1, false), // E: status lane 4 refused
            ]
        );
    }

    #[test]
    fn strengthened_bounds_prove_ops_and_dominating_guards_without_trusting_inactive_lanes() {
        let mut m = Module::default();
        let [entry, body, exit] = std::array::from_fn(|_| m.new_block());
        let i32t = m.int(32);
        let i16t = m.int(16);
        let f32t = m.float();
        let x = input(&mut m, entry, 0);
        let big = m.i32(0x9E37_79B1);
        let any = m.bin(entry, Bin::Mul, x, big);
        let k0 = m.i32(0);
        let k4 = m.i32(4);
        let k10 = m.i32(10);
        let k16 = m.i32(16);
        let k20 = m.i32(20);
        let k255 = m.i32(0xFF);
        let k500 = m.i32(500);
        let k512 = m.i32(512);
        let k100 = m.i32(100);
        let k1000 = m.i32(1000);
        let k1023 = m.i32(1023);

        // Ubfe width & value tightening.
        let ubfe_w = call(&mut m, entry, "dx.op.tertiary.i32", i32t, 52, &[k10, k0, any]);
        assert_eq!(m.proven_most_whatever_lane(ubfe_w), Some(1023));
        let low8 = m.bin(entry, Bin::And, any, k255);
        let ubfe_v = call(&mut m, entry, "dx.op.tertiary.i32", i32t, 52, &[k16, k4, low8]);
        assert_eq!(m.proven_most_whatever_lane(ubfe_v), Some(0xF));

        // LShr, ZExt, Trunc, UMin, UMax, IMax/IMin, AShr.
        let lshr = m.bin(entry, Bin::LShr, any, k20);
        assert_eq!(m.proven_most_whatever_lane(lshr), Some(0xFFF));
        let tr16 = m.cast(entry, Cast::Trunc, any, i16t);
        let zx16 = m.cast(entry, Cast::ZExt, tr16, i32t);
        assert_eq!(m.proven_most_whatever_lane(zx16), Some(0xFFFF));
        let umin_v = call(&mut m, entry, "dx.op.binary.i32", i32t, UMIN as u32, &[any, k1000]);
        assert_eq!(m.proven_most_whatever_lane(umin_v), Some(1000));
        let low10 = m.bin(entry, Bin::And, any, k1023);
        let umax_v = call(&mut m, entry, "dx.op.binary.i32", i32t, UMAX as u32, &[low8, low10]);
        assert_eq!(m.proven_most_whatever_lane(umax_v), Some(1023));
        let imax_v = call(&mut m, entry, "dx.op.binary.i32", i32t, 37, &[any, k0]);
        assert_eq!(m.proven_most_whatever_lane(imax_v), Some(0x7FFF_FFFF));
        let imin_v = call(&mut m, entry, "dx.op.binary.i32", i32t, 38, &[imax_v, k500]);
        assert_eq!(m.proven_most_whatever_lane(imin_v), Some(500));
        let ashr_ok = m.bin(entry, Bin::AShr, zx16, k4);
        assert_eq!(m.proven_most_whatever_lane(ashr_ok), Some(0xFFF));
        let ashr_bad = m.bin(entry, Bin::AShr, any, k4);
        assert_eq!(m.proven_most_whatever_lane(ashr_bad), None);

        // Select condition narrowing (unsigned OK, signed refused).
        let c_ult = m.cmp(entry, pred::IULT, any, k512);
        let sel_ult = m.select(entry, c_ult, any, k100);
        assert_eq!(m.proven_most_whatever_lane(sel_ult), Some(511));
        let c_uge = m.cmp(entry, pred::IUGE, any, k512);
        let sel_uge = m.select(entry, c_uge, k100, any);
        assert_eq!(m.proven_most_whatever_lane(sel_uge), Some(511));
        let c_slt = m.cmp(entry, pred::SLT, any, k512);
        let sel_slt = m.select(entry, c_slt, any, k100);
        assert_eq!(m.proven_most_whatever_lane(sel_slt), None);

        // Extract(UMul), LegacyF32ToF16, Countbits, WaveReadLaneFirst vs WaveReadLaneAt.
        let magic = m.i32(0x1000_0000);
        let hi_mul = umulh(&mut m, entry, any, magic);
        assert_eq!(m.proven_most_whatever_lane(hi_mul), Some(0x0FFF_FFFF));
        let f_any = m.cast(entry, Cast::Bitcast, any, f32t);
        let f16_v = call(&mut m, entry, "dx.op.legacyF32ToF16", i32t, 130, &[f_any]);
        assert_eq!(m.proven_most_whatever_lane(f16_v), Some(0xFFFF));
        let cbits = call(&mut m, entry, "dx.op.unaryBits.i32", i32t, 31, &[any]);
        assert_eq!(m.proven_most_whatever_lane(cbits), Some(32));
        let first_lane = call(&mut m, entry, "dx.op.waveReadLaneFirst.i32", i32t, 118, &[low8]);
        assert_eq!(m.proven_most_whatever_lane(first_lane), Some(255));
        let lane63 = m.i32(63);
        let at_lane = call(&mut m, entry, "dx.op.waveReadLaneAt.i32", i32t, 117, &[low8, lane63]);
        assert_eq!(m.proven_most_whatever_lane(at_lane), None);

        // Dominating branch-guard proof in `revert_bound`: loop `phi` (`0, phi + 1`) has no
        // standalone `proven_most`, yet inside `CondBr(phi < 128, body, exit)` `UMin((phi << 4) + 12,
        // 0x7FFF_FFC0)` is proven redundant, while `UMin(phi, 64)` stays!
        let k128 = m.i32(128);
        let k1 = m.i32(1);
        let k12 = m.i32(12);
        let k64 = m.i32(64);
        let clamp = m.i32(0x7FFF_FFC0);
        let loop_hdr = m.new_block();
        m.terminate(entry, Term::Br(loop_hdr));
        let phi = m.phi(loop_hdr, i32t);
        let cond = m.cmp(loop_hdr, pred::IULT, phi, k128);
        m.terminate(loop_hdr, Term::CondBr(cond, body, exit));
        let shifted = m.bin(body, Bin::Shl, phi, k4);
        let off = m.bin(body, Bin::Add, shifted, k12);
        let drop_ok = call(&mut m, body, "dx.op.binary.i32", i32t, UMIN as u32, &[off, clamp]);
        let keep_tight = call(&mut m, body, "dx.op.binary.i32", i32t, UMIN as u32, &[phi, k64]);
        let next_i = m.bin(body, Bin::Add, phi, k1);
        m.terminate(body, Term::Br(loop_hdr));
        m.set_phi(phi, vec![(k0, entry), (next_i, body)]);
        m.terminate(exit, Term::Ret);

        assert_eq!(m.proven_most_whatever_lane(phi), None);
        assert!(m.revert_bound());
        assert!(m.well_formed().is_ok());
        let V::Inst(ok_id) = drop_ok else { unreachable!() };
        let V::Inst(keep_id) = keep_tight else { unreachable!() };
        assert!(matches!(m.insts[ok_id as usize].op, Op::Bin(Bin::Or, ..)));
        assert!(matches!(m.insts[keep_id as usize].op, Op::Call(..)));
    }

    #[test]
    fn guarded_join_reads_uses_dominating_branch_guards_and_respects_opt_out() {
        use crate::emit::shader::Shader;
        let build = || {
            let mut s = Shader::new(false);
            s.threads = Some([64, 1, 1]);
            let entry = s.entry;
            let body = s.m.new_block();
            let exit = s.m.new_block();
            let i32t = s.t.i32;
            let zero = s.m.i32(0);
            let k4 = s.m.i32(4);
            let k12 = s.m.i32(12);
            let k65536 = s.m.i32(65536);
            let tid = s.dx_op(entry, "threadId.i32", Attr::ReadNone, i32t, 93, &[zero]);
            let big = s.m.i32(0x9E37_79B1);
            let any = s.m.bin(entry, Bin::Mul, tid, big);
            let cond = s.m.cmp(entry, pred::IULT, any, k65536);
            s.m.terminate(entry, Term::CondBr(cond, body, exit));

            let h = s.root_srv_handle(0);
            let uav = s.root_uav_handle(0);
            // `any * 12` is only 4B-aligned (`even_low_bits == 2`), so alignment rule cannot prove it;
            // ONLY dominating branch guard `any < 65536` proves `any * 12 <= 786420 << 2^32`!
            let base = s.m.bin(body, Bin::Mul, any, k12);
            let off4 = s.m.bin(body, Bin::Add, base, k4);
            let (_, l0) = emit_raw_srv_load(&mut s, body, h, base, 1, false);
            let (_, l1) = emit_raw_srv_load(&mut s, body, h, off4, 1, false);
            let sum = s.m.bin(body, Bin::Add, l0[0], l1[0]);
            let out = s.m.cast(body, Cast::Bitcast, sum, i32t);
            let u = s.m.undef(i32t);
            let m1 = s.m.i8(1);
            s.dx_op(body, "rawBufferStore.i32", Attr::NoUnwind, s.t.void, 140, &[uav, zero, u, out, u, u, u, m1, k4]);
            s.m.terminate(body, Term::Br(exit));
            s.m.terminate(exit, Term::Ret);
            (s, body)
        };
        let (mut s_on, body_on) = build();
        assert!(s_on.m.revert_join_reads());
        assert!(s_on.m.well_formed().is_ok());
        assert_eq!(raw_srv_masks_in(&s_on.m, body_on), vec![(3, false)]);

        // Verify `LARP_SHADER_REVERT=0` cleanly disables guarded join even under full `MODULE`,
        // while default `ALL_RULES` (`0x3f`) coalesces it during `optimise(MODULE)`.
        let (mut s_off, body_off) = build();
        crate::emit::with_shader_revert(0, || {
            s_off.m.optimise(super::MODULE);
        });
        assert_eq!(raw_srv_masks_in(&s_off.m, body_off), vec![(1, false), (1, false)]);
        let (mut s_full, body_full) = build();
        crate::emit::with_shader_revert(ALL_RULES, || {
            s_full.m.optimise(super::MODULE);
        });
        assert_eq!(raw_srv_masks_in(&s_full.m, body_full), vec![(3, false)]);
    }

    #[test]
    fn phi_bounds_handle_acyclic_and_conditional_preservation_and_pc_bound_drop_works_opt_in() {
        let mut m = Module::default();
        let [entry, a, b, join, loop_b, exit] = std::array::from_fn(|_| m.new_block());
        let i32t = m.int(32);
        let x = input(&mut m, entry, 0);
        let big = m.i32(0x9E37_79B1);
        let any = m.bin(entry, Bin::Mul, x, big);
        let k0 = m.i32(0);
        let k10 = m.i32(10);
        let k200 = m.i32(200);
        let k255 = m.i32(255);
        let low8 = m.bin(entry, Bin::And, any, k255);
        let c = m.cmp(entry, pred::EQ, low8, k0);
        m.terminate(entry, Term::CondBr(c, a, b));
        m.terminate(a, Term::Br(join));
        m.terminate(b, Term::Br(join));
        let phi_acyc = m.phi(join, i32t);
        m.set_phi(phi_acyc, vec![(k10, a), (k200, b)]);
        m.terminate(join, Term::Br(loop_b));
        let phi_keep = m.phi(loop_b, i32t);
        let next_keep = m.select(loop_b, c, low8, phi_keep);
        m.set_phi(phi_keep, vec![(phi_acyc, join), (next_keep, loop_b)]);
        let clamp = m.i32(0x7FFF_FFC0);
        let _unproven = call(&mut m, loop_b, "dx.op.binary.i32", i32t, UMIN as u32, &[any, clamp]);
        m.terminate(loop_b, Term::CondBr(c, exit, loop_b));
        m.terminate(exit, Term::Ret);

        assert_eq!(m.proven_most_whatever_lane(phi_acyc), Some(200));
        assert_eq!(m.proven_most_whatever_lane(phi_keep), Some(255));
        assert!(!m.revert_bound(), "unproven UMin(any, 0x7FFF_FFC0) must stay");
        assert!(m.pc_drop_offset_bounds(), "opt-in PC_NO_OFFSET_BOUND drops it");
        assert!(m.well_formed().is_ok());
    }

    // ---- BandAid 0.0.4 exact `revert_udiv` + mask tests ----

    fn made_of(m: &Module, results: &[V], wanted: impl Fn(&Op) -> bool) -> bool {
        let mut seen = vec![false; m.insts.len()];
        let mut work = results.to_vec();
        let mut found = false;
        while let Some(v) = work.pop() {
            let V::Inst(i) = v else { continue };
            if std::mem::replace(&mut seen[i as usize], true) {
                continue;
            }
            found |= wanted(&m.insts[i as usize].op);
            for_each_operand(&m.insts[i as usize].op, |o| work.push(o));
        }
        found
    }

    fn opaque_input(m: &mut Module, block: usize, n: u32) -> V {
        let i32t = m.int(32);
        let ty = m.func_ty(i32t, vec![i32t, i32t]);
        let f = m.function("dx.op.loadInput.i32", ty, Some(Attr::ReadNone), false);
        let (code, component) = (m.i32(4), m.i32(n));
        m.call(block, f, vec![code, component])
    }

    fn umulh64(m: &mut Module, block: usize, a: V, b: V) -> V {
        let (i32t, i64t) = (m.int(32), m.int(64));
        let a = m.cast(block, Cast::ZExt, a, i64t);
        let b = m.cast(block, Cast::ZExt, b, i64t);
        let product = m.bin(block, Bin::Mul, a, b);
        let k32 = m.int_const(i64t, 32);
        let high = m.bin(block, Bin::LShr, product, k32);
        m.cast(block, Cast::Trunc, high, i32t)
    }

    fn shared_cbuf(m: &mut Module, b: usize) -> V {
        let i32t = m.int(32);
        let (slot, row) = (m.i32(0), m.i32(1));
        let handle = call(
            m,
            b,
            "dx.op.createHandleFromBinding",
            i32t,
            CREATE_HANDLE_FROM_BINDING as u32,
            &[slot],
        );
        call(
            m,
            b,
            "dx.op.cbufferLoadLegacy.i32",
            i32t,
            CBUFFER_LOAD_LEGACY as u32,
            &[handle, row],
        )
    }

    /// `r = 1.0 / a` moved to the nearest float as `Lower::rcp_rounded` writes it.
    fn rounded_rcp(m: &mut Module, b: usize, a: V, r: V) -> V {
        let (f32t, i32t) = (m.float(), m.int(32));
        let ab = m.cast(b, Cast::Bitcast, a, i32t);
        let r0 = m.cast(b, Cast::Bitcast, r, i32t);
        let (frac, hidden) = (m.i32(0x7F_FFFF), m.i32(0x80_0000));
        let (zero, one, k23, k255) = (m.i32(0), m.i32(1), m.i32(23), m.i32(255));
        let ma = m.bin(b, Bin::And, ab, frac);
        let ma = m.bin(b, Bin::Or, ma, hidden);
        let e = m.bin(b, Bin::LShr, ab, k23);
        let e = m.bin(b, Bin::And, e, k255);
        let e1 = m.bin(b, Bin::Sub, e, one);
        let top = m.i32(250);
        let normal = m.cmp(b, pred::IULE, e1, top);
        let mr = m.bin(b, Bin::And, r0, frac);
        let mr = m.bin(b, Bin::Or, mr, hidden);
        let d = m.bin(b, Bin::Mul, ma, mr);
        let (abs, exp) = (m.i32(0x7FFF_FFFF), m.i32(0x7F80_0000));
        let inv = m.bin(b, Bin::And, r0, abs);
        let inv = m.cast(b, Cast::Bitcast, inv, f32t);
        let scale = m.bin(b, Bin::And, ab, exp);
        let scale = m.cast(b, Cast::Bitcast, scale, f32t);
        let inv = m.bin(b, Bin::Mul, inv, scale);
        let ulp = m.f32(0x3400_0000);
        let inv = m.bin(b, Bin::Mul, inv, ulp);
        let df = m.cast(b, Cast::SiToFp, d, f32t);
        let off = m.bin(b, Bin::Mul, df, inv);
        let off = call(m, b, "dx.op.unary.f32", f32t, 26, &[off]);
        let off = m.cast(b, Cast::FpToSi, off, i32t);
        let rb = m.bin(b, Bin::Sub, r0, off);
        let mr = m.bin(b, Bin::And, rb, frac);
        let mr = m.bin(b, Bin::Or, mr, hidden);
        let d = m.bin(b, Bin::Mul, ma, mr);
        let d2 = m.bin(b, Bin::Shl, d, one);
        let nma = m.bin(b, Bin::Sub, zero, ma);
        let high = m.cmp(b, pred::SGT, d2, ma);
        let down = m.select(b, high, one, zero);
        let rb = m.bin(b, Bin::Sub, rb, down);
        let low = m.cmp(b, pred::SLT, d2, nma);
        let up = m.select(b, low, one, zero);
        let rb = m.bin(b, Bin::Add, rb, up);
        let rb = m.select(b, normal, rb, r0);
        m.cast(b, Cast::Bitcast, rb, f32t)
    }

    #[derive(Clone, Copy, PartialEq, Eq, Debug)]
    enum UdivForm {
        Legacy,
        Scalar { unfolded: bool },
        Pixel,
        Rounded,
        Rounded64,
    }

    fn divide_converting_form(
        m: &mut Module,
        b: usize,
        x: V,
        y: V,
        converted: V,
        form: UdivForm,
    ) -> (V, V) {
        let (f32t, i32t, i1t) = (m.float(), m.int(32), m.int(1));
        let (zero, one) = (m.i32(0), m.i32(1));
        let fy = m.cast(b, Cast::UiToFp, converted, f32t);
        let fone = m.f32(1.0f32.to_bits());
        let mut rcp = m.bin_flags(b, Bin::SDiv, fone, fy, crate::emit::bitcode::fmf::ARCP);
        if matches!(form, UdivForm::Rounded | UdivForm::Rounded64) {
            rcp = rounded_rcp(m, b, fy, rcp);
        }
        let scale = m.f32(RCP_SCALE);
        let product = m.bin(b, Bin::Mul, scale, rcp);
        let scaled = match form {
            UdivForm::Scalar { unfolded: true } => {
                let fzero = m.f32(0);
                let a = m.cmp(b, pred::OEQ, scale, fzero);
                let c = m.cmp(b, pred::OEQ, rcp, fzero);
                let none = m.bin(b, Bin::Or, a, c);
                m.select(b, none, fzero, product)
            }
            _ => {
                let fzero = m.f32(0);
                let none = m.cmp(b, pred::OEQ, rcp, fzero);
                m.select(b, none, fzero, product)
            }
        };
        let mut z0 = m.cast(b, Cast::FpToUi, scaled, i32t);
        if matches!(
            form,
            UdivForm::Scalar { .. } | UdivForm::Pixel | UdivForm::Rounded | UdivForm::Rounded64
        ) {
            let first = call(
                m,
                b,
                "dx.op.waveReadLaneFirst.i32",
                i32t,
                WAVE_READ_LANE_FIRST as u32,
                &[z0],
            );
            z0 = if matches!(form, UdivForm::Pixel | UdivForm::Rounded | UdivForm::Rounded64) {
                let helper = call(m, b, "dx.op.isHelperLane.i1", i1t, IS_HELPER_LANE as u32, &[]);
                m.select(b, helper, z0, first)
            } else {
                first
            };
        }
        let hi = |m: &mut Module, b: usize, a: V, bb: V| {
            if form == UdivForm::Rounded64 {
                umulh64(m, b, a, bb)
            } else {
                umulh(m, b, a, bb)
            }
        };
        let neg = m.bin(b, Bin::Sub, zero, y);
        let t = m.bin(b, Bin::Mul, neg, z0);
        let h = hi(m, b, z0, t);
        let z = m.bin(b, Bin::Add, z0, h);
        let q0 = hi(m, b, x, z);
        let p = m.bin(b, Bin::Mul, q0, y);
        let r0 = m.bin(b, Bin::Sub, x, p);
        let c1 = m.cmp(b, pred::IULE, y, r0);
        let s1 = m.bin(b, Bin::Sub, r0, y);
        let r1 = m.select(b, c1, s1, r0);
        let c2 = m.cmp(b, pred::IULE, y, r1);
        let s2 = m.bin(b, Bin::Sub, r1, y);
        let r2 = m.select(b, c2, s2, r1);
        let a1 = m.bin(b, Bin::Add, one, q0);
        let q1 = m.select(b, c1, a1, q0);
        let a2 = m.bin(b, Bin::Add, one, q1);
        let q2 = m.select(b, c2, a2, q1);
        (q2, r2)
    }

    fn lowered_divide_form(form: UdivForm) -> (Module, V, V, V, V) {
        let mut m = Module::default();
        let b = m.new_block();
        let x = opaque_input(&mut m, b, 0);
        let y = if form == UdivForm::Legacy {
            opaque_input(&mut m, b, 1)
        } else {
            shared_cbuf(&mut m, b)
        };
        let (q, r) = divide_converting_form(&mut m, b, x, y, y, form);
        m.terminate(b, Term::Ret);
        (m, x, y, q, r)
    }

    #[test]
    fn a_rounded_reciprocal_is_the_nearest_and_its_divide_reverts() {
        let mut m = Module::default();
        let b = m.new_block();
        let y = opaque_input(&mut m, b, 1);
        let f32t = m.float();
        let fy = m.cast(b, Cast::UiToFp, y, f32t);
        let fone = m.f32(1.0f32.to_bits());
        let r = m.bin_flags(b, Bin::SDiv, fone, fy, crate::emit::bitcode::fmf::ARCP);
        let rcp = rounded_rcp(&mut m, b, fy, r);
        m.terminate(b, Term::Ret);
        assert_eq!(m.rv_reciprocal_of(rcp), Some(fy));
        let mut divisors: Vec<u32> = EDGES.into_iter().chain(RECIPROCAL_ABOVE_FAILS).collect();
        for k in 1..32 {
            divisors.extend([(1u32 << k) - 1, 1 << k, (1 << k) + 1]);
        }
        let mut rng = Rng(0x5EED_0002);
        divisors.extend((0..10_000).map(|_| rng.sized()));
        for py in divisors {
            for ulps in [-1, 0, 1] {
                let got = Eval::new(&m, vec![(y, u64::from(py))], ulps).value(rcp) as u32;
                let want = if py == 0 {
                    f32::INFINITY.to_bits()
                } else {
                    ((1.0 / f64::from(py as f32)) as f32).to_bits()
                };
                assert_eq!(got, want, "{py} with the host's reciprocal {ulps} off");
            }
        }
        let (lowered, x, y, q, r) = lowered_divide_form(UdivForm::Rounded);
        for py in RECIPROCAL_ABOVE_FAILS {
            let inputs = vec![(x, u64::from(u32::MAX)), (y, u64::from(py))];
            let mut e = Eval::new(&lowered, inputs, 1);
            assert_eq!(
                (e.value(q) as u32, e.value(r) as u32),
                console(u32::MAX, py),
                "{py}"
            );
        }
    }

    #[test]
    fn a_divisor_negated_as_the_complement_of_one_less_reverts() {
        let build = |plus: u32| {
            let mut m = Module::default();
            let b = m.new_block();
            let x = opaque_input(&mut m, b, 0);
            let w = opaque_input(&mut m, b, 1);
            let k = m.i32(plus);
            let y = m.bin(b, Bin::Add, w, k);
            let (q, r) = divide_converting_form(&mut m, b, x, y, y, UdivForm::Legacy);
            m.terminate(b, Term::Ret);
            let (zero, ones) = (m.i32(0), m.i32(u32::MAX));
            let neg = m
                .insts
                .iter()
                .position(|inst| matches!(inst.op, Op::Bin(Bin::Sub, a, b, _) if a == zero && b == y))
                .expect("0 - y");
            m.insts[neg].op = Op::Bin(Bin::Xor, w, ones, 0);
            (m, x, w, q, r)
        };
        let (before, x, w, q, r) = build(1);
        let (mut after, ..) = build(1);
        assert!(after.revert_udiv());
        assert!(after.well_formed().is_ok());
        for (px, py) in pairs(10_000) {
            let inputs = vec![(x, u64::from(px)), (w, u64::from(py.wrapping_sub(1)))];
            let mut was = Eval::new(&before, inputs.clone(), 0);
            let mut is = Eval::new(&after, inputs, 0);
            let reverted = (is.value(q) as u32, is.value(r) as u32);
            assert_eq!(
                (was.value(q) as u32, was.value(r) as u32),
                reverted,
                "{px:#x} / {py:#x}"
            );
            assert_eq!(reverted, console(px, py), "{px:#x} / {py:#x}");
        }
        let (mut other, ..) = build(2);
        assert!(!other.revert_udiv(), "~w is not -(w + 2)");
    }

    #[test]
    fn each_form_the_lowering_writes_reverts_and_gives_the_same_bits_for_every_input() {
        for form in [
            UdivForm::Legacy,
            UdivForm::Scalar { unfolded: false },
            UdivForm::Pixel,
            UdivForm::Rounded,
            UdivForm::Rounded64,
        ] {
            let (before, x, y, q, r) = lowered_divide_form(form);
            let (mut after, ..) = lowered_divide_form(form);
            assert!(after.revert_udiv(), "{form:?}");
            assert!(after.well_formed().is_ok(), "{form:?}");
            let fptoui = |m: &Module| made_of(m, &[q, r], |op| matches!(op, Op::Cast(Cast::FpToUi, _)));
            assert!(
                fptoui(&before) && !fptoui(&after),
                "{form:?}: the reciprocal is no longer used"
            );
            for (px, py) in pairs(10_000) {
                let inputs = vec![(x, u64::from(px)), (y, u64::from(py))];
                let mut was = Eval::new(&before, inputs.clone(), 0);
                let mut is = Eval::new(&after, inputs, 0);
                let reverted = (is.value(q) as u32, is.value(r) as u32);
                assert_eq!(
                    (was.value(q) as u32, was.value(r) as u32),
                    reverted,
                    "{form:?}: {px:#x} / {py:#x}"
                );
                assert_eq!(reverted, console(px, py), "{form:?}: {px:#x} / {py:#x}");
            }
        }
    }

    #[test]
    fn a_first_lane_estimate_reverts_only_where_the_lanes_share_the_divisor() {
        let scalar = UdivForm::Scalar { unfolded: false };
        let one_block = |make: &dyn Fn(&mut Module, usize) -> V| {
            let reverts = [scalar, UdivForm::Pixel].map(|form| {
                let mut m = Module::default();
                let b = m.new_block();
                let x = opaque_input(&mut m, b, 0);
                let y = make(&mut m, b);
                divide_converting_form(&mut m, b, x, y, y, form);
                m.terminate(b, Term::Ret);
                m.revert_udiv()
            });
            assert_eq!(reverts[0], reverts[1], "the pixel program's form");
            reverts[0]
        };
        let i32t = |m: &mut Module| m.int(32);
        assert!(one_block(&|m, b| shared_cbuf(m, b)));
        assert!(one_block(&|m, b| {
            let (t, axis) = (i32t(m), m.i32(0));
            let group = call(m, b, "dx.op.groupId.i32", t, GROUP_ID as u32, &[axis]);
            let row = shared_cbuf(m, b);
            let sum = m.bin(b, Bin::Add, group, row);
            let k = m.i32(0xFFFF);
            call(m, b, "dx.op.binary.i32", t, UMIN as u32, &[sum, k])
        }));
        assert!(one_block(&|m, b| {
            let t = i32t(m);
            let own = opaque_input(m, b, 1);
            call(m, b, "dx.op.waveReadLaneFirst.i32", t, WAVE_READ_LANE_FIRST as u32, &[own])
        }));
        assert!(one_block(&|m, b| {
            let t = i32t(m);
            let (slot, k) = (m.i32(3), m.i32(16));
            let handle = call(
                m,
                b,
                "dx.op.createHandleFromBinding",
                t,
                CREATE_HANDLE_FROM_BINDING as u32,
                &[slot],
            );
            let offset = shared_cbuf(m, b);
            let at = m.bin(b, Bin::Add, offset, k);
            call(m, b, "dx.op.rawBufferLoad.i32", t, RAW_BUFFER_LOAD as u32, &[handle, at])
        }));
        // Per-lane values must NOT revert:
        assert!(!one_block(&|m, b| opaque_input(m, b, 1)));
        assert!(!one_block(&|m, b| {
            let (t, axis) = (i32t(m), m.i32(0));
            let thread = call(m, b, "dx.op.threadIdInGroup.i32", t, 95, &[axis]);
            let row = shared_cbuf(m, b);
            m.bin(b, Bin::Add, thread, row)
        }));
        assert!(!one_block(&|m, b| {
            let t = i32t(m);
            let slot = m.i32(3);
            let handle = call(
                m,
                b,
                "dx.op.createHandleFromBinding",
                t,
                CREATE_HANDLE_FROM_BINDING as u32,
                &[slot],
            );
            let at = opaque_input(m, b, 2);
            call(m, b, "dx.op.rawBufferLoad.i32", t, RAW_BUFFER_LOAD as u32, &[handle, at])
        }));

        // A join of shared values over per-lane paths is per-lane:
        let mut m = Module::default();
        let (entry, left, right, join) = (m.new_block(), m.new_block(), m.new_block(), m.new_block());
        let x = opaque_input(&mut m, entry, 0);
        let k = m.i32(0);
        let own = opaque_input(&mut m, entry, 1);
        let c = m.cmp(entry, pred::EQ, own, k);
        m.terminate(entry, Term::CondBr(c, left, right));
        let (a, b) = (shared_cbuf(&mut m, left), shared_cbuf(&mut m, right));
        m.terminate(left, Term::Br(join));
        m.terminate(right, Term::Br(join));
        let t = m.int(32);
        let y = m.phi(join, t);
        m.set_phi(y, vec![(a, left), (b, right)]);
        divide_converting_form(&mut m, join, x, y, y, scalar);
        m.terminate(join, Term::Ret);
        assert!(!m.revert_udiv(), "a join");

        // A buffer read in a loop: shared inside the loop, not after it.
        for inside in [false, true] {
            let mut m = Module::default();
            let (entry, body, after) = (m.new_block(), m.new_block(), m.new_block());
            let x = opaque_input(&mut m, entry, 0);
            m.terminate(entry, Term::Br(body));
            let t = m.int(32);
            let slot = m.i32(3);
            let handle = call(
                &mut m,
                body,
                "dx.op.createHandleFromBinding",
                t,
                CREATE_HANDLE_FROM_BINDING as u32,
                &[slot],
            );
            let at = shared_cbuf(&mut m, body);
            let y = call(
                &mut m,
                body,
                "dx.op.rawBufferLoad.i32",
                t,
                RAW_BUFFER_LOAD as u32,
                &[handle, at],
            );
            if inside {
                divide_converting_form(&mut m, body, x, y, y, scalar);
            }
            let (own, k) = (opaque_input(&mut m, body, 1), m.i32(7));
            let again = m.cmp(body, pred::NE, own, k);
            m.terminate(body, Term::CondBr(again, body, after));
            if !inside {
                divide_converting_form(&mut m, after, x, y, y, scalar);
            }
            m.terminate(after, Term::Ret);
            assert_eq!(m.revert_udiv(), inside, "inside={inside}");
        }
        // A constant buffer row after a loop is still shared.
        let mut m = Module::default();
        let (entry, body, after) = (m.new_block(), m.new_block(), m.new_block());
        let x = opaque_input(&mut m, entry, 0);
        m.terminate(entry, Term::Br(body));
        let y = shared_cbuf(&mut m, body);
        let (own, k) = (opaque_input(&mut m, body, 1), m.i32(7));
        let again = m.cmp(body, pred::NE, own, k);
        m.terminate(body, Term::CondBr(again, body, after));
        divide_converting_form(&mut m, after, x, y, y, scalar);
        m.terminate(after, Term::Ret);
        assert!(m.revert_udiv(), "a constant buffer's row after the loop");
    }

    #[test]
    fn a_rounded_reciprocal_with_one_piece_changed_is_left_alone() {
        let changes: [(&str, fn(&mut Module, &mut Inst) -> bool); 4] = [
            ("another bound", |m, inst| {
                let top = m.i32(250);
                let other = m.i32(251);
                match &mut inst.op {
                    Op::Cmp(pred::IULE, _, k) if *k == top => {
                        *k = other;
                        true
                    }
                    _ => false,
                }
            }),
            ("another step", |m, inst| {
                let ulp = m.f32(0x3400_0000);
                let other = m.f32(0x3480_0000);
                match &mut inst.op {
                    Op::Bin(Bin::Mul, _, k, _) if *k == ulp => {
                        *k = other;
                        true
                    }
                    _ => false,
                }
            }),
            ("a midpoint", |_, inst| match &mut inst.op {
                Op::Cmp(p @ pred::SGT, ..) => {
                    *p = pred::SGE;
                    true
                }
                _ => false,
            }),
            ("backwards", |_, inst| match &mut inst.op {
                Op::Cmp(p @ pred::SLT, ..) => {
                    *p = pred::SGT;
                    true
                }
                _ => false,
            }),
        ];
        for (what, change) in changes {
            let (mut m, ..) = lowered_divide_form(UdivForm::Rounded);
            let mut insts = std::mem::take(&mut m.insts);
            let changed = insts.iter_mut().map(|inst| change(&mut m, inst)).filter(|&c| c).count();
            m.insts = insts;
            assert_eq!(changed, 1, "{what}");
            assert!(!m.revert_udiv(), "{what} is not the lowering's");
        }
    }

    #[test]
    fn the_clean_up_reverts_the_scalar_divide_as_the_lowering_writes_it() {
        let build = || {
            let (mut m, x, y, q, r) = lowered_divide_form(UdivForm::Scalar { unfolded: true });
            m.blocks[0].term = None;
            let i32t = m.int(32);
            let void = m.void();
            let store_ty = m.func_ty(void, vec![i32t; 3]);
            let store = m.function("dx.op.bufferStore.i32", store_ty, Some(Attr::NoUnwind), false);
            let code = m.i32(69);
            m.call(0, store, vec![code, q, r]);
            m.terminate(0, Term::Ret);
            (m, x, y)
        };
        let stored = |m: &Module, inputs: &[(V, u64)]| -> Vec<u64> {
            let at = m.blocks[0]
                .body
                .iter()
                .rev()
                .find(|&&i| {
                    matches!(&m.insts[i as usize].op, Op::Call(f, _) if m.funcs[*f as usize].name == "dx.op.bufferStore.i32")
                })
                .copied()
                .expect("the store");
            let Op::Call(_, args) = &m.insts[at as usize].op else { unreachable!() };
            let mut e = Eval::new(m, inputs.to_vec(), 0);
            args[1..].iter().map(|&a| e.value(a)).collect()
        };
        let (before, x, y) = build();
        let (mut after, ..) = build();
        crate::emit::with_shader_revert(ALL_RULES, || {
            after.optimise(MODULE);
        });
        assert!(after.well_formed().is_ok());
        let has_udiv = after.insts.iter().any(|inst| matches!(inst.op, Op::Bin(Bin::UDiv, ..)));
        let has_urem = after.insts.iter().any(|inst| matches!(inst.op, Op::Bin(Bin::URem, ..)));
        assert!(has_udiv && has_urem, "scalar divide with unfolded legacy mul must revert");
        let mut rng = Rng(11);
        for _ in 0..10_000 {
            let (px, py) = (rng.sized(), rng.sized());
            let inputs = [(x, u64::from(px)), (y, u64::from(py))];
            assert_eq!(stored(&before, &inputs), stored(&after, &inputs), "{px:#x} / {py:#x}");
        }
    }

    #[test]
    fn the_clean_up_reverts_a_divide_by_a_bit_count_converted_a_byte_at_a_time() {
        let build = || {
            let mut m = Module::default();
            let b = m.new_block();
            let i32t = m.int(32);
            let x = opaque_input(&mut m, b, 0);
            let bits = shared_cbuf(&mut m, b);
            let y = call(&mut m, b, "dx.op.unaryBits.i32", i32t, 31, &[bits]);
            let ff = m.i32(0xFF);
            let byte = m.bin(b, Bin::And, y, ff);
            let (q, r) =
                divide_converting_form(&mut m, b, x, y, byte, UdivForm::Scalar { unfolded: true });
            let void = m.void();
            let store_ty = m.func_ty(void, vec![i32t; 3]);
            let store = m.function("dx.op.bufferStore.i32", store_ty, Some(Attr::NoUnwind), false);
            let code = m.i32(69);
            m.call(b, store, vec![code, q, r]);
            m.terminate(b, Term::Ret);
            (m, x, bits)
        };
        let stored = |m: &Module, inputs: &[(V, u64)]| -> Vec<u64> {
            let at = m.blocks[0]
                .body
                .iter()
                .rev()
                .find(|&&i| {
                    matches!(&m.insts[i as usize].op, Op::Call(f, _) if m.funcs[*f as usize].name == "dx.op.bufferStore.i32")
                })
                .copied()
                .expect("the store");
            let Op::Call(_, args) = &m.insts[at as usize].op else { unreachable!() };
            let mut e = Eval::new(m, inputs.to_vec(), 0);
            args[1..].iter().map(|&a| e.value(a)).collect()
        };
        let (before, x, bits) = build();
        let (mut after, ..) = build();
        crate::emit::with_shader_revert(ALL_RULES, || {
            after.optimise(MODULE);
        });
        assert!(after.well_formed().is_ok());
        let has_udiv = after.insts.iter().any(|inst| matches!(inst.op, Op::Bin(Bin::UDiv, ..)));
        let has_urem = after.insts.iter().any(|inst| matches!(inst.op, Op::Bin(Bin::URem, ..)));
        assert!(has_udiv && has_urem, "mask drop then scalar divide must revert");
        let mut rng = Rng(13);
        for _ in 0..10_000 {
            let (px, pbits) = (rng.sized(), rng.next());
            let inputs = [(x, u64::from(px)), (bits, u64::from(pbits))];
            assert_eq!(stored(&before, &inputs), stored(&after, &inputs), "{px:#x} / bits({pbits:#x})");
        }
    }

    #[test]
    fn a_shift_or_and_mask_of_a_value_proven_to_fit_is_the_value_and_others_stay() {
        let build = || {
            let mut m = Module::default();
            let b = m.new_block();
            let x = opaque_input(&mut m, b, 0);
            let (eight, low, k24, field) = (m.i32(8), m.i32(0xFFFF), m.i32(0xFF_FFFF), m.i32(0xFF00));
            let small = m.bin(b, Bin::And, x, low);
            let up = m.bin(b, Bin::Shl, small, eight);
            let fits = m.bin(b, Bin::LShr, up, eight);
            let wide_up = m.bin(b, Bin::Shl, x, eight);
            let wide = m.bin(b, Bin::LShr, wide_up, eight);
            let masked = m.bin(b, Bin::And, small, k24);
            let off = m.bin(b, Bin::And, small, field);
            let k23 = m.i32(0x7F_FFFF);
            let under = m.bin(b, Bin::And, x, k23);
            let s_up = m.bin(b, Bin::Shl, under, eight);
            let signed_fits = m.bin(b, Bin::AShr, s_up, eight);
            let over = m.bin(b, Bin::And, x, k24);
            let o_up = m.bin(b, Bin::Shl, over, eight);
            let signed_wide = m.bin(b, Bin::AShr, o_up, eight);
            m.terminate(b, Term::Ret);
            (m, x, [fits, wide, masked, off, signed_fits, signed_wide])
        };
        let (before, x, values) = build();
        let (mut after, ..) = build();
        assert!(after.revert_mask());
        assert!(after.well_formed().is_ok());
        let op = |v: V| match v {
            V::Inst(i) => after.insts[i as usize].op.clone(),
            _ => unreachable!(),
        };
        let [fits, wide, masked, off, signed_fits, signed_wide] = values;
        assert!(matches!(op(fits), Op::Bin(Bin::Or, ..)), "24-bit logical shift fits");
        assert!(matches!(op(wide), Op::Bin(Bin::LShr, ..)), "unbounded x stays");
        assert!(matches!(op(masked), Op::Bin(Bin::Or, ..)), "0xFFFFFF mask fits");
        assert!(matches!(op(off), Op::Bin(Bin::And, ..)), "non-bit-0 mask stays");
        assert!(matches!(op(signed_fits), Op::Bin(Bin::Or, ..)), "signed < 2^23 fits");
        assert!(matches!(op(signed_wide), Op::Bin(Bin::AShr, ..)), "signed < 2^24 may set sign bit");
        // Idempotent on second call.
        assert!(!after.revert_mask());
        let mut rng = Rng(24);
        for px in EDGES.into_iter().chain((0..10_000).map(|_| rng.next())) {
            for &v in &values {
                let mut was = Eval::new(&before, vec![(x, u64::from(px))], 0);
                let mut is = Eval::new(&after, vec![(x, u64::from(px))], 0);
                assert_eq!(was.value(v), is.value(v), "{px:#x}");
            }
        }
    }
}
