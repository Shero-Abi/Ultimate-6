//! Split a large COPY recording across two CPU threads. The existing run
//! planner guarantees disjoint destinations within each run. Keep both
//! command lists in order and leave all submission and retirement to the
//! original thread. In particular no worker acquires the submission lock.
use super::{
    COPIES_UNSIGNALLED, COPY_CLASSES, COPY_COUNTS, COPY_LIST_COUNT, CopyRef, Host, Small,
    execute_lists, fail, keep_copy,
};
use std::sync::OnceLock;
use std::sync::atomic::Ordering::Relaxed;
use windows::Win32::Graphics::Direct3D12::*;
use windows::core::Interface;

const MIN: usize = 2048;
type Counts = [u64; 2 * COPY_CLASSES];
type Batch = Vec<Vec<usize>>;

fn split(runs: &mut Batch) -> Batch {
    let mut left = runs.iter().map(Vec::len).sum::<usize>() / 2;
    for i in 0..runs.len() {
        let n = runs[i].len();
        if left <= n {
            if left == n {
                return runs.split_off(i + 1);
            }
            let tail = runs[i].split_off(left);
            let mut right = runs.split_off(i + 1);
            right.insert(0, tail);
            return right;
        }
        left -= n;
    }
    unreachable!("nonempty planned batch");
}

fn record(
    list: &ID3D12GraphicsCommandList,
    list7: &ID3D12GraphicsCommandList7,
    runs: &mut Batch,
    emit: &impl Fn(&ID3D12GraphicsCommandList, &mut [usize], &mut Counts),
) -> (ID3D12CommandList, Counts) {
    let global = D3D12_GLOBAL_BARRIER {
        SyncBefore: D3D12_BARRIER_SYNC_COPY,
        SyncAfter: D3D12_BARRIER_SYNC_COPY,
        AccessBefore: D3D12_BARRIER_ACCESS_COPY_DEST,
        AccessAfter: D3D12_BARRIER_ACCESS_COPY_DEST,
    };
    let group = D3D12_BARRIER_GROUP {
        Type: D3D12_BARRIER_TYPE_GLOBAL,
        NumBarriers: 1,
        Anonymous: D3D12_BARRIER_GROUP_0 {
            pGlobalBarriers: &global,
        },
    };
    let mut counts = [0; 2 * COPY_CLASSES];
    // SAFETY: exclusive list and allocator for this worker, group points
    // to live stack storage, same barrier policy as the serial recorder.
    unsafe {
        for (i, run) in runs.iter_mut().enumerate() {
            if i != 0 {
                list7.Barrier(&[group]);
            }
            emit(list, run, &mut counts);
        }
        list.Close()
            .and_then(|_| list.cast())
            .map(|cmd| (cmd, counts))
            .unwrap_or_else(|e| fail(format_args!("parallel copy list close ({e})")))
    }
}

// No references to submitter stack memory cross the channel. Consecutive
// copies often share the same two resources for thousands of calls.
struct Entry {
    pair: usize,
    class: usize,
    offset: u64,
    at: u64,
    len: u64,
}
struct Job {
    list: ID3D12GraphicsCommandList,
    list7: ID3D12GraphicsCommandList7,
    pairs: Vec<(ID3D12Resource, ID3D12Resource)>,
    entries: Vec<Entry>,
    runs: Batch,
    done: std::sync::mpsc::SyncSender<(ID3D12CommandList, Counts)>,
}
impl Job {
    fn new(
        list: &ID3D12GraphicsCommandList,
        list7: ID3D12GraphicsCommandList7,
        copies: &[CopyRef<'_>],
        mut runs: Batch,
        done: std::sync::mpsc::SyncSender<(ID3D12CommandList, Counts)>,
    ) -> Job {
        let mut pairs: Vec<(ID3D12Resource, ID3D12Resource)> = Vec::new();
        let mut entries = Vec::with_capacity(runs.iter().map(Vec::len).sum());
        for i in runs.iter_mut().flatten() {
            let c = &copies[*i];
            if !matches!(pairs.last(),Some((to,from)) if to.as_raw()==c.to.as_raw() && from.as_raw()==c.from.as_raw())
            {
                pairs.push((c.to.clone(), c.from.clone()));
            }
            *i = entries.len();
            entries.push(Entry {
                pair: pairs.len() - 1,
                class: c.class as usize,
                offset: c.offset,
                at: c.at,
                len: c.len,
            });
        }
        Self {
            list: list.clone(),
            list7,
            pairs,
            entries,
            runs,
            done,
        }
    }
    fn finish(mut self) -> (ID3D12CommandList, Counts) {
        let result = record(
            &self.list,
            &self.list7,
            &mut self.runs,
            &|list, run, counts| {
                // Runs are already disjoint. Preserve their order and send the
                // original byte ranges, including nonadjacent upload sources.
                for &i in run.iter() {
                    let e = &self.entries[i];
                    let (to, from) = &self.pairs[e.pair];
                    // SAFETY: the submitter acquired an exclusive recording lease
                    // and retains the resources until retirement.
                    unsafe {
                        list.CopyBufferRegion(to, e.at, from, e.offset, e.len);
                    }
                    counts[2 * e.class] += 1;
                    counts[2 * e.class + 1] += e.len;
                }
            },
        );
        result
    }
}
fn worker() -> Option<&'static std::sync::mpsc::SyncSender<Job>> {
    static WORKER: OnceLock<Option<std::sync::mpsc::SyncSender<Job>>> = OnceLock::new();
    WORKER
        .get_or_init(|| {
            let (tx, rx) = std::sync::mpsc::sync_channel::<Job>(1);
            std::thread::Builder::new()
                .name("u6-copy".into())
                .spawn(move || {
                    while let Ok(job) = rx.recv() {
                        let done = job.done.clone();
                        let _ = done.send(job.finish());
                    }
                })
                .ok()?;
            Some(tx)
        })
        .as_ref()
}

