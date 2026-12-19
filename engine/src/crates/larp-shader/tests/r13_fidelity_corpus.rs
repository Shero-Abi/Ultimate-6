//! U6 R13 Fidelity+: an offline harness over the title's own programs (ignored by default).
//!
//! Translates every console container of a directory as the game's NVIDIA wave32 host does
//! (`set_translation_host`), and writes one line per program: its name, stage, result, DXIL size
//! and BLAKE3 of the DXIL, and the branches it had each quad take together
//! (`LARP_QUAD_BRANCHES`, `quad_branches_taken`). Two runs of two builds (or of one build with a switch set) compare
//! line by line: a switch that is exactly off leaves every line as it was.
//!
//! - `LARP_R13_CORPUS`: the directory of `.cdxil` / `.dxbc` containers (named by hash).
//! - `LARP_R13_OUT`: the file the lines go to (sorted by name).
//! - `LARP_R13_STAGE`: `ps`, `cs`, `vs`, `ms` or `all` (default) to translate only that stage.
//! - `LARP_R13_ONLY`: comma-separated hashes to translate only those.
//! - `LARP_R13_THREADS`: worker threads (default 4).
//! - LARP_U6_CORPUS_HOST: w32 (default), w32-op98 or w64 (simulated host features).
//! - `LARP_R13_VALIDATE=1`: every DXIL also through `dxil.dll` (`LARP_DXIL` names it); a
//!   refusal is a line `INVALID` and fails the test.
//! - `LARP_R13_SAVE`: a directory each translated program's DXIL is written to as `<hash>.dxil`
//!   (for `dxc -dumpbin`; with `LARP_R13_ONLY`, as the files are large).
//!
//! Here, not in `src/`: a test in the translator's sources would change the key of every kept
//! translation (`larp_shader::sources`).

use std::path::{Path, PathBuf};
use std::sync::Mutex;
use std::sync::atomic::{AtomicUsize, Ordering};

fn set_translation_host() {
    larp_shader::emit::set_host_native_16bit(true);
    let host = std::env::var("LARP_U6_CORPUS_HOST").unwrap_or_else(|_| "w32".into());
    assert!(matches!(host.as_str(), "w32" | "w32-op98" | "w64"), "unknown corpus host");
    let amd = host == "w64";
    larp_shader::emit::set_host_nvidia_windows(!amd);
    larp_shader::emit::set_host_max_wave(if amd { 64 } else { 32 });
    larp_shader::emit::set_host_nvidia(!amd);
    larp_shader::emit::set_host_amd(amd);
    if host == "w32-op98" {
        use larp_shader::emit::sites::{TrianglePositions, set_host_rt_mode};
        set_host_rt_mode(true, TrianglePositions::NvapiOp98, false);
    }
    larp_shader::emit::set_view_heap_limit(999_999);
    larp_shader::emit::set_view_title_limit(1_000_000 - (2 + (1 << 17) + (1 << 18)));
}

fn corpus(dir: &Path) -> Vec<PathBuf> {
    let mut entries: Vec<PathBuf> = std::fs::read_dir(dir)
        .unwrap_or_else(|e| panic!("{}: {e}", dir.display()))
        .filter_map(Result::ok)
        .map(|e| e.path())
        .filter(|p| matches!(p.extension().and_then(|s| s.to_str()), Some("cdxil" | "dxbc")))
        .collect();
    entries.sort();
    entries
}

/// The program's stage as the harness filters by it, or `None` where the container does not
/// parse (the translation then reports why).
fn stage_of(bytes: &[u8]) -> Option<&'static str> {
    let c = larp_shader::Container::parse(bytes).ok()?;
    let dxil = c.part(larp_shader::FourCC::DXIL)?.data;
    let native = larp_shader::native::native_programs(dxil).ok()?.into_iter().next()?;
    Some(match native.stage {
        larp_shader::HwStage::Ps => "ps",
        larp_shader::HwStage::Cs => "cs",
        larp_shader::HwStage::Ms => "ms",
        _ => "vs",
    })
}

/// `LARP_R13_DUMP`: comma-separated hashes whose title code (as stored, before any rule) is
/// written to `LARP_R13_OUT` as `offset<TAB>words<TAB>SP3 text` lines, with the code's length
/// and FNV-1a (the key of `by_hash::CODE`).
#[test]
#[ignore = "requires LARP_R13_CORPUS, LARP_R13_DUMP and LARP_R13_OUT"]
fn r13_corpus_dump() {
    let dir = PathBuf::from(std::env::var_os("LARP_R13_CORPUS").expect("LARP_R13_CORPUS"));
    let out = PathBuf::from(std::env::var_os("LARP_R13_OUT").expect("LARP_R13_OUT"));
    let mut text = String::new();
    for hash in std::env::var("LARP_R13_DUMP").expect("LARP_R13_DUMP").split(',').map(str::trim) {
        let path = ["cdxil", "dxbc"].iter().map(|e| dir.join(format!("{hash}.{e}"))).find(|p| p.is_file()).expect(hash);
        let bytes = std::fs::read(path).unwrap();
        let c = larp_shader::Container::parse(&bytes).unwrap();
        let dxil = c.part(larp_shader::FourCC::DXIL).unwrap().data;
        let native = larp_shader::native::native_programs(dxil).unwrap().into_iter().next().unwrap();
        let code = &native.code;
        text.push_str(&format!(
            "# {hash} stage {:?} wave64 {} len {} fnv {:#018x}\n",
            native.stage,
            native.wave64,
            code.len(),
            larp_shader::emit::code_key(code)
        ));
        for inst in larp_shader::gfx10::decode(code).unwrap() {
            let words: Vec<String> = inst.words.iter().map(|w| format!("{w:08X}")).collect();
            text.push_str(&format!("{:#x}\t{}\t{}\n", inst.offset, words.join(" "), inst.text(native.wave64)));
        }
    }
    std::fs::write(&out, text).unwrap();
}

