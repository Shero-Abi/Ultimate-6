//! R8-16l: the fed-heap scatter of R8-16k on the real device, read back.
//!
//! Every test here is `#[ignore]`: it needs a D3D12 adapter and runs only by hand. Each one goes
//! through the real path (`send_with`: plan, table in the ring, the real PSO and root signature,
//! the scatter queue and its fence; for the engine switches the host's copy queue,
//! `heap_via_copy`, `copy_send_refs_on_queue` and `signal_copies`) and compares the fed-heap
//! buffer, read back through a copy queue of the test's own, with the copies applied on the CPU in
//! the order they were taken. Bytes no copy writes must keep the sentinel (no gap filled).
//!
//! The tests take the host's submission lock (as every caller of the copy paths does) and one lock
//! of their own, so they neither race each other nor other host tests.

use std::sync::Mutex;

use windows::Win32::Foundation::{CloseHandle, WAIT_OBJECT_0};
use windows::Win32::Graphics::Direct3D12::*;
use windows::Win32::Graphics::Dxgi::Common::DXGI_SAMPLE_DESC;
use windows::Win32::System::Threading::{CreateEventW, WaitForSingleObject};
use windows::core::Interface;

use super::super::{CopyClass, CopyRef, Host};
use super::{ENTRY_DWORDS, Taken, heap_via_copy, last_scatter, plan, send_with};

static SERIAL: Mutex<()> = Mutex::new(());
const SENTINEL: u8 = 0xEE;

struct Rng(u64);
impl Rng {
    fn next(&mut self) -> u64 {
        self.0 ^= self.0 << 13;
        self.0 ^= self.0 >> 7;
        self.0 ^= self.0 << 17;
        self.0
    }
    fn below(&mut self, n: u64) -> u64 {
        self.next() % n.max(1)
    }
    /// A multiple of 4 below `n`.
    fn dword_below(&mut self, n: u64) -> u64 {
        4 * self.below(n / 4)
    }
}

fn buffer(host: &Host, kind: D3D12_HEAP_TYPE, state: D3D12_RESOURCE_STATES, flags: D3D12_RESOURCE_FLAGS, size: u64) -> ID3D12Resource {
    let desc = D3D12_RESOURCE_DESC {
        Dimension: D3D12_RESOURCE_DIMENSION_BUFFER,
        Width: size,
        Height: 1,
        DepthOrArraySize: 1,
        MipLevels: 1,
        SampleDesc: DXGI_SAMPLE_DESC { Count: 1, Quality: 0 },
        Layout: D3D12_TEXTURE_LAYOUT_ROW_MAJOR,
        Flags: flags,
        ..Default::default()
    };
    let mut made: Option<ID3D12Resource> = None;
    unsafe {
        host.device
            .CreateCommittedResource(&D3D12_HEAP_PROPERTIES { Type: kind, ..Default::default() }, D3D12_HEAP_FLAG_NONE, &desc, state, None, &mut made)
            .expect("CreateCommittedResource");
    }
    made.expect("buffer")
}

fn mapped(buffer: &ID3D12Resource) -> *mut u8 {
    let mut at = std::ptr::null_mut();
    unsafe { buffer.Map(0, None, Some(&mut at)) }.expect("Map");
    at.cast()
}

/// An upload buffer of `size` bytes with `bytes` in it.
fn upload(host: &Host, bytes: &[u8]) -> ID3D12Resource {
    let b = buffer(host, D3D12_HEAP_TYPE_UPLOAD, D3D12_RESOURCE_STATE_GENERIC_READ, D3D12_RESOURCE_FLAG_NONE, bytes.len() as u64);
    unsafe { std::ptr::copy_nonoverlapping(bytes.as_ptr(), mapped(&b), bytes.len()) };
    b
}

/// Source bytes with the edge values a dword copy must keep as they are.
fn source(rng: &mut Rng, size: usize) -> Vec<u8> {
    (0..size / 4)
        .flat_map(|i| {
            let v: u32 = match i % 7 {
                0 => 0xFFFF_FFFF,
                1 => 0x8000_0000,
                2 => 0,
                3 => 0x0000_00EE,
                _ => rng.next() as u32,
            };
            v.to_le_bytes()
        })
        .collect()
}

/// The test's own copy queue: fills and reads the fed-heap buffer, behind the fences given.
struct Reader {
    queue: ID3D12CommandQueue,
    fence: ID3D12Fence,
    value: u64,
}

