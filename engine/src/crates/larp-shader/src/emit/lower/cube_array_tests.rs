//! Far-lamp profiles sampled as cube arrays (Vodka v0.8.0 `599d6c4`, `by_hash::CUBE_ARRAYS`): an
//! `image_sample_lz` of the console's 2D array dimension whose third coordinate is a face plus 8
//! times the slice reads a cube array view. A separate file of tests, so that they do not key the
//! translation (`build.rs` lists it among the auxiliary sources).
use super::array_kind;
use crate::emit::by_hash::{Lowering, enter_lowering};
use crate::native::{ComputeIo, HwStage, NativeProgram, ResourceType, RootParam, RootType, StageIo, UsedResource};
use crate::{io, ir, resource, structure};

/// `image_sample_lz v4, v[9:11], s[8:15], s[16:19] dmask:0x1 dim:SQ_RSRC_IMG_2D_ARRAY`.
const SAMPLE_LZ_2D_ARRAY: [u32; 2] = [0xF09C_0128, 0x0082_0409];
/// The sample's byte offset in [`program`].
const AT: usize = 0x40;

/// A compute program that samples a 2D-array-dimension view at v9..v11 (s, t and face + 8 * slice)
/// and stores the result: the sample sits at [`AT`].
fn program(wave64: bool) -> NativeProgram {
    let root = |user_data, slot| RootParam {
        root: RootType::Table,
        table_offset_dwords: 0,
        sgprs: 1,
        base_register: 0,
        user_data,
        slot,
    };
    let range = |kind, table_offset_dwords, dwords, user_data, slot| UsedResource {
        kind,
        root: RootType::Table,
        table_offset_dwords,
        lower_bound: 0,
        stride: 0,
        dwords,
        user_data,
        slot,
    };
    let mut words = vec![
        0xBE84_0300u32, // s_mov_b32 s4, s0
        0xBE85_0380,    // s_mov_b32 s5, 0
        0xBE86_0301,    // s_mov_b32 s6, s1
        0xBE87_0380,    // s_mov_b32 s7, 0
        0xF40C_0202,
        0xFA00_0000, // s_load_dwordx8 s[8:15], s[4:5], 0
        0xF408_0403,
        0xFA00_0000, // s_load_dwordx4 s[16:19], s[6:7], 0
        0xF408_0502,
        0xFA00_0040, // s_load_dwordx4 s[20:23], s[4:5], 64
        0x7E12_02FF,
        1.5f32.to_bits(), // v9: s
        0x7E14_02FF,
        1.25f32.to_bits(), // v10: t
        0x7E16_02FF,
        10.0f32.to_bits(), // v11: face 2 of slice 1
    ];
    assert_eq!(words.len() * 4, AT);
    words.extend(SAMPLE_LZ_2D_ARRAY);
    words.extend([
        0xE070_0000,
        0x8005_0400, // buffer_store_dword v4, off, s[20:23], 0
        0xBF81_0000, // s_endpgm
    ]);
    NativeProgram {
        stage: HwStage::Cs,
        wave64,
        vgprs: 16,
        layout: vec![root(0, 0), root(1, 1)],
        used: vec![
            range(ResourceType::Srv, 0, 8, 0, 0),
            range(ResourceType::Sampler, 0, 4, 1, 1),
            range(ResourceType::Uav, 16, 4, 0, 0),
        ],
        io: StageIo::Cs(ComputeIo { rsrc2: 2 << 1, threads: [1, 1, 1] }),
        code: words.iter().flat_map(|w| w.to_le_bytes()).collect(),
    }
}

/// The program's DXIL with `sample` as the program's [`Lowering::cube_array_sample`], validated by
/// `dxil.dll` where there is one.
fn dxil(sample: Option<usize>, wave64: bool) -> Vec<u8> {
    let _rule = enter_lowering(Lowering { cube_array_sample: sample, ..Lowering::default() });
    let native = program(wave64);
    let p = ir::build(&native.code, native.wave64, native.vgprs).expect("ir::build");
    let st = structure::structure(&p).expect("structure");
    let res = resource::track(&p, &native.layout, native.stage, Some(&st)).expect("resource::track");
    let stage_io = io::raise(&p, &native).expect("io::raise");
    #[allow(unused_mut)]
    let mut l = super::lower(&super::Parts {
        native: &native,
        p: &p,
        st: &st,
        io: &stage_io,
        res: &res,
        inputs: Vec::new(),
        outputs: Vec::new(),
        prims: Vec::new(),
        mesh_stride: 0,
    })
    .expect("lower");
    #[cfg(windows)]
    if let Ok(mut v) =
        crate::emit::validator::Validator::load(crate::emit::validator::Validator::default_path().as_deref())
    {
        v.validate(&mut l.dxil).expect("DXIL validation failed");
    }
    l.dxil
}

#[test]
fn cube_array_requires_the_exact_profile_sample() {
    let rule = enter_lowering(Lowering { cube_array_sample: Some(0x1600), ..Lowering::default() });
    assert_eq!(array_kind("image_sample_lz", 0x1600), 9);
    assert_eq!(array_kind("image_sample_lz", 0x1608), 7);
    assert_eq!(array_kind("image_sample_l", 0x1600), 7);
    assert_eq!(array_kind("image_load", 0x1600), 7);
    assert_eq!(array_kind("image_get_resinfo", 0x1600), 7);
    drop(rule);
    assert_eq!(array_kind("image_sample_lz", 0x1600), 7);
}

/// Only the listed sample changes: a cube array handle, a direction and a slice, valid DXIL; the
/// same program without the entry, or with an entry at another offset, keeps its 2D array.
#[test]
fn only_the_listed_sample_reads_a_cube_array() {
    for wave64 in [false, true] {
        let plain = dxil(None, wave64);
        assert_eq!(dxil(Some(AT + 8), wave64), plain, "another offset, wave64={wave64}");
        assert_eq!(dxil(Some(AT - 8), wave64), plain, "another offset, wave64={wave64}");
        let cube = dxil(Some(AT), wave64);
        assert_ne!(cube, plain, "listed sample, wave64={wave64}");
        assert_eq!(dxil(Some(AT), wave64), cube, "deterministic, wave64={wave64}");
    }
}
