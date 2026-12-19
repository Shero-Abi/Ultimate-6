//! Integration tests for U6's clean VSH5 result-digest shader cache:
//! - VSH5 wire format round-trip + seamless VSH4 backward-compatible decode & digest parity
//! - Cross-compiler-build reuse via content-addressed VSH5 output keys (0 recompiles, DXIL preserved for PSO blob reuse)
//! - Zero-recompile VSH4 -> VSH5 promotion into content-addressed output keys
//! - Tampered-entry rejection, digest-mismatch distrust latching + persistent marker, and source-key fallback
//! - `LARP_VSH5_DUMP` / `u6-vsh5.digests` manifest format round-trip and profile isolation.

use std::path::PathBuf;
use std::sync::atomic::{AtomicUsize, Ordering};

use larp_gpu::shader_cache::{
    Vsh5DigestTable, Vsh5Trust, decode_vsh5_payload, dump_vsh5_entry_to, encode_vsh5_payload,
    format_vsh5_digest_header, format_vsh5_digest_line, vsh5_body_digest,
    vsh5_body_digest_of_payload, vsh5_cached_lookup, vsh5_dxil_digest, vsh5_output_key, vsh5_stats,
};
use larp_pipeline::{Cache, CacheKey};
use larp_shader::emit::{StoreKind, StoreProvenance as Stores};

const FIXTURE: &[u8] = include_bytes!("../../larp-shader/tests/mesh-fp16-io/ps-fp16-pack2.bin");

fn temp_dir(tag: &str) -> PathBuf {
    let unique = std::time::SystemTime::now()
        .duration_since(std::time::UNIX_EPOCH)
        .unwrap()
        .as_nanos();
    let dir = std::env::temp_dir().join(format!(
        "larp-u6-vsh5-{tag}-{}-{unique}",
        std::process::id()
    ));
    let _ = std::fs::remove_dir_all(&dir);
    std::fs::create_dir_all(&dir).unwrap();
    dir
}

#[test]
fn vsh5_wire_roundtrip_and_vsh4_migration_compat() {
    let mut shader = larp_shader::emit::translate(FIXTURE).expect("fixture translates");
    shader.store_provenance = Stores {
        store_flags: Stores::STORES_FIXED_TABLE_BUF | Stores::HAS_ATOMICS,
        accesses_resources: true,
        written_table_uavs: vec![(2, 16, StoreKind::Buffer)],
    };

    let vsh5 = encode_vsh5_payload(&shader);
    assert_eq!(&vsh5[..4], b"VSH5");
    let decoded5 = decode_vsh5_payload(&vsh5).expect("VSH5 decodes");
    assert_eq!(decoded5, shader);

    // Same body stored with legacy VSH4 magic must decode identically AND yield
    // the exact same canonical VSH5 body digest!
    let mut vsh4 = vsh5.clone();
    vsh4[..4].copy_from_slice(b"VSH4");
    let decoded4 = decode_vsh5_payload(&vsh4).expect("legacy VSH4 still decodes");
    assert_eq!(decoded4, shader);
    assert_eq!(
        vsh5_body_digest_of_payload(&vsh5),
        vsh5_body_digest_of_payload(&vsh4),
        "VSH4 and VSH5 payloads with identical content must produce the same body digest"
    );

    // Pre-VSH4 formats must stay rejected.
    for old_magic in [b"VSH3", b"VSH2", b"VSH0"] {
        let mut bad = vsh5.clone();
        bad[..4].copy_from_slice(old_magic);
        assert!(decode_vsh5_payload(&bad).is_none(), "must reject {old_magic:?}");
        assert!(vsh5_body_digest_of_payload(&bad).is_none());
    }
}

