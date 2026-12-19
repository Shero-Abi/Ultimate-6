//! One-shot photo mode capture (the title's `XAppCaptureTakeScreenshot`, `larp_hle` `display`): the next presented
//! frame, at full size, as a PNG, and on an HDR output also as a 16-bit HDR PNG.
//!
//! Ported from VODKA v0.7.7 (`crates/larp-gpu/src/capture/photo.rs`, #1756). U6 differences: the present is not
//! touched for it. A request makes [`crate::capture::wanted`] true from the next present on, so that present reads
//! its frame back at once on a list it waits for (as a saved frame does), and [`crate::capture::save_read_back`]
//! hands the completed read-back here ([`deliver`]). Mapping, pixel conversion and PNG compression run on the
//! caller's thread. Nothing of this runs, and the present asks one relaxed load, while no photo is asked for.
//!
//! The HDR PNG (U6): an HDR10 frame (PQ, BT.2020, 10:10:10:2) is kept as it is, its 10-bit codes widened to 16 bits,
//! and tagged with a `cICP` chunk (BT.2020 primaries, PQ transfer, RGB, full range; PNG Third Edition), which HDR
//! viewers and browsers show in HDR; an scRGB half-float frame is turned into the same. The SDR PNG beside it is the
//! frame tone mapped as VODKA's is. Only crates of the workspace (`zlib-rs`) are used.

use std::sync::Mutex;
use std::sync::atomic::{AtomicBool, AtomicU64, Ordering::Relaxed};
use std::sync::mpsc::{self, Receiver, RecvTimeoutError, Sender};
use std::time::Duration;

use anyhow::{Context, Result, bail, ensure};
use windows::Win32::Graphics::Direct3D12::{D3D12_PLACED_SUBRESOURCE_FOOTPRINT, D3D12_RANGE, ID3D12Resource};
use windows::Win32::Graphics::Dxgi::Common::*;

const PRESENT_TIMEOUT: Duration = Duration::from_secs(2);

pub(crate) struct PhotoFrame {
    pub(crate) buffer: ID3D12Resource,
    pub(crate) footprint: D3D12_PLACED_SUBRESOURCE_FOOTPRINT,
    /// The output's paper white in nits when the frame is HDR10, else `None`.
    pub(crate) hdr_paper_white: Option<f32>,
}

struct PhotoRequests {
    pending: AtomicBool,
    next: AtomicU64,
    /// U6: the present that first saw the request (`u64::MAX`: none yet); the frames after it are read back.
    armed: AtomicU64,
    slot: Mutex<Option<(u64, Sender<PhotoFrame>)>>,
}

impl PhotoRequests {
    const fn new() -> Self {
        Self {
            pending: AtomicBool::new(false),
            next: AtomicU64::new(0),
            armed: AtomicU64::new(u64::MAX),
            slot: Mutex::new(None),
        }
    }

    fn request(&self) -> Result<(u64, Receiver<PhotoFrame>)> {
        let mut slot = self.slot.lock().unwrap_or_else(|e| e.into_inner());
        ensure!(slot.is_none(), "a photo is already waiting for a frame");
        let id = self.next.fetch_add(1, Relaxed);
        let (send, receive) = mpsc::channel();
        *slot = Some((id, send));
        self.armed.store(u64::MAX, Relaxed);
        self.pending.store(true, Relaxed);
        Ok((id, receive))
    }

    /// U6: whether the present of `frame` reads its frame back for the photo. The present asks twice (whether it
    /// reads back at once, then whether it reads this frame); a request between the two must not get a read-back
    /// on a list sent ahead, so the present that first sees it only arms it and the ones after it read.
    fn wanted(&self, frame: u64) -> bool {
        if !self.pending.load(Relaxed) {
            return false;
        }
        let armed = match self.armed.compare_exchange(u64::MAX, frame, Relaxed, Relaxed) {
            Ok(_) => frame,
            Err(armed) => armed,
        };
        frame > armed
    }

