//! Performance strip and extended view, in reference pixels at 1080p.
use super::super::panels::{self, Part};
use super::canvas::{Align, Canvas, Face};
use super::paint::{Snapshot, System};
use super::perf::Size;

type Color = [u8; 3];
const WHITE: Color = [255, 249, 253];
const SOFT: Color = [213, 201, 231];
const PINK: Color = [255, 112, 183];
const PURPLE: Color = [189, 145, 255];
const PEACH: Color = [255, 185, 133];
/// The launcher's cut: the top-left and bottom-right corners leave at 45°, as its sidebar.
const CUT: f32 = 14.0;

fn gradient(f: f32) -> Color {
    std::array::from_fn(|i| (f32::from(PINK[i]) * (1.0 - f) + f32::from(PURPLE[i]) * f) as u8)
}

impl Canvas {
    fn value(&mut self, x: f32, y: f32, size: f32, color: Color, text: &str) {
        self.text(
            x * self.k,
            y * self.k,
            size * self.k,
            600,
            color,
            1.0,
            Align::Right,
            text,
        );
    }

    fn line(&mut self, y: f32, x0: f32, x1: f32, color: Color, a: f32, thickness: f32) {
        let start = (y * self.k).round() as i32;
        for yy in start..start + (thickness * self.k).round().max(1.0) as i32 {
            for x in (x0 * self.k).round() as i32..(x1 * self.k).round() as i32 {
                self.put(x, yy, color, a);
            }
        }
    }

    fn graph(&mut self, samples: &[f32], y: f32, width: f32, height: f32) {
        let samples = &samples[samples.len().saturating_sub(120)..];
        let mut sorted = samples.to_vec();
        if sorted.len() < 2 {
            return;
        }
        sorted.sort_unstable_by(f32::total_cmp);
        let median = sorted[sorted.len() / 2].max(1.0);
        let top = sorted[sorted.len() - 1].clamp(median * 1.6, median * 3.0);
        let base = ((y + height) * self.k).round() as i32;
        let n = (width * self.k).round() as i32;
        let mut prev = None;
        for i in 0..n {
            let f = i as f32 / (n - 1).max(1) as f32;
            let sample = f * (samples.len() - 1) as f32;
            let a = samples[sample.floor() as usize];
            let b = samples[sample.ceil() as usize];
            let ms = a + (b - a) * sample.fract();
            let sy = base as f32 - (ms / top).min(1.0) * height * self.k;
            let sx = (16.0 * self.k).round() as i32 + i;
            let color = if ms > median * 1.5 {
                PEACH
            } else {
                gradient(f)
            };
            for j in sy.ceil() as i32..base {
                self.put(sx, j, color, 0.21 * (base - j) as f32 / (height * self.k));
            }
            let last = prev.unwrap_or(sy);
            let d = self.k.max(0.8);
            for j in (sy.min(last) - d).floor() as i32..=(sy.max(last) + d).ceil() as i32 {
                let dist = (j as f32 - sy.max(last)).max(sy.min(last) - j as f32);
                self.put(sx, j, color, (d + 0.38 - dist).min(1.0));
            }
            prev = Some(sy);
        }
    }

    /// A labelled bar from x 16 to `right`, `used / total` GB.
    fn meter(&mut self, y: f32, right: f32, title: &str, data: Option<(f64, f64)>, tint: Color) {
        self.text(16.0 * self.k, (y + 1.0) * self.k, 10.5 * self.k, 600, SOFT, 0.75, Align::Left, title);
        let (used, total) = data.unwrap_or_default();
        let ratio = if total > 0.0 { (used / total) as f32 } else { 0.0 };
        let color = if ratio > 0.9 { PEACH } else { tint };
        let text = if total > 0.0 { format!("{used:.1} / {total:.1} GB") } else { DASH.into() };
        self.value(right, y - 3.0, 15.0, color, &text);
        self.line(y + 22.0, 16.0, right, SOFT, 0.18, 3.0);
        self.line(y + 22.0, 16.0, 16.0 + (right - 16.0) * ratio.min(1.0), color, 1.0, 3.0);
    }

    /// Text in the launcher's display type (its condensed headings), `size` reference units.
    fn display(&mut self, x: f32, y: f32, size: f32, color: Color, alpha: f32, align: Align, text: &str) -> f32 {
        let face = self.face;
        self.face = Face::Display;
        let w = self.text(x * self.k, y * self.k, size * self.k, 400, color, alpha, align, text);
        self.face = face;
        w / self.k
    }

    /// A rule as under the launcher's headings: `tint` fading out to the right.
    fn rule(&mut self, y: f32, x0: f32, x1: f32, tint: Color, a: f32, thickness: f32) {
        let (start, end) = ((x0 * self.k).round() as i32, (x1 * self.k).round() as i32);
        let top = (y * self.k).round() as i32;
        for x in start..end {
            let f = (x - start) as f32 / (end - start).max(1) as f32;
            for yy in top..top + (thickness * self.k).round().max(1.0) as i32 {
                self.put(x, yy, tint, a * (1.0 - f).powf(1.4));
            }
        }
    }

    /// A caption: the display type, small and quieter than what it names.
    fn caption(&mut self, x: f32, y: f32, text: &str) {
        self.display(x, y - 1.0, 12.0, SOFT, 0.72, Align::Left, text);
    }

    /// A small caption over a figure, left aligned at `x`.
    fn figure(&mut self, x: f32, y: f32, caption: &str, value: &str, color: Color) {
        self.caption(x, y, caption);
        self.text(x * self.k, (y + 12.0) * self.k, 17.0 * self.k, 700, color, 1.0, Align::Left, value);
    }