#[test]
#[ignore = "requires LARP_R13_CORPUS (the title's containers) and LARP_R13_OUT"]
fn r13_corpus_translate() {
    let dir = PathBuf::from(std::env::var_os("LARP_R13_CORPUS").expect("LARP_R13_CORPUS"));
    let out = PathBuf::from(std::env::var_os("LARP_R13_OUT").expect("LARP_R13_OUT"));
    let stage = std::env::var("LARP_R13_STAGE").unwrap_or_else(|_| "all".to_owned());
    let only: Vec<String> = std::env::var("LARP_R13_ONLY")
        .map(|s| s.split(',').map(|h| h.trim().to_ascii_lowercase()).filter(|h| !h.is_empty()).collect())
        .unwrap_or_default();
    let threads: usize = std::env::var("LARP_R13_THREADS").ok().and_then(|s| s.parse().ok()).unwrap_or(4);
    let validate = std::env::var("LARP_R13_VALIDATE").as_deref() == Ok("1");
    let save = std::env::var_os("LARP_R13_SAVE").map(PathBuf::from);
    if let Some(dir) = &save {
        std::fs::create_dir_all(dir).unwrap();
    }
    if validate {
        let path = larp_shader::emit::validator::Validator::default_path();
        larp_shader::emit::validator::Validator::load(path.as_deref()).expect("LARP_R13_VALIDATE=1 needs dxil.dll (LARP_DXIL)");
    }
    set_translation_host();
    let entries: Vec<PathBuf> = corpus(&dir)
        .into_iter()
        .filter(|p| only.is_empty() || only.iter().any(|h| p.file_stem().is_some_and(|s| s.to_string_lossy() == *h)))
        .collect();
    assert!(!entries.is_empty(), "no matching input shaders");
    let next = AtomicUsize::new(0);
    let lines = Mutex::new(Vec::with_capacity(entries.len()));
    std::thread::scope(|s| {
        for _ in 0..threads.max(1) {
            std::thread::Builder::new()
                .stack_size(256 << 20)
                .spawn_scoped(s, || {
                    set_translation_host();
                    let mut validator = validate.then(|| {
                        let path = larp_shader::emit::validator::Validator::default_path();
                        larp_shader::emit::validator::Validator::load(path.as_deref()).expect("dxil.dll")
                    });
                    loop {
                        let i = next.fetch_add(1, Ordering::Relaxed);
                        let Some(path) = entries.get(i) else { break };
                        let stem = path.file_stem().unwrap().to_string_lossy().into_owned();
                        let bytes = std::fs::read(path).unwrap();
                        let kind = stage_of(&bytes).unwrap_or("?");
                        if stage != "all" && kind != stage {
                            continue;
                        }
                        larp_shader::emit::quad_branches_taken();
                        let line = match larp_shader::emit::translate(&bytes) {
                            Ok(mut shader) => {
                                let digest = blake3::hash(&shader.dxil).to_hex();
                                let len = shader.dxil.len();
                                let quad = larp_shader::emit::quad_branches_taken();
                                if let Some(dir) = &save {
                                    std::fs::write(dir.join(format!("{stem}.dxil")), &shader.dxil).unwrap();
                                }
                                match validator.as_mut().map(|v| v.validate(&mut shader.dxil)) {
                                    Some(Err(e)) => format!(
                                        "{stem}\t{kind}\tINVALID\t{len}\t{digest}\tquad={quad}\t{}",
                                        e.replace(['\n', '\t'], " ")
                                    ),
                                    _ => format!("{stem}\t{kind}\tOK\t{len}\t{digest}\tquad={quad}"),
                                }
                            }
                            Err(e) => format!("{stem}\t{kind}\tERR\t0\t-\t{e}"),
                        };
                        lines.lock().unwrap().push(line);
                    }
                })
                .unwrap();
        }
    });
    let mut lines = lines.into_inner().unwrap();
    assert!(!lines.is_empty(), "no shaders matched the stage");
    lines.sort();
    eprintln!("U6 instruction recovery: {:?}", larp_shader::emit::shader_revert_counts());
    let invalid = lines.iter().filter(|l| l.contains("\tINVALID\t")).count();
    let mut text = lines.join("\n");
    text.push('\n');
    std::fs::write(&out, text).unwrap();
    eprintln!("r13 corpus: {} programs ({stage}) -> {}; {invalid} refused by dxil.dll", lines.len(), out.display());
    assert_eq!(invalid, 0, "programs refused by dxil.dll: see {}", out.display());
}