    fn wait(&self, id: u64, receive: Receiver<PhotoFrame>, timeout: Duration) -> Result<PhotoFrame> {
        match receive.recv_timeout(timeout) {
            Ok(photo) => Ok(photo),
            Err(RecvTimeoutError::Disconnected) => bail!("could not read back the presented frame"),
            Err(RecvTimeoutError::Timeout) => {
                // The presenter may already own our sender and a retry may be queued.
                drop(self.clear_if(|pending_id| pending_id == id));
                bail!("no photo frame read back within {} seconds", timeout.as_secs());
            }
        }
    }

    fn take(&self) -> Option<Sender<PhotoFrame>> {
        if !self.pending.load(Relaxed) {
            return None;
        }
        self.clear_if(|_| true)
    }

    fn clear_if(&self, matches: impl FnOnce(u64) -> bool) -> Option<Sender<PhotoFrame>> {
        let mut slot = self.slot.lock().unwrap_or_else(|e| e.into_inner());
        if slot.as_ref().is_some_and(|(id, _)| matches(*id)) {
            self.pending.store(false, Relaxed);
            self.armed.store(u64::MAX, Relaxed);
            return slot.take().map(|(_, sender)| sender);
        }
        None
    }
}

static PHOTOS: PhotoRequests = PhotoRequests::new();

/// Whether the present of `frame` reads its frame back for a photo (`crate::capture::wanted`).
#[inline]
pub(crate) fn wanted(frame: u64) -> bool {
    PHOTOS.wanted(frame)
}

/// The present's read-back of a frame, its copy done (`crate::capture::save_read_back`): to the photo waiting for
/// one, if any.
pub(crate) fn deliver(buffer: &ID3D12Resource, footprint: &D3D12_PLACED_SUBRESOURCE_FOOTPRINT) {
    let Some(sender) = PHOTOS.take() else { return };
    let hdr10 = matches!(footprint.Footprint.Format, DXGI_FORMAT_R10G10B10A2_UNORM | DXGI_FORMAT_R10G10B10A2_TYPELESS);
    let hdr_paper_white = (hdr10 && crate::hdr::hdr_active()).then(|| crate::hdrshot::active_hdr_nits().0);
    // The photo may have given up waiting: nothing to do then.
    let _ = sender.send(PhotoFrame { buffer: buffer.clone(), footprint: *footprint, hdr_paper_white });
}

/// A photo's files.
pub struct Photo {
    /// The request's number.
    pub id: u64,
    /// 8-bit RGB, full size; an HDR frame tone mapped to SDR.
    pub png: Vec<u8>,
    /// 16-bit RGB, PQ / BT.2020 (`cICP`), for an HDR10 or scRGB frame; `None` for an SDR one.
    pub hdr_png: Option<Vec<u8>>,
}

/// Waits up to two seconds for a presented frame, then encodes it at full resolution: an SDR PNG, and an HDR PNG
/// beside it where the frame is HDR.
pub fn capture() -> Result<Photo> {
    let (id, receive) = PHOTOS.request()?;
    let photo = PHOTOS.wait(id, receive, PRESENT_TIMEOUT)?;
    let (png, hdr_png) = photo.encode()?;
    Ok(Photo { id, png, hdr_png })
}

/// VODKA's call: the SDR PNG only.
pub fn capture_png() -> Result<(u64, Vec<u8>)> {
    let photo = capture()?;
    Ok((photo.id, photo.png))
}

fn pixel_size(format: DXGI_FORMAT) -> Result<usize> {
    match format {
        DXGI_FORMAT_R8G8B8A8_UNORM
        | DXGI_FORMAT_R8G8B8A8_UNORM_SRGB
        | DXGI_FORMAT_B8G8R8A8_UNORM
        | DXGI_FORMAT_B8G8R8A8_UNORM_SRGB
        | DXGI_FORMAT_R10G10B10A2_UNORM
        | DXGI_FORMAT_R10G10B10A2_TYPELESS => Ok(4),
        DXGI_FORMAT_R16G16B16A16_FLOAT => Ok(8),
        _ => bail!("unsupported screenshot format {}", format.0),
    }
}

