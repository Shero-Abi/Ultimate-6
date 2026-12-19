"""Reconstruct the Ultimate 6 engine from the pinned upstream source archive."""
import base64
import hashlib
import json
import os
from pathlib import Path
import subprocess
import sys
import xml.etree.ElementTree as ET
import zipfile

HERE = Path(__file__).resolve().parent
BASE = "b3677de03f59d917c4c4884f74d8260b9e7e905ec771991f27c27d5db62074a0"


PATCHES = (
    "changes.patch",
    "changes-gpu.patch",
    "changes-hle.patch",
    "changes-memory.patch",
    "changes-pipeline.patch",
    "changes-rendering.patch",
    "changes-resources.patch",
    "changes-shader.patch",
    "canon.patch",
    "vodka.patch",
    "vodka-gpu.patch",
    "u6-104.patch",
    "u6-104-draw.patch",
    "u6-104-host.patch",
    "u6-104-shader.patch",
)


WINDOWS_TEST_HASHES = {
    "crates/larp-gpu/src/pipeline.rs": "8f6677b639f2a0c04b0d4027a08fd1b5001e4067503a1a788a404718ce3a80f4",
    "crates/larp-gpu/src/pipeline/make.rs": "3886ecdfceb47b5bac06bdc9f6781fc984ad4bfc0057028a62991a9af2d2d269",
    "crates/larp-gpu/src/texture.rs": "ad30e25d428616a3a22149fae10a1bfaf1e759f44a7920d78226eaf87710941a",
    "crates/larp-pipeline/src/packfile.rs": "e5495e873e088cf90bb6075a758acb57560319d58d5eb05b42352af35e053df5",
}


def inside(root: Path, name: str) -> Path:
    path = (root / name).resolve()
    path.relative_to(root)
    return path


def prepare(archive: Path, output: Path, *, windows_tests: bool = False) -> Path:
    if hashlib.sha256(archive.read_bytes()).hexdigest() != BASE:
        raise ValueError("Expected the original LMB v0.6.3 source ZIP")
    if output.exists() and (not output.is_dir() or any(output.iterdir())):
        raise ValueError("Choose a new or empty output directory")
    with zipfile.ZipFile(archive) as source:
        # This upstream pass has been retired along with its call sites.
        retired = "larp-more-better/crates/larp-shader/src/emit/bitcode/lds_preload.rs"
        source.extractall(output, members=(item for item in source.infolist() if item.filename != retired))
    root = output.resolve() / "larp-more-better"
    manifest = json.loads((HERE / "manifest.json").read_text("utf8"))
    for name, info in manifest.items():
        path = inside(root, name)
        if "asset" in info:
            path.parent.mkdir(parents=True, exist_ok=True)
            if name == "apps/larp/u6.ico":
                artwork = ET.parse(inside(HERE.parent, info["asset"]))
                data = base64.b64decode(artwork.findtext("./data[@name='U6.ico']/value") or "")
            else:
                data = inside(HERE.parent, info["asset"]).read_bytes()
        else:
            data = path.read_bytes()
        path.write_bytes(data if path.suffix == ".ico" else data.replace(b"\r\n", b"\n"))

    # Apply only inside the extracted tree, even when output is under a Git checkout.
    env = {k: v for k, v in os.environ.items() if not k.startswith("GIT_")}
    env.update(GIT_CONFIG_GLOBAL=os.devnull, GIT_CONFIG_NOSYSTEM="1", GIT_CEILING_DIRECTORIES=str(root.parent))
    patches = PATCHES
    if windows_tests:
        patches += ("windows-tests.patch",)
        for name, digest in WINDOWS_TEST_HASHES.items():
            manifest[name]["sha256"] = digest
    for patch in patches:
        subprocess.run(["git", "-c", "core.autocrlf=false", "apply", "--whitespace=nowarn", "-"],
                       cwd=root, env=env, input=(HERE / patch).read_bytes(), check=True)
    for name, info in manifest.items():
        path = inside(root, name)
        data = path.read_bytes()
        if info.get("crlf"):
            data = data.replace(b"\n", b"\r\n")
            path.write_bytes(data)
        if hashlib.sha256(data).hexdigest() != info["sha256"]:
            raise ValueError(f"Unexpected result for {name}")
    return root


if __name__ == "__main__":
    import argparse
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("archive", type=Path)
    parser.add_argument("output", type=Path)
    parser.add_argument("--windows-tests", action="store_true", help="use the Windows regression fixtures")
    args = parser.parse_args()
    print(prepare(args.archive, args.output, windows_tests=args.windows_tests))
