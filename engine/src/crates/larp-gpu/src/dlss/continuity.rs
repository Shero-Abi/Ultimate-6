//! Outcome accounting follows actual NGX evaluations, once per RR-requested
//! dispatch. No feature or guide references survive here.
use std::collections::BTreeMap;
use std::sync::atomic::{AtomicU64, Ordering::Relaxed};

#[derive(Clone, Copy, PartialEq, Eq, Debug)]
pub(super) struct Stamp {
    dispatch: u64,
    frame: u64,
    generation: u64,
    render: [u32; 2],
    output: [u32; 2],
    raw_eligible: bool,
}

impl Stamp {
    pub(super) fn new(dispatch: u64, render: [u32; 2], output: [u32; 2]) -> Self {
        Self {
            dispatch,
            render,
            output,
            raw_eligible: crate::rrraw::takes_frame() && crate::rrhit::full_grid(),
            generation: crate::rrhit::generation(),
            frame: crate::rrhit::frame(),
        }
    }

    pub(super) fn current(self) -> bool {
        self.generation == crate::rrhit::generation() && self.frame == crate::rrhit::frame()
    }

    fn follows(self, old: Self) -> bool {
        self.dispatch.checked_sub(old.dispatch) == Some(1)
            && (self.frame.checked_sub(old.frame) == Some(1) || (self.frame == 0 && old.frame == 0))
            && self.generation == old.generation
            && self.render == old.render
            && self.output == old.output
    }
}

pub(super) const CREATE: &str = "RR feature creation failed";
pub(super) const EVALUATE: &str = "RR evaluation failed";
pub(super) const RETRY: &str = "waiting to retry NGX";
pub(super) const CHANGED: &str = "RR frame or generation changed";

/// Only process-wide capability failures are sticky. An allocation failure,
/// unsupported scene input or a single failed evaluation can recover.
pub(super) fn permanent(result: u32) -> bool {
    matches!(
        result,
        0xBAD0_0001 | 0xBAD0_000C | 0xBAD0_0011 | 0xBAD0_0012
    )
}

pub(super) fn rejection(reason: &str) -> &'static str {
    if reason.contains("view changed") {
        CHANGED
    } else if reason.contains("heaps are still in use") {
        "RR descriptor heaps busy"
    } else if reason.contains("strict mode") {
        "RR depth, vectors or jitter rejected"
    } else if reason.contains("not read") || reason.contains("cannot be read") {
        "RR texture format or shape"
    } else {
        "RR guide conversion rejected"
    }
}

#[derive(Default)]
pub(super) struct Tracker {
    id: u64,
    last: Option<Stamp>,
    consecutive: u8,
    required: u8,
    retry_at: u64,
    errors: u32,
    rr: u64,
    sr: u64,
    failed: u64,
    raw_fallback: u64,
    reasons: BTreeMap<&'static str, u64>,
}

impl Tracker {
    pub(super) fn new() -> Self {
        static NEXT: AtomicU64 = AtomicU64::new(1);
        Self {
            id: NEXT.fetch_add(1, Relaxed),
            ..Self::default()
        }
    }

    /// A pause, discontinuity or resized view starts clean. Guide misses
    /// never delay RR. Repeated NGX failures back off for this view only.
    pub(super) fn begin(&mut self, now: Stamp, reset: bool) -> (bool, bool) {
        let cut = reset || !self.last.is_some_and(|p| now.follows(p));
        if cut {
            self.retry_at = 0;
            self.errors = 0;
            self.consecutive = 0;
            self.required = 2;
        }
        (cut, now.dispatch < self.retry_at)
    }

    fn account(
        &mut self,
        now: Stamp,
        result: Option<bool>,
        reason: Option<&'static str>,
        raw: bool,
    ) -> bool {
        // The title ran its filters before this evaluation. Never change
        // what was recorded. Restore filtering on any miss and permit a
        // bypass again only after two consecutive successful RR renders.
        let rr = result == Some(true);
        let adjacent = self.last.is_some_and(|p| now.follows(p));
        if rr {
            self.rr += 1;
            self.consecutive = if adjacent {
                self.consecutive.saturating_add(1)
            } else {
                1
            };
            if self.consecutive >= 8 {
                self.required = 2;
            }
            self.errors = 0;
            self.retry_at = 0;
        } else {
            // If a newly enabled bypass immediately lost RR again, wait
            // for a longer run. The RR feature itself keeps evaluating.
            if raw && (2..8).contains(&self.consecutive) {
                self.required = (self.required.max(2) * 2).min(8);
            }
            self.consecutive = 0;
            if result.is_some() {
                self.sr += 1;
                self.raw_fallback += u64::from(raw);
            } else {
                self.failed += 1;
            }
            let why = reason.unwrap_or("RR unavailable");
            *self.reasons.entry(why).or_default() += 1;
            if matches!(why, CREATE | EVALUATE) {
                // Retry a single failure immediately. Repeated failures
                // cost at most one probe per 64 dispatches at steady state.
                self.retry_at = now.dispatch.saturating_add(1 << self.errors.min(6));
                self.errors = self.errors.saturating_add(1);
            }
        }
        self.last = Some(now);
        now.frame != 0 && self.consecutive >= self.required.max(2)
    }

