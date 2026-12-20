"""Build the two Windows x64 distributions from local inputs, without a network restore."""
import argparse
import hashlib
import io
import re
import shutil
import os
import subprocess
import zipfile
from pathlib import Path
from xml.etree import ElementTree

ROOT = Path(__file__).resolve().parents[1]
PROJECT = ROOT / "launcher" / "Ultimate6.csproj"
VERSION = ElementTree.parse(PROJECT).findtext(".//Version")
ENGINE = "1.0.4"
SDK = "10.0.203"
ARCHIVE = "6dc06c3a24e532836e6f1c2611c4bf770452075c1688e7b0db10efe6833ca384"
MARKER = "207516e1646463c7169da6779b77c86d409e4e7d401169a64b6460a54a1ea9b7"
SCRIPTS = {"bin/launch.ps1", "bin/gamesettings.ps1", "bin/setup.ps1", "bin/tracks.ps1"}


def digest(data):
    return hashlib.sha256(data).hexdigest()


def checked(data, expected, name):
    if digest(data) != expected:
        raise ValueError(f"{name} checksum mismatch")
    return data


def inputs(args):
    if args.release:
        marker = checked((args.release / "engine.json").read_bytes(), MARKER, "engine.json")
        data = b"".join((args.release / f"Ultimate6-Engine-{ENGINE}.zip.{n:03}").read_bytes()
                        for n in range(1, 5))
        with zipfile.ZipFile(io.BytesIO(checked(data, ARCHIVE, "engine archive"))) as z:
            files = {name: z.read(name) for name in z.namelist()}
            if len(files) != len(z.infolist()):
                raise ValueError("Duplicate engine entry")
    elif args.online_zip:
        # A mirror-independent rebuild can take only the verified engine from an Online package.
        # Never extract or execute the supplied launcher.
        folder = "engines/Ultimate 6/"
        with zipfile.ZipFile(args.online_zip) as z:
            marker = checked(z.read(folder + "engine.json"), MARKER, "engine.json")
            manifest = checked(z.read(folder + "U6.sha256"),
                               "9b0b7000348c33b71235a247d1bd1c6e2c8b58ed71e7d383fcd2e0d3eeee1a2d", "U6.sha256")
            files = {"U6.sha256": manifest}
            for line in manifest.decode("ascii").splitlines():
                name = line[66:]
                files[name] = z.read(folder + name)
    else:
        # Only accept a locally built, explicitly supplied engine in this mode.
        marker = None
        files = {p.relative_to(args.engine_dir).as_posix(): p.read_bytes()
                 for p in args.engine_dir.rglob("*") if p.is_file()}
    manifest = files.pop("U6.sha256")
    names = set()
    for line in manifest.decode("ascii").splitlines():
        checksum, name = line.split("  ", 1)
        if ("\\" in name or ":" in name or name.lower() in names or
                any(not part or part.endswith((".", " ")) for part in name.split("/"))):
            raise ValueError(f"Invalid manifest path {name}")
        names.add(name.lower())
        checked(files[name], checksum, name)
    # Published 1.0.4 inputs stay pinned above. A local 1.0.5 build also has
    # three aligned compute shaders in each of the two heap layouts.
    current = not marker and digest(manifest) == "d60b030aea4c8d7b61901366e32288d3701bad913b7ef82a696f08c3a9fc3322"
    expected = 280 if marker else 309 if current else 286
    if len(files) != expected or len(names) != len(files) or not SCRIPTS.issubset(files) or "bin/u6.exe" not in files:
        raise ValueError(f"Expected the clean {expected}-file engine from engine/package.py")
    if not marker:
        aligned = {f"bin/shader-replace/{folder}{stem}.compute.aligned.dxil"
                   for folder in ("", "heap-2097152/")
                   for stem in ("2dc364df5d3278b8", "940c2635dc1312f4", "f0c91b4d2578f5bf")}
        if {name for name in files if name.endswith(".aligned.dxil")} != aligned:
            raise ValueError("Missing or unexpected local 1.0.5 aligned shaders")
    return files, manifest, marker


