# Run only on a trusted local build from build_editions.py. Never execute a downloaded candidate here.
[CmdletBinding()]
param([Parameter(Mandatory)][string]$Build)
$ErrorActionPreference = 'Stop'
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$env:DOTNET_CLI_WORKLOAD_UPDATE_NOTIFY_DISABLE = '1'
$folder = (Get-Item -LiteralPath $Build).FullName
$test = Join-Path $folder 'verification'
if (Test-Path -LiteralPath $test) { throw 'Use a fresh build directory.' }
New-Item -ItemType Directory -Path $test | Out-Null
$project = Join-Path (Split-Path -Parent $PSScriptRoot) 'launcher\Ultimate6.csproj'
$feed = Join-Path $folder 'empty-feed'
$checksums = Get-Content -LiteralPath (Join-Path $folder 'SHA256SUMS.txt')
Push-Location -LiteralPath $test
try {
    foreach ($edition in 'Offline','Online') {
        $items = @(Get-ChildItem -LiteralPath $folder -File -Filter "Ultimate6-*-$edition*.zip")
        if ($items.Count -ne 1) { throw "Expected one $edition package" }
        $zip = $items[0]
        $hash = (Get-FileHash -LiteralPath $zip.FullName).Hash
        if ($checksums -notcontains "$hash  $($zip.Name)") { throw "$edition ZIP hash mismatch" }
        $package = Join-Path $test "$edition-package"
        Expand-Archive -LiteralPath $zip.FullName -DestinationPath $package
        $exeHash = (Get-FileHash -LiteralPath (Join-Path $folder "$edition\app\Ultimate6.exe")).Hash
        if ((Get-FileHash -LiteralPath (Join-Path $package 'Ultimate6-Setup.exe')).Hash -ne $exeHash -or
            !(Select-String -LiteralPath (Join-Path $package 'BUILD.txt') -SimpleMatch $exeHash -Quiet)) {
            throw "$edition launcher mismatch"
        }
        $argsForEdition = @("-p:Edition=$edition")
        $name = 'Ultimate 6'
        if ($edition -eq 'Offline') {
            $name = 'Ultimate 6 Offline'
            $manifest = (Get-FileHash -LiteralPath (Join-Path $package 'engines\Ultimate 6\U6.sha256')).Hash.ToLowerInvariant()
            $argsForEdition += "-p:OfflineManifestSha256=$manifest"
        }
        $artifacts = Join-Path $test "$edition-debug"
        dotnet build $project -c Debug @argsForEdition -m:1 -warnaserror --source $feed --artifacts-path $artifacts
        if ($LASTEXITCODE) { throw "Debug build failed for $edition" }
        $scratch = Join-Path $test "$edition-fixture"
        dotnet (Join-Path $artifacts 'bin\Ultimate6\debug\Ultimate6.dll') --verify-bundle $package $scratch
        if ($LASTEXITCODE) { throw "Setup failed for $edition. See verification-error.txt." }
        $root = Join-Path $scratch "game\$name"
        $launcher = Join-Path $root 'Ultimate6.exe'
        if ((Get-FileHash -LiteralPath $launcher).Hash -ne $exeHash) { throw "Installed launcher mismatch" }
        foreach ($mode in '--check','--check-lmb') {
            $process = Start-Process -FilePath $launcher -ArgumentList $mode -WorkingDirectory $root -WindowStyle Hidden -PassThru -Wait
            if ($process.ExitCode -ne 0) { throw "$edition $mode failed with code $($process.ExitCode)" }
        }
        Write-Output "PASS $edition setup, presets, launch plan and engine check"
    }
} finally { Pop-Location }