impl PhotoFrame {
    fn encode(&self) -> Result<(Vec<u8>, Option<Vec<u8>>)> {
        let format = self.footprint.Footprint.Format;
        let pixel_size = pixel_size(format)?;
        let pq = self.hdr_paper_white.map(pq_table);
        with_read_back(&self.buffer, &self.footprint, pixel_size, |width, height, pitch, rows| {
            let sdr = png_rows(width, height, pitch, rows, pixel_size, |p| photo_pixel(format, p, pq.as_ref()))?;
            let hdr = match format {
                DXGI_FORMAT_R10G10B10A2_UNORM | DXGI_FORMAT_R10G10B10A2_TYPELESS if pq.is_some() => {
                    Some(hdr_rows(width, height, pitch, rows, pixel_size, hdr10_pixel)?)
                }
                DXGI_FORMAT_R16G16B16A16_FLOAT => Some(hdr_rows(width, height, pitch, rows, pixel_size, scrgb_pixel)?),
                _ => None,
            };
            Ok((sdr.encode()?, hdr.map(PngRows::encode).transpose()?))
        })
    }
}

/// Maps the read-back `buffer` and hands `with` the footprint's rows: (width, height, row pitch, bytes).
fn with_read_back<T>(
    buffer: &ID3D12Resource,
    footprint: &D3D12_PLACED_SUBRESOURCE_FOOTPRINT,
    pixel_size: usize,
    with: impl FnOnce(u32, u32, usize, &[u8]) -> Result<T>,
) -> Result<T> {
    let f = footprint.Footprint;
    let pitch = f.RowPitch as usize;
    let span = pixel_span(f.Width, f.Height, pitch, pixel_size).context("invalid capture dimensions or row pitch")?;
    // SAFETY: a live buffer.
    let size = unsafe { buffer.GetDesc() }.Width;
    let start = usize::try_from(footprint.Offset).ok().context("capture offset out of range")?;
    let end = start.checked_add(span).context("capture offset out of range")?;
    ensure!(end as u64 <= size, "the read-back buffer is smaller than its footprint");
    let mut data = std::ptr::null_mut();
    let range = D3D12_RANGE { Begin: start, End: end };
    // SAFETY: a read-back buffer whose copy finished (the present waited for its list); the range lies in it.
    unsafe { buffer.Map(0, Some(&range), Some(&mut data)) }.context("mapping the read-back buffer")?;
    // SAFETY: mapped above, `end` bytes long at least.
    let rows = unsafe { std::slice::from_raw_parts(data.cast::<u8>().add(start), span) };
    let result = with(f.Width, f.Height, pitch, rows);
    let none = D3D12_RANGE { Begin: 0, End: 0 };
    // SAFETY: mapped above; nothing written.
    unsafe { buffer.Unmap(0, Some(&none)) };
    result
}

/// The bytes the rows of a `width` x `height` footprint span, or `None` when the footprint is impossible.
fn pixel_span(width: u32, height: u32, pitch: usize, pixel_size: usize) -> Option<usize> {
    let row = (width as usize).checked_mul(pixel_size)?;
    if row == 0 || row > pitch {
        return None;
    }
    (height.checked_sub(1)? as usize).checked_mul(pitch)?.checked_add(row)
}

/// Filtered PNG scanlines (filter type None) and their PNG header.
struct PngRows {
    width: u32,
    height: u32,
    /// 8 or 16 bits per sample.
    depth: u8,
    /// The `cICP` chunk's four bytes, if any.
    cicp: Option<[u8; 4]>,
    raw: Vec<u8>,
}