    /// A section's head as the launcher's: its name in the display type over a rule in `tint`
    /// fading out, what it is on the right, quiet.
    fn head(&mut self, y: f32, right: f32, name: &str, what: &str, tint: Color) {
        self.display(16.0, y - 3.0, 17.0, WHITE, 1.0, Align::Left, name);
        let what: String = what.chars().take(36).collect();
        self.text(right * self.k, (y + 1.0) * self.k, 11.0 * self.k, 400, SOFT, 0.75, Align::Right, &what);
        self.rule(y + 16.0, 16.0, right, tint, 0.9, 1.5);
    }

    /// The section's main figure: its caption, the figure large, a bar of `ratio` under it.
    fn big(&mut self, y: f32, caption: &str, value: &str, ratio: Option<f32>, tint: Color, warn_full: bool) {
        self.caption(16.0, y, caption);
        // (A card at full load is the aim; a processor at full load holds the frame back.)
        let hot = warn_full && ratio.is_some_and(|r| r >= 0.95);
        self.display(16.0, y + 9.0, 31.0, if hot { PEACH } else { WHITE }, 1.0, Align::Left, value);
        if let Some(r) = ratio {
            self.line(y + 47.0, 16.0, 118.0, SOFT, 0.18, 3.0);
            self.line(y + 47.0, 16.0, 16.0 + 102.0 * r.clamp(0.0, 1.0), if hot { PEACH } else { tint }, 1.0, 3.0);
        }
    }

    /// A quiet name and its figure on one line, between `x0` and `x1`.
    fn row(&mut self, x0: f32, x1: f32, y: f32, name: &str, value: &str, color: Color) {
        self.text(x0 * self.k, y * self.k, 11.5 * self.k, 400, SOFT, 0.78, Align::Left, name);
        self.text(x1 * self.k, (y - 1.0) * self.k, 13.0 * self.k, 600, color, 1.0, Align::Right, value);
    }

    /// Even-odd coverage (0 to 1) of `polys` (logo units) scaled by `s` and moved by `(dx, dy)`
    /// pixels, over a `w` × `h` pixel box: four rows a pixel, each crossed exactly.
    fn coverage(polys: &[&[[f32; 2]]], s: f32, dx: f32, dy: f32, w: usize, h: usize) -> Vec<f32> {
        const ROWS: usize = 4;
        let mut cover = vec![0.0f32; w * h];
        let mut xs: Vec<f32> = Vec::new();
        for r in 0..h {
            for i in 0..ROWS {
                let y = r as f32 + (i as f32 + 0.5) / ROWS as f32;
                xs.clear();
                for poly in polys {
                    for j in 0..poly.len() {
                        let [x0, y0] = poly[j];
                        let [x1, y1] = poly[(j + 1) % poly.len()];
                        let (y0, y1) = (y0 * s + dy, y1 * s + dy);
                        if (y0 <= y) != (y1 <= y) {
                            let t = (y - y0) / (y1 - y0);
                            xs.push(x0 * s + dx + t * (x1 - x0) * s);
                        }
                    }
                }
                xs.sort_unstable_by(f32::total_cmp);
                for span in xs.chunks_exact(2) {
                    let (a, b) = (span[0].max(0.0), span[1].min(w as f32));
                    if b <= a {
                        continue;
                    }
                    for x in a.floor() as usize..(b.ceil() as usize).min(w) {
                        let part = (b.min(x as f32 + 1.0) - a.max(x as f32)).max(0.0);
                        cover[r * w + x] += part / ROWS as f32;
                    }
                }
            }
        }
        cover
    }

    /// The ULTIMATE 6 wordmark as the launcher's sidebar draws it (`logo`): the letters white, the
    /// raised 6 in its blush with the palm cut out, over a soft shadow; `height` units tall (the
    /// 6's top to its foot), its top left at `(x, y)`.
    fn wordmark(&mut self, x: f32, y: f32, height: f32, short: bool) {
        use super::logo::{BLUSH, BOUNDS, PALM, SIX, WORD};
        const INK: Color = [12, 8, 20];
        let s = height * self.k / (BOUNDS[3] - BOUNDS[1]);
        let pad = (8.0 * s).ceil() + 2.0;
        // Keep the U and bring the raised six to x=174, preserving the palm.
        let shift = if short { 1078.0 } else { 0.0 };
        let letters = if short { &WORD[..1] } else { WORD };
        let w = ((BOUNDS[2] - BOUNDS[0] - shift) * s + 2.0 * pad).ceil() as usize;
        let h = ((BOUNDS[3] - BOUNDS[1]) * s + 2.0 * pad).ceil() as usize;
        let (dx, dy) = (pad - BOUNDS[0] * s, pad - BOUNDS[1] * s);
        let (ox, oy) = ((x * self.k - pad).round() as i32, (y * self.k - pad).round() as i32);
        let sx = dx - shift * s;
        let shadow = Self::coverage(letters, s, dx + 3.0 * s, dy + 5.0 * s, w, h);
        let six_shadow = Self::coverage(SIX, s, sx + 3.0 * s, dy + 5.0 * s, w, h);
        let word = Self::coverage(letters, s, dx, dy, w, h);
        let six = Self::coverage(SIX, s, sx, dy, w, h);
        let palm = Self::coverage(PALM, s, sx, dy, w, h);
        let (six_top, six_foot) = (dy + SIX_TOP * s, dy + BOUNDS[3] * s);
        for yy in 0..h {
            let f = ((yy as f32 - six_top) / (six_foot - six_top)).clamp(0.0, 1.0);
            let blush: Color = std::array::from_fn(|j| (f32::from(BLUSH[0][j]) * (1.0 - f) + f32::from(BLUSH[1][j]) * f) as u8);
            for xx in 0..w {
                let i = yy * w + xx;
                let (px, py) = (ox + xx as i32, oy + yy as i32);
                let shade = shadow[i].max(six_shadow[i]);
                if shade > 0.0 {
                    self.put(px, py, INK, 0.35 * shade.min(1.0));
                }
                if word[i] > 0.0 {
                    self.put(px, py, WHITE, word[i].min(1.0));
                }
                let cut = six[i].min(1.0) * (1.0 - palm[i].min(1.0));
                if cut > 0.0 {
                    self.put(px, py, blush, cut);
                }
            }
        }
    }

