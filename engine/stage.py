"""Stage the official 0.6.3 runtime, the U6 R14 Native binary, and its compiled shader-replace folder.

usage: package.py <official 0.6.3 package> <new u6.exe> <shader-replace dir> <target folder>

Extends the pinned 0.6.3 / R13 Fidelity+ packaging contract for U6 R14 Native:
  - Verifies the official 0.6.3 package manifest (SHA256SUMS.txt) and launch.ps1.
  - Verifies all U6 core, 0.6.3 safety, R12 Ultra, R13 Fidelity+, and R14 Native markers in bin/larp.exe.
  - Stages the compiled shader-replace folder (including heap-2097152/ wide variants,
    sun-alpha/ and sun-4ray/ toggleable overlays with their heap-2097152/ wide variants
    and .views declarations, and .interface files, excluding .larp-build build markers)
    into bin/shader-replace/.
  - Configures bin/launch.ps1 to use bin/shader-replace automatically when present
    unless LARP_SHADER_REPLACE=off/0/none is explicitly set by the user or launcher.
  - Writes a complete U6.sha256 manifest covering every staged file.
"""
from pathlib import Path
import hashlib
import shutil
import sys

if len(sys.argv) != 5:
    raise SystemExit("usage: package.py <official 0.6.3 package> <new u6.exe> <shader-replace dir> <target folder>")

source, engine, replace_src, target = map(Path, sys.argv[1:])


def digest(p: Path) -> str:
    return hashlib.sha256(p.read_bytes()).hexdigest()


manifest = source / "SHA256SUMS.txt"
if digest(manifest) != "8dee8493620245fcd6342406e177606da60940e8d393eec415bd258cec82f114":
    raise ValueError("Expected the official larp-more-better 0.6.3 package")
verified = set()
for row in manifest.read_text().splitlines():
    sha, rel = row.split("  ", 1)
    if digest(source / rel) != sha:
        raise ValueError(rel)
    verified.add(Path(rel))
if any("shader-replace" in part for rel in verified for part in rel.parts):
    raise ValueError("unexpected shader-replace entry in the official manifest")
script = source / "bin/launch.ps1"
if digest(script) != "953b28214ea51d3bfc3f2e388774efbba3b2a1bfca4f6ecb2cee6ad2532f9e4d":
    raise ValueError("launch.ps1 is not the pinned official 0.6.3 script")

image = engine.read_bytes()
engine_sha = hashlib.sha256(image).hexdigest()
if engine_sha == "516ab4598a7ffec2cd3be7a88606a6dc07d7fd79845cc230afef5a9852207405":
    raise ValueError("upstream 0.6.3 binary from the package carries no U6 patches")
if engine_sha == "0231bf5474dac791beafc61c5573b6a63895fad5c32bd745e8c15d2fa1dd5b5f":
    raise ValueError("0.6.2-series U6 build of the R4 round, not the 0.6.3 candidate")

