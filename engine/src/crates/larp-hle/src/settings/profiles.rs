//! Console profiles use the launcher's exact table. The four values outside
//! the choice ranges come from the title, never from a made-up slider level.
use super::{Opt, Pick, State, file, menu, parse, save};
use larp_game::settings::Page;
use std::io;

pub(super) const KEY: &str = "u6_console_profile";
const TABLE: &str = include_str!("console_profiles.tsv");
const NAMES: [&str; 3] = ["XSX", "Series S", "PS5 Pro"];
pub(super) const LABELS: [&str; 3] = ["Xbox Series X", "Xbox Series S", "PS5 Pro"];
const EXTRAS: &[(&str, &str)] = &[
    ("upscaler","off"), ("upscaler_mode","default"), ("rr_mode","default"),
    ("rr_preset","default"), ("upscaler_sharpening","off"), ("texture_bias","auto"),
    ("texture_detail","full"), ("exposure","default"), ("frame_generation","off"),
    ("frame_generator","default"), ("crowd_density","default"), ("traffic_density","default"),
    ("vram_limit","off"),
];

pub(super) fn index(name: &str) -> Option<usize> {
    NAMES.iter().position(|&n| n == name)
}

pub(super) fn initial(file: &file::File) -> Option<usize> {
    file.entries().filter(|e| e.key == KEY).last().and_then(|e| index(e.value))
        .or_else(|| std::env::var("LARP_U6_PROFILE").ok().and_then(|v| index(&v)))
}

pub(super) fn words(en: &'static str, de: &'static str) -> &'static str {
    if larp_core::i18n::language() == "de" { de } else { en }
}

pub(super) fn reported(key: &str) -> bool {
    matches!(key, "texture_quality" | "desired_fps" | "graphics_quality_preset" | "sharpen_intensity")
}

fn inherited(id: usize, key: &str) -> bool {
    (id != 2 && matches!(key, "water_quality" | "volumetrics_quality"))
        || (id == 1 && matches!(key, "grass_lod" | "manual_mip_bias"))
}

pub(super) fn default_text(s: &State, opt: &Opt) -> String {
    if let Some(id) = s.menu.profile {
        if inherited(id, opt.def.key) {
            return match opt.def.key {
                "grass_lod" => "80 %".into(),
                "manual_mip_bias" => "-1.5".into(),
                _ => words("Game · 4 (Custom)", "Spiel · 4 (Custom)").into(),
            };
        }
    }
    opt.display_text(None)
}

// Validate the entire selection before publishing any change. Never leave a
// partially staged profile, even when an option disappears in a later engine.
fn plan(s: &State, id: usize) -> io::Result<Vec<(usize, Pick)>> {
    if id >= NAMES.len() { return Err(io::Error::other("unknown console profile")); }
    let mut picks = Vec::with_capacity(93 + EXTRAS.len());
    for (key, raw) in TABLE.lines().skip(2).map(|row| {
        let mut cols = row.split('\t');
        (cols.next().unwrap_or(""), cols.nth(id).unwrap_or(""))
    }).chain(EXTRAS.iter().copied()) {
        let i = s.opts.iter().position(|o| o.def.key == key)
            .ok_or_else(|| io::Error::other(format!("unknown profile key {key}")))?;
        let text = if inherited(id, key) { "default" } else { raw };
        let pick = parse(s.opts[i].def, text)
            .ok_or_else(|| io::Error::other(format!("invalid profile value {key}={text}")))?;
        if picks.iter().any(|&(n, _)| n == i) { return Err(io::Error::other("duplicate profile key")); }
        picks.push((i, pick));
    }
    if picks.len() != 93 + EXTRAS.len() { return Err(io::Error::other("incomplete console profile")); }
    // Turn generation off before retiring an external upscaler.
    picks.sort_by_key(|&(i,_)| match s.opts[i].def.key {
        "frame_generation" => 0, "upscaler" => 2, _ => 1,
    });
    Ok(picks)
}

fn stage(s: &mut State, id: usize) -> io::Result<Vec<(usize, Pick)>> {
    if super::multiplayer_session() {
        return Err(io::Error::other("console profile changes require single player"));
    }
    let picks = plan(s, id)?;
    let mut next = file::File::parse(&s.file.text());
    for &(i, pick) in &picks {
        let def = s.opts[i].def;
        next.set(def.key, pick.map_or("default", |j| def.choices[j].text), def.page);
    }
    next.set(KEY, NAMES[id], Page::Picture);
    // A confirmed switch gets a recovery point for the full input file.
    // Preserve the original across repeated model switches in this session.
    if !s.menu.profile_changed && s.path.try_exists()? {
        let old = std::fs::read_to_string(&s.path)?;
        save(&s.path.with_extension("before-profile.bak"), &old)?;
    }
    save(&s.path, &next.text())?;
    s.file = next;
    s.menu.profile = Some(id);
    s.menu.profile_changed = true;
    s.menu.profile_custom = false;
    Ok(picks)
}

