//! `LARP_QUAD_BRANCHES` (U6 R13, ported from Fidelity): a pixel program's per-lane branch around
//! a sample with implicit derivatives taken by each quad together, as the console's whole-quad
//! mode brings the quad to its sampler. A separate file of tests, so that they do not key the
//! translation (`build.rs` lists it among the auxiliary sources).
use crate::native::{HwStage, NativeProgram, ResourceType, RootParam, RootType, StageIo, UsedResource};
use crate::{io, ir, resource, structure};

const S_ENDPGM: u32 = 0xBF81_0000;

const fn s_mov_b32(sdst: u8, src0: u8) -> u32 {
    0xBE80_0000 | (sdst as u32) << 16 | 0x03 << 8 | src0 as u32
}

const fn s_load_dwordx4(dst: u8, base: u8) -> [u32; 2] {
    [0x3D << 26 | 0x02 << 18 | (dst as u32) << 6 | (base as u32 >> 1), 125 << 25]
}

const fn s_load_dwordx8(dst: u8, base: u8) -> [u32; 2] {
    [0x3D << 26 | 0x03 << 18 | (dst as u32) << 6 | (base as u32 >> 1), 125 << 25]
}

const fn vop1(op: u16, vdst: u8, src0: u16) -> u32 {
    0x7E00_0000 | (vdst as u32) << 17 | (op as u32) << 9 | (src0 as u32 & 0x1FF)
}

const fn vop2(op: u8, vdst: u8, vsrc1: u8, src0: u16) -> u32 {
    (op as u32) << 25 | (vdst as u32) << 17 | (vsrc1 as u32) << 9 | (src0 as u32 & 0x1FF)
}

const fn vop3(op: u16, vdst: u8, src0: u16, src1: u16, src2: u16) -> [u32; 2] {
    [
        0x35 << 26 | (op as u32 & 0x3FF) << 16 | vdst as u32,
        (src2 as u32 & 0x1FF) << 18 | (src1 as u32 & 0x1FF) << 9 | (src0 as u32 & 0x1FF),
    ]
}

const fn vopc(op: u32, vsrc1: u32, src0: u32) -> u32 {
    0x7C00_0000 | op << 17 | vsrc1 << 9 | src0
}

/// The head both programs share: the descriptors, the lane's number v4 (as a float in v5) and
/// v8..v11 = 0.
fn head() -> Vec<u32> {
    let mut words = vec![s_mov_b32(1, 0x80), s_mov_b32(3, 0x80)];
    words.extend_from_slice(&s_load_dwordx8(16, 0));
    words.extend_from_slice(&s_load_dwordx4(24, 2));
    // v_mbcnt_lo_u32_b32 v4, -1, 0; v_cvt_f32_u32 v5, v4; v8..v11 = 0
    words.extend_from_slice(&vop3(0x365, 4, 193, 128, 128));
    words.push(vop1(0x006, 5, 256 + 4));
    for r in 8..12 {
        words.push(vop1(0x001, r, 128));
    }
    words
}

/// The sample: coordinates (half the lane's number, 0.5), `image_sample v[8:11], v[6:7],
/// s[16:23], s[24:27] dmask:0xf dim:2D` (implicit derivatives).
fn sample() -> Vec<u32> {
    vec![
        vop2(0x08, 6, 5, 240),
        vop1(0x001, 7, 240),
        0x3C << 26 | 0x20 << 18 | 0xF << 8 | 1 << 3,
        (24 >> 2) << 21 | (16 >> 2) << 16 | 8 << 8 | 6,
    ]
}