/// 8-bit RGB scanlines of the footprint's pixels, each from `rgb`.
fn png_rows(width: u32, height: u32, pitch: usize, rows: &[u8], pixel_size: usize, rgb: impl Fn(&[u8]) -> [u8; 3]) -> Result<PngRows> {
    let raw = scanlines(width, height, pitch, rows, pixel_size, 3, |p, out| out.extend(rgb(p)))?;
    Ok(PngRows { width, height, depth: 8, cicp: None, raw })
}

/// `cICP` for PQ BT.2020 full-range RGB: colour primaries 9 (BT.2020), transfer 16 (SMPTE ST 2084), matrix 0
/// (RGB, as PNG requires), full range.
const CICP_PQ_BT2020: [u8; 4] = [9, 16, 0, 1];

/// 16-bit RGB scanlines (big-endian samples) of the footprint's pixels, each from `rgb`, tagged PQ / BT.2020.
fn hdr_rows(width: u32, height: u32, pitch: usize, rows: &[u8], pixel_size: usize, rgb: impl Fn(&[u8]) -> [u16; 3]) -> Result<PngRows> {
    let raw = scanlines(width, height, pitch, rows, pixel_size, 6, |p, out| {
        for c in rgb(p) {
            out.extend(c.to_be_bytes());
        }
    })?;
    Ok(PngRows { width, height, depth: 16, cicp: Some(CICP_PQ_BT2020), raw })
}

fn scanlines(
    width: u32,
    height: u32,
    pitch: usize,
    rows: &[u8],
    pixel_size: usize,
    out_pixel: usize,
    mut put: impl FnMut(&[u8], &mut Vec<u8>),
) -> Result<Vec<u8>> {
    let span = pixel_span(width, height, pitch, pixel_size)
        .filter(|&len| len <= rows.len())
        .context("invalid capture dimensions or row pitch")?;
    let (w, h) = (width as usize, height as usize);
    let capacity = w
        .checked_mul(out_pixel)
        .and_then(|n| n.checked_add(1))
        .and_then(|n| n.checked_mul(h))
        .context("capture is too large")?;
    let mut raw = Vec::new();
    raw.try_reserve_exact(capacity)?;
    for row in rows[..span].chunks(pitch).take(h) {
        raw.push(0); // PNG filter type None.
        for pixel in row.chunks_exact(pixel_size).take(w) {
            put(pixel, &mut raw);
        }
    }
    Ok(raw)
}

impl PngRows {
    fn encode(self) -> Result<Vec<u8>> {
        let Self { width, height, depth, cicp, raw } = self;
        let mut png = b"\x89PNG\r\n\x1a\n".to_vec();
        let mut header = [0; 13];
        header[..4].copy_from_slice(&width.to_be_bytes());
        header[4..8].copy_from_slice(&height.to_be_bytes());
        header[8] = depth;
        header[9] = 2; // RGB
        chunk(&mut png, b"IHDR", &header);
        if let Some(cicp) = cicp {
            // Before IDAT, as the specification asks.
            chunk(&mut png, b"cICP", &cicp);
        }
        let mut compressed = Vec::new();
        compressed.try_reserve_exact(zlib_rs::compress_bound(raw.len()))?;
        compressed.resize(zlib_rs::compress_bound(raw.len()), 0);
        let (idat, rc) = zlib_rs::compress_slice(&mut compressed, &raw, zlib_rs::DeflateConfig::new(6));
        ensure!(rc == zlib_rs::ReturnCode::Ok, "compressing the PNG failed ({rc:?})");
        chunk(&mut png, b"IDAT", idat);
        chunk(&mut png, b"IEND", &[]);
        Ok(png)
    }
}

fn chunk(png: &mut Vec<u8>, kind: &[u8; 4], data: &[u8]) {
    png.extend((data.len() as u32).to_be_bytes());
    let start = png.len();
    png.extend(kind);
    png.extend(data);
    let crc = zlib_rs::crc32::crc32(0, &png[start..]);
    png.extend(crc.to_be_bytes());
}