    /// Match the tab slope without skewing either label.
    fn key(&mut self, right: f32, does: &str) {
        let cy = 15.5;
        let caption = self.badge_text(right, cy, false, does, SOFT);
        let cx = right - caption - 8.0 - 14.0;
        let k = self.k;
        let rim = k.clamp(1.0, 1.6);
        for y in (6.0 * k).floor() as i32..(25.0 * k).ceil() as i32 {
            let dy = y as f32 + 0.5 - cy * k;
            for x in ((cx - 16.0) * k).floor() as i32..((cx + 16.0) * k).ceil() as i32 {
                let dx = x as f32 + 0.5 - cx * k + dy * 0.176327;
                let edge = (13.5 * k - dx.abs()).min(9.0 * k - dy.abs());
                let cover = (edge + 0.5).clamp(0.0, 1.0);
                if cover == 0.0 { continue; }
                let line = (rim + 0.5 - edge).clamp(0.0, 1.0);
                let tint = gradient((dx / (27.0 * k) + 0.5).clamp(0.0, 1.0));
                self.put(x, y, tint, cover * (0.16 + 0.72 * line));
            }
        }
        self.badge_text(cx, cy, true, "F1", WHITE);
    }

    /// The wordmark, the panel's key, and the rule under them, on every view.
    fn header(&mut self, right: f32, hint: Option<&str>) {
        self.wordmark(16.0 + CUT * 0.5, 8.0, 15.5, false);
        if let Some(does) = hint {
            self.key(right, does);
        }
    }

    /// The pipeline cache's progress: its name, the count and a bar.
    fn loading(&mut self, y: f32, right: f32, (made, of, cache): (u64, u64, bool)) {
        let name = if cache { "LOADING CACHE" } else { "BUILDING CACHE" };
        self.text(16.0 * self.k, y * self.k, 12.0 * self.k, 700, PINK, 1.0, Align::Left, name);
        self.value(right, y - 2.0, 13.0, WHITE, &format!("{made} / {of}"));
        let f = if of == 0 { 1.0 } else { (made as f32 / of as f32).min(1.0) };
        self.line(y + 22.0, 16.0, right, SOFT, 0.18, 4.0);
        let start = (16.0 * self.k).round() as i32;
        let end = ((16.0 + (right - 16.0) * f) * self.k).round() as i32;
        let top = ((y + 22.0) * self.k).round() as i32;
        for x in start..end {
            let color = gradient((x - start) as f32 / ((right - 16.0) * self.k));
            for yy in top..top + (4.0 * self.k).round().max(1.0) as i32 {
                self.put(x, yy, color, 1.0);
            }
        }
    }

    /// Fraction of the pixel at `(x, y)` inside the launcher's cut outline.
    fn inside(&self, x: u32, y: u32) -> f32 {
        let c = CUT * self.k;
        let (fx, fy) = (x as f32 + 0.5, y as f32 + 0.5);
        let top_left = (fx + fy - c) / std::f32::consts::SQRT_2;
        let bottom_right = ((self.w as f32 - fx) + (self.h as f32 - fy) - c) / std::f32::consts::SQRT_2;
        (top_left.min(bottom_right) + 0.5).clamp(0.0, 1.0)
    }

    fn finish(&mut self) {
        let k = self.k;
        let c = CUT * k;
        super::shade(&mut self.px, self.w, |_| panels::opacity());
        // The edge, as the launcher's cards: a fine light line along the cut outline.
        let (w, h) = (self.w as i32, self.h as i32);
        let t = k.max(1.0).round() as i32;
        let edge = [255, 255, 255];
        for x in c.round() as i32..w {
            for y in 0..t {
                self.put(x, y, edge, 0.16);
            }
        }
        for x in 0..w - c.round() as i32 {
            for y in h - t..h {
                self.put(x, y, edge, 0.10);
            }
        }
        for y in c.round() as i32..h {
            for x in 0..t {
                self.put(x, y, edge, 0.12);
            }
        }
        for y in 0..h - c.round() as i32 {
            for x in w - t..w {
                self.put(x, y, edge, 0.12);
            }
        }
        // A short horizon after the cut, in the colours of the launch button and the wordmark's 6.
        let start = c.round() as i32;
        for x in start..start + (112.0 * k) as i32 {
            self.put(x, 0, gradient((x - start) as f32 / (112.0 * k)), 1.0);
        }
        // The cut itself, anti-aliased along both diagonals.
        for y in 0..self.h {
            for x in 0..self.w {
                let near = (x as f32 + y as f32) < c + 2.0
                    || ((self.w - x) as f32 + (self.h - y) as f32) < c + 2.0;
                if !near {
                    continue;
                }
                let coverage = self.inside(x, y);
                let i = ((y * self.w + x) * 4) as usize;
                for b in &mut self.px[i..i + 4] {
                    *b = (*b as f32 * coverage).round() as u8;
                }
            }
        }
        // The diagonal edges, inside the cut.
        for i in 0..c.ceil() as i32 {
            let (x, y) = (i, (c - 1.0 - i as f32).round() as i32);
            self.put(x, y + 1, edge, 0.14);
            self.put(w - 1 - i, h - (c - i as f32).round() as i32, edge, 0.10);
        }
    }
}

