// Shared by the Windows build and the portable runtime fallback.
const SOURCE: &str = include_str!("mvfg.hlsl");
pub const RESOLVE: usize = 5;
pub const PASSES: usize = 8;

pub fn pass_source(index: usize) -> String {
    match index {
        PASSES => format!("#define PASS {RESOLVE}\n#define U6_SDR_RESOLVE 1\n{SOURCE}"),
        _ => format!("#define PASS {index}\n{SOURCE}"),
    }
}