pub(super) fn select(s: &mut State, id: usize) {
    match stage(s, id) {
        Ok(picks) => {
            // The state lock holds the settings manager until all live fields
            // have been queued. Leave locked and startup-only fields pending.
            for (i, pick) in picks {
                let o = &mut s.opts[i];
                if o.env.is_some() {
                    o.wanted = pick;
                    o.queued = None;
                } else if o.wanted != pick || o.running != pick || o.queued.is_some() {
                    menu::apply_pick(s, i, pick);
                }
            }
            println!("settings       F2 profile {} staged (93 title fields)", NAMES[id]);
            s.menu.note = Some(words("Profile saved · restart for all changes", "Profil gespeichert · Neustart für alle Werte").into());
        }
        Err(err) => {
            tracing::warn!("settings: could not apply console profile: {err}");
            s.menu.note = Some(words("Profile not saved", "Profil nicht gespeichert").into());
        }
    }
}

pub(super) fn refresh(s: &mut State) {
    // Preserve the underlying console identity for restart and inherited
    // values, but never claim an edited bundle is the original preset.
    s.menu.profile_custom = s.menu.profile.is_some_and(|id| {
        plan(s, id).map_or(true, |v| v.iter().any(|&(i, pick)| s.opts[i].wanted != pick))
    });
}

pub(super) fn current(s: &State) -> Option<usize> {
    s.menu.profile.filter(|_| !s.menu.profile_custom)
}

pub(super) fn step(s: &mut State, back: bool, reset: bool) {
    if reset { return; }
    let n=LABELS.len();
    let id=match current(s) {
        Some(i) => (i + if back { n - 1 } else { 1 }) % n,
        None if back => n - 1,
        None => 0,
    };
    preview(s,id);
}

pub(super) fn preview(s: &mut State, id: usize) {
    if id >= LABELS.len() { return; }
    s.menu.look.choosing = Some(id);
    s.menu.note = Some(format!("{} · {}", LABELS[id], words(
        "Confirm to replace all graphics settings", "Zum Übernehmen aller Grafikwerte bestätigen")));
}

// The regular launcher consumes the handoff above. In-menu restart bypasses
// the launcher, so also retire the old per-run options in the child process.
pub(super) fn restart_args(mut args: Vec<std::ffi::OsString>, id: usize) -> Vec<std::ffi::OsString> {
    let console = if id == 1 { "series-s" } else { "series-x" };
    // Only touch U6 switches. Anything after -- belongs to the title.
    let mut i = 0;
    while i < args.len() && args[i] != "--" {
        if args[i] == "--stream-budget" && i + 1 < args.len() {
            args.drain(i..=i+1);
            continue;
        }
        if args[i].to_string_lossy().starts_with("--stream-budget=") {
            args.remove(i);
            continue;
        }
        if args[i] == "--console" && i + 1 < args.len() {
            args[i+1]=console.into();
            i += 1;
        } else if args[i].to_string_lossy().starts_with("--console=") {
            args[i]=format!("--console={console}").into();
        }
        i += 1;
    }
    args
}

