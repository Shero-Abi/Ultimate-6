# Optional branded fonts. Both licenses are in Art/Fonts.
$ErrorActionPreference = 'Stop'
$folder = Join-Path $PSScriptRoot 'Art\Fonts'
function Get-LauncherFont([string]$Path, [string]$Name, [string]$Expected) {
    $file = Join-Path $folder $Name
    if (Test-Path -LiteralPath $file) {
        if ((Get-FileHash -LiteralPath $file).Hash -eq $Expected) { return }
        throw "Different local file already present: $Name"
    }
    $temp = Join-Path $folder ([IO.Path]::GetRandomFileName())
    try {
        Invoke-WebRequest -UseBasicParsing -Uri "https://raw.githubusercontent.com/google/fonts/main/ofl/$Path" -OutFile $temp
        if ((Get-FileHash -LiteralPath $temp).Hash -ne $Expected) { throw "Unexpected font checksum: $Name" }
        [IO.File]::Move($temp, $file)
    } finally {
        if (Test-Path -LiteralPath $temp) { Remove-Item -LiteralPath $temp }
    }
}
Get-LauncherFont 'bebasneue/BebasNeue-Regular.ttf' 'bebasneue-BebasNeue-Regular.ttf' '08E4623805102D819F58601E46E345648846075E363B2CEB23313C2D1C83EC73'
Get-LauncherFont 'outfit/Outfit%5Bwght%5D.ttf' 'outfit-Outfit-wght.ttf' 'FC7287273E66929776E2BA54F144FE699080BEC29F61BF649D70D871468AEADE'
