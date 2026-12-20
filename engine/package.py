"""Package Ultimate 6 1.0.8: verify all 1.0.8 markers, strip 8 legacy LMB GUI scripts, and write verified 309-entry U6.sha256."""
from pathlib import Path
import hashlib
import subprocess
import sys

REQUIRED_MARKERS = (
    b"LARP_SHADER_REVERT",
    b"LARP_DIRECT_CONSTANTS",
    b"LARP_USER_LIST_WORDS",
    b"LARP_OBJECT_DIRECT",
    b"LARP_GFX_SMALL_ROOT",
    b"LARP_NARROW_RESTORE",
    b"LARP_CARD_COPY_BARRIERS",
    b"LARP_HEAP_COPY_COMPACT",
    b"LARP_RT_SITE_HEAP_STRUCTURES",
    b"LARP_PRECOMPILE_ZERO_COPY",
    b"LARP_PRECOMPILE_DEDUP",
    b"LARP_PRECOMPILE_HEAVIEST",
    b"LARP_SUN_ALPHA_SHADOWS",
    b"look.u6.graphics",
    b"nvapi_op98_active",
    b"aniso16_abi01_fix",
    b"dlss_jitter_floor16",
    b"dlss_pause_reset",
    b"fg_gap_reset",
    b"precompile: translating ",
    # 1.0.3 (Vodka v0.8.1 port)
    b"LARP_REFLEX_CPU_SLEEP",
    b"LARP_SUBRENDER_FAST_POP",
    b"LARP_LIGHTING_3WAY_SYNC",
    b"LARP_SUN_TILE_PACK",
    # 1.0.4 (Deep GPU/Shader Opts + Quality)
    b"LARP_U6_MVFG_SHARP",
    b"LARP_U6_MVFG_QUALITY",
    b"LARP_RR_ROUGH_MAX",
    b"LARP_GFX_ULDC_PS_S2_CAP",
    b"LARP_W4_CLIFF_ARCH",
    b"shader_replace_space2",
    b"LARP_RT_GI_ULTRA",
    b"LARP_RT_ULTRA",
    b"LARP_U6_SDR_DITHER",
    b"full-resolution reflection targets are allocated at startup",
    b"available levels",
    b"LARP_RR_FULL_RES",
    b"u6_console_profile",
    b"internal_resolution",
    b"LARP_RENDER_SIZE_DIAG",
    b"LARP_RR_FIDELITY",
    b"LARP_RR_MIXED",
    b"DLSSD.ResponsivityMask",
    b"DLSSD.ScreenSpaceSubsurfaceScatteringGuide",
    b"ray-traced shadows allocate their pools at startup",
)

FORBIDDEN_MARKERS = (
    b"show_at_top",
    b"LARP_U6_COPY_SCATTER",
    b"LARP_U6_ZERO_MEMO",
    b"LARP_U6_TWIN_ELIDE",
    b"LARP_U6_MVFG_ASYNC",
    b"LARP_LOCAL_WAVE_BODY",
    b"LARP_U6_ALIGNED_PROMO_EXT",
    b"LARP_U6_LOAD_VEC_CLAMPED",
)

LEGACY_GUI_SCRIPTS = (
    "bin/launcher.ps1",
    "bin/saves.ps1",
    "bin/buildview.ps1",
    "bin/hdrshots.ps1",
    "bin/display.ps1",
    "bin/dlssversions.ps1",
    "bin/updater.ps1",
    "bin/configure.ps1",
)


def digest(p: Path) -> str:
    return hashlib.sha256(p.read_bytes()).hexdigest()


def verify_manifest(root: Path) -> dict[str, str]:
    entries: dict[str, str] = {}
    for line in (root / "U6.sha256").read_text("ascii").splitlines():
        sha, rel = line.split("  ", 1)
        file = (root / rel).resolve()
        file.relative_to(root.resolve())
        actual = digest(file)
        if rel in entries or actual != sha:
            raise ValueError(f"Invalid manifest entry {rel}")
        entries[rel] = sha
    return entries


