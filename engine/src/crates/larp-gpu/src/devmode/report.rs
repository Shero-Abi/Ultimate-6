//! The card's time by what ran (`crate::cardzones::report`), handed to the
//! developer mode as one window per report ([`submit`]) and written by the
//! `u6-dev` worker as `report.json` and a line of `history.jsonl`
//! (`DEV-CONTRACT.md` section 6). Nothing here runs on the bind path.

use std::fmt::Write as _;
use std::sync::Mutex;

/// The tag `crate::cardzones::report` gives a row of the compute queue.
pub(crate) const COMPUTE_TAG: &str = " (compute queue)";
/// What an alternative's card time goes under, after its program's name.
pub(crate) const ALT_TAG: &str = " [dev-alt g";

/// One row of a report: a kind of work on one queue.
#[derive(Debug, Clone, PartialEq)]
pub(crate) struct Entry {
    pub(crate) name: String,
    pub(crate) queue: usize,
    pub(crate) ms_per_frame: f64,
    pub(crate) per_frame: f64,
    pub(crate) longest_ms: f64,
}

/// One report window.
#[derive(Debug, Clone, Default)]
pub(crate) struct Window {
    pub(crate) unix_ms: u128,
    pub(crate) frame: u64,
    pub(crate) frames: f64,
    /// Per queue: the sum of its stretches a frame and its kinds, `None` when
    /// its clock could not be read (not measured).
    pub(crate) queues: [Option<(f64, usize)>; 2],
    pub(crate) full_per_frame: f64,
    /// Heaviest first.
    pub(crate) entries: Vec<Entry>,
    /// Draws by their last stage's program, heaviest first.
    pub(crate) draws: Vec<(String, f64)>,
    /// Frames presented under the original and the alternative (`super::hot`).
    pub(crate) hot_frames: [u64; 2],
}

static LATEST: Mutex<Option<Window>> = Mutex::new(None);

/// From `crate::cardzones::report`, in developer mode: its rows (ms a frame,
/// stretches a frame, longest ms, name with the compute queue's tag), sorted
/// heaviest first.
pub(crate) fn submit(
    frames: f64,
    queues: [Option<(f64, usize)>; 2],
    full_per_frame: f64,
    rows: &[(f64, f64, f64, String)],
    draws: &[(String, f64)],
) {
    let window = Window {
        unix_ms: super::unix_ms(),
        frame: crate::frame::current(),
        frames,
        queues,
        full_per_frame,
        entries: rows
            .iter()
            .map(|(ms, n, longest, name)| entry(*ms, *n, *longest, name))
            .collect(),
        draws: draws.to_vec(),
        hot_frames: super::hot::window_frames(),
    };
    *LATEST.lock().unwrap_or_else(|e| e.into_inner()) = Some(window);
}

/// The window [`submit`] left, once.
pub(crate) fn take() -> Option<Window> {
    LATEST.lock().unwrap_or_else(|e| e.into_inner()).take()
}

fn entry(ms: f64, n: f64, longest: f64, name: &str) -> Entry {
    let (name, queue) = match name.strip_suffix(COMPUTE_TAG) {
        Some(name) => (name, crate::queues::COMPUTE),
        None => (name, 0),
    };
    Entry {
        name: name.to_owned(),
        queue,
        ms_per_frame: ms,
        per_frame: n,
        longest_ms: longest,
    }
}

/// What a row's name says it is.
pub(crate) fn kind(name: &str) -> &'static str {
    if name.starts_with("draws") {
        "draws"
    } else if name.starts_with("layer: ") {
        "layer"
    } else if name == crate::cardzones::START {
        "start"
    } else if name.starts_with("between lists") {
        "between"
    } else if name.starts_with("compute ") || name.contains("[compute ") || name == "dispatches" {
        "dispatch"
    } else {
        "other"
    }
}

/// The programs a row's name lists.
pub(crate) fn programs(name: &str) -> Vec<String> {
    match kind(name) {
        "draws" => name
            .strip_prefix("draws: ")
            .map(|p| p.split(" + ").map(str::to_owned).collect())
            .unwrap_or_default(),
        "dispatch" => {
            let base = name.find(ALT_TAG).map_or(name, |at| &name[..at]);
            vec![base.to_owned()]
        }
        _ => Vec::new(),
    }
}

