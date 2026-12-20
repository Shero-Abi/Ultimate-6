//! F2 restart options. Keep the handoff in the same atomic settings.ini
//! replacement as the title fields. The launcher consumes only known values.
use super::{
    State,
    extra::{STARTS, Start, Store},
    file, profiles, save,
};
use larp_game::settings::Page;
use std::process::Command;

fn key(row: &Start) -> String {
    format!("u6_{}", row.key)
}

fn rows() -> impl Iterator<Item = &'static Start> {
    STARTS.iter().filter(|row| row.store == Store::Render)
}

fn validated(row: &Start, text: &str) -> Option<usize> {
    row.values
        .iter()
        .position(|v| v.0.eq_ignore_ascii_case(text))
}

fn saved(file: &file::File, row: &Start) -> Option<usize> {
    let k = key(row);
    let entry = file.entries().filter(|e| e.key == k).last()?;
    validated(row, entry.value)
}

fn active(row: &Start) -> usize {
    let read = |key| std::env::var(key).unwrap_or_default();
    let value = match row.key {
        "rr_reflections" if read("LARP_RR_FULL_RES") == "0" => "game".into(),
        "rr_reflections" if read("LARP_RR_MIXED") == "1" => "full".into(),
        "rr_responsivity" if read("LARP_RR_RESPONSIVITY") == "1" => "on".into(),
        "rr_phase" if read("LARP_RR_PHASE") == "1" => "on".into(),
        "rt_ultra" => match read("LARP_RT_ULTRA").as_str() {
            "rr" => "raw".into(),
            s => s.to_owned(),
        },
        "rr_rt_blend" => read("LARP_RR_RT_BLEND"),
        "sun_alpha_shadows" => read("LARP_SUN_ALPHA_SHADOWS"),
        "mvfg_sharp" if read("LARP_U6_MVFG_SHARP") == "0" => "off".into(),
        "mvfg_hudless" if read("LARP_U6_MVFG_HUDLESS") == "0" => "off".into(),
        _ => String::new(),
    };
    validated(row, &value).unwrap_or(0)
}

pub(super) fn current(s: &State, row: &Start) -> usize {
    saved(&s.file, row).unwrap_or_else(|| active(row))
}

pub(super) fn pending(s: &State, row: &Start) -> bool {
    row.store == Store::Render && saved(&s.file, row).is_some_and(|v| v != active(row))
}

pub(super) fn changes(s: &State) -> usize {
    if super::multiplayer_session() {
        return 0;
    }
    rows().filter(|row| pending(s, row)).count()
}

pub(super) fn console_defaults(file: &mut file::File) {
    for row in rows() {
        if row.key.starts_with("mvfg_") {
            continue;
        }
        file.set(&key(row), row.values[0].0, Page::Picture);
    }
}

pub(super) fn set(s: &mut State, row: &Start, value: &str) {
    if super::multiplayer_session() || validated(row, value).is_none() {
        return;
    }
    if row.key == "rr_phase"
        && value == "on"
        && current(s, &STARTS[super::extra::start("rr_reflections").unwrap()]) != 2
    {
        s.menu.note = Some(
            profiles::words(
                "Select Game filters for sample phase",
                "Abtastphase erfordert Spielfilter",
            )
            .into(),
        );
        return;
    }
    let mut next = file::File::parse(&s.file.text());
    next.set(&key(row), value, Page::Picture);
    if row.key == "rr_reflections" && value != "game" {
        next.set("u6_rr_phase", "off", Page::Picture);
    }
    // Same pairing as the launcher. Turning alpha shadows off changes a
    // manually selected full sun setting to low in the same transaction.
    let low = (row.key == "sun_alpha_shadows" && value == "off")
        .then(|| {
            let i = s
                .opts
                .iter()
                .position(|o| o.def.key == "rt_directional_shadows")?;
            let o = &s.opts[i];
            if o.wanted.is_none_or(|j| o.def.choices[j].text != "medium") {
                return None;
            }
            let j = o.def.choices.iter().position(|c| c.text == "low")?;
            next.set(o.def.key, "low", o.def.page);
            Some((i, j))
        })
        .flatten();
    if save(&s.path, &next.text()).is_err() {
        s.menu.note = Some(profiles::words("Option not saved", "Option nicht gespeichert").into());
        return;
    }
    s.file = next;
    if let Some((i, j)) = low {
        super::menu::apply_pick(s, i, Some(j));
        profiles::refresh(s);
    }
    s.menu.note = Some(
        profiles::words(
            "Saved for next launch",
            "Für den nächsten Start gespeichert",
        )
        .into(),
    );
}

fn value(s: &State, k: &str) -> &'static str {
    let row = &STARTS[super::extra::start(k).expect("F2 renderer key")];
    row.values[current(s, row)].0
}

pub(super) fn full_sun(s: &mut State) {
    if !super::multiplayer_session() && value(s, "sun_alpha_shadows") == "off" {
        s.file.set("u6_sun_alpha_shadows", "alpha", Page::Picture);
    }
}