for key in [
    # Core U6 launcher markers
    b"LARP_U6_OVERLAY", b"LARP_U6_LMB_HUD", b"LARP_SUBRENDER_WORKERS", b"LARP_RT_OFF",
    b"LARP_U6_FG_FALLBACK", b"LARP_AUDIO_FAST", b"u6-hybrid", b"LARP_U6_AUTO_FSR",
    b"LARP_U6_MVFG_REUSE",
    # 0.6.3 safety flags
    b"LARP_HEAP_PASS_CLAIM", b"LARP_DEEP_BARRIERS", b"LARP_COPY_BATCH_BARRIERS",
    b", default off)",
    b"narrowed Enhanced Barriers sync/access scopes (Loom C51/C67B)",
    # R12 Ultra feature markers
    b"LARP_U6_R12_SHADER_OPT", b"LARP_U6_COPYBACK_OFFLOAD", b"LARP_SUBMIT_AHEAD",
    b"LARP_VRAM_ZONES", b"LARP_ULTRAWIDE", b"LARP_PHOTO_PNG",
    b"bogdy_engine_menu_open", b"bogdy_menu_hold",
    # R13 Fidelity+ feature markers
    b"LARP_RR_RAW_REFLECTIONS", b"LARP_QUAD_BRANCHES", b"LARP_RR_GBUFFER_PAIR",
    b"LARP_RR_MIN_PHASES", b"LARP_RR_SKY_HIT", b"LARP_RR_SPECULAR",
    b"LARP_RR_GUIDE_JITTER", b"LARP_WATER_FULL_RECORD", b"LARP_TREE_QUALITY_V10",
    b"LARP_RR_FIDELITY", b"LARP_RR_MIXED", b"DLSSD.ResponsivityMask",
    b"DLSSD.ScreenSpaceSubsurfaceScatteringGuide",
    b"LARP_DS_PS5_REPORT", b"ambient_lighting_quality",
    b"particle_lighting_quality", b"volumetrics_raymarch_quality",
    b"structure quality 4 gets level 3",
    # R14 Native + Complete Fidelity feature markers
    b"LARP_SHADOW_ATLAS_LINEAR", b"LARP_SUN_ALPHA_SHADOWS",
    b"sun-alpha", b"sun-4ray",
    b"LARP_DS_TOUCHPAD", b"LARP_DS_PS5_DRIVE",
    b"DualSense: PS5 drive/rumble hooks skipped",
    # R14 Ultimate (LMB v0.7.0 adapted) feature markers
    b"LARP_VRAM_TRIM", b"LARP_COMMIT_GIVE_BACK", b"LARP_PLACED_RT",
    b"LARP_RT_NVAPI_NATIVE", b"LARP_RT_NVAPI_ELIDE_COPIES",
    b"LARP_BIND_PLAN", b"LARP_PATCH_INSERTQ",
    b"LARP_BURST_DIFF", b"LARP_RUNTIME_TRUTH_DUMP",
    # U6 Overlays (F1 panel, F2 graphics overlay, U6 menu design & current logo) + U6 branding
    b"Bahnschrift SemiBold Condensed", b"EXPAND", b"HIDE", b"ultimate",
    b"look.u6.graphics", b"Ultimate 6",
]:
    if key not in image:
        raise ValueError(f"missing R14 Ultimate binary marker: {key!r}")

if not replace_src.is_dir():
    raise ValueError(f"shader-replace directory not found: {replace_src}")
root_dxils = sorted(p.name for p in replace_src.glob("*.dxil"))
wide_dir = replace_src / "heap-2097152"
wide_dxils = sorted(p.name for p in wide_dir.glob("*.dxil")) if wide_dir.is_dir() else []
if not root_dxils:
    raise ValueError("shader-replace directory contains no compiled .dxil files")
if root_dxils != wide_dxils:
    raise ValueError("shader-replace heap-2097152/ wide variants do not match root .dxil set")
if not (replace_src / "e4a9f58e3acfcf7b.compute.interface").is_file():
    raise ValueError("missing e4a9f58e3acfcf7b.compute.interface in shader-replace")

# Verify both toggleable sun-shadow overlay subfolders (20 DXIL + 20 wide DXIL + 20 .views each).
for sub in ("sun-alpha", "sun-4ray"):
    sdir = replace_src / sub
    if not sdir.is_dir():
        raise ValueError(f"missing R14 sun-shadow overlay dir: {sdir}")
    s_dxils = sorted(p.name for p in sdir.glob("*.dxil"))
    s_wide = sorted(p.name for p in (sdir / "heap-2097152").glob("*.dxil")) if (sdir / "heap-2097152").is_dir() else []
    s_views = sorted(p.name for p in sdir.glob("*.views"))
    if len(s_dxils) != 20 or s_dxils != s_wide:
        raise ValueError(f"{sub}: expected 20 matching 1M/2M .dxil files (got {len(s_dxils)}/{len(s_wide)})")
    if len(s_views) != 20:
        raise ValueError(f"{sub}: expected 20 .views files (got {len(s_views)})")

target.mkdir()
for name in ["LICENSE", "LICENSE.txt", "THIRD-PARTY.txt", "THIRD-PARTY.md", "THIRD-PARTY-launcher.txt", "options.ini", "bindings.ini"]:
    if Path(name) not in verified:
        raise ValueError(name)
    shutil.copy2(source / name, target / name)

for rel in sorted(verified):
    if rel.parts[0] != "bin" or rel.match("larp*.exe"):
        continue
    (target / rel).parent.mkdir(parents=True, exist_ok=True)
    shutil.copy2(source / rel, target / rel)
shutil.copy2(engine, target / "bin/u6.exe")

replace_dst = target / "bin/shader-replace"
replace_dst.mkdir(parents=True)
for item in sorted(replace_src.rglob("*")):
    if not item.is_file():
        continue
    if item.name == ".larp-build" or ".larp-build" in item.parts:
        continue
    if item.suffix not in (".dxil", ".interface", ".views"):
        continue
    rel = item.relative_to(replace_src)
    (replace_dst / rel).parent.mkdir(parents=True, exist_ok=True)
    shutil.copy2(item, replace_dst / rel)