/// An alternative's row: its generation.
pub(crate) fn dev_alt(name: &str) -> Option<u64> {
    let at = name.find(ALT_TAG)?;
    name[at + ALT_TAG.len()..].strip_suffix(']')?.parse().ok()
}

/// A JSON string.
pub(crate) fn esc(s: &str) -> String {
    let mut out = String::with_capacity(s.len() + 2);
    out.push('"');
    for c in s.chars() {
        match c {
            '"' => out.push_str("\\\""),
            '\\' => out.push_str("\\\\"),
            '\n' => out.push_str("\\n"),
            '\r' => out.push_str("\\r"),
            '\t' => out.push_str("\\t"),
            c if (c as u32) < 0x20 => {
                let _ = write!(out, "\\u{:04x}", c as u32);
            }
            c => out.push(c),
        }
    }
    out.push('"');
    out
}

/// A JSON number, `null` when not measured or not finite.
pub(crate) fn num(v: Option<f64>) -> String {
    match v {
        Some(v) if v.is_finite() => format!("{v:.3}"),
        _ => "null".into(),
    }
}

const QUEUE_NAMES: [&str; 2] = ["graphics", "compute"];

/// What the hot reload was doing over a window, for the report.
pub(crate) struct HotLine<'a> {
    pub(crate) state: &'a str,
    pub(crate) target: Option<&'a str>,
    pub(crate) effective: &'a str,
    pub(crate) generation: u64,
}

/// The parts of a window that were not measured, said plainly.
pub(crate) fn missing(w: &Window) -> Vec<String> {
    let mut out = vec![
        "copy queue: no timestamps (by design: its lists take none, see cardzones)".to_owned(),
    ];
    if crate::cardzones::compute_focus() {
        out.push("compute focus: adjacent draws grouped, no per-draw shader timings".to_owned());
    }
    for (q, name) in QUEUE_NAMES.iter().enumerate() {
        if w.queues[q].is_none() {
            out.push(format!(
                "{name} queue: clock unreadable or no list landed, n/a"
            ));
        }
    }
    if w.full_per_frame > 0.0 {
        out.push(format!(
            "{:.1} marks a frame not taken (list full): their work is counted in the list's last mark",
            w.full_per_frame
        ));
    }
    out
}

impl Window {
    fn total(&self) -> f64 {
        self.queues.iter().flatten().map(|q| q.0).sum()
    }

