//! The F3 panel (top right): the card's time by what ran from the last
//! report, its course over the last reports, and the hot reload's state.
//! Made on the `u6-dev` worker; the present only copies the picture.

use super::report::{self, Window};
use crate::overlay::{Band, Panel, Row, Span, Tone};
use std::collections::VecDeque;

/// The hot reload as the panel shows it.
pub(super) struct Hot {
    pub(super) state: &'static str,
    pub(super) target: Option<String>,
    pub(super) requested: &'static str,
    pub(super) effective: &'static str,
    pub(super) generation: u64,
    pub(super) pipelines: usize,
    pub(super) alt_binds: u64,
    pub(super) original_binds: u64,
    pub(super) error: String,
    pub(super) last: Option<String>,
}

const WIDTH: u16 = 72;

fn row(band: Band, spans: Vec<(u16, String, Tone)>) -> Row {
    Row {
        band,
        spans: spans
            .into_iter()
            .map(|(column, text, tone)| Span { column, text, tone })
            .collect(),
    }
}

fn text(column: u16, s: impl Into<String>, tone: Tone) -> (u16, String, Tone) {
    (column, s.into(), tone)
}

fn ms(v: Option<f64>) -> String {
    v.map_or_else(|| "n/a".into(), |v| format!("{v:.3}"))
}

/// A name cut to `n` characters.
fn cut(s: &str, n: usize) -> String {
    if s.chars().count() <= n {
        s.to_owned()
    } else {
        let mut out: String = s.chars().take(n.saturating_sub(1)).collect();
        out.push('~');
        out
    }
}

pub(super) fn build(
    detail: bool,
    latest: Option<&Window>,
    history: &VecDeque<(Option<f64>, Option<f64>)>,
    hot: &Hot,
) -> Panel {
    let mut rows = vec![row(
        Band::Title,
        vec![
            text(0, "U6 DEV  GPU analysis", Tone::Heading),
            text(
                WIDTH - 22,
                if detail { "F3: detail" } else { "F3: summary" },
                Tone::Dim,
            ),
        ],
    )];
    match latest {
        None => rows.push(row(
            Band::Plain,
            vec![text(
                0,
                "waiting for the first report (~5 s, LARP_CARD_TIMES)",
                Tone::Dim,
            )],
        )),
        Some(w) => {
            rows.push(row(
                Band::Plain,
                vec![
                    text(0, "graphics queue", Tone::Text),
                    text(
                        16,
                        format!("{} ms/frame", ms(w.queues[0].map(|q| q.0))),
                        Tone::Value,
                    ),
                    text(36, "compute queue", Tone::Text),
                    text(
                        51,
                        format!("{} ms/frame", ms(w.queues[1].map(|q| q.0))),
                        Tone::Value,
                    ),
                ],
            ));
            rows.push(row(
                Band::Plain,
                vec![
                    text(
                        0,
                        format!("{:.0} frames, frame {}", w.frames, w.frame),
                        Tone::Dim,
                    ),
                    text(
                        36,
                        format!("marks not taken {:.1}/frame", w.full_per_frame),
                        Tone::Dim,
                    ),
                ],
            ));
            let peak = history
                .iter()
                .filter_map(|h| h.0)
                .fold(0.0f64, f64::max)
                .max(1.0);
            let bars: Vec<(u8, Tone)> = history
                .iter()
                .map(|h| match h.0 {
                    Some(v) => (
                        ((v / peak) * 255.0).round().clamp(1.0, 255.0) as u8,
                        Tone::Value,
                    ),
                    None => (255, Tone::Dim),
                })
                .collect();
            if !bars.is_empty() {
                rows.push(row(
                    Band::Plain,
                    vec![text(
                        0,
                        format!(
                            "graphics queue over the last {} reports, peak {peak:.2} ms",
                            bars.len()
                        ),
                        Tone::Dim,
                    )],
                ));
                rows.push(row(Band::Bars(bars), Vec::new()));
            }
            rows.push(row(Band::Rule, Vec::new()));
            rows.push(row(
                Band::Plain,
                vec![
                    text(0, "top pipelines / programs", Tone::Heading),
                    text(42, "ms/fr", Tone::Dim),
                    text(50, "n/fr", Tone::Dim),
                    text(57, "max", Tone::Dim),
                    text(65, "queue", Tone::Dim),
                ],
            ));
            let n = if detail { 30 } else { 12 };
            for e in w
                .entries
                .iter()
                .filter(|e| report::kind(&e.name) != "between")
                .take(n)
            {
                let tone = if report::dev_alt(&e.name).is_some() {
                    Tone::Now
                } else {
                    Tone::Text
                };
                rows.push(row(
                    Band::Plain,
                    vec![
                        text(0, cut(&e.name, 41), tone),
                        text(42, format!("{:.3}", e.ms_per_frame), Tone::Value),
                        text(50, format!("{:.1}", e.per_frame), Tone::Value),
                        text(57, format!("{:.3}", e.longest_ms), Tone::Value),
                        text(65, if e.queue == 0 { "gfx" } else { "comp" }, Tone::Dim),
                    ],
                ));
            }
            if detail {
                rows.push(row(Band::Rule, Vec::new()));
                rows.push(row(
                    Band::Plain,
                    vec![text(0, "draws by last stage", Tone::Heading)],
                ));
                for (name, v) in w.draws.iter().take(8) {
                    rows.push(row(
                        Band::Plain,
                        vec![
                            text(0, cut(name, 41), Tone::Text),
                            text(42, format!("{v:.3}"), Tone::Value),
                        ],
                    ));
                }
                rows.push(row(
                    Band::Plain,
                    vec![text(0, "time between lists", Tone::Heading)],
                ));
                for e in w
                    .entries
                    .iter()
                    .filter(|e| report::kind(&e.name) == "between")
                    .take(6)
                {
                    rows.push(row(
                        Band::Plain,
                        vec![
                            text(
                                0,
                                cut(e.name.trim_start_matches("between lists: "), 41),
                                Tone::Text,
                            ),
                            text(42, format!("{:.3}", e.ms_per_frame), Tone::Value),
                            text(65, if e.queue == 0 { "gfx" } else { "comp" }, Tone::Dim),
                        ],
                    ));
                }
                rows.push(row(
                    Band::Plain,
                    vec![text(0, "not measured", Tone::Heading)],
                ));
                for m in report::missing(w) {
                    rows.push(row(
                        Band::Plain,
                        vec![text(
                            0,
                            format!("n/a  {}", cut(&m, WIDTH as usize - 6)),
                            Tone::Dim,
                        )],
                    ));
                }
            }
        }
    }
    rows.push(row(Band::Rule, Vec::new()));
    rows.push(row(
        Band::Plain,
        vec![
            text(0, "hot reload", Tone::Heading),
            text(12, hot.state, Tone::Value),
            text(24, hot.target.as_deref().unwrap_or("no target"), Tone::Text),
            text(
                44,
                format!("bound {} (asked {})", hot.effective, hot.requested),
                if hot.effective == "alt" {
                    Tone::Now
                } else {
                    Tone::Value
                },
            ),
        ],
    ));
    rows.push(row(
        Band::Plain,
        vec![text(
            0,
            format!(
                "g{}  {} pipeline(s)  binds orig {} alt {}   F4 toggles",
                hot.generation, hot.pipelines, hot.original_binds, hot.alt_binds
            ),
            Tone::Dim,
        )],
    ));
    if detail && let Some(last) = &hot.last {
        rows.push(row(
            Band::Plain,
            vec![text(0, cut(last, WIDTH as usize), Tone::Dim)],
        ));
    }
    if !hot.error.is_empty() {
        rows.push(row(
            Band::Plain,
            vec![text(
                0,
                cut(&format!("error: {}", hot.error), WIDTH as usize),
                Tone::Later,
            )],
        ));
    }
    Panel {
        columns: WIDTH,
        rows,
    }
    .fit(WIDTH)
}

