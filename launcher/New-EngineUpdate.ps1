[CmdletBinding()]
param([Parameter(Mandatory)][string]$Archive,[Parameter(Mandatory)][version]$Version,[switch]$Offline)
$ErrorActionPreference='Stop'
$file=Get-Item -LiteralPath $Archive
if ($Version.Build -lt 0 -or $Version.Revision -ge 0 -or $file.Length -gt 480000000) { throw 'Expected an engine ZIP and a three-part version.' }
$hash=(Get-FileHash -LiteralPath $file.FullName).Hash
$parts=[int][Math]::Ceiling($file.Length/60000000.0)
$scope=if($Offline){'Ultimate6-Engine-Offline-win-x64'}else{'Ultimate6-Engine-win-x64'}
$name=if($Offline){'engine-offline.json'}else{'engine.json'}
$body="$scope`n$Version`n$hash`n$parts"
if ($Offline) {
    if ($file.Name -cne "Ultimate6-Engine-Offline-$Version.zip") { throw 'Expected the Offline engine archive from build_editions.py.' }
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $zip=[IO.Compression.ZipFile]::OpenRead($file.FullName)
    try {
        $scripts=@($zip.Entries | Where-Object { $_.FullName -like '*.ps1' })
        if ($scripts.Count -ne 4 -or $zip.GetEntry('engine.json') -or $zip.GetEntry('engine-offline.json')) { throw 'Unexpected engine package.' }
        foreach($script in $scripts){
            if($script.FullName -notin 'bin/launch.ps1','bin/setup.ps1','bin/gamesettings.ps1','bin/tracks.ps1'){ throw 'Unexpected script.' }
            $reader=[IO.StreamReader]::new($script.Open())
            try {
                if ($reader.ReadToEnd() -match 'https?://|Invoke-(WebRequest|RestMethod)|WebClient|HttpClient|Start-BitsTransfer') { throw 'Network code in Offline runtime.' }
            } finally { $reader.Dispose() }
        }
        $inputStream=$zip.GetEntry('U6.sha256').Open()
        try { $manifestHash=(Get-FileHash -InputStream $inputStream -Algorithm SHA256).Hash }
        finally { $inputStream.Dispose() }
    } finally { $zip.Dispose() }
    $body+="`n$manifestHash"
}
$message=[Text.Encoding]::UTF8.GetBytes($body)
$key=[Security.Cryptography.CngKey]::Open('Ultimate6.Launcher.Releases.v1')
try {
    $public=[Convert]::ToBase64String($key.Export([Security.Cryptography.CngKeyBlobFormat]::EccPublicBlob))
    $source=[IO.File]::ReadAllText((Join-Path $PSScriptRoot 'LauncherFeed.cs'))
    if (!$source.Contains('Publisher="' + $public + '"')) { throw 'Publisher key mismatch.' }
    $signer=[Security.Cryptography.ECDsaCng]::new($key)
    try { $signature=$signer.SignData($message,[Security.Cryptography.HashAlgorithmName]::SHA256) }
    finally { $signer.Dispose() }
} finally { $key.Dispose() }
$data=[ordered]@{Version=$Version.ToString();Sha256=$hash;Parts=$parts;Signature=[Convert]::ToBase64String($signature)}
if ($Offline) {
    $data['ManifestSha256']=$manifestHash
    $stream=$file.OpenRead()
    try {
        $buffer=New-Object byte[] 1000000
        for ($i=1; $i -le $parts; $i++) {
            $part=[IO.File]::Open($file.FullName+'.'+$i.ToString('000'),[IO.FileMode]::CreateNew,[IO.FileAccess]::Write)
            try {
                $remaining=[Math]::Min([long]60000000,$stream.Length-$stream.Position)
                while ($remaining -gt 0) {
                    $count=$stream.Read($buffer,0,[int][Math]::Min([long]$buffer.Length,$remaining))
                    if (!$count) { throw 'Unexpected end of engine archive.' }
                    $part.Write($buffer,0,$count)
                    $remaining-=$count
                }
            } finally { $part.Dispose() }
        }
    } finally { $stream.Dispose() }
}
if ((Get-FileHash -LiteralPath $file.FullName).Hash -cne $hash) { throw 'Archive changed during signing.' }
[IO.File]::WriteAllText((Join-Path $file.DirectoryName $name),($data|ConvertTo-Json),[Text.UTF8Encoding]::new($false))