    /// `report.json`.
    pub(crate) fn json(&self, seq: u64, marks: &[String], hot: &HotLine) -> String {
        let mut s = String::with_capacity(16 << 10);
        let _ = write!(
            s,
            "{{\n  \"schema\": \"u6-dev/1\",\n  \"seq\": {seq},\n  \"unix_ms\": {},\n  \"frame\": {},\n  \"frames\": {:.0},\n  \"queues\": [",
            self.unix_ms, self.frame, self.frames
        );
        for (q, name) in QUEUE_NAMES.iter().enumerate() {
            let (ms, kinds) = match self.queues[q] {
                Some((ms, kinds)) => (Some(ms), kinds.to_string()),
                None => (None, "null".into()),
            };
            let _ = write!(
                s,
                "{}\n    {{ \"queue\": \"{name}\", \"ms_per_frame\": {}, \"kinds\": {kinds}, \"available\": {} }}",
                if q == 0 { "" } else { "," },
                num(ms),
                ms.is_some()
            );
        }
        let total = self.total();
        let _ = write!(
            s,
            "\n  ],\n  \"marks_not_taken_per_frame\": {},\n  \"top\": [",
            num(Some(self.full_per_frame))
        );
        let mut rank = 0;
        for e in self
            .entries
            .iter()
            .filter(|e| kind(&e.name) != "between")
            .take(60)
        {
            rank += 1;
            let programs: Vec<String> = programs(&e.name).iter().map(|p| esc(p)).collect();
            let alt = match (dev_alt(&e.name), hot.target) {
                (Some(g), Some(t)) => format!("{{ \"target\": {}, \"generation\": {g} }}", esc(t)),
                (Some(g), None) => format!("{{ \"target\": null, \"generation\": {g} }}"),
                _ => "null".into(),
            };
            let share = (total > 0.0).then(|| e.ms_per_frame * 100.0 / total);
            let _ = write!(
                s,
                "{}\n    {{ \"rank\": {rank}, \"name\": {}, \"kind\": \"{}\", \"programs\": [{}], \"queue\": \"{}\", \
                 \"ms_per_frame\": {}, \"ms_total\": {}, \"per_frame\": {}, \"longest_ms\": {}, \"share_pct\": {}, \"dev_alt\": {alt} }}",
                if rank == 1 { "" } else { "," },
                esc(&e.name),
                kind(&e.name),
                programs.join(", "),
                QUEUE_NAMES[e.queue & 1],
                num(Some(e.ms_per_frame)),
                num(Some(e.ms_per_frame * self.frames)),
                num(Some(e.per_frame)),
                num(Some(e.longest_ms)),
                num(share),
            );
        }
        s.push_str("\n  ],\n  \"draw_programs\": [");
        for (i, (name, ms)) in self.draws.iter().take(30).enumerate() {
            let _ = write!(
                s,
                "{}\n    {{ \"name\": {}, \"ms_per_frame\": {} }}",
                if i == 0 { "" } else { "," },
                esc(name),
                num(Some(*ms))
            );
        }
        s.push_str("\n  ],\n  \"between\": [");
        for (i, e) in self
            .entries
            .iter()
            .filter(|e| kind(&e.name) == "between")
            .enumerate()
        {
            let _ = write!(
                s,
                "{}\n    {{ \"name\": {}, \"queue\": \"{}\", \"ms_per_frame\": {}, \"per_frame\": {}, \"longest_ms\": {} }}",
                if i == 0 { "" } else { "," },
                esc(&e.name),
                QUEUE_NAMES[e.queue & 1],
                num(Some(e.ms_per_frame)),
                num(Some(e.per_frame)),
                num(Some(e.longest_ms))
            );
        }
        let [orig, alt] = self.hot_frames;
        let _ = write!(
            s,
            "\n  ],\n  \"hot\": {{ \"state\": {}, \"target\": {}, \"effective\": {}, \"generation\": {}, \"frames_orig\": {orig}, \
             \"frames_alt\": {alt}, \"pure\": {} }},\n  \"marks\": [{}],\n  \"missing\": [{}]\n}}\n",
            esc(hot.state),
            hot.target.map_or("null".into(), esc),
            esc(hot.effective),
            hot.generation,
            orig == 0 || alt == 0,
            marks.iter().map(|m| esc(m)).collect::<Vec<_>>().join(", "),
            missing(self)
                .iter()
                .map(|m| esc(m))
                .collect::<Vec<_>>()
                .join(", "),
        );
        s
    }