impl Reader {
    fn new(host: &Host) -> Self {
        unsafe {
            Self {
                queue: host
                    .device
                    .CreateCommandQueue(&D3D12_COMMAND_QUEUE_DESC { Type: D3D12_COMMAND_LIST_TYPE_COPY, ..Default::default() })
                    .expect("CreateCommandQueue"),
                fence: host.device.CreateFence(0, D3D12_FENCE_FLAG_NONE).expect("CreateFence"),
                value: 0,
            }
        }
    }

    /// Records `copy` on a new list, waits on the GPU for `after`, runs it and waits on the CPU.
    fn run(&mut self, host: &Host, after: &[(&ID3D12Fence, u64)], copy: impl FnOnce(&ID3D12GraphicsCommandList)) {
        unsafe {
            let allocator: ID3D12CommandAllocator = host.device.CreateCommandAllocator(D3D12_COMMAND_LIST_TYPE_COPY).expect("allocator");
            let list: ID3D12GraphicsCommandList = host
                .device
                .CreateCommandList(0, D3D12_COMMAND_LIST_TYPE_COPY, &allocator, None::<&ID3D12PipelineState>)
                .expect("CreateCommandList");
            copy(&list);
            list.Close().expect("close");
            for &(fence, value) in after {
                self.queue.Wait(fence, value).expect("Wait");
            }
            self.queue.ExecuteCommandLists(&[Some(list.cast().expect("cast"))]);
            self.value += 1;
            self.queue.Signal(&self.fence, self.value).expect("Signal");
            let event = CreateEventW(None, false, false, None).expect("CreateEventW");
            self.fence.SetEventOnCompletion(self.value, event).expect("SetEventOnCompletion");
            let waited = WaitForSingleObject(event, 20_000);
            let _ = CloseHandle(event);
            assert_eq!(waited, WAIT_OBJECT_0, "the GPU did not finish within 20 s (a wait that is never met?)");
            host.device.GetDeviceRemovedReason().expect("device removed");
        }
    }

    fn fill(&mut self, host: &Host, dst: &ID3D12Resource, size: usize) {
        let sentinel = upload(host, &vec![SENTINEL; size]);
        self.run(host, &[], |list| unsafe { list.CopyBufferRegion(dst, 0, &sentinel, 0, size as u64) });
    }

    fn read(&mut self, host: &Host, dst: &ID3D12Resource, size: usize, after: &[(&ID3D12Fence, u64)]) -> Vec<u8> {
        let back = buffer(host, D3D12_HEAP_TYPE_READBACK, D3D12_RESOURCE_STATE_COPY_DEST, D3D12_RESOURCE_FLAG_NONE, size as u64);
        self.run(host, after, |list| unsafe { list.CopyBufferRegion(&back, 0, dst, 0, size as u64) });
        let bytes = unsafe { std::slice::from_raw_parts(mapped(&back), size).to_vec() };
        unsafe { back.Unmap(0, None) };
        bytes
    }
}

/// One copy of the test: source buffer index, source offset, destination offset, bytes.
type Copy = (usize, u64, u64, u64);

fn refs<'a>(dst: &'a ID3D12Resource, sources: &'a [ID3D12Resource], copies: &[Copy]) -> Vec<CopyRef<'a>> {
    copies
        .iter()
        .map(|&(s, offset, at, len)| CopyRef { class: CopyClass::Heap, to: dst, from: &sources[s], offset, at, len, shadow: None })
        .collect()
}

fn apply(model: &mut [u8], bytes: &[Vec<u8>], copies: &[Copy]) {
    for &(s, offset, at, len) in copies {
        let (offset, at, len) = (offset as usize, at as usize, len as usize);
        model[at..at + len].copy_from_slice(&bytes[s][offset..offset + len]);
    }
}

fn assert_same(got: &[u8], want: &[u8], what: &str) {
    if let Some(i) = got.iter().zip(want).position(|(a, b)| a != b) {
        let bad = got.iter().zip(want).filter(|(a, b)| a != b).count();
        panic!(
            "{what}: {bad} bytes differ, the first at {i:#x} (dword {}): got {:#04x}, want {:#04x}{}",
            i / 4,
            got[i],
            want[i],
            if want[i] == SENTINEL { " (a byte no copy writes: a gap was written)" } else { "" }
        );
    }
}

fn the_scatter() -> (ID3D12Fence, u64) {
    last_scatter().expect("the scatter's objects were made (shader compiled, queue and fence made)")
}