fn rgb8(p: &[u8], bgra: bool) -> [u8; 3] {
    if bgra { [p[2], p[1], p[0]] } else { [p[0], p[1], p[2]] }
}

fn photo_pixel(format: DXGI_FORMAT, p: &[u8], pq: Option<&[f32; 1024]>) -> [u8; 3] {
    match format {
        DXGI_FORMAT_R10G10B10A2_UNORM | DXGI_FORMAT_R10G10B10A2_TYPELESS => {
            let rgb = rgb10(p);
            if let Some(pq) = pq {
                return hdr_to_sdr(rgb.map(|code| pq[code as usize]));
            }
            rgb.map(|code| ((code * 255 + 511) / 1023) as u8)
        }
        DXGI_FORMAT_R16G16B16A16_FLOAT => [0, 2, 4].map(|i| quantize(half_to_f32(u16::from_le_bytes([p[i], p[i + 1]])))),
        _ => rgb8(p, matches!(format, DXGI_FORMAT_B8G8R8A8_UNORM | DXGI_FORMAT_B8G8R8A8_UNORM_SRGB)),
    }
}

fn rgb10(p: &[u8]) -> [u32; 3] {
    let word = u32::from_le_bytes([p[0], p[1], p[2], p[3]]);
    [word & 1023, (word >> 10) & 1023, (word >> 20) & 1023]
}

/// An HDR10 pixel's PQ codes widened to 16 bits (bit replication: 0 stays 0, 1023 becomes 65535).
fn hdr10_pixel(p: &[u8]) -> [u16; 3] {
    rgb10(p).map(|c| ((c << 6) | (c >> 4)) as u16)
}

/// An scRGB pixel (linear BT.709, 1.0 = 80 nits) as 16-bit PQ BT.2020.
fn scrgb_pixel(p: &[u8]) -> [u16; 3] {
    let [r, g, b] = [0, 2, 4].map(|i| half_to_f32(u16::from_le_bytes([p[i], p[i + 1]])));
    // BT.709 to BT.2020 primaries (ITU-R BT.2087).
    let rgb = [
        0.627_403_9 * r + 0.329_283_04 * g + 0.043_313_07 * b,
        0.069_097_29 * r + 0.919_540_4 * g + 0.011_362_32 * b,
        0.016_391_44 * r + 0.088_013_31 * g + 0.895_595_3 * b,
    ];
    rgb.map(|c| (pq_encode(c * 80.0) * 65535.0).round() as u16)
}

/// Nits (0 to 10,000) to the ST 2084 signal, 0 to 1.
fn pq_encode(nits: f32) -> f32 {
    const M1: f32 = 0.159_301_76;
    const M2: f32 = 78.843_75;
    const C1: f32 = 0.835_937_5;
    const C2: f32 = 18.851_563;
    const C3: f32 = 18.6875;
    let y = (if nits.is_finite() { nits } else { 0.0 } / 10_000.0).clamp(0.0, 1.0).powf(M1);
    ((C1 + C2 * y) / (1.0 + C3 * y)).powf(M2)
}

/// IEEE half to f32 (subnormals, infinities and NaN included).
fn half_to_f32(h: u16) -> f32 {
    let sign = if h & 0x8000 != 0 { -1.0 } else { 1.0 };
    let exp = (h >> 10) & 0x1f;
    let frac = f32::from(h & 0x3ff);
    sign * match exp {
        0 => frac * 2f32.powi(-24),
        0x1f if frac == 0.0 => f32::INFINITY,
        0x1f => f32::NAN,
        e => (1.0 + frac / 1024.0) * 2f32.powi(i32::from(e) - 15),
    }
}

fn pq_table(paper_white: f32) -> [f32; 1024] {
    std::array::from_fn(|i| {
        let p = (i as f32 / 1023.0).powf(1.0 / 78.84375);
        ((p - 0.8359375).max(0.0) / (18.851_563 - 18.6875 * p)).powf(1.0 / 0.1593017578125) * (10_000.0 / paper_white)
    })
}

