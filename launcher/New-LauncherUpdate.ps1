# Windows PowerShell. Create a local release folder, without uploading anything.
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Launcher,
    [Parameter(Mandatory)][string]$Output
)
$ErrorActionPreference = 'Stop'
$file = Get-Item -LiteralPath $Launcher
$info = $file.VersionInfo
if ($file.Name -ne 'Ultimate6.exe' -or $info.ProductName -notin 'Ultimate 6','Ultimate 6 Offline' -or
    $info.IsDebug -or $info.FilePrivatePart -ne 0 -or $file.Length -gt 96MB) {
    throw 'Expected a published win-x64 Ultimate6.exe with a three-part release version.'
}
if (Test-Path -LiteralPath $Output) { throw 'Choose a new release folder.' }
$offline = $info.ProductName -eq 'Ultimate 6 Offline'
$scope = if ($offline) { 'Ultimate6-Launcher-Offline-win-x64' } else { 'Ultimate6-Launcher-win-x64' }
$metadata = if ($offline) { 'launcher-offline.json' } else { 'launcher.json' }
$prefix = if ($offline) { 'Ultimate6-Offline-' } else { 'Ultimate6-' }
$version = '{0}.{1}.{2}' -f $info.FileMajorPart,$info.FileMinorPart,$info.FileBuildPart
$hash = (Get-FileHash -LiteralPath $file.FullName -Algorithm SHA256).Hash
$message = [Text.Encoding]::UTF8.GetBytes("$scope`n$version`n$hash")
$key = [Security.Cryptography.CngKey]::Open('Ultimate6.Launcher.Releases.v1')
try {
    $public = [Convert]::ToBase64String($key.Export([Security.Cryptography.CngKeyBlobFormat]::EccPublicBlob))
    $source = [IO.File]::ReadAllText((Join-Path $PSScriptRoot 'LauncherFeed.cs'))
    if (!$source.Contains('Publisher="' + $public + '"')) { throw 'Publisher key mismatch.' }
    $signer = [Security.Cryptography.ECDsaCng]::new($key)
    try { $signature = $signer.SignData($message,[Security.Cryptography.HashAlgorithmName]::SHA256) }
    finally { $signer.Dispose() }
} finally { $key.Dispose() }
$manifest = [ordered]@{
    Version = $version
    Sha256 = $hash
    Signature = [Convert]::ToBase64String($signature)
} | ConvertTo-Json
$folder = New-Item -ItemType Directory -Path $Output
$payload = Join-Path $folder.FullName "$prefix$version.exe"
Copy-Item -LiteralPath $file.FullName -Destination $payload
if ((Get-FileHash -LiteralPath $payload).Hash -cne $hash) { throw 'File changed while signing.' }
[IO.File]::WriteAllText((Join-Path $folder.FullName $metadata),$manifest,[Text.UTF8Encoding]::new($false))
Get-ChildItem -LiteralPath $folder.FullName