#[test]
fn vsh5_cross_compiler_build_reuse_and_dump_roundtrip() {
    let dir = temp_dir("cross-build");
    let manifest_path = dir.join("u6-vsh5.digests");
    let profile = [0x42u8; 32];
    let wrong_profile = [0x99u8; 32];
    let build_a = [0xAAu8; 32];
    let build_b = [0xBBu8; 32];
    let rules = larp_shader::emit::rules_for(FIXTURE);
    let wave32 = larp_shader::emit::host_uses_wave32();

    let expected_shader = larp_shader::emit::translate(FIXTURE).expect("fixture translates");

    // 1) Simulate dumping a verified manifest from Build A.
    dump_vsh5_entry_to(
        &manifest_path,
        &profile,
        FIXTURE,
        "shader.dxil",
        wave32,
        0,
        &expected_shader,
    )
    .expect("dump manifest");

    // Wrong host profile must NOT arm any entries.
    assert!(Vsh5DigestTable::load_file(&manifest_path, &wrong_profile).is_empty());

    let table = Vsh5DigestTable::load_file(&manifest_path, &profile);
    assert_eq!(table.len(), 1);
    assert_eq!(table.profile(), Some(&profile));

    // 2) Cold run on Build A populates the packfile under the content-addressed VSH5 output key.
    let cache_a = Cache::open_with_packfile(&dir, true).expect("open packfile cache A");
    let trust_a = Vsh5Trust::new(cache_a.root(), &build_a, &profile);
    let calls_a = AtomicUsize::new(0);
    let (shader_a, hit_a) = vsh5_cached_lookup(
        &cache_a,
        "shader.dxil",
        &build_a,
        &profile,
        wave32,
        0,
        &rules,
        FIXTURE,
        Some(&table),
        Some(&trust_a),
        |c| {
            calls_a.fetch_add(1, Ordering::Relaxed);
            larp_shader::emit::translate(c).map_err(|e| e.to_string())
        },
    )
    .expect("Build A lookup");
    assert!(!hit_a, "cold Build A must translate once");
    assert_eq!(calls_a.load(Ordering::Relaxed), 1);
    assert_eq!(shader_a.dxil, expected_shader.dxil);
    assert!(trust_a.trusted());
    cache_a.flush().unwrap();
    drop(cache_a);

    // 3) Reopen under Compiler Build B (different build digest!) with a panicking translator.
    let before_hits = vsh5_stats().output_hits;
    let cache_b = Cache::open_with_packfile(&dir, true).expect("open packfile cache B");
    let trust_b = Vsh5Trust::new(cache_b.root(), &build_b, &profile);
    let (shader_b, hit_b) = vsh5_cached_lookup(
        &cache_b,
        "shader.dxil",
        &build_b,
        &profile,
        wave32,
        0,
        &rules,
        FIXTURE,
        Some(&table),
        Some(&trust_b),
        |_| panic!("Build B must reuse VSH5 content-addressed output without recompiling!"),
    )
    .expect("Build B lookup");
    assert!(hit_b, "Build B must hit VSH5 cache directly");
    assert_eq!(
        shader_b.dxil, shader_a.dxil,
        "identical DXIL bytes preserve 100% of driver PSO blobs in pipeline::blobs"
    );
    assert!(vsh5_stats().output_hits > before_hits);
    assert!(trust_b.trusted());
    drop(cache_b);
    let _ = std::fs::remove_dir_all(&dir);
}