fn hdr_to_sdr([r, g, b]: [f32; 3]) -> [u8; 3] {
    let rgb = [
        1.660_491 * r - 0.587_641 * g - 0.072_850 * b,
        -0.124_550 * r + 1.132_900 * g - 0.008_349 * b,
        -0.018_151 * r - 0.100_579 * g + 1.118_730 * b,
    ];
    let peak = rgb[0].max(rgb[1]).max(rgb[2]);
    const KNEE: f32 = 0.75;
    let scale = if peak > KNEE { (1.0 - (1.0 - KNEE).powi(2) / (peak + 1.0 - 2.0 * KNEE)) / peak } else { 1.0 };
    rgb.map(|c| {
        let linear = (c * scale).clamp(0.0, 1.0);
        quantize(if linear <= 0.003_130_8 { 12.92 * linear } else { 1.055 * linear.powf(1.0 / 2.4) - 0.055 })
    })
}

fn quantize(c: f32) -> u8 {
    (c.clamp(0.0, 1.0) * 255.0).round() as u8
}

#[cfg(test)]
mod tests {
    use super::*;

    /// The chunks of a PNG, each CRC checked: (kind, data).
    fn chunks(png: &[u8]) -> Vec<([u8; 4], Vec<u8>)> {
        assert_eq!(&png[..8], b"\x89PNG\r\n\x1a\n");
        let mut rest = &png[8..];
        let mut out = Vec::new();
        while !rest.is_empty() {
            let n = u32::from_be_bytes(rest[..4].try_into().unwrap()) as usize;
            let crc = zlib_rs::crc32::crc32(0, &rest[4..8 + n]);
            assert_eq!(&rest[8 + n..12 + n], &crc.to_be_bytes());
            out.push((rest[4..8].try_into().unwrap(), rest[8..8 + n].to_vec()));
            rest = &rest[12 + n..];
        }
        out
    }

    fn inflate(data: &[u8], size: usize) -> Vec<u8> {
        let mut out = vec![0; size];
        let (got, rc) = zlib_rs::decompress_slice(&mut out, data, Default::default());
        assert_eq!(rc, zlib_rs::ReturnCode::Ok);
        got.to_vec()
    }

    #[test]
    fn screenshot_png_preserves_full_size_and_ignores_row_padding() {
        let pixels = [
            0, 0, 255, 0, 0, 255, 0, 1, 255, 0, 0, 2, 99, 99, 99, 99, 30, 20, 10, 3, 60, 50, 40, 4, 90, 80, 70, 5,
        ];
        let pack = |data| png_rows(3, 2, 16, data, 4, |p| photo_pixel(DXGI_FORMAT_B8G8R8A8_UNORM, p, None));
        let png = pack(&pixels).unwrap().encode().unwrap();
        assert_eq!(&png[..8], b"\x89PNG\r\n\x1a\n");
        assert_eq!(&png[12..29], b"IHDR\0\0\0\x03\0\0\0\x02\x08\x02\0\0\0");
        let c = chunks(&png);
        assert_eq!(c.iter().map(|c| c.0).collect::<Vec<_>>(), [*b"IHDR", *b"IDAT", *b"IEND"]);
        assert!(c[2].1.is_empty());
        assert_eq!(inflate(&c[1].1, 20), [0, 255, 0, 0, 0, 255, 0, 0, 0, 255, 0, 10, 20, 30, 40, 50, 60, 70, 80, 90]);
        assert!(pack(&pixels[..27]).is_err(), "cut short");
    }