pub(super) fn restart(cmd: &mut Command, s: &State) {
    if super::multiplayer_session() {
        return;
    }
    let edited = |k: &str| rows().any(|r| r.key == k && saved(&s.file, r).is_some());
    if edited("rr_reflections") || edited("rr_phase") {
        let mode = value(s, "rr_reflections");
        let on = if mode == "game" { "0" } else { "1" };
        cmd.env("LARP_RR_FULL_RES", on)
            .env("LARP_RR_RAW_REFLECTIONS", on)
            .env("LARP_RR_MIXED", if mode == "full" { "1" } else { "0" })
            .env(
                "LARP_RR_PHASE",
                if mode == "game" && value(s, "rr_phase") == "on" {
                    "1"
                } else {
                    "0"
                },
            );
    }
    for (k, var) in [
        ("rr_responsivity", "LARP_RR_RESPONSIVITY"),
        ("mvfg_sharp", "LARP_U6_MVFG_SHARP"),
        ("mvfg_hudless", "LARP_U6_MVFG_HUDLESS"),
    ] {
        if edited(k) {
            cmd.env(var, if value(s, k) == "on" { "1" } else { "0" });
        }
    }
    if edited("rr_rt_blend") {
        match value(s, "rr_rt_blend") {
            "off" | "auto" => cmd.env_remove("LARP_RR_RT_BLEND"),
            v => cmd.env("LARP_RR_RT_BLEND", v),
        };
    }
    if edited("rt_ultra") {
        let v = value(s, "rt_ultra");
        cmd.env("LARP_RT_ULTRA", v);
        if v == "off" && std::env::var("LARP_RT_Q3_PROBES").as_deref() == Ok("32") {
            cmd.env_remove("LARP_RT_Q3_PROBES");
        }
    }
    if edited("sun_alpha_shadows") {
        cmd.env("LARP_SUN_ALPHA_SHADOWS", value(s, "sun_alpha_shadows"));
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn only_a_real_half_grid_can_enable_phase_and_saved_edits_reach_restart() {
        let mut s = super::super::MenuProbe::new().0;
        let dir = std::env::temp_dir().join(format!("u6-render-options-{}", std::process::id()));
        std::fs::create_dir_all(&dir).unwrap();
        s.path = dir.join("settings.ini");
        s.file = file::File::parse("[picture]\nwater_quality = high\n");
        let row = |k| &STARTS[super::super::extra::start(k).unwrap()];
        set(&mut s, row("rr_reflections"), "game");
        set(&mut s, row("rr_phase"), "on");
        set(&mut s, row("mvfg_sharp"), "off");
        let env = |s: &State, key: &str| {
            let mut cmd = Command::new("test-only");
            restart(&mut cmd, s);
            let value = cmd
                .get_envs()
                .find(|(k, _)| *k == key)
                .and_then(|(_, v)| v)
                .unwrap();
            value.to_string_lossy().into_owned()
        };
        assert_eq!(env(&s, "LARP_RR_FULL_RES"), "0");
        assert_eq!(env(&s, "LARP_RR_PHASE"), "1");
        assert_eq!(env(&s, "LARP_U6_MVFG_SHARP"), "0");
        set(&mut s, row("rr_reflections"), "full");
        set(&mut s, row("rr_phase"), "on");
        assert_eq!(env(&s, "LARP_RR_PHASE"), "0");
        assert_eq!(env(&s, "LARP_RR_MIXED"), "1");
        assert_eq!(env(&s, "LARP_RR_RAW_REFLECTIONS"), "1");
        let sun = s
            .opts
            .iter()
            .position(|o| o.def.key == "rt_directional_shadows")
            .unwrap();
        let medium = s.opts[sun]
            .def
            .choices
            .iter()
            .position(|c| c.text == "medium")
            .unwrap();
        super::super::menu::change(&mut s, sun, Some(medium));
        assert_eq!(env(&s, "LARP_SUN_ALPHA_SHADOWS"), "alpha");
        set(&mut s, row("sun_alpha_shadows"), "off");
        let saved = std::fs::read_to_string(&s.path).unwrap();
        assert!(
            saved.contains("rt_directional_shadows = low")
                && saved.contains("water_quality = high")
        );
        std::fs::remove_file(s.path).unwrap();
        std::fs::remove_dir(dir).unwrap();
    }
    #[test]
    fn console_reset_replaces_stale_overrides_and_keeps_other_title_values() {
        let mut f = file::File::parse(
            "[picture]\nu6_rr_reflections = full\nu6_mvfg_sharp = off\nu6_rr_phase = unknown\nwater_quality = high\n",
        );
        let get =
            |f: &file::File, k: &str| saved(f, &STARTS[super::super::extra::start(k).unwrap()]);
        assert_eq!(get(&f, "rr_phase"), None);
        assert_eq!(get(&f, "rr_reflections"), Some(1));
        console_defaults(&mut f);
        let fresh = file::File::parse(&f.text());
        assert_eq!(get(&fresh, "rr_reflections"), Some(0));
        assert_eq!(get(&fresh, "rr_phase"), Some(0));
        assert_eq!(get(&fresh, "mvfg_sharp"), Some(1));
        assert!(fresh.text().contains("water_quality = high"));
    }
}