if not (target / "bin/version.json").exists():
    raise ValueError("version.json")

text = script.read_text(encoding="utf-8-sig")


def replace(old: str, new: str) -> None:
    global text
    if text.count(old) != 1:
        raise ValueError(old)
    text = text.replace(old, new)


replace(
    "$exe = Join-Path $bin (@{ release = 'larp.exe'; bench = 'larp-bench.exe'; diag = 'larp-diag.exe' }[$Build])",
    "$exe = Join-Path $bin (@{ release = 'u6.exe'; bench = 'larp-bench.exe'; diag = 'larp-diag.exe' }[$Build])",
)
replace(
    "$v3Exe = Join-Path $BinDir 'larp.exe'",
    "$v3Exe = Join-Path $BinDir 'u6.exe'",
)
replace(
    "$v3 = Join-Path $BinDir 'larp.exe'",
    "$v3 = Join-Path $BinDir 'u6.exe'",
)
replace(
    "CPU auto-select: LARP_CPU_VARIANT=x86-64-v3 -> using universal x86-64-v3 bin\\larp.exe",
    "CPU auto-select: LARP_CPU_VARIANT=x86-64-v3 -> using universal x86-64-v3 bin\\u6.exe",
)
replace("[switch]$Intro,", "[switch]$CheckU6,\n    [switch]$Intro,")
replace("$logs = Join-Path $here 'logs'", "$logs = Join-Path $here 'logs'\nif ($CheckU6) { $logs = Join-Path $logs 'plan-check' }")
replace("if (-not $held) {", "if (-not $held -and !$CheckU6) {")
replace("$gameFile = Join-Path $here 'game-dir.txt'", "$gameFile = Join-Path $DataRoot 'game-dir.txt'")
replace("[ValidateSet('', 'High End PC'", "[ValidateSet('', 'Default', 'High End PC'")
replace("if ($startupProfile.ClearAuto -and", "if (!$tool -and $startupProfile.ClearAuto -and")
replace("Write-GameSettings $gameIniPath $profGame", "# U6 owns game settings. Never overwrite F10 or Quick Start edits here.")
replace("if ($Profile) {\n    $appliedProf =", """if ($Profile) {
    if (!(Test-Path -LiteralPath (Resolve-PresetFile $bin $here $Profile))) { throw 'LMB preset missing' }
    $appliedProf =""")