fn fed(host: &Host, size: usize) -> ID3D12Resource {
    buffer(host, D3D12_HEAP_TYPE_DEFAULT, D3D12_RESOURCE_STATE_COMMON, D3D12_RESOURCE_FLAG_ALLOW_UNORDERED_ACCESS, size as u64)
}

macro_rules! device_or_skip {
    () => {
        match crate::host::host() {
            Some(host) => host,
            None => {
                eprintln!("skip: no D3D12 adapter available");
                return;
            }
        }
    };
}

/// Overlapping copies in many layers, untouched gaps, copies of one dword, copies at the end of
/// the buffer and of the source, copies just below, at and above an entry's size
/// ([`ENTRY_DWORDS`]), several upload buffers, edge values: the real scatter writes exactly what
/// the copies in their order write.
#[test]
#[ignore = "needs a D3D12 adapter; run by hand (R8-16l)"]
fn scatter_matches_the_copies_byte_for_byte_with_overlaps_gaps_and_dword_edges() {
    let host = device_or_skip!();
    let _serial = SERIAL.lock().unwrap_or_else(|e| e.into_inner());
    let _submitted = host.submitted.lock().unwrap_or_else(|e| e.into_inner());
    const SIZE: usize = 8 << 20;
    const SRC: usize = 1 << 20;
    let mut rng = Rng(0x5EED_16E1);
    let bytes: Vec<Vec<u8>> = (0..3).map(|_| source(&mut rng, SRC)).collect();
    let sources: Vec<ID3D12Resource> = bytes.iter().map(|b| upload(host, b)).collect();
    let dst = fed(host, SIZE);
    let mut reader = Reader::new(host);
    reader.fill(host, &dst, SIZE);
    let entry = u64::from(ENTRY_DWORDS) * 4;
    let mut copies: Vec<Copy> = vec![
        // One dword; the last dword of the buffer from the last dword of a source.
        (0, 0, 0, 4),
        (1, SRC as u64 - 4, SIZE as u64 - 4, 4),
        // Around one entry's size.
        (2, 4, 4096, entry - 4),
        (0, 8, 2 * entry, entry),
        (1, 12, 4 * entry, entry + 4),
        (2, 16, 8 * entry, 3 * entry + 12),
    ];
    // A dense window: many overlaps, so many layers, with gaps between them.
    for _ in 0..1500 {
        let bound = if rng.below(10) == 0 { 3 * entry } else { 512 };
        let len = 4 + rng.dword_below(bound);
        let at = (1 << 20) + rng.dword_below(256 << 10);
        let s = rng.below(3) as usize;
        copies.push((s, rng.dword_below(SRC as u64 - len), at, len));
    }
    // Spread copies with untouched gaps between them.
    for k in 0..500u64 {
        copies.push((rng.below(3) as usize, rng.dword_below(SRC as u64 - 64), (4 << 20) + k * 128, 4 + rng.dword_below(60)));
    }
    let pieces: Vec<_> = copies
        .iter()
        .map(|&(s, offset, at, len)| super::Piece { to: 1, from: s, at, offset, len })
        .collect();
    let layers = plan(&pieces).expect("plan").layers;
    assert!(layers > 2, "the test must cover several layers (got {layers})");
    let refs = refs(&dst, &sources, &copies);
    assert!(matches!(send_with(host, u64::MAX, &refs, 0), Taken::All), "the batch qualifies");
    let (fence, value) = the_scatter();
    let got = reader.read(host, &dst, SIZE, &[(&fence, value)]);
    let mut want = vec![SENTINEL; SIZE];
    apply(&mut want, &bytes, &copies);
    assert_same(&got, &want, &format!("scatter of {} copies in {layers} layers", copies.len()));
}