pub(super) fn restart_env(cmd: &mut std::process::Command, s: &State, id: usize) {
    for opt in &s.opts {
        if let Some(var) = opt.def.env
            && (opt.def.target.in_block() || EXTRAS.iter().any(|&(k,_)| k == opt.def.key))
        { cmd.env_remove(var); }
    }
    for k in ["NATIVE_OUTPUT","NATIVE_SIZE","RR_FULL_RES","RR_RAW_REFLECTIONS","FG_BACKEND","FG_PACE_MADE","RT_OFF","RT_GI_ULTRA","RT_Q3_PROBES","SUN_ALPHA_SHADOWS","RR_RT_BLEND",
              "FRAME_CAP","STREAM_BUDGET","TEXTURE_BIAS","DOF","HEAT_HAZE","VIGNETTE","HDR_VIGNETTE","DARK_EDGES"] {
        cmd.env_remove(format!("LARP_{k}"));
    }
    cmd.env("LARP_U6_PROFILE", NAMES[id]).env("LARP_DOF","1").env("LARP_STREAM_POOL_12G","0")
        .env("LARP_DLSS_PRESET","0").env("LARP_ANISO_16","0").env("LARP_RT_ULTRA","off");
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn console_picks_round_trip_the_complete_title_block() {
        use super::super::{BLOCK_SIZE, MenuProbe, get, put};
        let s = MenuProbe::new().0;
        for id in 0..NAMES.len() {
            let mut buf = vec![0u128; BLOCK_SIZE.div_ceil(16)];
            let block = buf.as_mut_ptr().cast::<u8>();
            let picks = plan(&s, id).unwrap();
            let rows: Vec<_> = TABLE.lines().skip(2).map(|row| {
                let mut fields = row.split('\t');
                let key = fields.next().unwrap();
                let opt = s.opts.iter().find(|o| o.def.key == key).unwrap();
                let raw = fields.nth(id).unwrap();
                // Recreate only the values supplied by the console. All other
                // fields must be written by the picks, never by the reference.
                if inherited(id, key) {
                    // SAFETY: full aligned, private settings block.
                    unsafe { put(block, opt.def.target, raw.parse().unwrap()) };
                }
                (opt, raw)
            }).collect();
            for (i, pick) in picks {
                let def = s.opts[i].def;
                if let Some(j) = pick {
                    // SAFETY: full aligned, private settings block.
                    unsafe { put(block, def.target, def.choices[j].value) };
                }
            }
            assert_eq!(rows.len(), 93);
            for (opt, raw) in rows {
                // SAFETY: same block, after all writes including neighbouring bit fields.
                let value = unsafe { get(block, opt.def.target) }.unwrap();
                assert_eq!(opt.number(value), raw, "{} {}", NAMES[id], opt.def.key);
            }
        }
    }

    #[test]
    fn switch_all_console_fields_without_leaking_pc_overrides() {
        let mut s=super::super::MenuProbe::new().0;
        let dir=std::env::temp_dir().join(format!("u6-profile-{}",std::process::id()));
        std::fs::create_dir_all(&dir).unwrap();
        s.path=dir.join("settings.ini");
        s.file=file::File::parse("[picture]\nlanguage = de\nframe_generation = 3x\n[untested]\nwater_quality = low\n");
        let original = s.file.text();
        std::fs::write(&s.path,&original).unwrap();
        step(&mut s,false,true);
        assert!(s.menu.look.choosing.is_none());
        step(&mut s,true,false);
        assert_eq!(s.menu.look.choosing,Some(2));
        assert_eq!(std::fs::read_to_string(&s.path).unwrap(),original);
        assert!(!s.menu.profile_changed);
        for id in [0,1,2,1,0,2,0] {
            let picks=stage(&mut s,id).unwrap();
            assert_eq!(picks.len(),106);
            let text=std::fs::read_to_string(&s.path).unwrap();
            let saved=file::File::parse(&text);
            assert_eq!(initial(&saved),Some(id));
            assert!(super::super::console_handoff_pending(&s.path));
            let values: std::collections::BTreeMap<_,_>=saved.entries().map(|e|(e.key,e.value)).collect();
            assert_eq!(values.len(),108);
            assert_eq!(values["language"],"de");
            assert_eq!(values["frame_generation"],"off");
            assert_eq!(values["resolution"], if id==1 {"1920x1080"} else {"3840x2160"});
            assert_eq!(values["water_quality"],if id==2 {"high"} else {"default"});
            assert_eq!(values["volumetrics_quality"],if id==2 {"medium"} else {"default"});
            assert_eq!(values["reflection_quality"],if id==2 {"high"} else {"low"});
            assert_eq!(values["manual_mip_bias"],if id==1 {"default"} else {"0"});
            assert_eq!(values["vehicle_hd_count"],if id==1 {"0"} else {"2"});
            for (i,pick) in picks {
                let def=s.opts[i].def;
                assert_eq!(parse(def,values[def.key]),Some(pick),"{}",def.key);
            }
        }
        let backup=dir.join("settings.before-profile.bak");
        assert_eq!(std::fs::read_to_string(&backup).unwrap(),original);
        std::fs::remove_file(backup).unwrap();
        let before=s.file.text();
        s.path=dir.join("absent").join("settings.ini");
        assert!(stage(&mut s,1).is_err());
        assert_eq!(s.file.text(),before);
        assert_eq!(s.menu.profile,Some(0));
        std::fs::remove_file(dir.join("settings.ini")).unwrap();
        std::fs::remove_dir(dir).unwrap();
    }
    #[test]
    fn restart_replaces_previous_command_line_model() {
        let args=vec!["run".into(),"--console".into(),"series-x".into()];
        assert_eq!(restart_args(args,1)[2],"series-s");
        let args = ["run","--stream-budget","6000","--card-budget","10240",
                    "--console","series-x","--","--stream-budget=3000","--console=series-x"];
        let actual = restart_args(args.into_iter().map(Into::into).collect(),1);
        assert_eq!(actual, ["run","--card-budget","10240","--console","series-s",
                            "--","--stream-budget=3000","--console=series-x"]);
        assert!(restart_args(vec!["--stream-budget=3000".into()],2).is_empty());
        assert_eq!(restart_args(vec!["--console=series-s".into()],2)[0],"--console=series-x");
    }
}
