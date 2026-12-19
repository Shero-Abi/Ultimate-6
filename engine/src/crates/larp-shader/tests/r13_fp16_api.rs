//! U6 R13: Fidelity's names for the native 16-bit math switch (`set_host_native_fp16`,
//! `native_fp16_enabled`) over U6's own (`set_host_native_16bit`, `LARP_NATIVE_F16`, on by
//! default where the host supports it). A process of its own: the host setting is global.

#[test]
fn fidelitys_names_follow_the_host_and_u6s_switch() {
    let switched_off = std::env::var("LARP_NATIVE_F16").is_ok_and(|v| matches!(v.trim(), "0" | "off" | "false" | "no"));
    larp_shader::emit::set_host_native_fp16(true);
    assert!(larp_shader::emit::host_native_16bit());
    assert_eq!(larp_shader::emit::native_fp16_enabled(), !switched_off);
    larp_shader::emit::set_host_native_fp16(false);
    assert!(!larp_shader::emit::host_native_16bit());
    assert!(!larp_shader::emit::native_fp16_enabled());
    // U6's own setter and Fidelity's set the same thing.
    larp_shader::emit::set_host_native_16bit(true);
    assert_eq!(larp_shader::emit::native_fp16_enabled(), !switched_off);
}
