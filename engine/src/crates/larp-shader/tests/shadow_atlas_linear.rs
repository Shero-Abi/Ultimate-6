//! Issue #2806: linear local shadow-mask atlas (`LARP_SHADOW_ATLAS_LINEAR`, default ON).
//!
//! All nine local shadow-atlas writers and readers (7 IR-rewritten passes + 2 `code.rs`
//! screen-space writers `eb9a057a81d18c42` and `e6ac855a4cddb16d`) use linear visibility
//! `round(63 * v) << 2 | min(class, 3)` instead of `sqrt(v)`, and the two denoise passes
//! (`b1eb5db361c10621`, `c07823591d4c66c0`) store the 1/9 mean of the 9-lane gather (with
//! own-tile column clamping for the 2-tile pass `c07823591d4c66c0`).
//!
//! `LARP_SHADOW_ATLAS_LINEAR=0|off|false|no` restores 100% byte-identical R13 DXIL for all 9.

use std::path::PathBuf;

use larp_shader::emit::{
    code_key, rules_for, shadow_atlas_all_hashes, shadow_atlas_layout_hashes, shadow_atlas_linear,
    with_shadow_atlas_linear,
};

fn decode_words(words: &[u32]) -> Vec<String> {
    let mut bytes: Vec<u8> = words.iter().flat_map(|w| w.to_le_bytes()).collect();
    bytes.extend(0xBF81_0000u32.to_le_bytes()); // s_endpgm
    let insts = larp_shader::gfx10::decode(&bytes).unwrap();
    insts[..insts.len() - 1]
        .iter()
        .map(|i| i.text(false))
        .collect()
}

#[test]
fn switch_is_registered_for_vsh5_cache_key() {
    assert!(
        larp_shader::SWITCHES.contains(&"LARP_SHADOW_ATLAS_LINEAR"),
        "LARP_SHADOW_ATLAS_LINEAR must be in larp_shader::SWITCHES for automatic VSH5 keying"
    );
    let on = larp_shader::switch_values(|name| {
        (name == "LARP_SHADOW_ATLAS_LINEAR").then(|| "1".into())
    });
    let off = larp_shader::switch_values(|name| {
        (name == "LARP_SHADOW_ATLAS_LINEAR").then(|| "0".into())
    });
    assert_ne!(on, off);
}

#[test]
fn all_nine_hashes_and_override_behave_consistently() {
    assert_eq!(shadow_atlas_layout_hashes().len(), 7);
    assert_eq!(shadow_atlas_all_hashes().len(), 9);
    for &h in shadow_atlas_layout_hashes() {
        assert!(shadow_atlas_all_hashes().contains(&h), "{h:#018x}");
    }
    assert!(shadow_atlas_all_hashes().contains(&0xeb9a_057a_81d1_8c42));
    assert!(shadow_atlas_all_hashes().contains(&0xe6ac_855a_4cdd_b16d));

    with_shadow_atlas_linear(true, || assert!(shadow_atlas_linear()));
    with_shadow_atlas_linear(false, || assert!(!shadow_atlas_linear()));
}

#[test]
fn linear_code_patch_instructions_decode_as_expected() {
    // 0xBF80_0000 -> s_nop 0x0000 (drops v_sqrt_f32 v5,v5 in eb9a and v_sqrt_f32 v9,v9 in e6ac)
    // 0x7E0C_0307 -> v_mov_b32 v6, v7 (replaces v_sqrt_f32 v6, v7 in e6ac)
    assert_eq!(decode_words(&[0xBF80_0000]), ["s_nop 0x0000"]);
    assert_eq!(decode_words(&[0x7E0C_0307]), ["v_mov_b32 v6, v7"]);
}

/// Translates and validates all 9 shadow-atlas containers from the real corpus with
/// `LARP_SHADOW_ATLAS_LINEAR` both ON and OFF via `dxil.dll`, asserting:
/// - 0 refused by `dxil.dll` in both modes,
/// - `rules_for` digest differs between ON and OFF for all 9 programs,
/// - emitted DXIL differs between ON and OFF for all 9 programs.
#[test]
#[ignore = "requires LARP_R13_CORPUS and LARP_DXIL"]
fn corpus_all_nine_shadow_atlas_linear_on_and_off() {
    let dir = PathBuf::from(std::env::var_os("LARP_R13_CORPUS").expect("LARP_R13_CORPUS"));
    let dxil_path = larp_shader::emit::validator::Validator::default_path();
    let mut validator = larp_shader::emit::validator::Validator::load(dxil_path.as_deref())
        .expect("dxil.dll (set LARP_DXIL)");

    larp_shader::emit::set_host_native_16bit(true);
    larp_shader::emit::set_host_nvidia_windows(true);
    larp_shader::emit::set_host_max_wave(32);
    larp_shader::emit::set_host_nvidia(true);
    larp_shader::emit::set_view_heap_limit(999_999);
    larp_shader::emit::set_view_title_limit(1_000_000 - (2 + (1 << 17) + (1 << 18)));

    for &h in shadow_atlas_all_hashes() {
        let name = format!("{h:016x}");
        let path = ["cdxil", "dxbc"]
            .iter()
            .map(|ext| dir.join(format!("{name}.{ext}")))
            .find(|p| p.is_file())
            .unwrap_or_else(|| panic!("missing corpus shader {name}"));
        let bytes = std::fs::read(&path).unwrap();

        // Sanity-check FNV keys for the two code-patched writers.
        let c = larp_shader::Container::parse(&bytes).unwrap();
        let dxil = c.part(larp_shader::FourCC::DXIL).unwrap().data;
        let native = larp_shader::native::native_programs(dxil).unwrap().into_iter().next().unwrap();
        if h == 0xeb9a_057a_81d1_8c42 {
            assert_eq!(native.code.len(), 29632);
            assert_eq!(code_key(&native.code), 0x40c3_10aa_bce1_82f4);
        } else if h == 0xe6ac_855a_4cdd_b16d {
            assert_eq!(native.code.len(), 32896);
            assert_eq!(code_key(&native.code), 0x342a_9848_c7dc_1377);
        }

        let key_off = with_shadow_atlas_linear(false, || rules_for(&bytes));
        let key_on = with_shadow_atlas_linear(true, || rules_for(&bytes));
        assert_ne!(key_off, key_on, "{name}: rules_for must separate linear ON vs OFF");

        let mut off = with_shadow_atlas_linear(false, || larp_shader::emit::translate(&bytes))
            .unwrap_or_else(|e| panic!("{name} OFF failed: {e}"));
        let mut on = with_shadow_atlas_linear(true, || larp_shader::emit::translate(&bytes))
            .unwrap_or_else(|e| panic!("{name} ON failed: {e}"));

        validator
            .validate(&mut off.dxil)
            .unwrap_or_else(|e| panic!("{name} OFF refused by dxil.dll: {e}"));
        validator
            .validate(&mut on.dxil)
            .unwrap_or_else(|e| panic!("{name} ON refused by dxil.dll: {e}"));

        assert_ne!(
            off.dxil, on.dxil,
            "{name}: linear ON DXIL must differ from R13 sqrt OFF DXIL"
        );
        eprintln!(
            "SHADOW_ATLAS {name}: OFF={} B ({}) -> ON={} B ({}) delta={:+}",
            off.dxil.len(),
            &blake3::hash(&off.dxil).to_hex()[..16],
            on.dxil.len(),
            &blake3::hash(&on.dxil).to_hex()[..16],
            on.dxil.len() as isize - off.dxil.len() as isize
        );
    }
}