def offline(files):
    # Only keep the PowerShell entry point and the three scripts it sources.
    result = {k: v for k, v in files.items() if not k.lower().endswith(".ps1") or k in SCRIPTS}
    expected_script = ("9372da973bbd649557624fe130f297d83bcaf575e26cd97eb1829d26ac09d2e0" if len(files) == 309
                       else "642d1669aecebccbec2ef7aaa3a66170fc91e44af18e98dc71fe964131c2747b")
    script = checked(result["bin/launch.ps1"], expected_script, "launch.ps1")
    local = b"""# Offline edition. Only use Intel libraries already available locally.
$xess = $false
if ($opt['xess_fg'] -ne 'off') {
    $dir = Join-Path $bin 'xess'
    $xess = (Test-Path -LiteralPath (Join-Path $dir 'libxess_fg.dll') -PathType Leaf) -and
            (Test-Path -LiteralPath (Join-Path $dir 'libxell.dll') -PathType Leaf)
    if (-not $xess) { Write-Warning 'XeSS FG unavailable offline. Using the local frame generator.' }
}

"""
    result["bin/launch.ps1"] = (script[:script.index(b"# Intel XeSS frame generation:")] + local +
                                script[script.index(b'# The output size. "monitor"'):])
    setup = checked(result["bin/setup.ps1"],
                    "18f85345b61e01c6bb1d33985c81e027483a981a298db8463871271711fbe71e", "setup.ps1")
    setup = setup[:setup.index(b"#   Get-Streamline ")] + setup[setup.index(b"#   Set-ShaderHeap "):]
    setup = re.sub(rb"(?m)^\$StreamlineUrl = .*\n", b"", setup)
    result["bin/setup.ps1"] = setup[:setup.index(b"function Get-Streamline(")] + setup[setup.index(b"# Read memory in the background."):]
    for name in SCRIPTS:
        if re.search(rb"https?://|Invoke-(WebRequest|RestMethod)|WebClient|HttpClient|Start-BitsTransfer",
                     result[name], re.I):
            raise ValueError(f"Unexpected network dependency in {name}")
    manifest = "".join(f"{digest(result[name])}  {name}\n" for name in sorted(result)).encode("ascii")
    return result, manifest


def archive(path, files):
    with zipfile.ZipFile(path, "x") as z:
        for name in sorted(files):
            entry = zipfile.ZipInfo(name, (1980, 1, 1, 0, 0, 0))
            entry.create_system = 3
            entry.external_attr = 0o100644 << 16
            z.writestr(entry, files[name], compress_type=zipfile.ZIP_DEFLATED, compresslevel=6)