const DASH: &str = "–";

/// The top of the raised 6 in the logo's units (its outline begins 25 above the letters).
const SIX_TOP: f32 = -25.0;

/// The wordmark alone, `height` pixels tall, on a transparent picture with room for its shadow and
/// rim: width, height and premultiplied RGBA bytes (for the settings menu's header).
pub(super) fn wordmark_picture(height: f32) -> (u32, u32, Vec<u8>) {
    use super::logo::BOUNDS;
    let height = height.clamp(8.0, 400.0);
    let s = height / (BOUNDS[3] - BOUNDS[1]);
    let pad = (8.0 * s).ceil() + 2.0;
    let w = ((BOUNDS[2] - BOUNDS[0]) * s + 2.0 * pad).ceil() as u32 + 2;
    let h = (height + 2.0 * pad).ceil() as u32 + 2;
    let mut c = Canvas::new(w, h);
    c.k = 1.0;
    c.wordmark(pad, pad, height, false);
    (c.w, c.h, c.px)
}

fn number(n: f32, unit: &str) -> String {
    if n.is_finite() {
        format!("{n:.1} {unit}")
    } else {
        DASH.into()
    }
}

/// `v` with `digits` decimals and `unit`, or a dash where no source gives it.
fn opt(v: Option<f64>, digits: usize, unit: &str) -> String {
    v.filter(|v| v.is_finite()).map_or_else(|| DASH.into(), |v| format!("{v:.digits$}{unit}"))
}

fn gib(bytes: u64) -> f64 {
    bytes as f64 / (1u64 << 30) as f64
}

/// Heights of the parts below the 31 of the header.
const HEADER: f32 = 31.0;
const LOADING: f32 = 46.0;
/// The detailed view's hardware part: card, processor, memory.
const HARDWARE: f32 = 332.0;
const FOOTER_ROW: f32 = 22.0;
const FOOTER: f32 = 62.0 + FOOTER_ROW;

fn generated(s: &Snapshot) -> Option<f64> {
    s.screen_fps.filter(|v| !s.generation.is_empty() && v.is_finite() && *v > 0.0)
}

fn rate(fps: f64) -> String {
    format!("{:.0}", fps.clamp(0.0, 999.0))
}

fn scale_label(mode: u32) -> Option<&'static str> {
    use crate::dlss::*;
    match mode {
        DLSS_RR => Some("DLSS RR"),
        DLSS => Some("DLSS SR"),
        FSR => Some("FSR"),
        DITTO => Some("DittoSR"),
        XESS => Some("XeSS"),
        _ => None,
    }
}

fn panel(w: f32, h: f32, (sw, sh): (u32, u32)) -> Canvas {
    let k = ((sh as f32 / 1080.0).clamp(0.8, 1.8) * panels::scale())
        .min(sw as f32 / (w + 40.0))
        .min(sh as f32 / (h + 40.0))
        .max(0.25);
    let mut c = Canvas::new((w * k).ceil() as u32, (h * k).ceil() as u32);
    c.k = k;
    c
}

impl Canvas {
    // Theme.xaml Tab uses a -10 degree horizontal skew on its background only.
    // Inset each scanline from both ends, keeping the lettering upright.
    fn finish_tab(&mut self) {
        super::shade(&mut self.px, self.w, |_| panels::opacity());
        let (w, h) = (self.w as i32, self.h as i32);
        let slope = 10.0_f32.to_radians().tan();
        let start = (h as f32 * slope).round() as i32;
        let length = 112.0 * self.k;
        for x in start..start + length as i32 {
            self.put(x, 0, gradient((x - start) as f32 / length), 1.0);
        }
        let edge = [255; 3];
        for y in 0..h {
            let right = (y as f32 + 0.5) * slope;
            let left = h as f32 * slope - right;
            let shine = if y == 0 { 0.16 } else { 0.10 };
            if y == 0 || y == h - 1 {
                for x in 0..w {
                    if y != 0 || x < start || x >= start + length as i32 {
                        self.put(x, y, edge, shine);
                    }
                }
            }
            for (inset, origin, step) in [(left, 0, 1), (right, w - 1, -1)] {
                let whole = inset.floor() as i32;
                let frac = inset.fract();
                for dx in 0..=whole {
                    let i = ((y * w + origin + dx * step) * 4) as usize;
                    let coverage = if dx == whole { 1.0 - frac } else { 0.0 };
                    for channel in &mut self.px[i..i + 4] {
                        *channel = (*channel as f32 * coverage).round() as u8;
                    }
                }
                if y > 0 && y < h - 1 {
                    self.put(origin + whole * step, y, edge, 0.24 * (1.0 - frac));
                    self.put(origin + (whole + 1) * step, y, edge, 0.24 * frac);
                }
            }
        }
    }

    fn divider(&mut self, x: f32) {
        let k = self.k;
        for y in (9.0 * k).round() as i32..(25.0 * k).round() as i32 {
            let at = x * k + (17.0 * k - y as f32 - 0.5) * 10.0_f32.to_radians().tan();
            self.put(at.floor() as i32, y, SOFT, 0.4 * (1.0 - at.fract()));
            self.put(at.floor() as i32 + 1, y, SOFT, 0.4 * at.fract());
        }
    }

    // Centre a group without moving neighbouring fields when a digit changes.
    fn inline(&mut self, left: f32, width: f32, parts: &[(&str, f32, Color)]) {
        let gap = 4.0;
        let measure = parts.iter().map(|&(text, size, tint)| {
            self.display(0.0, 0.0, size, tint, 0.0, Align::Left, text) + gap
        }).sum::<f32>() - gap;
        let scale = ((width - 6.0) / measure.max(1.0)).min(1.0);
        let mut x = left + (width - measure * scale) * 0.5;
        for &(text, size, tint) in parts {
            let size = size * scale;
            x += self.display(x, 17.0 - size * 0.73, size, tint, 1.0, Align::Left, text) + gap * scale;
        }
    }

