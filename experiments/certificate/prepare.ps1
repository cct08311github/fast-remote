# For the experiment about certificates, after tools/prepare-loopback.ps1 and tools/prepare-nla-server.ps1, only on a
# throwaway computer of GitHub. The relay has to have the private key of each server, so that the binding of CredSSP holds:
# this computer's Remote Desktop gets a certificate with a key that can be taken out (its own cannot), and the key of the
# server in WSL is copied out. With -Restore, everything is put back.
param([switch]$Restore)
$ErrorActionPreference = 'Stop'
if ($env:GITHUB_ACTIONS -ne 'true') { throw 'This changes the settings of the computer. It only runs on GitHub.' }
$dir = "$env:RUNNER_TEMP\certificate"
$listener = Get-CimInstance -Namespace root/cimv2/TerminalServices -ClassName Win32_TSGeneralSetting

if ($Restore) {
    if (Test-Path "$dir\before.txt") {
        $listener | Set-CimInstance -Property @{ SSLCertificateSHA1Hash = (Get-Content "$dir\before.txt") }
        "The certificate of Remote Desktop is put back"
    }
    # The authority of one of the cases, should the run have been stopped before it took it out itself.
    Get-ChildItem Cert:\LocalMachine\Root | Where-Object Subject -eq 'CN=FastRemote experiment CA' | Remove-Item
    if (Test-Path "$dir\made.txt") { Remove-Item "Cert:\LocalMachine\My\$(Get-Content "$dir\made.txt")" -DeleteKey }
    if (Test-Path "$dir\audit.csv") { auditpol /restore /file:"$dir\audit.csv" | Out-Null; "The audit policy is put back" }
    Remove-Item $dir, C:\target\experiment.key -Recurse -Force -ErrorAction Ignore
    exit 0
}

New-Item $dir -ItemType Directory -Force | Out-Null
# Sign-ins that pass and fail (4624, 4625) and the checking of credentials (4776), by their fixed numbers.
auditpol /backup /file:"$dir\audit.csv" | Out-Null
foreach ($kind in '0CCE9215-69AE-11D9-BED3-505054503030', '0CCE923F-69AE-11D9-BED3-505054503030') {
    auditpol /set /subcategory:"{$kind}" /success:enable /failure:enable | Out-Null
    if ($LASTEXITCODE) { throw "auditpol: $LASTEXITCODE" }
}

$listener.SSLCertificateSHA1Hash | Set-Content "$dir\before.txt"
$certificate = New-SelfSignedCertificate -DnsName loopback.test -CertStoreLocation Cert:\LocalMachine\My -KeyExportPolicy Exportable `
    -Provider 'Microsoft Software Key Storage Provider' -TextExtension @('2.5.29.37={text}1.3.6.1.5.5.7.3.1')
$certificate.Thumbprint | Set-Content "$dir\made.txt"
$key = [Security.Cryptography.X509Certificates.RSACertificateExtensions]::GetRSAPrivateKey($certificate).Key.UniqueName
# For the account that Remote Desktop runs as.
icacls "$env:ProgramData\Microsoft\Crypto\Keys\$key" /grant '*S-1-5-20:R' | Out-Null
$listener | Set-CimInstance -Property @{ SSLCertificateSHA1Hash = $certificate.Thumbprint }
$bytes = [byte[]]::new(24)
[Security.Cryptography.RandomNumberGenerator]::Fill($bytes)
$secret = [Convert]::ToHexString($bytes)
"::add-mask::$secret"
Export-PfxCertificate -Cert $certificate -FilePath "$dir\w.pfx" -Password (ConvertTo-SecureString $secret -AsPlainText -Force) | Out-Null
"CERT_W_KEY=$dir\w.pfx" >> $env:GITHUB_ENV
"CERT_W_KEY_PASSWORD=$secret" >> $env:GITHUB_ENV

# Without the server in WSL, its cases are told as not measured, and those of this computer still run.
if (Test-Path C:\target\target.cer) {
    wsl -d target -u root -- bash -c 'cp "$(find /root -name shadow.key | head -n 1)" /mnt/c/target/experiment.key'
    if (-not $LASTEXITCODE -and (Test-Path C:\target\experiment.key)) {
        "CERT_F_KEY=C:\target\experiment.key" >> $env:GITHUB_ENV
        "The key of the server in WSL is copied"
    }
    else { "::warning::the key of the server in WSL was not copied: $LASTEXITCODE" }
    $global:LASTEXITCODE = 0
}
else { "::warning::there is no server in WSL" }
