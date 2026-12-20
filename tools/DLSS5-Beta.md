# DLSS 5 Beta in Ultimate 6

This is the name of a local U6 single-player experiment. It is not an NVIDIA release or
certification. No performance, image-quality or driver-compatibility guarantee is implied.
The optional packages include unsigned community code running in the game process. Use
only trusted sources. Keep normal NVIDIA and Windows trust checks enabled. The neural
rendering runtime on RTX 20/30/40 is the modified, unsigned ShortFuse build. INT8 NR
has not been verified in game here. RTX 50 uses the signed NVIDIA runtime through
the community F5 loader for this optional effect.

**Known issue.** Severe pixelation and low frame rates have been reported on an RTX
2080 Ti with the beta enabled. The cause is still under investigation. Leave the
beta disabled for regular play. To return to the standard path, turn off **DLSS 5
Beta** in **Advanced → Display**, apply and start a fresh session.

## Try it

1. Use the local 1.8.25-beta.1 launcher with the verified 1.0.8 U6 engine. Start with a
   separate test library. In Advanced → Display enable **DLSS 5 Beta**. The tab opens.
2. Select a row to read its explanation, GPU recommendation and next-start summary.
   Scroll the panel with the mouse or Ctrl + Page Up / Page Down. Up / Down reaches
   the file actions below the settings. Auto alone preserves the normal U6 plan.
3. Use **Follow U6** for the usual upscaler, RR preset and Reflex. DLSS RR requires
   ray tracing. The U6 reflection grid, motion mask and fixed internal resolution stay
   active. The optimized RR option requests model F with the SM86 RR runtime instead
   of the original U6 runtime. Test it separately from F5 Neural Rendering.
4. With an optional module selected, choose **Import files** and select the folder
   with the listed archives and U6-F5.dll. Only required, pinned inputs are copied.
   **Check files** verifies the current selection. The launcher checks each input
   again when preparing a session. An incorrect existing file is never overwritten.
5. Frame generation is the same switch in Quick Start, Graphics and the beta tab.
   Off hides the method, disables generated frames and suppresses automatic fallback.
   Re-enabling it restores the saved method. With F5Low the built-in generator stays
   off. Changes apply at the next launch. A profile restart from F2 returns to U6.
6. Compatibility mode runs the usual U6 plan while preserving beta choices. Restore
   turns the tab off and resets only its own options. Apply to save. The shared
   frame-generation setting remains as selected.

## GPU choices

| Adapter | Default with a module enabled | Other choices |
|---|---|---|
| RTX 20 Turing | U6 MVFG, 40% NR | Optional INT8 and SM86 DLSS-G |
| RTX 30 Ampere, including RTX 2050 | U6 MVFG, 50% NR | Optional INT8 and SM86 DLSS-G |
| RTX 40 Ada | Native DLSS-G at 2×, U6 MVFG above 2×, 65% NR | Native SR/RR |
| RTX 50 Blackwell | Native NVIDIA FG including multiple frames, 75% NR | Native SR/RR, original NVIDIA NR model through F5 if selected |

These are conservative starting values. Up to 8 GiB of detected VRAM lowers the NR
size to 35% per axis. The launcher never enables NR or an extra frame automatically.
Several NVIDIA adapters or an unrecognized device leave the normal U6 launch intact.
SM86 needs R580 or later and F5 rendering needs 616.56 or later. F5 can coexist with
SM86 for frame generation. Only one module may supply the SR/RR input at a time.
For SM86, the U6 presenter calls NGX directly and keeps the adapter's real architecture.
If the runtime does not offer DLSS-G on a particular card, choose U6 MVFG.
Combined F5 and SM86 image quality remains unverified across GPU generations.

The launcher flags a combined F5/SM86 launch. On RTX 20 start at 2× and
check the frame-generation log before trying larger multipliers. With optimized
RR and generation off, U6 requests F and the SM86 configuration switches off
its generation component. Confirm actual RR acceleration in the SM86 log.
Neither the launcher plan nor a successful file import proves it ran.

## Local checks and recovery

The local build uses the 309-file engine from 1.0.8 and its derived offline edition.
The optional inputs are separate from both launcher packages. The F5 base is
janblade/OptiScaler-F5-DLSSNR-Multipass v0.1.43 at 48a5c9efa584006b4d81ccc428744d5006cc1fc1,
with the U6 changes at 64b3587d6ffcf2e6849caec77599e5be4a729c54. The local DXGI
build removes trust hooks, checks the game command and launch environment, and limits
ASI loading to the selected SM86 plugin. The SM86 input is sdli1995/dlssg_for_sm86
0.4.3-bugfix2. See launcher/DlssProvider.cs for the exact filenames and SHA-256 values.
Hash verification identifies the inputs. It does not certify third-party modules.

The [U6 loader patch](OptiScaler-F5.patch) contains the changes to the GPLv3
[F5 source](https://github.com/janblade/OptiScaler-F5-DLSSNR-Multipass/tree/48a5c9efa584006b4d81ccc428744d5006cc1fc1).
Apply it with `git apply` in a clean checkout of that revision with its submodules.
The local build used the OptiScaler target in OptiScaler.sln, Release x64, MSVC
v145 and `/utf-8`. The output was named `U6-F5.dll` for import. A new compilation
can have different bytes. The launcher accepts only the pinned binary.

The unchanged `Optional-INT8-Kernels.zip` comes from
[janblade v0.1.43](https://github.com/janblade/OptiScaler-F5-DLSSNR-Multipass/releases/tag/v0.1.43).
The GitHub release digest and local SHA-256 both match
`4c4dda55bd16d5aa941c36ec9b647bf284ee25e60f0c4b4049ce29b42ce8fcae`.
RTX 30 INT8 also uses the files selected from
[wilsjo2 v0.10.3.3](https://github.com/wilsjo2/OptiScaler-DLSSNR-PreSR-Multipass/releases/tag/v0.10.3.3).
In plugin-only mode the loader enforces synchronous logging even without an INI
override. The ASI entry point still runs during loader initialization. The local
smoke test uses a stub ASI to check process selection. A real game run is needed
to assess the plugin's initialization and interaction with the driver.

The Online Debug launcher accepts `--verify-dlss-beta ENGINE INPUTS NEW_OUTPUT` to
exercise WPF, synthetic devices, package selection and the PowerShell launch plan
without running a game. On a configured copy `--check-dlss-beta` checks the saved
selection and staged plan. Normal `--check` and `--check-lmb` validate the base product
independently so a missing optional module cannot roll back a launcher update.

Providers run from a private engine copy under `DLSS 5 Beta/Session-1.0.8` in the
library. SixM and the installed engine receive no files. The session keeps the
original data directory, screenshots, HDR captures and pipeline cache. Diagnostics
are saved under the engine's logs folder in a DLSS5 subdirectory. After a crash,
the next launch archives an identifiable idle session as `Session-1.0.8.recovered-…`.
Unrecognized folders stay untouched. If a folder still blocks a new session, close
the game and move it aside. Leave the small session lock file in place.