    fn chevrons(&mut self, x: f32) {
        let k = self.k;
        for y in (11.0 * k).floor() as i32..(23.0 * k).ceil() as i32 {
            let d = ((y as f32 + 0.5) / k - 17.0).abs();
            let end = ((5.5 - d) * k + 0.5).clamp(0.0, 1.0);
            for offset in [0.0, 5.0] {
                let centre = (x + offset + d * 0.65) * k;
                for px in (centre - k).floor() as i32..=(centre + k).ceil() as i32 {
                    let a = (k + 0.5 - (px as f32 + 0.5 - centre).abs()).clamp(0.0, 1.0);
                    self.put(px, y, PINK, end * a);
                }
            }
        }
    }
}

fn strip(s: &Snapshot, mode: u32) -> Canvas {
    let fg = generated(s);
    let upscale = scale_label(mode);
    let rate_width = if fg.is_some() { 110.0 } else { 70.0 };
    let scale_width = match upscale {
        None => 0.0,
        Some("FSR" | "XeSS") => 52.0,
        Some(_) => 72.0,
    };
    let fg_width = if fg.is_some() { 82.0 } else { 0.0 };
    let width: f32 = 47.0 + rate_width + scale_width + 69.0 + fg_width + 6.0;
    let (w, h) = if s.loading.is_some() { (width.max(260.0), 34.0 + LOADING) } else { (width, 34.0) };
    let mut c = panel(w, h, s.output);
    c.wordmark(12.0, 8.5, 17.0, true);
    let mut x = 47.0;
    c.divider(x);
    c.inline(x, 70.0, &[
        (&rate(fg.unwrap_or(s.fps)), 23.0, WHITE),
        ("FPS", 15.0, WHITE),
    ]);
    if fg.is_some() {
        c.chevrons(x + 69.0);
        c.inline(x + 78.0, 31.0, &[(&rate(s.fps), 16.0, SOFT)]);
    }
    x += rate_width;
    if let Some(name) = upscale {
        c.divider(x);
        c.inline(x, scale_width, &[(name, 16.0, WHITE)]);
        x += scale_width;
    }
    c.divider(x);
    c.inline(x, 69.0, &[(&format!("{:.1}", s.frame_ms), 17.0, WHITE), ("ms", 15.0, SOFT)]);
    x += 69.0;
    if fg.is_some() {
        c.divider(x);
        c.inline(x, fg_width, &[("FG", 15.0, SOFT), (s.generation, 16.0, PURPLE)]);
    }
    if let Some(progress) = s.loading {
        c.loading(40.0, w - 16.0, progress);
    }
    c.finish_tab();
    c
}

pub(super) fn paint(s: &Snapshot, sys: &System) -> Canvas {
    let size = Size::of(s.revision);
    let expanded = size == Size::Medium;
    let card_only = size == Size::Off;
    let details = expanded || (!card_only && panels::shows(Part::SmallDetail));
    if !details && !card_only {
        return strip(s, crate::dlss::panel_upscaler());
    }
    let hardware = if expanded { sys.hardware.as_ref() } else { None };
    let w = if expanded { 400.0 } else { 260.0 };
    let body = if card_only {
        0.0
    } else if expanded {
        // Frames, graph, lows, then the hardware (or the card's figures alone), then the foot.
        170.0 + if hardware.is_some() { HARDWARE } else { 170.0 } + FOOTER
    } else {
        124.0
    };
    let h = HEADER + body + if s.loading.is_some() { LOADING } else { 0.0 };
    let mut c = panel(w, h, s.output);
    let right = w - 16.0;
    c.header(right, if expanded { Some("HIDE") } else if card_only { None } else { Some("EXPAND") });
    c.rule(HEADER - 2.0, 16.0, right, PINK, 0.65, 1.0);
    let top = HEADER;
    let mut y = top + body;
    if !card_only {
        let fg = generated(s);
        let label = if fg.is_some() { "FG FPS" } else { "FPS" };
        c.display(16.0, top + 1.0, 40.0, WHITE, 1.0, Align::Left, &rate(fg.unwrap_or(s.fps)));
        c.display(90.0, top + 17.0, 16.0, PINK, 1.0, Align::Left, label);
        if fg.is_some() {
            c.display(160.0, top + 12.0, 23.0, WHITE, 1.0, Align::Left, &rate(s.fps));
            c.display(206.0, top + 18.0, 14.0, SOFT, 1.0, Align::Left, "FPS");
        }
        if expanded {
            c.value(right, top + 10.0, 21.0, WHITE, &format!("{:.1} ms", s.frame_ms));
        }
    }
    if details {
        paint_details(&mut c, s, sys, hardware, w, expanded);
    }
    if let Some(progress) = s.loading {
        if !card_only {
            c.line(y + 4.0, 16.0, right, SOFT, 0.22, 1.0);
        }
        y += if card_only { 8.0 } else { 14.0 };
        c.loading(y, right, progress);
    }
    c.finish();
    c
}

/// Standalone Ultimate 6 pipeline cache progress card drawn in the bottom-left corner
/// (`Place::Loading`): dark obsidian-plum 45°-cut card, ULTIMATE 6 wordmark, and pink→purple bar.
pub(super) fn paint_loading_card(output: (u32, u32), progress: (u64, u64, bool)) -> Canvas {
    let w = 270.0;
    let h = HEADER + LOADING + 10.0;
    let mut c = panel(w, h, output);
    let right = w - 16.0;
    c.header(right, None);
    c.rule(HEADER - 2.0, 16.0, right, PINK, 0.65, 1.0);
    c.loading(HEADER + 8.0, right, progress);
    c.finish();
    c
}

