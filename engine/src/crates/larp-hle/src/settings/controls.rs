//! U6 list presentation. The launcher catalog uses the canonical engine keys.
//! Keep the underlying choice order intact for INIs and existing menu presets.
use super::{Opt, Pick, choice_pick, effective_block_value, keep_game_taa, lod_default, rt_local_booted_off};
use std::collections::HashMap;
use std::sync::OnceLock;

type Labels = HashMap<&'static str, HashMap<&'static str, [&'static str; 2]>>;

pub(super) fn label(key: &str, value: &str) -> Option<&'static str> {
    let lang = match larp_core::i18n::language() {
        "en" => 0,
        "de" => 1,
        _ => return None,
    };
    static MAP: OnceLock<Labels> = OnceLock::new();
    let map = MAP.get_or_init(|| {
        let mut map = Labels::new();
        for row in include_str!("launcher.tsv").lines() {
            let mut cells = row.split('\t');
            if let (Some(k), Some(v), Some(en), Some(de)) = (cells.next(), cells.next(), cells.next(), cells.next()) {
                map.entry(k).or_default().insert(v, [en, de]);
            }
        }
        map
    });
    Some(map.get(key)?.get(value)?[lang])
}

impl Opt {
    fn limit(&self) -> Option<f64> {
        match self.def.key {
            "rt_directional_shadows" => Some(0.0),
            "rt_local_shadows" => Some(self.title.unwrap_or(0.0)),
            "tree_quality" | "imposter_quality" => Some(self.title.unwrap_or(1.0)),
            "alpha_transmission" => Some(self.title.unwrap_or(2.0)),
            "global_illumination_quality" if std::env::var("LARP_RT_OFF").as_deref() == Ok("1")
                || (self.title.is_some() && super::gi_ultra_requested() && !crate::rtultra::q3_ready()) => Some(2.0),
            _ => None,
        }
    }

    pub(super) fn visible_choices(&self) -> usize {
        match self.limit() {
            Some(cap) => self.def.choices.iter().take_while(|c| c.value <= cap).count(),
            None => self.def.choices.len(),
        }
    }

    pub(super) fn selection(&self) -> Pick {
        self.wanted.and_then(|i| self.visible_choices().checked_sub(1).map(|last| i.min(last)))
    }

    pub(super) fn effective_text(&self) -> Option<String> {
        if !self.def.target.in_block() { return None; }
        let mut value = effective_block_value(self.def.key, self.written(), larp_gpu::dlss::external_active(),
            keep_game_taa(), self.title);
        if self.def.key == "lod_scale" { value = value.or_else(lod_default); }
        if self.def.key == "rt_local_shadows" && rt_local_booted_off() { value = Some(0.0); }
        let v = value.or(self.title)?;
        Some(match choice_pick(self.def, v) {
            Some(i) => self.display_text(Some(i)),
            None => self.number(v),
        })
    }
}