    /// One line of `history.jsonl`.
    pub(crate) fn history_line(&self, seq: u64, marks: &[String], hot: &HotLine) -> String {
        let top: Vec<String> = self
            .entries
            .iter()
            .filter(|e| kind(&e.name) != "between")
            .take(10)
            .map(|e| format!("[{}, {}]", esc(&e.name), num(Some(e.ms_per_frame))))
            .collect();
        let [orig, alt] = self.hot_frames;
        format!(
            "{{\"seq\": {seq}, \"unix_ms\": {}, \"frame\": {}, \"frames\": {:.0}, \"gfx_ms\": {}, \"compute_ms\": {}, \"top\": [{}], \
             \"hot\": {{\"effective\": {}, \"generation\": {}, \"frames_orig\": {orig}, \"frames_alt\": {alt}}}, \"marks\": [{}]}}\n",
            self.unix_ms,
            self.frame,
            self.frames,
            num(self.queues[0].map(|q| q.0)),
            num(self.queues[1].map(|q| q.0)),
            top.join(", "),
            esc(hot.effective),
            hot.generation,
            marks.iter().map(|m| esc(m)).collect::<Vec<_>>().join(", "),
        )
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    fn window() -> Window {
        Window {
            unix_ms: 1,
            frame: 100,
            frames: 300.0,
            queues: [Some((12.5, 40)), None],
            full_per_frame: 0.0,
            entries: vec![
                entry(2.0, 4.0, 0.7, "compute 3f12a9c0d4e5b6a7"),
                entry(1.5, 4.0, 0.5, "compute 3f12a9c0d4e5b6a7 [dev-alt g2]"),
                entry(1.0, 2.0, 0.6, "between lists: lists of one submission"),
                entry(
                    0.9,
                    1.0,
                    0.9,
                    "draws: vertex 0011223344556677 + pixel 8899aabbccddeeff",
                ),
                entry(0.2, 3.0, 0.1, "layer: DLSS upscaling (compute queue)"),
            ],
            draws: vec![("pixel 8899aabbccddeeff".into(), 0.9)],
            hot_frames: [0, 300],
        }
    }

    #[test]
    fn rows_are_classified_by_their_card_names() {
        assert_eq!(kind("compute 3f12a9c0d4e5b6a7"), "dispatch");
        assert_eq!(kind("blur x [compute 3f12a9c0d4e5b6a7]"), "dispatch");
        assert_eq!(kind("draws: vertex a + pixel b"), "draws");
        assert_eq!(kind("layer: DLSS upscaling"), "layer");
        assert_eq!(kind(crate::cardzones::START), "start");
        assert_eq!(kind("between lists: a submission not yet sent"), "between");
        assert_eq!(
            programs("draws: vertex a + pixel b"),
            ["vertex a", "pixel b"]
        );
        assert_eq!(
            programs("compute 3f12a9c0d4e5b6a7 [dev-alt g2]"),
            ["compute 3f12a9c0d4e5b6a7"]
        );
        assert_eq!(dev_alt("compute 3f12a9c0d4e5b6a7 [dev-alt g2]"), Some(2));
        assert_eq!(dev_alt("compute 3f12a9c0d4e5b6a7"), None);
        let e = entry(0.2, 3.0, 0.1, "layer: DLSS upscaling (compute queue)");
        assert_eq!(
            (e.name.as_str(), e.queue),
            ("layer: DLSS upscaling", crate::queues::COMPUTE)
        );
    }

    #[test]
    fn the_report_says_what_was_not_measured_as_null_and_keeps_alternatives_apart() {
        let hot = HotLine {
            state: "active",
            target: Some("3f12a9c0d4e5b6a7"),
            effective: "alt",
            generation: 2,
        };
        let json = window().json(7, &["B1-alt".into()], &hot);
        assert!(json.contains(
            "\"queue\": \"compute\", \"ms_per_frame\": null, \"kinds\": null, \"available\": false"
        ));
        assert!(
            json.contains("\"dev_alt\": { \"target\": \"3f12a9c0d4e5b6a7\", \"generation\": 2 }")
        );
        assert!(json.contains("\"ms_total\": 600.000"));
        assert!(json.contains("\"frames_orig\": 0, \"frames_alt\": 300, \"pure\": true"));
        assert!(json.contains("compute queue: clock unreadable"));
        assert!(json.contains("\"marks\": [\"B1-alt\"]"));
        // Between-list time is not ranked among the kinds of work.
        let top = &json[json.find("\"top\"").unwrap()..json.find("\"draw_programs\"").unwrap()];
        assert!(!top.contains("between lists"));
        assert_eq!(json.matches('{').count(), json.matches('}').count());
        let line = window().history_line(7, &[], &hot);
        assert!(line.ends_with('\n') && !line[..line.len() - 1].contains('\n'));
        assert!(line.contains("\"compute_ms\": null"));
    }

    #[test]
    fn strings_are_escaped_for_json() {
        assert_eq!(esc("a\"b\\c\nd\u{1}"), "\"a\\\"b\\\\c\\nd\\u0001\"");
        assert_eq!(num(Some(f64::NAN)), "null");
        assert_eq!(num(None), "null");
        assert_eq!(num(Some(1.23456)), "1.235");
    }
}
