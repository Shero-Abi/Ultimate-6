<p align="center">
  <img src="launcher/Art/ultimate6-wordmark.svg" alt="Ultimate 6" width="460">
</p>

<p align="center">
  <strong>Windows x64 &nbsp;·&nbsp; Engine 1.0.3 &nbsp;·&nbsp; Launcher 1.8.14 &nbsp;·&nbsp; Multiplayer Beta</strong>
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

<p align="center">
  <a href="https://git.gtahub.st/SheroAbi/Ultimate-6/releases/download/launcher-v1.8.14/Ultimate6-Setup.exe"><img src="https://img.shields.io/badge/DOWNLOAD%20ULTIMATE%206-WINDOWS%20x64-ff75af?style=for-the-badge" alt="Download Ultimate 6 for Windows x64"></a>
</p>

# Ultimate 6

Choose an engine, tune graphics, share a preset or host a lobby from one Windows launcher. Each engine has its own files and pipeline cache. Single-player and multiplayer profiles stay separate.

## Getting started

1. Install the **.NET 10 Desktop Runtime** for Windows x64. You need your own compatible game files.
2. Run [Ultimate6-Setup.exe](https://git.gtahub.st/SheroAbi/Ultimate-6/releases/download/launcher-v1.8.14/Ultimate6-Setup.exe) and select the game folder containing `game_scarlett_master.exe`, `data` and `pack`.
3. Setup downloads and verifies the engine. Open **Quick Start** to choose a profile. Use **Advanced** for individual settings or **Presets** to copy and import a configuration.

A launcher-only update needs an existing installation. For multiplayer, import the compatible SixM runtime when prompted. Game files, external runtimes, private keys and live database contents are excluded from this repository.

Your launcher, engine and caches live in **Ultimate 6** inside your game folder. Start **Ultimate6.exe** there next time. The launcher checks both release feeds for signed updates. Pipeline warm-up runs locally.

Engine **1.0.3** brings every applicable engine change from Vodka v0.8.1 to Ultimate 6 on top of the unified graphics and compute roots of 1.0.2: distant streetlamps light up again, no black squares in sunlight, gap-free underwater light, race-free split lighting and phase 11, the draw-record pool crash fix, streamed-texture repair, safer descriptor and texture retirement, lower CPU cost in the descriptor and bind paths, AMD RDNA fixes, and Reflex that steps aside while the CPU is the limit (never during frame generation). Default graphics settings stay unchanged; the shader changes only fix rendering errors. The first warm-up rebuilds the shader translations once.

**Updating from 1.8.13?** Restart after the launcher update, then close the launcher once the engine update is ready. Web installations keep a backup of the old engine. The first warm-up may rebuild pipelines.

<details>
<summary><strong>Developer guide · Source and builds</strong></summary>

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
@("Ultimate 6 | 1.0.3 (Launcher $version)", "Launcher    Ultimate6.exe", "SHA-256     $hash") |
    Set-Content build/launcher/BUILD.txt -Encoding UTF8
.\launcher\New-LibrarySetup.ps1 -Build build/launcher -Output build/Ultimate6-Setup.zip
```

The web installer downloads a signed engine. For an offline build, run Ultimate6.exe beside the packaged engines folder and BUILD.txt.

### Launcher updates

Starting with 1.8.11, the launcher checks GitHub and GTAHub at startup, every 30 minutes while idle and on a click on the version in the sidebar. A local `Updates/launcher.json` or custom HTTPS feed in `Updates/source.txt` overrides automatic discovery.

Web installations also check for signed `engine.json` and numbered `Ultimate6-Engine-X.Y.Z.zip.001` parts of 60,000,000 bytes each, with a shorter final part. Engine updates are applied at launcher exit. Existing unmarked engine folders stay untouched.

Maintainers publish the **same** signed `launcher.json` and `Ultimate6-X.Y.Z.exe` together under `launcher-vX.Y.Z` on both hosts. Drafts, pre-releases and incomplete pairs are skipped. The newest trusted version wins. If the hashes disagree for that version, the update stops. Installation runs on exit and restores the previous launcher if validation fails.

</details>

## Credits and license

Based on [LARP More Better](https://git.gtahub.st/larp-more-better/larp-more-better) with contributions from [Vodka](https://github.com/skuza-oss/vodka) (v0.8.1), [Fidelity](https://git.gtahub.st/808squigg/Fidelity), BandAid and [VI-Ultrawide](https://github.com/outcome/VI-Ultrawide).

[GNU GPL v3](LICENSE) · Bundled components and fonts retain their respective licenses.