fn paint_details(c: &mut Canvas, s: &Snapshot, sys: &System, hardware: Option<&super::paint::Hardware>, w: f32, expanded: bool) {
    let top = HEADER;
    let right = w - 16.0;
    let [busy, copied, submit, wait] = sys.meters;
    let gpu_busy = if busy.is_finite() { format!("{busy:.0}%") } else { DASH.into() };
    let lows = s.lows();
    let low = |i: usize| lows.map_or_else(|| DASH.into(), |v| format!("{:.0}", 1000.0 / v[i].max(0.01)));
    c.graph(&s.times, top + 49.0, w - 32.0, if expanded { 52.0 } else { 26.0 });
    if !expanded {
        c.figure(16.0, top + 82.0, "FRAME", &format!("{:.1} ms", s.frame_ms), WHITE);
        c.figure(105.0, top + 82.0, "1% LOW", &low(0), WHITE);
        let vram = sys.video.map_or_else(|| DASH.into(), |(v, _, _)| format!("{v:.1} GB"));
        let full = sys.video.is_some_and(|(v, t, _)| t > 0.0 && v > t * 0.9);
        c.figure(178.0, top + 82.0, "VRAM", &vram, if full { PEACH } else { WHITE });
        return;
    }
    let col = (w - 32.0) / 4.0;
    let avg = s.times.iter().sum::<f32>() / s.times.len().max(1) as f32;
    let stats = [
        ("AVG FPS", if avg > 0.0 { format!("{:.0}", 1000.0 / avg) } else { DASH.into() }),
        ("1% LOW", low(0)),
        ("0.1% LOW", low(1)),
        ("MAX MS", lows.map_or_else(|| DASH.into(), |v| format!("{:.1}", v[2]))),
    ];
    // The lows warm when they fall far below the average: the stutter shows at a glance.
    let stutter = |i: usize| lows.is_some_and(|v| avg > 0.0 && 1000.0 / v[i].max(0.01) < 0.6 * 1000.0 / avg);
    for (i, (label, value)) in stats.iter().enumerate() {
        let warm = (i == 1 && stutter(0)) || (i == 2 && stutter(1));
        c.figure(16.0 + i as f32 * col, top + 112.0, label, value, if warm { PEACH } else { WHITE });
    }
    let mut y = top + 158.0;
    c.line(y, 16.0, right, SOFT, 0.22, 1.0);
    y += 12.0;
    match hardware {
        Some(hw) => {
            let g = &hw.gpu;
            let (c0, c1, c2, c3) = (128.0, 262.0, 282.0, right);
            // The card: its load large, the rest as rows.
            c.head(y, right, "GPU", &hw.gpu_name, PINK);
            y += 22.0;
            c.big(y, "LOAD", &opt(g.load_percent, 0, "%"), g.load_percent.map(|l| (l / 100.0) as f32), PINK, false);
            let hot = g.temperature_c.is_some_and(|t| t >= 83.0);
            c.row(c0, c1, y + 2.0, "Clock", &opt(g.core_mhz, 0, " MHz"), WHITE);
            c.row(c0, c1, y + 21.0, "Memory", &opt(g.memory_mhz, 0, " MHz"), WHITE);
            c.row(c0, c1, y + 40.0, "Temp", &opt(g.temperature_c, 0, " °C"), if hot { PEACH } else { WHITE });
            c.row(c2, c3, y + 2.0, "Power", &opt(g.power_w, 0, " W"), WHITE);
            c.row(c2, c3, y + 21.0, "Busy", &gpu_busy, WHITE);
            c.row(c2, c3, y + 40.0, "Wait", &number(wait, "ms"), WHITE);
            y += 62.0;
            let game = match (g.game_used, g.game_budget) {
                (Some(u), Some(b)) => Some((gib(u), gib(b))),
                _ => sys.video.map(|(v, t, _)| (v, t)),
            };
            c.meter(y, right, "VRAM  ·  GAME", game, PINK);
            let card = match (g.card_used, g.card_total) {
                (Some(u), Some(t)) => format!("{:.1} / {:.1} GB", gib(u), gib(t)),
                (Some(u), None) => format!("{:.1} GB", gib(u)),
                _ => DASH.into(),
            };
            let shared = sys.video.map_or_else(|| DASH.into(), |(_, _, sh)| format!("{sh:.1} GB"));
            c.row(16.0, 180.0, y + 32.0, "Card", &card, SOFT);
            c.row(212.0, right, y + 32.0, "Shared", &shared, SOFT);
            y += 54.0;
            c.line(y, 16.0, right, SOFT, 0.22, 1.0);
            y += 12.0;
            // The processor.
            let p = &hw.cpu;
            c.head(y, right, "CPU", &hw.cpu_name, PURPLE);
            y += 22.0;
            c.big(y, "LOAD", &opt(p.load_percent, 0, "%"), p.load_percent.map(|l| (l / 100.0) as f32), PURPLE, true);
            let busiest = p.cores.iter().filter_map(|c| c.load_percent).fold(None, |m: Option<f64>, v| Some(m.map_or(v, |m| m.max(v))));
            let threads = if p.cores.is_empty() { DASH.into() } else { p.cores.len().to_string() };
            c.row(c0, c1, y + 2.0, "Game", &opt(hw.game_cpu, 0, "%"), WHITE);
            c.row(c0, c1, y + 21.0, "Clock", &opt(p.mhz.map(|m| m / 1000.0), 2, " GHz"), WHITE);
            c.row(c0, c1, y + 40.0, "Power", &opt(p.package_w, 0, " W"), WHITE);
            c.row(c2, c3, y + 2.0, "Top core", &opt(busiest, 0, "%"), if busiest.is_some_and(|b| b >= 95.0) { PEACH } else { WHITE });
            c.row(c2, c3, y + 21.0, "Submit", &number(submit, "ms"), WHITE);
            c.row(c2, c3, y + 40.0, "Threads", &threads, WHITE);
            y += 64.0;
            // Every logical core's load, as a bar.
            let n = p.cores.len().max(1) as f32;
            let gap = if n > 24.0 { 1.0 } else { 2.0 };
            let bar = ((right - 16.0) - gap * (n - 1.0)) / n;
            let bar_h = 22.0;
            for (i, core) in p.cores.iter().enumerate() {
                let x0 = 16.0 + i as f32 * (bar + gap);
                let load = core.load_percent.unwrap_or(0.0).clamp(0.0, 100.0) as f32;
                let color = if load >= 95.0 { PEACH } else { gradient(0.35 + 0.65 * i as f32 / n) };
                let (bx0, bx1) = ((x0 * c.k).round() as i32, ((x0 + bar) * c.k).round() as i32);
                let base = ((y + bar_h) * c.k).round() as i32;
                let fill = (load / 100.0 * bar_h * c.k).round() as i32;
                for x in bx0..bx1.max(bx0 + 1) {
                    for yy in ((y * c.k).round() as i32)..base {
                        let on = yy >= base - fill;
                        c.put(x, yy, if on { color } else { SOFT }, if on { 1.0 } else { 0.10 });
                    }
                }
            }
            y += bar_h + 12.0;
            c.line(y, 16.0, right, SOFT, 0.22, 1.0);
            y += 12.0;
            // The PC's memory.
            let kind = hw.ram_kind.as_deref().map_or_else(|| "RAM".to_owned(), |k| format!("RAM  ·  {k}"));
            let ram = if hw.ram.total > 0 { Some((gib(hw.ram.used), gib(hw.ram.total))) } else { sys.ram };
            let low_memory = ram.is_some_and(|(u, t)| t > 0.0 && u > t * 0.9);
            c.meter(y, right, if low_memory { "RAM  ·  LOW MEMORY" } else { &kind }, ram, PURPLE);
            c.row(16.0, 180.0, y + 32.0, "Game", &format!("{:.1} GB", gib(hw.ram.game_working_set)), SOFT);
            c.row(212.0, right, y + 32.0, "Commit", &format!("{:.1} GB", sys.commit), SOFT);
            debug_assert!(y + 50.0 <= HEADER + 170.0 + HARDWARE, "hardware part overruns: {y}");
        }
        None => {
            // No hardware figures yet: the card's and the memory's from the layer.
            c.figure(16.0, y, "CPU SUBMIT", &number(submit, "ms"), PINK);
            c.figure(16.0 + col, y, "GPU WAIT", &number(wait, "ms"), PINK);
            c.figure(16.0 + 2.0 * col, y, "GPU BUSY", &gpu_busy, PINK);
            c.figure(16.0 + 3.0 * col, y, "COPY", &number(copied, "MB/f"), WHITE);
            y += 50.0;
            c.meter(y, right, "VRAM", sys.video.map(|(v, t, _)| (v, t)), PINK);
            c.meter(y + 50.0, right, "RAM", sys.ram, PURPLE);
        }
    }
    // The foot: what the cache holds, the output and frame generation, the card's pools.
    let foot = HEADER + 170.0 + if hardware.is_some() { HARDWARE } else { 170.0 };
    c.line(foot + 2.0, 16.0, right, SOFT, 0.22, 1.0);
    let [made, loaded, _, waiting] = sys.pipelines;
    let pipes = if waiting > 0 { format!("{}  (+{waiting})", made + loaded) } else { (made + loaded).to_string() };
    // While building the cache, both the total and the queue can be five digits.
    c.row(16.0, right, foot + 13.0, "Pipelines", &pipes, WHITE);
    let mut output = format!("{} × {}", s.output.0, s.output.1);
    if generated(s).is_some() {
        output.push_str(&format!("   ·   FG {}", s.generation));
    }
    c.row(16.0, right, foot + 13.0 + FOOTER_ROW, "Output", &output, WHITE);
    let pools: Vec<String> = sys.pools.iter().take(3).map(|(t, gb)| format!("{} {gb:.1}", t.split_whitespace().next().unwrap_or(t))).collect();
    if !pools.is_empty() {
        c.text(16.0 * c.k, (foot + 35.0 + FOOTER_ROW) * c.k, 11.0 * c.k, 400, SOFT, 0.7, Align::Left, &format!("VRAM pools   {}  GB", pools.join("   ·   ")));
    }
}

