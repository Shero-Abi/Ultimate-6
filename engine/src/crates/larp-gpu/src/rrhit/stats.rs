//! CPU-side descriptor decisions only. No GPU readback or per-pixel claim.
use std::collections::BTreeMap;
use std::sync::{Mutex, OnceLock};

pub(crate) fn enabled() -> bool {
    static ON: OnceLock<bool> = OnceLock::new();
    *ON.get_or_init(|| std::env::var("LARP_RR_GUIDE_STATS").as_deref() == Ok("1"))
}

#[derive(Clone, Copy, PartialEq, Eq, PartialOrd, Ord, Debug)]
pub(crate) enum Reject {
    Reason(&'static str),
    View(&'static str),
    Replaced(&'static str),
    Shape(&'static str),
    Format(&'static str, i32),
    Layout(&'static str, Option<u32>, &'static str),
    Unsubmitted(&'static str),
}

#[derive(Default)]
struct Counts {
    count: u64,
    asked: [u64; 4],
    bound: [u64; 4],
    late: [u64; 3],
    rejected: BTreeMap<(&'static str, Reject), u64>,
    staged: BTreeMap<(&'static str, u32), u64>,
}

impl Counts {
    fn add(&mut self, asked: [bool; 4], decisions: [Result<(), Reject>; 4], early: [bool; 3]) {
        self.count += 1;
        for (i, name) in ["hit", "water", "glass", "motion"].into_iter().enumerate() {
            if !asked[i] { continue; }
            self.asked[i] += 1;
            match decisions[i] {
                Ok(()) => {
                    self.bound[i] += 1;
                    if i < 3 && !early[i] { self.late[i] += 1; }
                }
                Err(reason) => *self.rejected.entry((name, reason)).or_default() += 1,
            }
        }
    }
}

pub(crate) fn submit(
    frame: u64,
    list: u64,
    asked: [bool; 4],
    decisions: [Result<(), Reject>; 4],
    early: [bool; 3],
    water: Option<&super::layers::Water>,
) {
    if !enabled() { return; }
    static TOTALS: OnceLock<Mutex<Counts>> = OnceLock::new();
    let mut c = TOTALS.get_or_init(Mutex::default).lock().unwrap_or_else(|e| e.into_inner());
    c.add(asked, decisions, early);
    if let Some(w) = water {
        for copy in w.saved.iter().flatten() {
            *c.staged.entry((copy.name, copy.layout)).or_default() += 1;
        }
    }
    if c.count <= 4 || c.count.is_multiple_of(120) {
        tracing::info!(
            count = c.count, requested = ?c.asked, submitted = ?c.bound,
            late = ?c.late, rejected = ?c.rejected, staged = ?c.staged,
            frame, list, "RR guides: hit, water, glass, specular motion (submitted descriptor sets)"
        );
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn one_cause_per_requested_guide_and_late_submissions_separate() {
        let mut c = Counts::default();
        c.add([true, true, true, false], [Ok(()), Err(Reject::View("water depth")), Ok(()), Ok(())], [true, false, false]);
        c.add([true; 4], [Err(Reject::Reason("reset")); 4], [false; 3]);
        assert_eq!(c.asked, [2, 2, 2, 1]);
        assert_eq!(c.bound, [1, 0, 1, 0]);
        assert_eq!(c.late, [0, 0, 1]);
        assert_eq!(c.rejected.values().sum::<u64>(), 5);
    }
}