    #[test]
    fn hdr_png_is_16_bit_pq_bt2020_with_cicp_before_idat() {
        // Two HDR10 pixels: black, and red 1023 / green 512 / blue 1; the row padded to 16 bytes.
        let mut pixels = vec![0u8; 16];
        pixels[4..8].copy_from_slice(&(1023_u32 | 512 << 10 | 1 << 20 | 3 << 30).to_le_bytes());
        let png = hdr_rows(2, 1, 16, &pixels, 4, hdr10_pixel).unwrap().encode().unwrap();
        let c = chunks(&png);
        assert_eq!(c.iter().map(|c| c.0).collect::<Vec<_>>(), [*b"IHDR", *b"cICP", *b"IDAT", *b"IEND"]);
        // 2 x 1, 16 bits per sample, RGB, deflate, filter 0, not interlaced.
        assert_eq!(c[0].1, [0, 0, 0, 2, 0, 0, 0, 1, 16, 2, 0, 0, 0]);
        assert_eq!(c[1].1, [9, 16, 0, 1]);
        let raw = inflate(&c[2].1, 13);
        assert_eq!(raw, [0, 0, 0, 0, 0, 0, 0, 0xff, 0xff, 0x80, 0x20, 0x00, 0x40]);
    }

    #[test]
    fn hdr10_codes_widen_by_bit_replication() {
        let px = |c: u32| hdr10_pixel(&(c | c << 10 | c << 20).to_le_bytes());
        assert_eq!(px(0), [0; 3]);
        assert_eq!(px(1023), [65535; 3]);
        assert_eq!(px(512), [0x8020; 3]);
        // Monotonic over every code.
        let all: Vec<u16> = (0..1024).map(|c| px(c)[0]).collect();
        assert!(all.windows(2).all(|w| w[0] < w[1]));
    }

    #[test]
    fn scrgb_pixels_become_pq_bt2020() {
        let half = |v: [u16; 4]| v.iter().flat_map(|h| h.to_le_bytes()).collect::<Vec<u8>>();
        assert_eq!(scrgb_pixel(&half([0, 0, 0, 0x3c00])), [0; 3]);
        // scRGB 1.0 white is 80 nits: ST 2084 signal about 0.4858 in every channel (white stays white in BT.2020).
        let white = scrgb_pixel(&half([0x3c00, 0x3c00, 0x3c00, 0x3c00]));
        for c in white {
            assert!((f32::from(c) / 65535.0 - 0.4858).abs() < 0.002, "{white:?}");
        }
        assert!((pq_encode(10_000.0) - 1.0).abs() < 1e-5);
        assert!((pq_encode(100.0) - 0.5081).abs() < 0.001);
        // ST 2084 at 0 nits is c1^m2 (7.3e-7): code 0 at any bit depth.
        assert!(pq_encode(0.0) < 1e-6 && (pq_encode(0.0) * 65535.0).round() == 0.0);
        assert_eq!(pq_encode(-5.0), pq_encode(0.0));
        assert_eq!(pq_encode(f32::NAN), pq_encode(0.0));
        assert_eq!(half_to_f32(0x3c00), 1.0);
        assert_eq!(half_to_f32(0xc000), -2.0);
        assert_eq!(half_to_f32(0x3800), 0.5);
        assert_eq!(half_to_f32(0x0001), 2f32.powi(-24));
        assert!(half_to_f32(0x7c00).is_infinite() && half_to_f32(0x7e00).is_nan());
    }

    #[test]
    fn screenshot_pixel_decodes_sdr_and_hdr_ranges() {
        let rgb10 = (1023_u32 | 512 << 10 | 3 << 30).to_le_bytes();
        assert_eq!(photo_pixel(DXGI_FORMAT_R10G10B10A2_UNORM, &rgb10, None), [255, 128, 0]);
        let half = [0, 0x3c, 0, 0x38, 0, 0, 0, 0x3c];
        assert_eq!(photo_pixel(DXGI_FORMAT_R16G16B16A16_FLOAT, &half, None), [255, 128, 0]);
        let pq = pq_table(100.0);
        // ST 2084 code 520 is 100 nits and 1023 is 10,000 nits.
        assert!((0.99..1.02).contains(&pq[520]));
        assert!((99.99..100.01).contains(&pq[1023]));
        assert_eq!(hdr_to_sdr([pq[0]; 3]), [0; 3]);
        assert_eq!(hdr_to_sdr([pq[520]; 3]), [241; 3]);
        let gray = (520_u32 | 520 << 10 | 520 << 20).to_le_bytes();
        assert_eq!(photo_pixel(DXGI_FORMAT_R10G10B10A2_UNORM, &gray, Some(&pq)), [241; 3]);
    }