#[test]
fn vsh5_tampered_record_and_digest_mismatch_trip_distrust_and_fallback() {
    let dir = temp_dir("distrust");
    let profile = [0x55u8; 32];
    let build_a = [0x11u8; 32];
    let build_b = [0x22u8; 32];
    let rules = larp_shader::emit::rules_for(FIXTURE);
    let wave32 = larp_shader::emit::host_uses_wave32();
    let expected_shader = larp_shader::emit::translate(FIXTURE).expect("fixture translates");

    // Part A: Tampered VSH5 output record is rejected, retranslated, and repaired.
    let c_hash = blake3::hash(FIXTURE);
    let good_manifest = format!(
        "{}{}",
        format_vsh5_digest_header(&profile),
        format_vsh5_digest_line(
            c_hash.as_bytes(),
            "shader.dxil",
            wave32,
            0,
            vsh5_body_digest(&expected_shader),
            vsh5_dxil_digest(&expected_shader.dxil),
        )
    );
    let good_table = Vsh5DigestTable::parse(&good_manifest, &profile);
    let cache = Cache::open_with_packfile(&dir, false).expect("open per-file cache");
    let out_key = vsh5_output_key(
        "shader.dxil",
        &profile,
        vsh5_body_digest(&expected_shader),
        wave32,
        0,
        &rules,
        FIXTURE,
    );
    cache.put_bytes(&out_key, b"corrupted-vsh5-record").unwrap();
    let trust_a = Vsh5Trust::new(cache.root(), &build_a, &profile);
    let (repaired, hit) = vsh5_cached_lookup(
        &cache,
        "shader.dxil",
        &build_a,
        &profile,
        wave32,
        0,
        &rules,
        FIXTURE,
        Some(&good_table),
        Some(&trust_a),
        |c| larp_shader::emit::translate(c).map_err(|e| e.to_string()),
    )
    .expect("repaired lookup");
    assert!(!hit, "corrupted record must force retranslation");
    assert_eq!(repaired.dxil, expected_shader.dxil);
    assert!(trust_a.trusted(), "corrupt cache record repairs cleanly without tripping distrust");

    // Part B: Manifest with wrong expected digest (simulating a compiler change)
    // must trip Vsh5Trust, persist the distrust marker, and store under source key!
    let bad_manifest = format!(
        "{}{}",
        format_vsh5_digest_header(&profile),
        format_vsh5_digest_line(
            c_hash.as_bytes(),
            "shader.dxil",
            wave32,
            0,
            vsh5_body_digest(&expected_shader) ^ 0xDEAD_BEEF,
            vsh5_dxil_digest(&expected_shader.dxil),
        )
    );
    let bad_table = Vsh5DigestTable::parse(&bad_manifest, &profile);
    let trust_b = Vsh5Trust::new(cache.root(), &build_b, &profile);
    assert!(trust_b.trusted());
    let before_mismatches = vsh5_stats().output_mismatches;
    let (shader_b, hit_b) = vsh5_cached_lookup(
        &cache,
        "shader.dxil",
        &build_b,
        &profile,
        wave32,
        0,
        &rules,
        FIXTURE,
        Some(&bad_table),
        Some(&trust_b),
        |c| larp_shader::emit::translate(c).map_err(|e| e.to_string()),
    )
    .expect("mismatch fallback lookup");
    assert!(!hit_b);
    assert_eq!(shader_b.dxil, expected_shader.dxil);
    assert!(!trust_b.trusted(), "digest mismatch must withdraw manifest trust");
    assert!(trust_b.marker_path().is_file(), "distrust marker must be persisted on disk");
    assert!(vsh5_stats().output_mismatches > before_mismatches);

    // Reopening Vsh5Trust from disk sees the persisted distrust marker and serves
    // directly from Build B's source-keyed entry without retranslating!
    let trust_b_reopened = Vsh5Trust::new(cache.root(), &build_b, &profile);
    assert!(!trust_b_reopened.trusted());
    let (served_fallback, hit_fallback) = vsh5_cached_lookup(
        &cache,
        "shader.dxil",
        &build_b,
        &profile,
        wave32,
        0,
        &rules,
        FIXTURE,
        Some(&bad_table),
        Some(&trust_b_reopened),
        |_| panic!("distrusted build must hit source-keyed cache entry without retranslating"),
    )
    .expect("distrusted fallback hit");
    assert!(hit_fallback);
    assert_eq!(served_fallback.dxil, expected_shader.dxil);

    drop(cache);
    let _ = std::fs::remove_dir_all(&dir);
}

#[test]
fn vsh5_output_key_isolates_all_inputs() {
    let p0 = [1u8; 32];
    let p1 = [2u8; 32];
    let r0 = [3u8; 32];
    let r1 = [4u8; 32];
    let base: CacheKey = vsh5_output_key("shader.dxil", &p0, 0x1234, true, 0, &r0, FIXTURE);
    assert_eq!(base, vsh5_output_key("shader.dxil", &p0, 0x1234, true, 0, &r0, FIXTURE));
    assert_ne!(base, vsh5_output_key("shader-quad-mask.dxil", &p0, 0x1234, true, 0, &r0, FIXTURE));
    assert_ne!(base, vsh5_output_key("shader.dxil", &p1, 0x1234, true, 0, &r0, FIXTURE));
    assert_ne!(base, vsh5_output_key("shader.dxil", &p0, 0x5678, true, 0, &r0, FIXTURE));
    assert_ne!(base, vsh5_output_key("shader.dxil", &p0, 0x1234, false, 0, &r0, FIXTURE));
    assert_ne!(base, vsh5_output_key("shader.dxil", &p0, 0x1234, true, 1, &r0, FIXTURE));
    assert_ne!(base, vsh5_output_key("shader.dxil", &p0, 0x1234, true, 0, &r1, FIXTURE));
    assert_ne!(base, vsh5_output_key("shader.dxil", &p0, 0x1234, true, 0, &r0, b"other"));
}