    pub(super) fn finish(
        &mut self,
        now: Stamp,
        result: Option<bool>,
        reason: Option<&'static str>,
    ) {
        let raw = now.raw_eligible;
        let permit = self.account(now, result, reason, raw);
        crate::rrraw::permit_frame(if permit && now.current() {
            now.frame
        } else {
            0
        });
        let n = self.rr + self.sr + self.failed;
        if n <= 4 || n.is_multiple_of(120) {
            self.report(false);
        }
        if crate::rrhit::objects::logging() {
            tracing::info!(
                context = self.id,
                dispatch = now.dispatch,
                frame = now.frame,
                generation = now.generation,
                rr = result == Some(true),
                sr = result == Some(false),
                raw_eligible = raw,
                reason = if result == Some(true) { None } else { reason },
                "RR dispatch outcome"
            );
        }
    }

    pub(super) fn report(&self, complete: bool) {
        if let Some(last) = self.last {
            tracing::info!(
                context = self.id, complete, dispatch = last.dispatch, frame = last.frame,
                total = self.rr + self.sr + self.failed, rr = self.rr, sr_fallback = self.sr,
                failed = self.failed, sr_after_raw_eligible = self.raw_fallback, reasons = ?self.reasons,
                "RR dispatch totals"
            );
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    fn at(frame: u64) -> Stamp {
        Stamp {
            frame,
            dispatch: frame,
            generation: 1,
            raw_eligible: false,
            render: [1488, 832],
            output: [2560, 1440],
        }
    }

    #[test]
    fn one_result_per_dispatch_and_no_filter_chatter_during_alternating_failures() {
        let mut t = Tracker::default();
        for n in 1..=120 {
            let rr = n % 2 == 0;
            let (_, wait) = t.begin(at(n), false);
            assert!(!wait);
            assert!(!t.account(at(n), Some(rr), Some("missing guides"), false));
        }
        assert!(t.account(at(121), Some(true), None, false));
        assert!(!t.account(at(122), Some(false), Some("missing guides"), true));
        assert!(!t.account(at(123), None, Some("no input"), false));
        assert_eq!((t.rr, t.sr, t.failed, t.raw_fallback), (61, 61, 1, 1));
        assert_eq!(t.reasons.values().sum::<u64>(), t.sr + t.failed);
    }

    #[test]
    fn short_success_runs_do_not_keep_rearming_a_failing_filter_bypass() {
        let mut t = Tracker::default();
        assert!(!t.account(at(1), Some(true), None, false));
        assert!(t.account(at(2), Some(true), None, false));
        assert!(!t.account(at(3), Some(false), Some("missing guides"), true));
        for n in 4..=6 {
            assert!(!t.account(at(n), Some(true), None, false));
        }
        assert!(t.account(at(7), Some(true), None, false));
        assert_eq!(t.rr, 6);
    }

    #[test]
    fn a_cut_or_gap_invalidates_history_even_when_dispatch_numbers_are_adjacent() {
        for next in [
            Stamp { frame: 3, ..at(2) },
            Stamp {
                generation: 2,
                ..at(2)
            },
            Stamp {
                render: [1280, 720],
                ..at(2)
            },
            Stamp {
                output: [1920, 1080],
                ..at(2)
            },
            at(1),
        ] {
            let mut t = Tracker::default();
            t.account(at(1), Some(true), None, false);
            assert_eq!(t.begin(next, false), (true, false));
            assert!(!t.account(next, Some(true), None, false));
        }
    }

    #[test]
    fn an_isolated_ngx_failure_retries_immediately_and_resize_cancels_backoff() {
        let mut t = Tracker::default();
        t.account(at(1), Some(false), Some(CREATE), false);
        assert_eq!(t.begin(at(2), false), (false, false));
        t.account(at(2), Some(false), Some(EVALUATE), false);
        assert!(t.begin(at(3), false).1);
        assert!(
            !t.begin(
                Stamp {
                    render: [1280, 720],
                    ..at(3)
                },
                false
            )
            .1
        );
        assert!(!permanent(0xBAD0_000D));
        assert!(permanent(0xBAD0_0001));
    }
}