    #[test]
    fn invalid_footprints_and_unsupported_formats_are_rejected() {
        assert_eq!(pixel_span(0, 1, 4, 4), None);
        assert_eq!(pixel_span(1, 0, 4, 4), None);
        assert_eq!(pixel_span(2, 2, 7, 4), None);
        assert_eq!(pixel_span(2, 2, usize::MAX, 4), None);
        assert_eq!(pixel_span(2, 3, usize::MAX, 4), None);
        assert_eq!(pixel_span(2, 2, 256, 8), Some(272));
        assert!(pixel_size(DXGI_FORMAT_UNKNOWN).is_err());
        assert_eq!(pixel_size(DXGI_FORMAT_R16G16B16A16_FLOAT).unwrap(), 8);
        assert_eq!(pixel_size(DXGI_FORMAT_R10G10B10A2_UNORM).unwrap(), 4);
        for (format, expected) in [
            (DXGI_FORMAT_R8G8B8A8_UNORM, [1, 2, 3]),
            (DXGI_FORMAT_R8G8B8A8_UNORM_SRGB, [1, 2, 3]),
            (DXGI_FORMAT_B8G8R8A8_UNORM, [3, 2, 1]),
            (DXGI_FORMAT_B8G8R8A8_UNORM_SRGB, [3, 2, 1]),
        ] {
            assert_eq!(pixel_size(format).unwrap(), 4);
            assert_eq!(photo_pixel(format, &[1, 2, 3, 4], None), expected);
        }
    }

    #[test]
    fn a_request_reads_back_from_the_present_after_the_one_that_saw_it() {
        let requests = PhotoRequests::new();
        assert!(!requests.wanted(7), "nothing asked: no read-back");
        let (_id, _receive) = requests.request().unwrap();
        assert!(!requests.wanted(10), "the present that sees the request first only arms it");
        assert!(!requests.wanted(10), "its second question gives the same answer");
        assert!(requests.wanted(11));
        assert!(requests.wanted(11));
        assert!(requests.take().is_some());
        assert!(!requests.wanted(12), "taken: no more read-backs");
        let (_id, _receive) = requests.request().unwrap();
        assert!(!requests.wanted(20), "a new request arms anew");
        assert!(requests.wanted(21));
    }

    #[test]
    fn timeout_before_claim_frees_the_slot_and_disconnect_reports_failure() {
        let requests = PhotoRequests::new();
        let (id, receive) = requests.request().unwrap();
        assert!(requests.request().is_err());
        assert!(requests.wait(id, receive, Duration::ZERO).is_err());
        assert!(requests.take().is_none());
        assert!(!requests.wanted(1), "a request given up reads nothing back");
        let (retry, receive) = requests.request().unwrap();
        assert_ne!(id, retry);
        drop(requests.take().unwrap());
        let error = requests.wait(retry, receive, Duration::ZERO).err().unwrap();
        assert!(error.to_string().contains("could not read back"));
    }

    #[test]
    fn timeout_after_claim_cannot_cancel_or_complete_a_retry() {
        let requests = PhotoRequests::new();
        let (old, receive) = requests.request().unwrap();
        let late = requests.take().unwrap();
        assert!(requests.take().is_none());
        let (retry, next) = requests.request().unwrap();
        assert_ne!(old, retry);
        assert!(requests.wait(old, receive, Duration::ZERO).is_err());
        drop(late);
        assert!(matches!(next.try_recv(), Err(mpsc::TryRecvError::Empty)));
        assert!(requests.take().is_some());
        assert!(matches!(next.try_recv(), Err(mpsc::TryRecvError::Disconnected)));
    }
}
