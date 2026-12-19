# Windows PowerShell. Sign the engine, mod or link list for the U6 online service, without uploading.
# The release key never leaves this Windows user; the service only stores the signed file.
# Upload the file as the value of key <Kind> in the CATALOG store of the public Worker
# (online/Directory/README.md). A higher -Sequence replaces the list in every launcher.
[CmdletBinding()]
param(
    [Parameter(Mandatory)][ValidateSet('engines','mods','links')][string]$Kind,
    [Parameter(Mandatory)][string]$Catalog,
    [Parameter(Mandatory)][ValidateRange(2026121801,9999999999)][long]$Sequence,
    [Parameter(Mandatory)][string]$Output
)
$ErrorActionPreference = 'Stop'
if (Test-Path -LiteralPath $Output) { throw 'Choose a new output file.' }
$bytes = [IO.File]::ReadAllBytes((Resolve-Path -LiteralPath $Catalog))
if ($bytes.Length -eq 0 -or $bytes.Length -gt 200KB) { throw 'Catalog size out of range.' }
# Plain UTF-8 JSON without a byte order mark, so the launcher reads exactly what was signed.
if ($bytes.Length -ge 3 -and $bytes[0] -eq 0xEF -and $bytes[1] -eq 0xBB -and $bytes[2] -eq 0xBF) { throw 'Remove the byte order mark.' }
$null = [Text.Encoding]::UTF8.GetString($bytes) | ConvertFrom-Json
$hash = [BitConverter]::ToString([Security.Cryptography.SHA256]::Create().ComputeHash($bytes)).Replace('-','')
$message = [Text.Encoding]::UTF8.GetBytes("Ultimate6-Catalog-v1`n$Kind`n$Sequence`n$hash")
$key = [Security.Cryptography.CngKey]::Open('Ultimate6.Launcher.Releases.v1')
try {
    $public = [Convert]::ToBase64String($key.Export([Security.Cryptography.CngKeyBlobFormat]::EccPublicBlob))
    $source = [IO.File]::ReadAllText((Join-Path $PSScriptRoot 'LauncherFeed.cs'))
    if (!$source.Contains('Publisher="' + $public + '"')) { throw 'Publisher key mismatch.' }
    $signer = [Security.Cryptography.ECDsaCng]::new($key)
    try { $signature = $signer.SignData($message,[Security.Cryptography.HashAlgorithmName]::SHA256) }
    finally { $signer.Dispose() }
    $verifier = [Security.Cryptography.ECDsaCng]::new([Security.Cryptography.CngKey]::Import(
        [Convert]::FromBase64String($public),[Security.Cryptography.CngKeyBlobFormat]::EccPublicBlob))
    try { if (!$verifier.VerifyData($message,$signature,[Security.Cryptography.HashAlgorithmName]::SHA256)) { throw 'Signature check failed.' } }
    finally { $verifier.Dispose() }
} finally { $key.Dispose() }
$envelope = [ordered]@{
    Kind = $Kind
    Sequence = $Sequence
    Issued = [DateTime]::UtcNow.ToString('yyyy-MM-ddTHH:mm:ssZ')
    Payload = [Convert]::ToBase64String($bytes)
    Signature = [Convert]::ToBase64String($signature)
} | ConvertTo-Json -Compress
[IO.File]::WriteAllText($Output,$envelope,[Text.UTF8Encoding]::new($false))
Get-Item -LiteralPath $Output