#[test]
fn pipeline_queue_leaves_space_for_the_label_and_output() {
    let s = Snapshot {
        revision: 2, fps: 60.0, frame_ms: 16.7, generation: "Skodar",
        screen_fps: Some(120.0), times: vec![], output: (2560, 1440),
        loading: Some((69843, 77610, false)),
    };
    let mut sys = System {
        hardware: None, meters: [0.0; 4], video: None, ram: None, commit: 0.0,
        pipelines: [69843, 0, 0, 7767], pools: vec![("texture", 0.4), ("streamed", 0.2)],
    };
    for (count, queued) in [(69843, 7767), (1234567, 987654), (69843, 0)] {
        sys.pipelines = [count, 0, 0, queued];
        let c = paint(&s, &sys);
        let foot = HEADER + 170.0 + 170.0;
        // Check the actual raster. A misplaced counter paints bright pixels across
        // the gap even if the labels and both values happen to be present.
        let ink = |left: f32, right: f32, y: f32| {
            ((y * c.k).round() as u32..((y + 18.0) * c.k).round() as u32).any(|py|
                ((left * c.k).round() as u32..(right * c.k).round() as u32).any(|px|
                    c.px[((py * c.w + px) * 4) as usize] > 110))
        };
        for y in [foot + 13.0, foot + 13.0 + FOOTER_ROW] {
            assert!(ink(16.0, 90.0, y));
            assert!(!ink(96.0, 162.0, y), "overlap at {count} (+{queued})");
            assert!(ink(280.0, 384.0, y));
        }
        if queued == 7767 {
            if let Some(dir) = std::env::var_os("LARP_PANEL_PICTURES") {
                let name = format!("queue-{}-{}.rgba", c.w, c.h);
                std::fs::write(std::path::Path::new(&dir).join(name), c.px).unwrap();
            }
        }
    }
}

