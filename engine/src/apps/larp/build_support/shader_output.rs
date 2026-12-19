//! Puts the replacement shaders the build compiled beside the program it builds (`build.rs`).
//!
//! The layer looks for `shader-replace` beside its executable first
//! (`larp_gpu::shader_replace::candidates`), then one and two folders up. A build whose Cargo
//! target folder is not the repository's `target` (`CARGO_TARGET_DIR` elsewhere) would find
//! none of the repository's `target\shader-replace`, and a package takes the folder from beside
//! the executable: so the compiled files (and their variant folders) are mirrored there.
//!
//! Only a folder this build made is written: it holds [`MARKER`], a folder of its own. A folder
//! without it (put there by hand, to try other replacements) is left as it is. In a marked folder
//! a replacement file the build no longer makes (`.dxil`, `.views`, `.interface`) is taken out, so
//! a replacement removed from the sources does not go on running. A file is written beside its
//! place in the marker folder and renamed, so the layer never reads half a file.

use std::collections::HashSet;
use std::fs;
use std::io::{self, ErrorKind};
use std::path::{Path, PathBuf};

/// The folder in a staged `shader-replace` that marks it as the build's. The layer reads only
/// the files of `shader-replace` and of its variant folders, so it never reads this one.
pub const MARKER: &str = ".larp-build";

/// The kinds of file a build puts in the folder, which pruning may take out.
const OURS: [&str; 3] = ["dxil", "views", "interface"];

/// Mirrors `files` (relative to `from`) into `dir`. `Ok(false)`, and nothing touched, when `dir`
/// exists but was not made by a build.
pub fn stage(from: &Path, dir: &Path, files: &[PathBuf]) -> io::Result<bool> {
    let marker = dir.join(MARKER);
    match fs::create_dir(dir) {
        Ok(()) => fs::create_dir(&marker)?,
        Err(e) if e.kind() == ErrorKind::AlreadyExists => {
            if !marker.is_dir() || dir.is_symlink() || marker.is_symlink() {
                return Ok(false);
            }
        }
        Err(e) => return Err(e),
    }
    let wanted: HashSet<&Path> = files.iter().map(PathBuf::as_path).collect();
    prune(dir, dir, &wanted)?;
    for (n, relative) in files.iter().enumerate() {
        let bytes = fs::read(from.join(relative))?;
        let dest = dir.join(relative);
        if fs::read(&dest).is_ok_and(|current| current == bytes) {
            continue;
        }
        if let Some(parent) = dest.parent() {
            fs::create_dir_all(parent)?;
        }
        let part = marker.join(format!("{n}.part"));
        fs::write(&part, bytes)?;
        fs::rename(&part, &dest)?;
    }
    Ok(true)
}

/// Takes out of `at` (under `root`, the marker folder left alone) every file of a kind the build
/// makes that `wanted` does not name.
fn prune(root: &Path, at: &Path, wanted: &HashSet<&Path>) -> io::Result<()> {
    for entry in fs::read_dir(at)? {
        let entry = entry?;
        let path = entry.path();
        let kind = entry.file_type()?;
        if kind.is_dir() {
            if path != root.join(MARKER) {
                prune(root, &path, wanted)?;
            }
            continue;
        }
        let ours = path.extension().and_then(|e| e.to_str()).is_some_and(|e| OURS.contains(&e));
        let relative = path.strip_prefix(root).unwrap_or(&path);
        if ours && !wanted.contains(relative) {
            fs::remove_file(&path)?;
        }
    }
    Ok(())
}
