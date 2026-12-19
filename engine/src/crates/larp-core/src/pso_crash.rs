//! Allocation-free PSO crash context and lightweight on-disk crash journal
//! (`vodka#f5594ff` / #3182).
//!
//! Only plain `Copy` values cross into the vectored / unhandled exception
//! handler so even a fault during driver shader compilation or unwinding
//! cannot dereference a worker's stack frame or allocate on a poisoned heap.

use std::cell::Cell;
use std::fmt;
use std::fs::{File, OpenOptions};
use std::io::{Read, Write};
use std::path::Path;
use std::sync::atomic::{AtomicU64, Ordering};
use std::sync::{Mutex, OnceLock};

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum PsoPhase {
    StartupLoad,
    StartupMake,
    DemandLoad,
    DemandMake,
}

impl PsoPhase {
    fn tag(self) -> &'static str {
        match self {
            Self::StartupLoad => "startup-load",
            Self::StartupMake => "startup-make",
            Self::DemandLoad => "demand-load",
            Self::DemandMake => "demand-make",
        }
    }
}

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum PsoKind {
    Compute,
    Graphics,
    Stream,
}

impl PsoKind {
    pub fn from_label(label: &str) -> Self {
        if label.eq_ignore_ascii_case("compute") {
            Self::Compute
        } else if label.eq_ignore_ascii_case("graphics") {
            Self::Graphics
        } else {
            Self::Stream
        }
    }

    fn tag(self) -> &'static str {
        match self {
            Self::Compute => "compute",
            Self::Graphics => "graphics",
            Self::Stream => "stream",
        }
    }
}

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub struct PsoContext {
    pub phase: PsoPhase,
    pub kind: PsoKind,
    pub id_hi: u64,
    pub id_lo: u64,
    pub worker: u32,
    pub sequence: u64,
}

impl PsoContext {
    /// Derives a deterministic 128-bit ID from a pipeline blob key without
    /// heap allocation.
    pub fn from_name(phase: PsoPhase, kind: PsoKind, name: &str, worker: u32) -> Self {
        let mut h1 = 0xcbf2_9ce4_8422_2325u64;
        let mut h2 = 0x9e37_79b9_7f4a_7c15u64;
        for &b in name.as_bytes() {
            h1 = (h1 ^ u64::from(b)).wrapping_mul(0x0100_0000_01b3);
            h2 = (h2.rotate_left(7) ^ u64::from(b)).wrapping_mul(0x517c_c1b7_2722_0a95);
        }
        static SEQ: AtomicU64 = AtomicU64::new(1);
        Self {
            phase,
            kind,
            id_hi: h1,
            id_lo: h2,
            worker,
            sequence: SEQ.fetch_add(1, Ordering::Relaxed),
        }
    }
}

impl fmt::Display for PsoContext {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        write!(
            f,
            "pso phase={} kind={} id={:016x}{:016x} worker={} seq={}",
            self.phase.tag(),
            self.kind.tag(),
            self.id_hi,
            self.id_lo,
            self.worker,
            self.sequence,
        )
    }
}

thread_local! {
    static ACTIVE: Cell<Option<PsoContext>> = const { Cell::new(None) };
}

/// Returns the active PSO context on the current thread without allocating.
pub fn current() -> Option<PsoContext> {
    ACTIVE.get()
}

/// Runs `call` with `context` published on this thread and journaled on disk
/// (for uncached driver compiles or when `LARP_PSO_JOURNAL=1`). Restores any
/// outer context even on unwind.
pub fn with_pso_context<T>(context: PsoContext, name: &str, call: impl FnOnce() -> T) -> T {
    let journaled = should_journal(context.phase);
    if journaled {
        write_journal_event("BEGIN", context, name);
    }
    struct Guard {
        prev: Option<PsoContext>,
        ctx: PsoContext,
        journaled: bool,
    }
    impl Drop for Guard {
        fn drop(&mut self) {
            if self.journaled {
                write_journal_event("END", self.ctx, "");
            }
            ACTIVE.set(self.prev);
        }
    }
    let _guard = Guard {
        prev: ACTIVE.replace(Some(context)),
        ctx: context,
        journaled,
    };
    call()
}

fn journal_all() -> bool {
    static ALL: OnceLock<bool> = OnceLock::new();
    *ALL.get_or_init(|| std::env::var_os("LARP_PSO_JOURNAL").is_some_and(|v| v == "1"))
}

