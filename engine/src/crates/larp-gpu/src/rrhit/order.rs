//! RR producers and consumers record independently. Render tokens identify
//! their scene, not their execution order. Each producer places a unique
//! receipt in its list's submission steps. Decode binds only submitted
//! receipts of its own render token and reset generation. No CPU/GPU wait.

use std::sync::Arc;
use std::sync::atomic::{AtomicU64, Ordering};

static RENDER: AtomicU64 = AtomicU64::new(0);
static GENERATION: AtomicU64 = AtomicU64::new(1);

pub(super) fn begin() {
    RENDER.fetch_add(1, Ordering::AcqRel);
}

pub(super) fn reset() {
    GENERATION.fetch_add(1, Ordering::AcqRel);
    // A reset cannot manufacture a valid frame on an unhooked build.
    let _ = RENDER.fetch_update(Ordering::AcqRel, Ordering::Acquire, |v| (v != 0).then(|| v.wrapping_add(1)));
}

pub(super) fn generation() -> u64 {
    GENERATION.load(Ordering::Acquire)
}

pub(super) fn frame() -> u64 {
    RENDER.load(Ordering::Acquire)
}

#[derive(Clone)]
pub(crate) struct Receipt {
    producer: u64,
    submitted: Arc<AtomicU64>,
    sequence: Arc<AtomicU64>,
    generation: u64,
}

impl Receipt {
    pub(super) fn record(list: &crate::host::HostList) -> Self {
        let producer = list.id();
        let submitted = Arc::new(AtomicU64::new(0));
        let mark = submitted.clone();
        let generation = GENERATION.load(Ordering::Acquire);
        // run_deferred processes these in command-list submission order,
        // preceding the consumer's descriptor updates even on a single list.
        static SERIAL: AtomicU64 = AtomicU64::new(1);
        let sequence = Arc::new(AtomicU64::new(0));
        let stamp = sequence.clone();
        list.defer_rr(move |_, _| {
            if mark.load(Ordering::Acquire) == 0 {
                stamp.store(SERIAL.fetch_add(1, Ordering::Relaxed), Ordering::Relaxed);
                mark.store(producer, Ordering::Release);
            }
        });
        Self { producer, submitted, sequence, generation }
    }

    pub(super) fn precedes(&self, later: &Self) -> bool {
        self.ready() && later.ready() &&
            earlier(self.sequence.load(Ordering::Acquire), later.sequence.load(Ordering::Acquire))
    }

    pub(super) fn producer(&self) -> u64 { self.producer }

    pub(crate) fn ready(&self) -> bool {
        ready(self.producer, self.submitted.load(Ordering::Acquire), self.generation, GENERATION.load(Ordering::Acquire))
    }
}

fn earlier(a: u64, b: u64) -> bool {
    a != 0 && a < b
}

fn ready(producer: u64, submitted: u64, generation: u64, current: u64) -> bool {
    producer != 0 && producer == submitted && generation == current
}

// A padded direct texture can be larger than its render area. In that case
// require the last observed render size as well as today's matching views.
// A smaller active raster must never be stretched into another render size.
pub(super) fn fits(
    size: [u32; 2],
    render: [u32; 2],
    observed: Option<[u32; 2]>,
    mirror: bool,
) -> bool {
    !size.contains(&0) && !render.contains(&0)
        && if mirror {
            size == render || (observed == Some(render) && size[0] >= render[0] && size[1] >= render[1])
        } else {
            size == render || size == render.map(|n| n.div_ceil(2))
                || (observed == Some(render) && size[0] <= render[0] && size[1] <= render[1])
        }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn submission_sequence_must_prove_prepass_before_resolve() {
        assert!(!earlier(0, 7));
        assert!(!earlier(7, 7));
        assert!(!earlier(8, 7));
        assert!(earlier(7, 8));
    }

    #[test]
    fn missing_reversed_or_reset_producers_do_not_pass() {
        assert!(!ready(1, 0, 7, 7));
        assert!(!ready(0, 0, 7, 7));
        assert!(!ready(1, 2, 7, 7));
        assert!(!ready(1, 1, 7, 8));
        assert!(ready(1, 1, 7, 7));
        let submitted = Arc::new(AtomicU64::new(0));
        let old = Receipt { producer: 77, sequence: Arc::new(AtomicU64::new(0)), submitted: submitted.clone(), generation: GENERATION.load(Ordering::Acquire) };
        let next = Receipt { producer: 77, sequence: Arc::new(AtomicU64::new(0)), submitted: Arc::new(AtomicU64::new(0)), generation: old.generation };
        assert!(!old.ready());
        submitted.store(77, Ordering::Release);
        assert!(ready(old.producer, old.submitted.load(Ordering::Acquire), old.generation, old.generation));
        // Same list number alone must never validate another capture.
        assert!(!next.ready());
    }

    #[test]
    fn grid_assignment_rejects_stale_padding_and_changed_ratio() {
        let r = [1488, 832];
        let padded = [1536, 864];
        let low = [744, 416];
        assert!(fits(r, r, Some(low), true));
        assert!(fits(padded, r, Some(r), true));
        assert!(!fits(padded, r, Some(padded), true));
        assert!(!fits(padded, low, Some(r), true));
        assert!(!fits(low, r, Some(r), true));
        assert!(fits(low, r, None, false));
        assert!(!fits(low, [1440, 800], Some(r), false));
        assert!(!fits([0, 416], r, Some(r), false));
    }
}