/// A pixel program (a console wave of 32) that samples a 2D texture behind a branch on its
/// lane's number: lanes 0 and 1 (the top row of the first quad) take it, lanes 2 and 3 do not.
/// It exports v8..v11 (zero where it did not sample).
fn sample_behind_lane_branch_ps() -> (ir::Program, NativeProgram) {
    let mut words = head();
    // v_cmp_gt_u32 vcc_lo, 2, v4; s_and_saveexec_b32 s28, vcc_lo; s_cbranch_execz +4
    words.push(vopc(0xC4, 4, 130));
    words.push(0xBE80_0000 | 28 << 16 | 0x3C << 8 | 106);
    words.push(0xBF88_0000 | 4);
    words.extend(sample());
    // s_or_b32 exec_lo, exec_lo, s28; exp mrt0 v8, v9, v10, v11 done vm; s_endpgm
    words.push(0x8000_0000 | 0x10 << 23 | 126 << 16 | 28 << 8 | 126);
    words.extend_from_slice(&[0xF800_180F, 0x0B0A_0908, S_ENDPGM]);
    let table = |user_data: u8, slot: u8| RootParam {
        root: RootType::Table,
        table_offset_dwords: 0,
        sgprs: 1,
        base_register: 0,
        user_data,
        slot,
    };
    let used = |kind: ResourceType, dwords: u8, user_data: u8, slot: u8| UsedResource {
        kind,
        root: RootType::Table,
        table_offset_dwords: 0,
        lower_bound: 0,
        stride: 0,
        dwords,
        user_data,
        slot,
    };
    let native = NativeProgram {
        stage: HwStage::Ps,
        wave64: false,
        vgprs: 16,
        layout: vec![table(0, 0), table(2, 1)],
        used: vec![used(ResourceType::Srv, 8, 0, 0), used(ResourceType::Sampler, 4, 2, 1)],
        io: StageIo::Ps { inputs: Vec::new(), input_addr: 0, db_shader_control: 0, cb_shader_mask: 0xF, patches: Vec::new() },
        code: words.iter().flat_map(|w| w.to_le_bytes()).collect(),
    };
    let p = ir::build(&native.code, native.wave64, native.vgprs).expect("ir::build");
    (p, native)
}

/// The same with the branch inside another: lanes 0..2 take the outer one (lane < 3), lanes 0
/// and 1 the inner one (lane < 2), where it samples.
fn sample_behind_nested_lane_branches_ps() -> ir::Program {
    let mut words = head();
    // outer: v_cmp_gt_u32 vcc_lo, 3, v4; s_and_saveexec_b32 s29, vcc_lo; s_cbranch_execz +9
    words.push(vopc(0xC4, 4, 131));
    words.push(0xBE80_0000 | 29 << 16 | 0x3C << 8 | 106);
    words.push(0xBF88_0000 | 9);
    // inner: v_cmp_gt_u32 vcc_lo, 2, v4; s_and_saveexec_b32 s28, vcc_lo; s_cbranch_execz +4
    words.push(vopc(0xC4, 4, 130));
    words.push(0xBE80_0000 | 28 << 16 | 0x3C << 8 | 106);
    words.push(0xBF88_0000 | 4);
    words.extend(sample());
    words.push(0x8000_0000 | 0x10 << 23 | 126 << 16 | 28 << 8 | 126);
    words.push(0x8000_0000 | 0x10 << 23 | 126 << 16 | 29 << 8 | 126);
    words.extend_from_slice(&[0xF800_180F, 0x0B0A_0908, S_ENDPGM]);
    ir::build(&words.iter().flat_map(|w| w.to_le_bytes()).collect::<Vec<u8>>(), false, 16).expect("ir::build")
}

/// A program lowered with the structure `st`, the quad branches' form on (`quads`) or off.
fn lower_ps(p: &ir::Program, native: &NativeProgram, st: &structure::Structured, quads: bool) -> Vec<u8> {
    let res = resource::track(p, &native.layout, native.stage, Some(st)).expect("resource::track");
    let stage_io = io::raise(p, native).expect("io::raise");
    let target = super::SigElement {
        name: "SV_Target".into(),
        index: 0,
        kind: 16,
        comp: 9,
        interp: 0,
        row: Some(0),
        col: 0,
        cols: 4,
        usage: 15,
        half: false,
    };
    let lower = || {
        super::lower(&super::Parts {
            native,
            p,
            st,
            io: &stage_io,
            res: &res,
            inputs: Vec::new(),
            outputs: vec![target.clone()],
            prims: Vec::new(),
            mesh_stride: 0,
        })
        .expect("lower")
        .dxil
    };
    if quads { super::with_quad_branches(lower) } else { lower() }
}

fn names(dxil: &[u8]) -> Vec<String> {
    super::int_image_load_tests::dxil_names(dxil)
}

