# Run only on a fresh output of build_editions.py, using the publisher's Windows certificate.
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Launcher,
    [Parameter(Mandatory)][ValidatePattern('^[0-9A-Fa-f]{40}$')][string]$Thumbprint,
    [Parameter(Mandatory)][uri]$TimestampUrl,
    [Parameter(Mandatory)][string]$SignTool
)
$ErrorActionPreference = 'Stop'
if (!$TimestampUrl.IsAbsoluteUri -or $TimestampUrl.Scheme -ne 'https' -or $TimestampUrl.UserInfo) {
    throw 'An HTTPS RFC 3161 timestamp service is required.'
}
$tool = Get-Item -LiteralPath $SignTool
if ($tool.Name -ne 'signtool.exe' -or (Get-AuthenticodeSignature -LiteralPath $tool.FullName).Status -ne 'Valid') {
    throw 'Choose the signed SignTool executable from the Windows SDK.'
}
$exe = Get-Item -LiteralPath $Launcher
if ($exe.Name -ne 'Ultimate6.exe' -or $exe.VersionInfo.ProductName -notin 'Ultimate 6','Ultimate 6 Offline' -or
    $exe.VersionInfo.IsDebug -or (Get-AuthenticodeSignature -LiteralPath $exe.FullName).Status -ne 'NotSigned') {
    throw 'Expected a fresh unsigned Ultimate 6 release launcher.'
}
$cert = Get-Item -LiteralPath "Cert:\CurrentUser\My\$Thumbprint"
if (!$cert.HasPrivateKey -or $cert.Subject -eq $cert.Issuer -or
    $cert.EnhancedKeyUsageList.ObjectId -notcontains '1.3.6.1.5.5.7.3.3' -or !$cert.Verify()) {
    throw 'A trusted, valid code-signing certificate with a private key is required.'
}
& $tool.FullName sign /sha1 $Thumbprint /fd SHA256 /tr $TimestampUrl.AbsoluteUri /td SHA256 $exe.FullName
if ($LASTEXITCODE -ne 0) { throw 'Signing or timestamping failed.' }
& $tool.FullName verify /pa /v $exe.FullName
if ($LASTEXITCODE -ne 0) { throw 'Authenticode verification failed.' }
$signature = Get-AuthenticodeSignature -LiteralPath $exe.FullName
if ($signature.Status -ne 'Valid' -or $signature.SignerCertificate.Thumbprint -ne $Thumbprint -or
    !$signature.TimeStamperCertificate) { throw 'Unexpected signer or missing timestamp.' }