/// More entries than one dispatch dimension holds (Y groups): every entry reached, every
/// second dword left as it was.
#[test]
#[ignore = "needs a D3D12 adapter; run by hand (R8-16l)"]
fn more_entries_than_one_dispatch_dimension_reach_every_entry_and_nothing_between() {
    let host = device_or_skip!();
    let _serial = SERIAL.lock().unwrap_or_else(|e| e.into_inner());
    let _submitted = host.submitted.lock().unwrap_or_else(|e| e.into_inner());
    const N: u64 = 70_000;
    const SIZE: usize = (N * 8) as usize;
    let mut rng = Rng(0xD1CE);
    let bytes = vec![source(&mut rng, (N * 4) as usize)];
    let sources = vec![upload(host, &bytes[0])];
    let dst = fed(host, SIZE);
    let mut reader = Reader::new(host);
    reader.fill(host, &dst, SIZE);
    let copies: Vec<Copy> = (0..N).map(|k| (0, k * 4, k * 8, 4)).collect();
    let refs = refs(&dst, &sources, &copies);
    assert!(matches!(send_with(host, u64::MAX, &refs, 0), Taken::All));
    let (fence, value) = the_scatter();
    let got = reader.read(host, &dst, SIZE, &[(&fence, value)]);
    let mut want = vec![SENTINEL; SIZE];
    apply(&mut want, &bytes, &copies);
    assert_same(&got, &want, "70,000 one-dword entries");
}

/// A batch that does not qualify is not scattered and writes nothing; the scatter's fence does
/// not move. A batch with other classes scatters only the fed heap's part and hands the rest back.
#[test]
#[ignore = "needs a D3D12 adapter; run by hand (R8-16l)"]
fn refused_batches_write_nothing_and_other_classes_come_back() {
    let host = device_or_skip!();
    let _serial = SERIAL.lock().unwrap_or_else(|e| e.into_inner());
    let _submitted = host.submitted.lock().unwrap_or_else(|e| e.into_inner());
    const SIZE: usize = 1 << 16;
    let mut rng = Rng(0xBAD);
    let bytes = vec![source(&mut rng, SIZE)];
    let sources = vec![upload(host, &bytes[0])];
    let dst = fed(host, SIZE);
    let mut reader = Reader::new(host);
    reader.fill(host, &dst, SIZE);
    // Make sure the scatter exists, then note its fence.
    let warm = refs(&dst, &sources, &[(0, 0, 0, 4)]);
    assert!(matches!(send_with(host, u64::MAX, &warm, 0), Taken::All));
    let (fence, before) = the_scatter();
    let mut want = vec![SENTINEL; SIZE];
    apply(&mut want, &bytes, &[(0, 0, 0, 4)]);
    for (what, bad) in [
        ("unaligned destination", vec![(0, 0, 64, 4), (0, 0, 130, 8)]),
        ("unaligned source", vec![(0, 2, 256, 8)]),
        ("odd length", vec![(0, 0, 512, 6)]),
        ("empty copy", vec![(0, 0, 768, 4), (0, 0, 800, 0)]),
        ("past the destination", vec![(0, 0, SIZE as u64 - 4, 8)]),
        ("past the source", vec![(0, SIZE as u64 - 4, 1024, 8)]),
    ] {
        let r = refs(&dst, &sources, &bad);
        assert!(matches!(send_with(host, u64::MAX, &r, 0), Taken::Copy), "{what}: refused");
        assert_eq!(the_scatter().1, before, "{what}: nothing sent to the scatter queue");
    }
    let got = reader.read(host, &dst, SIZE, &[(&fence, before)]);
    assert_same(&got, &want, "after refused batches");
    // Mixed: the fed heap's copy scattered, the other class handed back untouched.
    let other = upload(host, &[7u8; 64]);
    let mixed = vec![
        CopyRef { class: CopyClass::Heap, to: &dst, from: &sources[0], offset: 64, at: 4096, len: 64, shadow: None },
        CopyRef { class: CopyClass::Object, to: &dst, from: &other, offset: 0, at: 8192, len: 64, shadow: Some(5) },
    ];
    match send_with(host, u64::MAX, &mixed, 0) {
        Taken::Rest(rest) => {
            assert_eq!(rest.len(), 1);
            assert!(matches!(rest[0].class, CopyClass::Object));
            assert_eq!((rest[0].at, rest[0].len, rest[0].shadow), (8192, 64, Some(5)));
        }
        _ => panic!("a mixed batch scatters the fed heap's part and hands the rest back"),
    }
    let (fence, value) = the_scatter();
    let got = reader.read(host, &dst, SIZE, &[(&fence, value)]);
    apply(&mut want, &bytes, &[(0, 64, 4096, 64)]);
    assert_same(&got, &want, "mixed batch (the object copy was not sent)");
}

