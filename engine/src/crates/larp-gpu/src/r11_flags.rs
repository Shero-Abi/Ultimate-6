//! U6 R11/R12 proven synchronization, copyback, and depth-twin optimization flags.
//! Each proven lever defaults ON and can be disabled individually via `=0` for
//! clean A/B comparison or rollback.

use std::sync::OnceLock;

pub(crate) fn parse_default_on(raw: Option<&str>) -> bool {
    !matches!(
        raw.map(|v| v.trim().to_ascii_lowercase()).as_deref(),
        Some("0" | "off" | "false" | "no")
    )
}

/// `LARP_U6_COPYBACK_OFFLOAD` (default on, `=0` disables): narrow `readbacks::before_barriers`
/// and stage `copyback::behind` copies to fast VRAM on the graphics queue, draining
/// VRAM -> PCIe readback asynchronously on a dedicated D2H copy queue.
pub(crate) fn copyback_offload() -> bool {
    static ON: OnceLock<bool> = OnceLock::new();
    *ON.get_or_init(|| {
        let on = parse_default_on(std::env::var("LARP_U6_COPYBACK_OFFLOAD").ok().as_deref());
        tracing::info!(
            on,
            "copyback: scoped pre-copy barriers + async D2H copy-queue readback offload \
             (LARP_U6_COPYBACK_OFFLOAD, default on, =0 disables)"
        );
        on
    })
}

/// `LARP_U6_TWIN_BATCH` (default on, `=0` disables): batch multi-entry depth-twin barriers
/// per title call and replace redundant GPU-wide `ACCESS_COMMON` global barriers on
/// depth-twin transitions with targeted UAV barriers.
pub(crate) fn twin_batch() -> bool {
    static ON: OnceLock<bool> = OnceLock::new();
    *ON.get_or_init(|| {
        let on = parse_default_on(std::env::var("LARP_U6_TWIN_BATCH").ok().as_deref());
        tracing::info!(
            on,
            "depth twins: batch multi-entry twin barriers and scope UAV sync \
             (LARP_U6_TWIN_BATCH, default on, =0 disables)"
        );
        on
    })
}

#[cfg(test)]
mod tests {
    use super::parse_default_on;

    #[test]
    fn r11_flags_default_on_and_parse_disable_values() {
        assert!(parse_default_on(None));
        assert!(parse_default_on(Some("")));
        assert!(parse_default_on(Some("1")));
        assert!(parse_default_on(Some("on")));
        assert!(parse_default_on(Some("true")));
        assert!(!parse_default_on(Some("0")));
        assert!(!parse_default_on(Some(" 0 ")));
        assert!(!parse_default_on(Some("off")));
        assert!(!parse_default_on(Some("FALSE")));
        assert!(!parse_default_on(Some("No")));
    }
}