impl Host {
    pub(super) fn record_parallel(
        &self,
        number: u64,
        copies: &[CopyRef<'_>],
        runs: &mut Batch,
        first: &mut Option<Small>,
        emit: &(impl Fn(&ID3D12GraphicsCommandList, &mut [usize], &mut Counts) + Sync),
    ) -> bool {
        static ENABLED: OnceLock<bool> = OnceLock::new();
        if copies.len() < MIN
            || !*ENABLED.get_or_init(|| std::env::var("LARP_U6_COPY_WORKER").as_deref() == Ok("1"))
            || runs.iter().map(Vec::len).sum::<usize>() < MIN
        {
            return false;
        }
        let Some((_, a)) = first.as_ref() else {
            return false;
        };
        let Ok(a7) = a.cast::<ID3D12GraphicsCommandList7>() else {
            return false;
        };
        let Some(worker) = worker() else {
            return false;
        };
        let Some(second) = self.copy_list() else {
            return false;
        };
        let b = &second.1;
        let Ok(b7) = b.cast::<ID3D12GraphicsCommandList7>() else {
            // SAFETY: no recording has been submitted. The extra list and
            // lease will be dropped, and the original list remains open.
            let _ = unsafe { b.Close() };
            return false;
        };
        let (tx, rx) = std::sync::mpsc::sync_channel(1);
        let job = Job::new(b, b7, copies, split(runs), tx);
        let local = worker.send(job).err().map(|failed| failed.0);
        let (ahead, ca) = record(a, &a7, runs, emit);
        let (behind, cb) = match local {
            Some(job) => job.finish(),
            None => rx
                .recv()
                .unwrap_or_else(|_| fail(format_args!("copy worker closed unexpectedly"))),
        };
        // Separate ExecuteCommandLists calls establish the order even when
        // the cut is exactly between two runs writing the same destination.
        let submit = || unsafe {
            execute_lists(&self.copy_queue, &[Some(ahead)]);
            execute_lists(&self.copy_queue, &[Some(behind)]);
            COPIES_UNSIGNALLED.store(true, Relaxed);
        };
        crate::submitzones::host(|| {
            if crate::perf_flags::precise_copy_wait() {
                let mut waits = self.copy_waited.lock().unwrap_or_else(|e| e.into_inner());
                waits.sent(copies.iter().map(|copy| copy.shadow));
                submit();
            } else {
                submit();
            }
        });
        keep_copy(number, first.take().unwrap());
        keep_copy(number, second);
        for (i, (a, b)) in ca.into_iter().zip(cb).enumerate() {
            if a + b != 0 {
                COPY_COUNTS[i].fetch_add(a + b, Relaxed);
            }
        }
        COPY_COUNTS[COPY_LIST_COUNT].fetch_add(2, Relaxed);
        true
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn cut_never_combines_ordered_copy_runs() {
        for lengths in [
            [1, 2, 9],
            [7, 1, 1],
            [4, 2, 2],
            [1, 1, 2],
            [1, 8, 1],
            [2048, 1, 2049],
        ] {
            let mut id = 0usize;
            let mut runs: Batch = lengths
                .into_iter()
                .map(|n| {
                    id += n;
                    (id - n..id).collect()
                })
                .collect();
            let original = runs.clone();
            let tail = split(&mut runs);
            assert_eq!(runs.iter().map(Vec::len).sum::<usize>(), id / 2);
            assert!(runs.iter().chain(&tail).flatten().copied().eq(0..id));
            for run in runs.iter().chain(&tail) {
                assert!(!run.is_empty());
                assert!(
                    original
                        .iter()
                        .any(|r| r.windows(run.len()).any(|x| x == run))
                );
            }
        }
    }
}