#[test]
fn strip_tracks_the_active_paths() {
    use crate::dlss::{OWN, DLSS, DLSS_RR, XESS, FSR, DITTO};
    let mut s = Snapshot {
        revision: 1, fps: 59.9, frame_ms: 16.7, generation: "Skodar",
        screen_fps: Some(119.8), times: vec![], output: (1920, 1080), loading: None,
    };
    let sample = |s: &Snapshot, mode, name: &str| {
        let c = strip(s, mode);
        assert_eq!(c.px[3], 0);
        // Parallel edges run the full height, including the loading row.
        // Measuring at quarter heights distinguishes a tab from clipped corners.
        for y in [c.h / 4, c.h / 2, 3 * c.h / 4] {
            let alpha = |x: u32| c.px[((y * c.w + x) * 4 + 3) as usize];
            let left = (0..c.w).find(|&x| alpha(x) > 0).unwrap();
            let right = (0..c.w).find(|&x| alpha(c.w - 1 - x) > 0).unwrap();
            let offset = |rows: u32| (rows as f32 * 0.176327).floor() as u32;
            assert!(left.abs_diff(offset(c.h - y)) <= 1);
            assert!(right.abs_diff(offset(y)) <= 1);
        }
        let x = (40.0 * c.k) as usize;
        assert!(c.px[x * 4] > 230 && c.px[(x + c.w as usize) * 4] < 180);
        if let Some(dir) = std::env::var_os("LARP_PANEL_PICTURES") {
            let path = std::path::Path::new(&dir).join(format!("strip-{name}-{}-{}.rgba", c.w, c.h));
            std::fs::write(path, &c.px).unwrap();
        }
        c
    };
    let rr = sample(&s, DLSS_RR, "rr");
    assert!(rr.w >= 10 * rr.h);
    s.generation = "MVFG";
    s.output = (2560, 1440);
    sample(&s, DLSS_RR, "mvfg");
    s.generation = "Skodar";
    s.output = (1920, 1080);
    let sr = sample(&s, DLSS, "sr");
    assert_eq!(rr.w, sr.w);
    assert_ne!(rr.px, sr.px);
    let fg = sample(&s, OWN, "fg");
    assert!(fg.w < rr.w);
    s.screen_fps = None;
    let native = sample(&s, OWN, "native");
    assert!(native.w < fg.w);
    s.generation = "";
    s.screen_fps = Some(120.0);
    assert_eq!(strip(&s, OWN).px, native.px);
    for mode in [DLSS_RR, DLSS, XESS, FSR, DITTO] {
        assert!(strip(&s, mode).w > native.w);
    }
    s.loading = Some((69843, 77610, false));
    assert!(sample(&s, OWN, "loading").h > native.h);
}

#[cfg(test)]
pub(super) fn preview_body(s: &Snapshot, sys: &System, dir: &std::path::Path) {
    // The launcher adds its own rates and generator. Never bake a logo or a mode into the art.
    let expanded = s.revision == 2;
    let (w, h) = if expanded { (400, 617) } else { (260, 155) };
    let mut c = Canvas::new(w, h);
    c.k = 1.0;
    paint_details(&mut c, s, sys, sys.hardware.as_ref(), w as f32, expanded);
    let path = dir.join(format!("body-{w}-{h}.rgba"));
    std::fs::write(path, c.px).unwrap();
}

#[test]
fn key_ink_is_centered_inside_its_tab_at_every_scale() {
    for k in [0.8, 1.0, 4.0 / 3.0, 1.8, 2.5] {
        let mut c = Canvas::new((128.0_f32 * k).ceil() as u32, (31.0 * k).ceil() as u32);
        c.k = k;
        let width = c.badge_text(120.0, 15.5, false, "HIDE", SOFT);
        let cx = (98.0 - width) * k;
        c.px.fill(0);
        c.key(120.0, "HIDE");
        let (mut x0, mut x1, mut y0, mut y1) = (f32::MAX, 0.0_f32, f32::MAX, 0.0_f32);
        for (i, p) in c.px.chunks_exact(4).enumerate() {
            let x = (i as u32 % c.w) as f32 + 0.5;
            let y = (i as u32 / c.w) as f32 + 0.5;
            if p[1] > 160 && x < cx + 16.0 * k {
                x0 = x0.min(x); x1 = x1.max(x);
                y0 = y0.min(y); y1 = y1.max(y);
            }
        }
        assert!(x1 - x0 > 5.0 * k && y1 - y0 > 4.0 * k);
        assert!(((x0 + x1) * 0.5 - cx).abs() <= 1.5);
        assert!(((y0 + y1) * 0.5 - 15.5 * k).abs() <= 1.5);
        assert!(y0 > 7.0 * k && y1 < 24.0 * k);
    }
}
