//! Full-rate sun shadow reconstruction, adapted from Fidelity 1.5.1
//! (9dbb660, GPL-3.0-or-later). U6 keeps its inexpensive one-ray variant.
//! Only the four-ray replacement owns the two reserved root dwords.
//! A failed or inactive RR dispatch retains the title's temporal denoiser.
pub(crate) const PROGRAMS: [&str; 10] = [
    "1250dc0656b3c091",
    "43ce3255529b200a",
    "534b3645dd344ab2",
    "813783478ebb80e6",
    "881646f629ed5b13",
    "a41f0b553a07e79d",
    "b1e1f8b58b12a8bb",
    "e9c39e7efe3c508d",
    "fb515ca95d694c18",
    "ffd9788ba9fec033",
];


const ON: u32 = 0x5252_3173;

pub(crate) fn enabled_for(hash: &str, replaced: bool) -> bool {
    replaced && crate::shader_replace::four_ray() && PROGRAMS.binary_search(&hash).is_ok()
}

fn words(active: bool, frame: u64) -> [u32;2] {
    if active { [ON, frame as u32] } else { [0,0] }
}

pub(crate) fn bind(values: &mut [u32]) {
    // All ten variants reserve c0.xy. Never touch the view table at c1.
    if let Some(pair) = values.get_mut(..2) {
        let active = crate::rrraw::takes_frame();
        pair.copy_from_slice(&words(active, crate::queue::presented()));
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn only_full_rate_replacements_use_the_frame_seed() {
        assert!(PROGRAMS.windows(2).all(|p| p[0] < p[1]));
        assert_eq!(words(false, 200), [0,0]);
        assert_eq!(words(true, 0x1_0000_0007), [ON,7]);
        assert!(!enabled_for(PROGRAMS[0],false));
        assert!(!enabled_for("71883e40620a567a",true));
        let dir = std::path::Path::new(env!("CARGO_MANIFEST_DIR")).join("../../shaders/replace");
        for name in PROGRAMS {
            let code = std::fs::read_to_string(dir.join(format!("{name}.compute.hlsl"))).unwrap();
            if code.contains("LARP_SUN_TWO_GROUPS") && code.starts_with("#ifdef LARP_SUN_SUPERSAMPLE") {
                assert!(code.contains("813783478ebb80e6.compute.hlsl") || code.contains("1250dc0656b3c091.compute.hlsl"));
            } else {
                assert!(code.contains("sun_rr_noise(") && code.contains("sun_block_start("), "{name}");
                assert!(code.contains("sun_rr_width(") && code.contains("#ifdef LARP_SUN_SUPERSAMPLE"), "{name}");
            }
        }
    }
}