#[test]
fn a_sample_behind_a_lane_branch_has_its_whole_quad() {
    let (p, native) = sample_behind_lane_branch_ps();
    let sample_block = p.blocks.iter().position(|b| b.insts.iter().any(|i| i.name() == "image_sample")).expect("the sample");
    let per_lane = structure::structure(&p).expect("structure");
    let whole = super::quad_blocks(&per_lane).expect("quad_blocks");
    assert!(!whole[sample_block], "per lane, the quad is apart at the sample");
    let branches = super::branches_apart_quads(&p, &per_lane).expect("branches");
    assert_eq!(branches.len(), 1, "one branch keeps the quad apart: {branches:?}");
    let together = crate::emit::quads_together(&p, &per_lane).expect("taken by the quad");
    assert_eq!(together.wide.len(), 1);
    assert!(super::quad_blocks(&together).expect("quad_blocks")[sample_block], "taken by the quad, the quad is whole there");
    // The quad decides with quad reads of each lane's bit; the sample stays, with implicit
    // derivatives, now where the whole quad is.
    super::take_quad_wide();
    let on = names(&lower_ps(&p, &native, &together, true));
    assert_eq!(super::take_quad_wide(), 1, "one branch taken by the quad");
    assert!(on.iter().any(|n| n == "dx.op.quadReadLaneAt.i32"), "the quad's decision: {on:?}");
    assert!(on.iter().any(|n| n == "dx.op.sample.f32"), "the sample: {on:?}");
    // Per lane (as before, and as `LARP_QUAD_BRANCHES=off` leaves it): no quad reads.
    let off = names(&lower_ps(&p, &native, &per_lane, false));
    assert_eq!(super::take_quad_wide(), 0);
    assert!(!off.iter().any(|n| n == "dx.op.quadReadLaneAt.i32"), "per lane: {off:?}");
    assert!(off.iter().any(|n| n == "dx.op.sample.f32"), "per lane, the sample: {off:?}");
}

#[test]
fn a_sample_behind_nested_lane_branches_has_its_whole_quad() {
    let (_, native) = sample_behind_lane_branch_ps();
    let p = sample_behind_nested_lane_branches_ps();
    let sample_block = p.blocks.iter().position(|b| b.insts.iter().any(|i| i.name() == "image_sample")).expect("the sample");
    let per_lane = structure::structure(&p).expect("structure");
    assert!(!super::quad_blocks(&per_lane).expect("quad_blocks")[sample_block]);
    let together = crate::emit::quads_together(&p, &per_lane).expect("taken by the quad");
    assert_eq!(together.wide.len(), 2, "both branches: {:?}", together.wide);
    assert!(super::quad_blocks(&together).expect("quad_blocks")[sample_block]);
    super::take_quad_wide();
    let on = names(&lower_ps(&p, &native, &together, true));
    assert_eq!(super::take_quad_wide(), 2, "two branches taken by the quad");
    assert!(on.iter().any(|n| n == "dx.op.sample.f32"), "the sample: {on:?}");
}

#[test]
fn a_program_whose_quads_stay_whole_needs_no_quad_branch() {
    // A sample before any branch: the quad is whole there, nothing is widened, and the program
    // is translated exactly as with the switch off.
    let mut words = head();
    words.extend(sample());
    words.extend_from_slice(&[0xF800_180F, 0x0B0A_0908, S_ENDPGM]);
    let p = ir::build(&words.iter().flat_map(|w| w.to_le_bytes()).collect::<Vec<u8>>(), false, 16).expect("ir::build");
    let per_lane = structure::structure(&p).expect("structure");
    assert_eq!(super::branches_apart_quads(&p, &per_lane).expect("branches"), Vec::<usize>::new());
    assert!(crate::emit::quads_together(&p, &per_lane).is_none());
    let (_, native) = sample_behind_lane_branch_ps();
    let native = NativeProgram { code: words.iter().flat_map(|w| w.to_le_bytes()).collect(), ..native };
    assert_eq!(lower_ps(&p, &native, &per_lane, true), lower_ps(&p, &native, &per_lane, false));
}

#[test]
fn the_switch_is_on_unless_set_off() {
    assert!(crate::emit::with_quad_branches(true, crate::emit::quad_branches_on));
    assert!(!crate::emit::with_quad_branches(false, crate::emit::quad_branches_on));
    for (value, on) in [(None, true), (Some("1"), true), (Some("on"), true), (Some("0"), false), (Some(" off "), false), (Some("OFF"), false)] {
        assert_eq!(crate::emit::quad_branches_requested(value), on, "{value:?}");
    }
}