/// Fed-heap batches alternate between the scatter and the host's copy queue over the same bytes;
/// the result is read behind the host's **copy fence only** (as every host submission waits): the
/// copy fence covers the scatters, and the engines keep the batches' order at every switch.
#[test]
#[ignore = "needs a D3D12 adapter; run by hand (R8-16l)"]
fn engine_switches_keep_the_order_and_the_copy_fence_covers_the_scatters() {
    let host = device_or_skip!();
    let _serial = SERIAL.lock().unwrap_or_else(|e| e.into_inner());
    let _submitted = host.submitted.lock().unwrap_or_else(|e| e.into_inner());
    const SIZE: usize = 1 << 20;
    let mut rng = Rng(0x5717C4);
    let bytes: Vec<Vec<u8>> = (0..4).map(|_| source(&mut rng, SIZE)).collect();
    let sources: Vec<ID3D12Resource> = bytes.iter().map(|b| upload(host, b)).collect();
    let dst = fed(host, SIZE);
    let mut reader = Reader::new(host);
    reader.fill(host, &dst, SIZE);
    let mut want = vec![SENTINEL; SIZE];
    for round in 0..8 {
        // Each batch from its own source over one window, so the last writer is visible.
        let s = round % 4;
        let batch: Vec<Copy> = (0..400)
            .map(|_| {
                let len = 4 + rng.dword_below(2048);
                (s, rng.dword_below(SIZE as u64 - len), rng.dword_below(64 << 10), len)
            })
            .collect();
        let r = refs(&dst, &sources, &batch);
        if round % 2 == 0 {
            assert!(matches!(send_with(host, u64::MAX, &r, 0), Taken::All), "round {round}: scattered");
        } else {
            heap_via_copy(host);
            host.copy_send_refs_on_queue(u64::MAX, &r);
        }
        apply(&mut want, &bytes, &batch);
    }
    let _ = host.signal_copies();
    let value = host.copy_sent.load(std::sync::atomic::Ordering::Acquire);
    let got = reader.read(host, &dst, SIZE, &[(&host.copy_fence, value)]);
    assert_same(&got, &want, "8 batches alternating scatter / copy queue, read behind the copy fence");
}

/// Many batches without a CPU wait between them: the ring wraps, the list pool runs dry, refused
/// batches go to the copy queue as the host does; nothing is reused before the scatter fence
/// passes it, and the end result is every batch in order.
#[test]
#[ignore = "needs a D3D12 adapter; run by hand (R8-16l)"]
fn many_batches_in_flight_reuse_the_ring_and_lists_only_behind_the_fence() {
    let host = device_or_skip!();
    let _serial = SERIAL.lock().unwrap_or_else(|e| e.into_inner());
    let _submitted = host.submitted.lock().unwrap_or_else(|e| e.into_inner());
    const SIZE: usize = 1 << 20;
    const SRC: usize = 256 << 10;
    let mut rng = Rng(0x0DD5_EED5);
    let dst = fed(host, SIZE);
    let mut reader = Reader::new(host);
    reader.fill(host, &dst, SIZE);
    let mut want = vec![SENTINEL; SIZE];
    // Every batch has sources of its own, kept until the end (their GPU reads may be late).
    let mut kept: Vec<(Vec<Vec<u8>>, Vec<ID3D12Resource>)> = Vec::new();
    let (mut scattered, mut copied) = (0, 0);
    for _ in 0..60 {
        let bytes = vec![source(&mut rng, SRC)];
        let sources = vec![upload(host, &bytes[0])];
        // ≈ 12 000 entries (≈ 144 KB of table): 60 batches wrap the 4 MiB ring twice.
        let batch: Vec<Copy> =
            (0..12_000).map(|_| (0, rng.dword_below(SRC as u64 - 16), rng.dword_below(SIZE as u64 - 16), 16)).collect();
        let r = refs(&dst, &sources, &batch);
        match send_with(host, u64::MAX, &r, 0) {
            Taken::All => scattered += 1,
            Taken::Copy => {
                heap_via_copy(host);
                host.copy_send_refs_on_queue(u64::MAX, &r);
                copied += 1;
            }
            _ => panic!("only fed-heap copies were sent"),
        }
        drop(r);
        apply(&mut want, &bytes, &batch);
        kept.push((bytes, sources));
    }
    let _ = host.signal_copies();
    let value = host.copy_sent.load(std::sync::atomic::Ordering::Acquire);
    let got = reader.read(host, &dst, SIZE, &[(&host.copy_fence, value)]);
    eprintln!("scatter hw: {scattered} batches scattered, {copied} sent on the copy queue (ring or lists full)");
    assert!(scattered > 0);
    assert_same(&got, &want, "60 batches in flight");
    drop(kept);
}