replace("# Intel XeSS frame generation:", """# U6: apply options in memory, without editing the upstream INI or the game profile.
if (!$tool) { throw 'Start this engine from Ultimate 6.' }
$opt['stream_budget'] = $env:U6_STREAM_BUDGET
$opt['card_budget'] = $env:U6_CARD_BUDGET
# A legacy options.ini must never override an explicit U6/F2 output.
$opt['resolution'] = if ($env:U6_PROFILE_MONITOR -eq '1' -and $Profile -eq 'Default') { 'monitor' } else { 'default' }
if ($Intro) { $opt['movies'] = 'off' }
# Intel XeSS frame generation:""")
replace("if ($resolution -in $listed) {", "if ($resolution -in $listed -and !$CheckU6) {")
# U6 R14 Native ships verified replacement DXILs under bin/shader-replace.
# Use them by default unless LARP_SHADER_REPLACE=0|off|none is explicitly set.
replace("""if (-not $env:LARP_SHADER_REPLACE) {
    $srBin = Join-Path $bin 'shader-replace'
    if ($opt['shadow_forms'] -eq 'alt') {
        $altSet = Join-Path $PSScriptRoot 'shader-replace-alt'
        if (Test-Path -LiteralPath $altSet) { $env:LARP_SHADER_REPLACE = $altSet } else { Write-Warning "shadow_forms = alt: no $altSet; translated shaders are used"; $env:LARP_SHADER_REPLACE = 'off' }
    } elseif ($opt['shader_replace'] -eq 'on' -and (Test-Path -LiteralPath $srBin)) {
        $env:LARP_SHADER_REPLACE = $srBin
    } elseif ($opt['shader_replace'] -eq 'auto' -and (Get-ChildItem -LiteralPath $srBin -Filter '*.dxil' -File -ErrorAction SilentlyContinue | Select-Object -First 1)) {
        $env:LARP_SHADER_REPLACE = $srBin
    } else {
        $env:LARP_SHADER_REPLACE = 'off'
    }
}""", """# U6 R14 Native: use the packaged bin/shader-replace set unless explicitly disabled.
if (-not $env:LARP_SHADER_REPLACE) {
    $srBin = Join-Path $bin 'shader-replace'
    if (Get-ChildItem -LiteralPath $srBin -Filter '*.dxil' -File -ErrorAction SilentlyContinue | Select-Object -First 1) {
        $env:LARP_SHADER_REPLACE = $srBin
    } else {
        $env:LARP_SHADER_REPLACE = 'off'
    }
}""")
replace("if ($ToolEnv) {", """# Recover the launcher values after upstream has filtered LARP_*.
# The bundled options always export 32, even with no probe override.
# Let the engine select its stock Q3 row. Explicit plan and tool values win below.
if ($env:U6_PLAN_LARP_RT_GI_ULTRA -eq '1' -and $env:U6_PLAN_LARP_RT_ULTRA -eq 'off' -and
    $env:LARP_RT_Q3_PROBES -eq '32') {
    $env:LARP_RT_Q3_PROBES = $null
}
foreach ($entry in Get-ChildItem env:U6_PLAN_*) {
    $key = $entry.Name.Substring(8)
    if ($key -cnotmatch '^LARP_[A-Z_0-9]+$') { throw 'Invalid U6 setting' }
    Set-Item -LiteralPath "env:$key" $entry.Value
    [void]$environmentOverrides.Add($key)
}
if ($ToolEnv) {""")
replace("Set-EnvIni (Join-Path $here 'env.ini') $environmentOverrides", "# U6 owns the environment. Never inherit a diagnostic script from env.ini.")
replace('Write-Host "game: $title, as an Xbox Series', """if ($env:LARP_INPUT_SCRIPT -or (Get-ChildItem env:LARP_BENCH_*)) { throw 'Unexpected benchmark settings in Play' }
Write-Host "U6 R14 Ultimate  F1=$env:LARP_U6_OVERLAY  corner=$env:LARP_PANEL_CORNER  scale=$env:LARP_PANEL_SCALE  threads=$env:LARP_SUBRENDER_WORKERS  LPT=$env:LARP_SUBRENDER_LPT"
if ($CheckU6) {
    $expectedSr = Join-Path $bin 'shader-replace'
    $srOk = ($env:LARP_SHADER_REPLACE -eq $expectedSr) -or ($env:LARP_SHADER_REPLACE -eq 'off')
    if (!$env:LARP_U6_OVERLAY -or $env:LARP_U6_LMB_HUD -ne 'off' -or $env:LARP_PERF_OVERLAY -ne '0' -or
        !$srOk -or $env:LARP_U6_SHADER_DIR -or
        $env:LARP_DATA_DIR -ne (Join-Path $DataRoot 'data') -or
        $env:LARP_CACHE_DIR -ne (Join-Path $here 'cache-v06') -or
        $env:LARP_HEAP_PASS_CLAIM -ne '0' -or $env:LARP_DEEP_BARRIERS -ne '0' -or
        $env:LARP_COPY_BATCH_BARRIERS -ne '0' -or
        $exe -ne (Join-Path $bin 'u6.exe')) { throw 'Invalid U6 launch plan' }
    $fgCheck = Get-GameFrameGenSettings $gameIniPath
    Write-Host "U6 profile=$Profile generator=$($fgCheck.FrameGenerator) multiplier=$($fgCheck.FrameGeneration) rate=$env:LARP_FRAME_RATE model=$env:LARP_DLSS_PRESET rtOff=$env:LARP_RT_OFF fallback=$env:LARP_U6_FG_FALLBACK autoFSR=$env:LARP_U6_AUTO_FSR audioFast=$env:LARP_AUDIO_FAST fgBackend=$env:LARP_FG_BACKEND cap=$env:LARP_FRAME_CAP shaderReplace=$env:LARP_SHADER_REPLACE safety=off"
    Write-Host "U6 check OK $exe $args_"
    exit 0
}
Write-Host "game: $title, as an Xbox Series""")

if text.count("U6_SHADER_DIR") != 1 or "$env:LARP_U6_SHADER_DIR" not in text:
    raise ValueError("U6 shader override")
if text.count("    LARP_DEEP_BARRIERS = '0'") != 1:
    raise ValueError("runtime defaults")

(target / "bin/launch.ps1").write_text(text, encoding="utf-8-sig", newline="\r\n")
with (target / "U6.sha256").open("w", encoding="ascii", newline="\n") as out:
    for path in sorted(target.rglob("*")):
        if path.is_file() and path.name != "U6.sha256":
            out.write(f"{digest(path)}  {path.relative_to(target).as_posix()}\n")
