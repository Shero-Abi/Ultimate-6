<p align="center">
  <img src="launcher/Art/ultimate6-wordmark.svg" alt="Ultimate 6" width="460">
</p>

<p align="center">
  <strong>Windows x64 &nbsp;·&nbsp; Engine 1.0.1 &nbsp;·&nbsp; Launcher 1.8.11 &nbsp;·&nbsp; Multiplayer Beta</strong>
</p>

<p align="center">
  <a href="https://fluxer.gg/KA6elvk3"><strong>Join us on Fluxer</strong></a>
  &nbsp;&nbsp; · &nbsp;&nbsp;
  <a href="https://ko-fi.com/sm401064"><strong>Support on Ko-fi</strong></a>
  &nbsp;&nbsp; · &nbsp;&nbsp;
  <a href="https://github.com/Shero-Abi/Ultimate-6/releases">GitHub releases</a>
  &nbsp;&nbsp; · &nbsp;&nbsp;
  <a href="https://git.gtahub.st/SheroAbi/Ultimate-6/releases">GTAHub releases</a>
</p>

# Ultimate 6

Choose an engine, tune graphics, share a preset or host a lobby from one Windows launcher. Each engine has its own files and pipeline cache. Single-player and multiplayer profiles stay separate.

## Getting started

1. Install the **.NET 10 Desktop Runtime** for Windows x64. You need your own compatible game files.
2. For a fresh install, extract a **setup ZIP** from a release and run `Ultimate6-Setup.exe`. Select the game folder containing `game_scarlett_master.exe`, `data` and `pack`.
3. Open **Quick Start** to choose a profile. Use **Advanced** for individual settings or **Presets** to copy and import a configuration.

A launcher-only update needs an existing installation. For multiplayer, import the compatible SixM runtime when prompted. Game files, external runtimes, private keys and live database contents are excluded from this repository.

## Source

| Directory | What's inside |
| --- | --- |
| [launcher](launcher) | WPF interface, engine management, mods, presets and signed updates |
| [engine](engine) | Ultimate 6 source additions, patch set and verified packaging tools |
| [online](online) | Multiplayer protocol, server, directory service, database schemas and tests |

### Build the launcher

Use the .NET 10 SDK on Windows x64. From the repository root in PowerShell, run

```powershell
.\launcher\Get-Fonts.ps1
dotnet publish launcher/Ultimate6.csproj -c Release -r win-x64 --self-contained false -p:PublishSingleFile=true -o build/launcher
```

The optional font script checks the hashes of Bebas Neue and Outfit. The public build uses the included Boulevard artwork. The published launcher needs a packaged engine to play.

### Build the engine

Install Git, Python 3.11+, Rust via rustup, Visual Studio C++ Build Tools, the Windows SDK and DXC. Download the [LMB 0.6.3 source ZIP](https://git.gtahub.st/larp-more-better/larp-more-better/archive/v0.6.3.zip) as `source063.zip`. For packaging, extract the [matching universal distribution](https://git.gtahub.st/larp-more-better/larp-more-better/releases/tag/v0.6.3) into `build/official` so it contains `SHA256SUMS.txt`.

```powershell
python -I engine/prepare.py source063.zip build/source
if ($LASTEXITCODE) { throw "Engine preparation failed" }
$env:CARGO_TARGET_DIR = Join-Path $PWD 'build/target'
Push-Location build/source/larp-more-better
try {
    cargo build --locked --profile dist -p larp --bin u6
    if ($LASTEXITCODE) { throw "Engine build failed" }
} finally { Pop-Location }
python -I engine/package.py build/official build/target/dist/u6.exe build/target/dist/shader-replace "build/launcher/engines/Ultimate 6"
```

Use fresh output directories. Preparation checks the upstream ZIP and the result of every change. Packaging verifies the runtime and produces `U6.sha256`.

To create a setup ZIP from the two builds, generate the launcher entry and run the packaging script.

```powershell
$exe = Get-Item build/launcher/Ultimate6.exe
$version = $exe.VersionInfo.ProductVersion.Split('+')[0]
$hash = (Get-FileHash $exe.FullName).Hash.ToLowerInvariant()
@("Ultimate 6 | 1.0.1 (Launcher $version)", "Launcher    Ultimate6.exe", "SHA-256     $hash") |
    Set-Content build/launcher/BUILD.txt -Encoding UTF8
.\launcher\New-LibrarySetup.ps1 -Build build/launcher -Output build/Ultimate6-Setup.zip
```

### Launcher updates

Starting with 1.8.11, the launcher checks GitHub and GTAHub at startup, every 30 minutes while idle and on a click on the version in the sidebar. A local `Updates/launcher.json` or custom HTTPS feed in `Updates/source.txt` overrides automatic discovery.

Maintainers publish the **same** signed `launcher.json` and `Ultimate6-X.Y.Z.exe` together under `launcher-vX.Y.Z` on both hosts. Drafts, pre-releases and incomplete pairs are skipped. The newest trusted version wins. If the hashes disagree for that version, the update stops. Installation runs on exit and restores the previous launcher if validation fails.

## Credits and license

Based on [LARP More Better](https://git.gtahub.st/larp-more-better/larp-more-better) with contributions from [Vodka](https://github.com/skuza-oss/vodka), [Fidelity](https://git.gtahub.st/808squigg/Fidelity), BandAid and [VI-Ultrawide](https://github.com/outcome/VI-Ultrawide).

[GNU GPL v3](LICENSE) · Bundled components and fonts retain their respective licenses.