def publish(work, edition, manifest, signing):
    target = work / edition
    # Roslyn file-local generated types include a digest of their source path.
    # Map both the project and intermediate roots, including referenced projects.
    props = [f"-p:Edition={edition}", "-p:IncludeSourceRevisionInInformationalVersion=false",
             "-p:EnableSourceControlManagerQueries=false",
             f"-p:PathMap={ROOT}=/_/src%2C{target}=/_/out"]
    if edition == "Offline":
        props.append(f"-p:OfflineManifestSha256={digest(manifest)}")
    subprocess.run(["dotnet", "publish", str(PROJECT), "-c", "Release", "-r", "win-x64",
                    "-p:PublishSelfContained=false", "-p:SelfContained=false", "-p:PublishSingleFile=true", "-p:DebugType=None",
                    "-p:DebugSymbols=false", "-p:EnableSingleFileAnalyzer=false",
                    "-warnaserror", "-m:1", "--source", str(work / "empty-feed"),
                    "--artifacts-path", str(target / "obj"), "-o", str(target / "app"), *props],
                   check=True, cwd=ROOT)
    app = target / "app/Ultimate6.exe"
    if list(app.parent.iterdir()) != [app]:
        raise ValueError(f"Unexpected dependencies in {app.parent}")
    if signing:
        # Keep the byte-reproducible intermediate separate from the timestamped distribution.
        unsigned = target / "unsigned"
        unsigned.mkdir()
        shutil.copyfile(app, unsigned / app.name)
        tool, thumbprint, timestamp = signing
        powershell = Path(os.environ["SystemRoot"]) / "System32/WindowsPowerShell/v1.0/powershell.exe"
        subprocess.run([str(powershell), "-NoProfile", "-NonInteractive", "-File", str(ROOT / "tools/Sign-Launcher.ps1"),
                        "-Launcher", str(app), "-SignTool", tool, "-Thumbprint", thumbprint,
                        "-TimestampUrl", timestamp], check=True, cwd=ROOT)
    return app.read_bytes()


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    source = parser.add_mutually_exclusive_group(required=True)
    source.add_argument("--release", type=Path, help="directory with engine.json and the four release parts")
    source.add_argument("--online-zip", type=Path, help="reuse the pinned engine from an Online ZIP")
    source.add_argument("--engine-dir", type=Path, help="fresh output of engine/package.py (local, unsigned)")
    parser.add_argument("--out", type=Path, required=True, help="new directory outside the source tree")
    parser.add_argument("--sign", nargs=3, metavar=("SIGNTOOL", "THUMBPRINT", "HTTPS_TIMESTAMP_URL"),
                        help="opt in to Windows code signing and RFC 3161 timestamping before packaging")
    args = parser.parse_args()
    os.environ["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1"
    os.environ["DOTNET_CLI_WORKLOAD_UPDATE_NOTIFY_DISABLE"] = "1"
    work = args.out.resolve()
    if work.is_relative_to(ROOT) or work.exists():
        parser.error("--out must be a new directory outside the source tree")
    if subprocess.check_output(["dotnet", "--version"], cwd=ROOT, text=True).strip() != SDK:
        parser.error(f"Use .NET SDK {SDK}")
    art = PROJECT.parent / "Art"
    fonts = re.findall(r"^Get-LauncherFont '\S+' '([^']+)' '([A-F0-9]{64})'",
                       (PROJECT.parent / "Get-Fonts.ps1").read_text("utf8"), re.M)
    if len(fonts) != 2 or {p.name for p in (art / "Fonts").glob("*.ttf")} != {n for n, _ in fonts}:
        parser.error("Supply both pinned fonts using launcher/Get-Fonts.ps1")
    for name, checksum in fonts:
        checked((art / "Fonts" / name).read_bytes(), checksum.lower(), name)
    if any((folder / "SettingsReference.png").exists() for folder in (art, ROOT / "target/launcher-art")):
        parser.error("Use a clean checkout without local artwork overrides")
    original, official, marker = inputs(args)
    reduced, local = offline(original)
    (work / "empty-feed").mkdir(parents=True)
    checksums = []
    for edition, files, manifest in (("Offline", reduced, local), ("Online", original, official)):
        exe = publish(work, edition, manifest, args.sign)
        if edition == "Offline" and marker:
            archive(work / edition / f"Ultimate6-Engine-Offline-{ENGINE}.zip", {**files, "U6.sha256": manifest})
        label = "Release" if marker else "Local"
        version = ENGINE if marker else "1.0.8" if len(files) == 309 else "1.0.5"
        info = (f"Ultimate 6 | {version} (Launcher {VERSION})\r\nLauncher    Ultimate6.exe\r\n"
                f"SHA-256     {digest(exe)}\r\nEdition     {edition} · {label}\r\n")
        payload = {"Ultimate6-Setup.exe": exe, "BUILD.txt": info.encode("utf-8-sig")}
        prefix = "engines/Ultimate 6/"
        payload.update({prefix + k: v for k, v in files.items()})
        payload[prefix + "U6.sha256"] = manifest
        if edition == "Online" and marker:
            payload[prefix + "engine.json"] = marker
        suffix = "" if marker else "-Local"
        path = work / f"Ultimate6-{VERSION}-{edition}{suffix}.zip"
        archive(path, payload)
        checksums.append(f"{digest(path.read_bytes())}  {path.name}\n")
        print(f"{edition} EXE {digest(exe)} | manifest {digest(manifest)} | {len(files)} engine files")
    (work / "SHA256SUMS.txt").write_bytes("".join(checksums).encode("ascii"))
    print("".join(checksums), end="")


if __name__ == "__main__":
    main()
