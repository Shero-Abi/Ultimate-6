# Package the published Windows build, never a recursive snapshot of a working installation.
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Build,
    [Parameter(Mandatory)][string]$Output
)
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.IO.Compression.FileSystem
$homeDir = (Get-Item -LiteralPath $Build).FullName
$slot = 'engines/Ultimate 6'
$source = Join-Path $homeDir $slot
$manifest = Join-Path $source 'U6.sha256'
$launcher = Join-Path $homeDir 'Ultimate6.exe'
$notes = Join-Path $homeDir 'BUILD.txt'
$sha = (Get-FileHash -LiteralPath $launcher -Algorithm SHA256).Hash
if (!(Select-String -LiteralPath $notes -Pattern $sha -SimpleMatch -Quiet)) { throw 'Launcher does not match BUILD.txt' }
$items = [ordered]@{
    'Ultimate6-Setup.exe' = $launcher
    'BUILD.txt' = $notes
    "$slot/U6.sha256" = $manifest
}
foreach ($line in Get-Content -LiteralPath $manifest) {
    if ($line -notmatch '^([0-9a-f]{64})  ([^:\\]+)$') { throw 'Invalid manifest' }
    $relative = $Matches[2]
    $expected = $Matches[1]
    if (($relative.Split('/') | Where-Object { !$_.Length -or $_.EndsWith('.') -or $_.EndsWith(' ') }) -or
        $items.Contains("$slot/$relative")) { throw "Invalid package path $relative" }
    $file = Join-Path $source $relative
    if ((Get-FileHash -LiteralPath $file -Algorithm SHA256).Hash -ne $expected) { throw "Invalid file $relative" }
    $items["$slot/$relative"] = $file
}
foreach ($name in @("bin/u6.exe","bin/launch.ps1")) {
    if (!$items.Contains("$slot/$name")) { throw "Missing $name" }
}
$destination = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($Output)
$temp = $destination + '.' + [Guid]::NewGuid().ToString('N') + '.tmp'
try {
    $archive = [IO.Compression.ZipFile]::Open($temp,'Create')
    try {
        foreach ($entry in $items.GetEnumerator()) {
            [IO.Compression.ZipFileExtensions]::CreateEntryFromFile($archive,$entry.Value,$entry.Key,'Optimal') | Out-Null
        }
    } finally { $archive.Dispose() }
    [IO.File]::Move($temp,$destination)
} finally {
    if (Test-Path -LiteralPath $temp) { Remove-Item -LiteralPath $temp }
}
Get-FileHash -LiteralPath $destination -Algorithm SHA256
