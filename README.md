<p align="center">
  <img src="launcher/Art/ultimate6-wordmark.svg" alt="Ultimate 6" width="460">
</p>

<p align="center">
  <strong>Windows x64 &nbsp;·&nbsp; Published packages &nbsp;·&nbsp; Engine 1.0.4 &nbsp;·&nbsp; Launcher 1.8.18 &nbsp;·&nbsp; Multiplayer Beta</strong>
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
  <a href="https://git.gtahub.st/SheroAbi/Ultimate-6/releases"><img src="https://img.shields.io/badge/DOWNLOAD%20ULTIMATE%206-WINDOWS%20x64-ff75af?style=for-the-badge" alt="Download Ultimate 6 for Windows x64"></a>
</p>

# Ultimate 6

**Development source** includes engine 1.0.8 and launcher 1.8.25-beta.1. The downloads below still refer to the published packages. See [building from source](tools/REPRODUCE.md) for the development build.

The optional [DLSS 5 Beta](tools/DLSS5-Beta.md) experiment is off by default. Severe pixelation and poor performance have been reported on an RTX 2080 Ti. Leave it off for regular play.

**Offline is the default build.** You can manually update the U6 launcher and engine. **Installing or updating other builds through the launcher requires Online.**

Both editions include Quick Start, Advanced settings, local pipeline warm-up and preset sharing. Online also includes multiplayer, the mod browser and optional bug reports.

**1.0.4** improves shader and render-path handling and removes eight unused setup scripts. The performance overlay fades out when you open the in-game settings and returns when you close them.

## Getting started

| Windows x64 package | Folder inside your game directory |
| --- | --- |
| `Ultimate6-1.8.18-Offline.zip` | `Ultimate 6 Offline` |
| `Ultimate6-1.8.18-Online.zip` | `Ultimate 6` |

1. Install the **.NET 10 Desktop Runtime** for Windows x64. You need your own compatible game files.
2. Check the ZIP against the release checksums and extract the **whole archive**. Close any running Ultimate 6 launcher and open **Ultimate6-Setup.exe**.
3. Choose the local folder containing `game_scarlett_master.exe`, `data` and `pack`. Setup copies the bundled engine, verifies the files and creates the folder above. Setup refuses to overwrite an existing folder.
4. Next time open **Ultimate6.exe** in that folder. Each installation keeps its own launcher settings and pipeline cache. Share settings between editions with **Presets**.

**Offline makes no automatic update requests.** You can play, warm pipelines and share presets without an internet connection. The only built-in network feature is the optional updater.

In Online, opening Mods or Multiplayer can request content. The multiplayer client needs a compatible SixM runtime. Bug reports are submitted manually. Log attachments are off by default. [Network scope and build verification](tools/REPRODUCE.md) explain what the launcher controls and the limits of these checks.

### Update the U6 launcher and engine in either edition

1. Click **Check updates** in the sidebar to request release information. There are no scheduled or startup update checks in these builds.
2. Click **Review update** to see the version and source. Confirm the download when you are ready.
3. Click **Install & restart** for the launcher or **Install & close** for the engine. Closing normally discards the download.

Updates keep your current edition. You can install Online alongside Offline at any time.

<details>
<summary><strong>Developer guide · Source and builds</strong></summary>

## Source

| Directory | What's inside |
| --- | --- |
| [editions/Offline](editions/Offline) | Offline UI, build exclusions, pinned engine and dedicated update channel |
| [editions/Online](editions/Online) | Online UI, embedded catalogs, multiplayer references and update channel |
| [launcher](launcher) | Shared WPF interface, settings, presets and manual updater |
| [engine](engine) | Ultimate 6 source additions, patch set and verified packaging tools |
| [online](online) | Multiplayer protocol, server, directory service, database schemas and tests |

### Build the two editions

The shared WPF project defaults to **Offline**. Pass `-p:Edition=Online` to build the launcher with multiplayer, the mod browser, other engines and bug reporting. The [reproduction guide](tools/REPRODUCE.md) explains how to package and verify both editions, including how to use a locally built engine.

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
python -I engine/package.py build/official build/target/dist/u6.exe build/target/dist/shader-replace build/engine
if ($LASTEXITCODE) { throw "Engine packaging failed" }
```

Use fresh output directories. Preparation checks the upstream ZIP and the result of every change. Packaging verifies the runtime and produces `U6.sha256`.

Pass the resulting `build/engine` folder to `tools/build_editions.py --engine-dir build/engine --out ../local-build` using Python. The `-Local` archives do not carry the signed engine marker.

### Edition-specific updates

Both editions query GitHub and GTAHub when you click **Check updates**. The first step retrieves release metadata. You can review the version and source before downloading. The launcher checks the signature and the SHA-256 digest and keeps a backup when applying an update. Local release files in `Updates` take precedence. Only Online permits a custom HTTPS source.

| Release tag | [Offline](editions/Offline) | [Online](editions/Online) |
| --- | --- | --- |
| `launcher-vX.Y.Z` | `launcher-offline.json` + `Ultimate6-Offline-X.Y.Z.exe` | `launcher.json` + `Ultimate6-X.Y.Z.exe` |
| `engine-vX.Y.Z` | `engine-offline.json` + `Ultimate6-Engine-Offline-X.Y.Z.zip.001` onwards | `engine.json` + `Ultimate6-Engine-X.Y.Z.zip.001` onwards |

Use identical assets on both mirrors. The two setup ZIPs are independent of these updater assets. Release signatures protect in-app updates. Windows verifies the publisher separately through [Authenticode](tools/REPRODUCE.md#windows-publisher-signing).

</details>

## Credits and license

Based on [LARP More Better](https://git.gtahub.st/larp-more-better/larp-more-better) with contributions from [Vodka](https://github.com/skuza-oss/vodka) (v0.8.1), [Fidelity](https://git.gtahub.st/808squigg/Fidelity), BandAid and [VI-Ultrawide](https://github.com/outcome/VI-Ultrawide).

[GNU GPL v3](LICENSE) · Bundled components and fonts retain their respective licenses.
