[CmdletBinding()]
param([Parameter(Mandatory)][string]$Archive,[Parameter(Mandatory)][version]$Version)
$ErrorActionPreference='Stop'
$file=Get-Item -LiteralPath $Archive
if ($Version.Build -lt 0 -or $Version.Revision -ge 0 -or $file.Length -gt 480000000) { throw 'Expected an engine ZIP and a three-part version.' }
$hash=(Get-FileHash -LiteralPath $file.FullName).Hash
$parts=[int][Math]::Ceiling($file.Length/60000000.0)
$message=[Text.Encoding]::UTF8.GetBytes("Ultimate6-Engine-win-x64`n$Version`n$hash`n$parts")
$key=[Security.Cryptography.CngKey]::Open('Ultimate6.Launcher.Releases.v1')
try {
    $signer=[Security.Cryptography.ECDsaCng]::new($key)
    try { $signature=$signer.SignData($message,[Security.Cryptography.HashAlgorithmName]::SHA256) }
    finally { $signer.Dispose() }
} finally { $key.Dispose() }
$json=[ordered]@{Version=$Version.ToString();Sha256=$hash;Parts=$parts;Signature=[Convert]::ToBase64String($signature)}|ConvertTo-Json
[IO.File]::WriteAllText((Join-Path $file.DirectoryName 'engine.json'),$json,[Text.UTF8Encoding]::new($false))