fn should_journal(phase: PsoPhase) -> bool {
    journal_all() || matches!(phase, PsoPhase::StartupMake | PsoPhase::DemandMake)
}

static JOURNAL: OnceLock<Mutex<File>> = OnceLock::new();

const JOURNAL_FILE: &str = "pso-crash-journal.log";

/// Opens `pso-crash-journal.log` in `dir`, checks for any unfinished `BEGIN`
/// entries left behind by a prior driver crash/TDR, logs them, and starts a
/// clean journal for this run.
pub fn open_journal(dir: &Path) {
    let _ = std::fs::create_dir_all(dir);
    let path = dir.join(JOURNAL_FILE);
    let unfinished = inspect_prior_journal(&path);
    if !unfinished.is_empty() {
        tracing::warn!(
            count = unfinished.len(),
            entries = %unfinished.join(" | "),
            "pso crash journal: previous run terminated during D3D12 PSO compilation"
        );
    }
    if let Ok(file) = OpenOptions::new()
        .create(true)
        .write(true)
        .truncate(true)
        .open(&path)
    {
        let _ = JOURNAL.set(Mutex::new(file));
    }
}

fn inspect_prior_journal(path: &Path) -> Vec<String> {
    let Ok(mut file) = File::open(path) else {
        return Vec::new();
    };
    let mut text = String::new();
    if file.read_to_string(&mut text).is_err() {
        return Vec::new();
    }
    unfinished_entries(&text)
}

fn unfinished_entries(text: &str) -> Vec<String> {
    let mut open: Vec<(u64, String)> = Vec::new();
    for line in text.lines() {
        let mut parts = line.splitn(3, ' ');
        let (Some(op), Some(seq_str), rest) = (parts.next(), parts.next(), parts.next().unwrap_or("")) else {
            continue;
        };
        let Ok(seq) = seq_str.parse::<u64>() else {
            continue;
        };
        match op {
            "BEGIN" => open.push((seq, rest.to_owned())),
            "END" => {
                if let Some(pos) = open.iter().rposition(|(s, _)| *s == seq) {
                    open.swap_remove(pos);
                }
            }
            _ => {}
        }
    }
    open.into_iter().map(|(_, desc)| desc).collect()
}

fn write_journal_event(op: &str, ctx: PsoContext, name: &str) {
    let Some(lock) = JOURNAL.get() else {
        return;
    };
    if let Ok(mut file) = lock.lock() {
        let _ = if name.is_empty() {
            writeln!(file, "{op} {} {}", ctx.sequence, ctx)
        } else {
            writeln!(file, "{op} {} {} name={name}", ctx.sequence, ctx)
        };
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn context_nests_and_restores_across_panics() {
        assert!(current().is_none());
        let outer = PsoContext::from_name(PsoPhase::StartupMake, PsoKind::Graphics, "gfx-a", 1);
        let inner = PsoContext::from_name(PsoPhase::DemandMake, PsoKind::Compute, "cs-b", 1);
        with_pso_context(outer, "gfx-a", || {
            assert_eq!(current(), Some(outer));
            let res = std::panic::catch_unwind(std::panic::AssertUnwindSafe(|| {
                with_pso_context(inner, "cs-b", || {
                    assert_eq!(current(), Some(inner));
                    panic!("simulated driver fault");
                });
            }));
            assert!(res.is_err());
            assert_eq!(current(), Some(outer));
        });
        assert!(current().is_none());
    }

    #[test]
    fn journal_parser_finds_only_unfinished_begin_entries() {
        let log = "\
BEGIN 1 pso phase=startup-make kind=compute id=0001 worker=2 seq=1 name=cs_ok\n\
END 1 pso phase=startup-make kind=compute id=0001 worker=2 seq=1\n\
BEGIN 2 pso phase=demand-make kind=graphics id=0002 worker=3 seq=2 name=gfx_crash\n\
BEGIN 3 pso phase=demand-make kind=stream id=0003 worker=4 seq=3 name=ms_ok\n\
END 3 pso phase=demand-make kind=stream id=0003 worker=4 seq=3\n";
        let stuck = unfinished_entries(log);
        assert_eq!(stuck.len(), 1);
        assert!(stuck[0].contains("gfx_crash"));
    }
}