def package(official: Path, binary: Path, replacements: Path, target: Path) -> None:
    image = binary.read_bytes()
    missing = [m.decode("ascii") for m in REQUIRED_MARKERS if m not in image]
    if missing:
        raise ValueError(f"Binary is missing Ultimate 6 1.0.8 markers: {missing}")
    present = [m.decode("ascii") for m in FORBIDDEN_MARKERS if m in image]
    if present:
        raise ValueError(f"Binary still contains removed dead-code markers: {present}")

    expected = {stem + ".compute.aligned.dxil" for stem in
                ("2dc364df5d3278b8", "940c2635dc1312f4", "f0c91b4d2578f5bf")}
    for folder in (replacements, replacements / "heap-2097152"):
        if {p.name for p in folder.glob("*.aligned.dxil")} != expected:
            raise ValueError(f"Incomplete 1.0.8 aligned shader set in {folder}")
    local = ("002e93a6cc2aa355", "0e64f14fae060d04", "96ccb14ef981fd85",
             "07c93bfb77fecebb", "dbdbf36298727135")
    for stem in (*local, "4e816e1ef600ddcf", "b1eb5db361c10621", "c07823591d4c66c0"):
        key = stem + ".compute."
        for folder in (replacements, replacements / "heap-2097152"):
            if not (folder / (key + "dxil")).is_file():
                raise ValueError(f"Missing local shadow program {stem} in {folder}")
        if stem in local or stem == "4e816e1ef600ddcf":
            views = (replacements / (key + "views")).read_text("utf8").splitlines()
            if "0 1 24" not in views:
                raise ValueError(f"Incomplete local shadow views for {stem}")
            if stem in local and ("heap" not in views or not (replacements / (key + "interface")).is_file()):
                raise ValueError(f"Incomplete local shadow interface for {stem}")
    # Standalone launch.ps1 still consumes the original PS5 Pro.ini.
    # Both U6 desktop editions and in-game F2 use console_profiles.tsv.
    parent = Path(__file__).with_name("stage.py")
    subprocess.run([sys.executable, "-I", str(parent), str(official), str(binary), str(replacements), str(target)], check=True)

    # Strip the 8 legacy LMB PowerShell WinForms GUI scripts (unused by U6 Launcher and launch.ps1).
    removed = 0
    for rel in LEGACY_GUI_SCRIPTS:
        p = target / rel
        if p.is_file():
            p.unlink()
            removed += 1
    if removed != len(LEGACY_GUI_SCRIPTS):
        raise ValueError(f"Expected to strip {len(LEGACY_GUI_SCRIPTS)} legacy GUI scripts, stripped {removed}")

    # Change only the staged templates. Existing users retain their overrides.
    presets = target / "bin/presets/launcher"
    for profile in ("Default", "PS5 Pro", "High End PC"):
        path = presets / (profile + ".ini")
        raw = path.read_bytes()
        model = b"k" if profile != "High End PC" else b"m"
        if raw.count(b"launcher.dlss_preset = " + model) != 1 or raw.count(b"launcher.rt_ultra = off") != 1:
            raise ValueError(f"Unexpected preset baseline for {profile}")
        nl = b"\r\n" if b"\r\n" in raw else b"\n"
        sun = b"4ray" if profile == "High End PC" else b"off"
        raw = raw.replace(b"launcher.dlss_preset = " + model, b"launcher.dlss_preset = m")
        path.write_bytes(raw.replace(b"launcher.rt_ultra = off",
                         b"launcher.rt_ultra = off" + nl + b"launcher.sun_alpha_shadows = " + sun))
    # Rewrite U6.sha256 cleanly covering the exact 309 staged files.
    with (target / "U6.sha256").open("w", encoding="ascii", newline="\n") as out:
        for path in sorted(target.rglob("*")):
            if path.is_file() and path.name != "U6.sha256":
                out.write(f"{digest(path)}  {path.relative_to(target).as_posix()}\n")

    staged = verify_manifest(target)
    if len(staged) != 309 or "bin/u6.exe" not in staged or "bin/larp.exe" in staged:
        raise ValueError(f"Unexpected Ultimate 6 1.0.8 payload layout ({len(staged)} entries)")
    for rel in LEGACY_GUI_SCRIPTS:
        if rel in staged:
            raise ValueError(f"Legacy GUI script still present in manifest: {rel}")
    print(f"Verified Ultimate 6 1.0.8 package ({len(staged)}/309 entries), bin/u6.exe={staged['bin/u6.exe']}")


if __name__ == "__main__":
    if len(sys.argv) != 5:
        raise SystemExit("usage: package.py <official-063> <u6.exe> <shader-replace> <new-output-dir>")
    package(*map(Path, sys.argv[1:]))
