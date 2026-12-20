# Rebuild and verify Ultimate 6

The two Windows x64 setup packages share one source tree. Offline is the default in [Ultimate6.csproj](../launcher/Ultimate6.csproj). Online is built explicitly with `-p:Edition=Online`. The two editions use independent intermediate directories. No publisher key or service account is needed.

## Build the development version

The current source builds launcher 1.8.25-beta.1 and prepares engine 1.0.8. Follow the [engine instructions](../README.md#build-the-engine), then use the `--engine-dir` command below with the freshly packaged engine. Both editions use the same local engine input. Optional [DLSS 5 Beta](DLSS5-Beta.md) modules are separate.

## Reproduce the 1.8.18 distribution

Use the [1.8.18 source on GitHub](https://github.com/Shero-Abi/Ultimate-6/tree/0dabe92f12ab28d0b7db6c6804f6457006216304) or [the matching GTAHub source](https://git.gtahub.st/SheroAbi/Ultimate-6/src/commit/57770ddf9aff22338cfb9d7a88a3bbf16d7873d5) for the following release hashes and archive commands.

Use a fresh source checkout or unpack the source ZIP. Run the commands from its root in PowerShell. Use .NET SDK **10.0.203** with its Windows x64 desktop and apphost packs and CPython **3.14.2** for Windows x64 (zlib **1.3.1.zlib-ng**). ZIP compression can differ with other zlib builds. For runtime checks install the .NET 10 Desktop Runtime.

1. Supply the two fonts in `launcher/Art/Fonts`. [Get-Fonts.ps1](../launcher/Get-Fonts.ps1) lists the exact file names and SHA-256 values. Running it explicitly fetches missing files from Google Fonts on GitHub. It also accepts local copies.
2. Put the **Online ZIP** beside the source directory. The builder reads only the pinned 1.0.4 engine and marker from the ZIP. It rebuilds both launchers from source. Alternatively, put `engine.json` and `Ultimate6-Engine-1.0.4.zip.001` through `.004` from the [engine release](https://git.gtahub.st/SheroAbi/Ultimate-6/releases/tag/engine-v1.0.4) into a folder named `engine-input` beside the source and substitute `--release ../engine-input` for `--online-zip ...`.
3. With the inputs present, the following commands use an empty local NuGet feed. Choose new output directories outside the checkout.

```powershell
python -I tools/build_editions.py --online-zip ../Ultimate6-1.8.18-Online.zip --out ../build-a
if ($LASTEXITCODE) { throw 'Build failed' }
.\tools\Verify-Editions.ps1 -Build ..\build-a
```

The check uses disposable game folders and a placeholder title file. It exercises setup, existing-target refusal, presets, local engine validation and the release launch plans. It runs the engine in check mode. Run it only on a trusted local build.

Repeat the build in a second clean checkout with `--out ../build-b`. Compare both ZIPs, both launcher binaries and the published SHA-256 list. The launcher inside an archive is named `Ultimate6-Setup.exe`. Setup copies the same bytes to `Ultimate6.exe`.

```powershell
foreach ($edition in 'Offline','Online') {
    foreach ($path in "Ultimate6-1.8.18-$edition.zip", "$edition/app/Ultimate6.exe") {
        $a = (Get-FileHash -LiteralPath "../build-a/$path").Hash
        $b = (Get-FileHash -LiteralPath "../build-b/$path").Hash
        if ($a -ne $b) { throw "Different bytes in $path" }
        Write-Output "$a  $path"
    }
}
```

## What is verified

| Input | SHA-256 |
| --- | --- |
| LMB 0.6.3 source archive | `b3677de03f59d917c4c4884f74d8260b9e7e905ec771991f27c27d5db62074a0` |
| Joined 1.0.4 engine ZIP | `6dc06c3a24e532836e6f1c2611c4bf770452075c1688e7b0db10efe6833ca384` |
| Shared u6.exe | `c6a5ad32671143bee47cb6f2e674d1e16b79396492643d6bfa9647dd98323768` |
| Online U6.sha256, 280 entries | `9b0b7000348c33b71235a247d1bd1c6e2c8b58ed71e7d383fcd2e0d3eeee1a2d` |
| Offline U6.sha256, 280 entries | `2c3795e124c29087753998c76c308d96d8a2d56ded138ebca215a525f0a992c2` |

The [builder](build_editions.py) verifies all engine file hashes, pins the launch scripts before changing them and fixes the ZIP entry order, timestamps and permissions. Offline keeps the startup scripts and removes the optional XeSS and Streamline installers. XeSS FG needs locally available libraries. The Offline launcher pins its own manifest. The initial Offline engine is pinned by its manifest hash. Future Offline updates sign the archive and the manifest hash. Online ships the signed engine release marker. Neither a hash nor an engine signature is a Windows signing certificate for the launcher.

## Build the engine from source

The release engine uses a local optimization profile (Fat LTO, PGO, x86-64-v3). The training profile is not included. The source reconstruction is hash-checked. Byte-for-byte reproduction of the setup packages uses the same pinned engine binary. A fresh Rust build can produce a different binary.

The recipe above treats the existing engine binary, shader payload and third-party runtimes as pinned inputs. It does **not** establish that a fresh Rust compilation matches the released executable byte for byte. The [engine build instructions](../README.md#build-the-engine) prepare the upstream source with verified patches and show how to rebuild the engine and shaders yourself. Pass the clean output of `engine/package.py` to the same builder.

```powershell
python -I tools/build_editions.py --engine-dir build/engine --out ../local-build
if ($LASTEXITCODE) { throw 'Local build failed' }
.\tools\Verify-Editions.ps1 -Build ..\local-build
```

Those archives are labelled `-Local` and omit the publisher's engine update marker.

## Windows regression tests

The 1.0.4 distribution's original tests had ten known failures on the 32 GB Windows test PC. To repeat the GPU and pipeline checks in a separate directory, use the test fixtures in [windows-tests.patch](../engine/windows-tests.patch). The patch changes four test modules and no runtime code. Both source variants have pinned file hashes.

```powershell
python -I engine/prepare.py source063.zip build/checks --windows-tests
if ($LASTEXITCODE) { throw "Engine preparation failed" }
$env:CARGO_TARGET_DIR = Join-Path $PWD 'build/test-target'
Push-Location build/checks/larp-more-better
try {
    cargo test --locked -p larp-gpu -p larp-pipeline --lib -- --test-threads=2
    if ($LASTEXITCODE) { throw "Regression tests failed" }
} finally { Pop-Location }
```

The readback fixture excludes padding after the last row. The residency test requests retention explicitly while a separate test checks the RAM threshold. The size test keeps the 700-byte budget for the original shader and permits one additional indirect cache slot of at most two pointer widths for the root-signature fallback. The index test uses Windows fsutil to mark its own temporary file sparse before assigning it a logical size of 256 GiB.

## Windows publisher signing

The default build creates reproducible unsigned EXEs. An optional publisher step uses a Windows SDK [SignTool](https://learn.microsoft.com/en-us/windows/win32/seccrypto/using-signtool-to-sign-a-file), a trusted code-signing certificate in the current user's personal store and an HTTPS RFC 3161 timestamp service. The signing key stays in the certificate provider. Do not commit credentials, certificates or private keys.

To opt in, append `--sign "C:\path\to\signtool.exe" "$env:U6_SIGN_THUMBPRINT" "$env:U6_TIMESTAMP_URL"` to the build command. Signing contacts the specified timestamp service and may perform certificate status checks. [Sign-Launcher.ps1](Sign-Launcher.ps1) checks the signing identity, timestamp and Windows Authenticode validation before packaging. The original build is retained under each edition's `unsigned/` directory. Compare those original bytes for reproducibility. Timestamps change the signed output and the resulting archive hashes. [SmartScreen](https://learn.microsoft.com/en-us/windows/apps/package-and-deploy/smartscreen-reputation) also considers reputation, so a valid signature does not guarantee a warning-free launch.

## Update publishing

The maintainer can run `launcher/New-LauncherUpdate.ps1 -Launcher <edition>/app/Ultimate6.exe -Output <fresh-folder>` on a verified release. It chooses the correct channel from the product name. For an Offline engine update, run `launcher/New-EngineUpdate.ps1 -Archive <build>/Offline/Ultimate6-Engine-Offline-1.0.4.zip -Version 1.0.4 -Offline` on a fresh output. Only distribute the manifest and numbered parts. The signing scripts require the project's local publisher key. The build, installer and ordinary verification steps work without it. Neither script uploads files.

## Network boundary

Offline excludes multiplayer, the report uploader, remote catalogs and the online project reference at compile time. The only network action available in the Offline launcher is a manual request for updates. The updater checks release metadata from GitHub and GTAHub only after a click. A second confirmation authorizes a download and installation requires a separate click. The Offline client ignores custom feed URLs and Online packages. The [bundle test](../launcher/VerifyBundle.cs) checks the referenced assemblies, resources, UI, isolation, and rejection of changed scripts or manifests. The [engine source preparation](../engine/prepare.py) exposes the title's loopback rules in `crates/larp-hle/src/modules/net.rs`. Local loopback stays on the PC.

Online uses the services chosen in the launcher. Opening Mods or Multiplayer can request content. A multiplayer connection exposes your network address to the services or peers involved. Engine and mod downloads go to their listed sources. Update checks and downloads are separate actions. Report logs are opt-in. The report preview shows the data sent with a submission.

Neither edition changes Windows firewall policy. Windows, drivers, vendor DLLs, external software and user-installed plug-ins each have their own network behavior. The checks here do not constitute a packet capture or a malware assessment.
