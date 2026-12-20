//! Offline validation of the local-light tile whose 64 lanes share a single classification.
//! Keep this in a separate test binary since the host settings are process-wide.

use larp_shader::{Container, FourCC, emit, native::StageIo};
use std::path::PathBuf;

#[test]
#[ignore = "requires LARP_R13_CORPUS with 2620618869072a85.cdxil and LARP_DXIL"]
fn corpus_local_light_uses_pairs_on_wave32_and_full_tiles_on_wave64() {
    const HASH: &str = "2620618869072a85";
    let dir = PathBuf::from(std::env::var_os("LARP_R13_CORPUS").expect("LARP_R13_CORPUS"));
    let bytes = std::fs::read(dir.join(format!("{HASH}.cdxil"))).expect("local-light shader");
    assert_eq!(&blake3::hash(&bytes).to_hex()[..16], HASH);
    let source = Container::parse(&bytes).unwrap();
    let programs = larp_shader::native_programs(source.part(FourCC::DXIL).unwrap().data).unwrap();
    let StageIo::Cs(cs) = &programs[0].io else { panic!("expected compute") };
    assert!(programs[0].wave64);
    let tile = cs.threads.iter().product::<u32>();
    let path = PathBuf::from(std::env::var_os("LARP_DXIL").expect("LARP_DXIL"));
    let mut validator = emit::validator::Validator::load(Some(&path)).expect("dxil.dll");
    emit::set_host_native_16bit(true);
    emit::set_view_heap_limit(999_999);
    emit::set_view_title_limit(1_000_000 - (2 + (1 << 17) + (1 << 18)));
    for wave in [32, 64] {
        emit::set_host_nvidia_windows(wave == 32);
        emit::set_host_nvidia(wave == 32);
        emit::set_host_amd(wave == 64);
        emit::set_host_max_wave(wave);
        let mut shader = emit::translate(&bytes).unwrap_or_else(|e| panic!("{HASH} wave{wave}: {e}"));
        validator.validate(&mut shader.dxil).unwrap_or_else(|e| panic!("{HASH} wave{wave}: {e}"));
        // PSV0 runtime info (size prefix, wave limits at 16/20, NumThreads at 36/40/44).
        // A valid but unpaired translation on wave32 would dispatch twice as many threads.
        let dxil = Container::parse(&shader.dxil).unwrap();
        let psv = dxil.part(FourCC::PSV0).unwrap().data;
        let word = |at: usize| u32::from_le_bytes(psv[4 + at..8 + at].try_into().unwrap());
        let group = word(36) * word(40) * word(44);
        eprintln!("{HASH} wave{wave}: {group} threads, wave {}..{}, {} bytes", word(16), word(20), shader.dxil.len());
        assert_eq!(group * (64 / wave), tile, "{HASH} wave{wave}: wrong tile coverage");
        if wave == 32 {
            assert_eq!((word(16), word(20)), (32, 32));
        }
    }
}
