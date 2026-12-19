"""Package Ultimate 6 1.0.2 and verify all 288 entries and the 1.0.1 binary markers."""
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
)

FORBIDDEN_MARKERS = (
    b"show_at_top",
)


def verify_manifest(root: Path) -> dict[str, str]:
    entries: dict[str, str] = {}
    for line in (root / "U6.sha256").read_text("ascii").splitlines():
        sha, rel = line.split("  ", 1)
        file = (root / rel).resolve()
        file.relative_to(root.resolve())
        actual = hashlib.sha256(file.read_bytes()).hexdigest()
        if rel in entries or actual != sha:
            raise ValueError(f"Invalid manifest entry {rel}")
        entries[rel] = sha
    return entries


def package(official: Path, binary: Path, replacements: Path, target: Path) -> None:
    image = binary.read_bytes()
    missing = [m.decode("ascii") for m in REQUIRED_MARKERS if m not in image]
    if missing:
        raise ValueError(f"Binary is missing Ultimate 6 1.0.1 markers: {missing}")
    present = [m.decode("ascii") for m in FORBIDDEN_MARKERS if m in image]
    if present:
        raise ValueError(f"Binary still contains removed legacy markers: {present}")
    parent = Path(__file__).with_name("stage.py")
    subprocess.run([sys.executable, "-I", str(parent), str(official), str(binary), str(replacements), str(target)], check=True)
    staged = verify_manifest(target)
    if len(staged) != 288 or "bin/u6.exe" not in staged or "bin/larp.exe" in staged:
        raise ValueError(f"Unexpected Ultimate 6 1.0.2 payload layout ({len(staged)} entries)")
    print(f"Verified Ultimate 6 1.0.2 package ({len(staged)}/288 entries), bin/u6.exe={staged['bin/u6.exe']}")


if __name__ == "__main__":
    if len(sys.argv) != 5:
        raise SystemExit("usage: package.py <official-063> <u6.exe> <shader-replace> <new-output-dir>")
    package(*map(Path, sys.argv[1:]))