#[cfg(test)]
mod tests {
    use super::*;

    fn hot() -> Hot {
        Hot {
            state: "active",
            target: Some("3f12a9c0d4e5b6a7".into()),
            requested: "alt",
            effective: "alt",
            generation: 2,
            pipelines: 1,
            alt_binds: 12,
            original_binds: 0,
            error: String::new(),
            last: None,
        }
    }

    #[test]
    fn without_a_report_the_panel_says_it_waits() {
        let p = build(false, None, &VecDeque::new(), &hot());
        let all: String = p
            .rows
            .iter()
            .flat_map(|r| r.spans.iter().map(|s| s.text.clone()))
            .collect();
        assert!(all.contains("waiting for the first report"));
        assert!(all.contains("bound alt"));
    }

    #[test]
    fn unmeasured_queues_show_na_and_detail_lists_what_is_missing() {
        let w = Window {
            frames: 100.0,
            queues: [Some((10.0, 3)), None],
            ..Default::default()
        };
        let mut history = VecDeque::new();
        history.push_back((Some(10.0), None));
        history.push_back((None, None));
        let p = build(true, Some(&w), &history, &hot());
        let all: String = p
            .rows
            .iter()
            .flat_map(|r| r.spans.iter().map(|s| s.text.clone()))
            .collect();
        assert!(all.contains("n/a ms/frame"));
        assert!(all.contains("copy queue: no timestamps"));
        assert!(
            p.rows
                .iter()
                .any(|r| matches!(&r.band, Band::Bars(b) if b.len() == 2))
        );
    }

    #[test]
    fn long_names_are_cut() {
        assert_eq!(cut("abcdef", 4), "abc~");
        assert_eq!(cut("abc", 4), "abc");
    }
}
