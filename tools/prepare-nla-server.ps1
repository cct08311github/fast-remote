# Sets up, on a throwaway machine of GitHub only, a Remote Desktop server inside WSL that does not share the accounts of
# Windows. Its certificate is not trusted, so the program asks about it, as for a person's server. For the check of a
# sign-in at low integrity, tests/FastRemote.WindowsCheck/LowSignIn.cs.
$ErrorActionPreference = 'Stop'
if ($env:GITHUB_ACTIONS -ne 'true') { throw 'This changes the settings of the computer. It only runs on GitHub.' }
$env:WSL_UTF8 = '1'
$dir = 'C:\target'
New-Item $dir -ItemType Directory -Force | Out-Null

curl.exe -sSfL --max-time 300 -o "$dir\ubuntu.wsl" https://releases.ubuntu.com/noble/ubuntu-24.04.5-wsl-amd64.wsl
if ($LASTEXITCODE) { throw "download failed: $LASTEXITCODE" }
if ((Get-FileHash "$dir\ubuntu.wsl" -Algorithm SHA256).Hash -ne 'bb415d824822c4b878125729af451a5d18fb13d1cf5cbed9a7393ad64ac6039e') { throw 'the download is not the expected file' }

# Version 2 where the machine can, else version 1. Either way the server's NTLM is its own code, not Windows'.
$version = 2
wsl --import target "$dir\fs2" "$dir\ubuntu.wsl" --version 2
if (-not $LASTEXITCODE) { wsl -d target -u root -- true }
if ($LASTEXITCODE) {
    "WSL 2 did not start ($LASTEXITCODE), using WSL 1"
    wsl --unregister target
    $version = 1
    wsl --import target "$dir\fs1" "$dir\ubuntu.wsl" --version 1
    if ($LASTEXITCODE) { throw "WSL 1 did not import: $LASTEXITCODE" }
}
"WSL version $version"

$bytes = [byte[]]::new(24)
[Security.Cryptography.RandomNumberGenerator]::Fill($bytes)
$password = 'Aa1!' + [Convert]::ToHexString($bytes)
"::add-mask::$password"
$env:TARGET_PASSWORD = $password
$env:WSLENV = 'TARGET_PASSWORD'
Copy-Item "$PSScriptRoot\nla-server.sh" "$dir\target.sh"
wsl -d target -u root -- bash -c "tr -d '\r' < /mnt/c/target/target.sh > /root/target.sh && bash /root/target.sh"
if ($LASTEXITCODE) { throw "the target was not set up: $LASTEXITCODE" }
# The check is about a certificate that Windows does not trust.
$thumbprint = [Security.Cryptography.X509Certificates.X509Certificate2]::new("$dir\target.cer").Thumbprint
foreach ($store in 'Cert:\LocalMachine\Root', 'Cert:\CurrentUser\Root') {
    if (Test-Path "$store\$thumbprint") { throw "the server's certificate is already trusted in $store" }
}

$address = '127.0.0.1'
if ($version -eq 2) { $address = ((wsl -d target -u root -- hostname -I) -split '\s+')[0] }
Add-Content "$env:windir\System32\drivers\etc\hosts" "`n127.0.0.1 target.test"
# A second name at the address of WSL 2, which is not one of this computer: the product's own containers reach it without
# a loopback exemption. WSL 1 has no such address, and the two values are then empty.
$directHost, $directPort = '', ''
if ($version -eq 2) {
    Add-Content "$env:windir\System32\drivers\etc\hosts" "$address direct.test"
    $directHost, $directPort = 'direct.test', '3390'
}
Start-Process wsl.exe -ArgumentList '-d', 'target', '-u', 'root', '--', 'bash', '/root/serve.sh' -WindowStyle Hidden
$listening = $false
foreach ($i in 1..30) {
    Start-Sleep 1
    $probe = [Net.Sockets.TcpClient]::new()
    try { $probe.Connect($address, 3390); $listening = $true } catch { } finally { $probe.Dispose() }
    if ($listening) { break }
}
if (-not $listening) { Get-Content "$dir\server.log" | Where-Object { $_ -notmatch '^\s+[/+-]|[0-9a-f]{32}|([0-9a-f]{2}[ :]){8}' } | Select-Object -Last 20; throw "no server on ${address}:3390" }
"the server listens on ${address}:3390"

"FASTREMOTE_TEST_USER=fr-target" >> $env:GITHUB_ENV
"FASTREMOTE_TEST_PASSWORD=$password" >> $env:GITHUB_ENV
"FASTREMOTE_TEST_HOST=target.test" >> $env:GITHUB_ENV
"FASTREMOTE_NLA_SERVER=${address}:3390" >> $env:GITHUB_ENV
"FASTREMOTE_NLA_DIRECT_HOST=$directHost" >> $env:GITHUB_ENV
"FASTREMOTE_NLA_DIRECT_PORT=$directPort" >> $env:GITHUB_ENV
"FASTREMOTE_NLA_EVENTS=$dir\events.txt" >> $env:GITHUB_ENV
"FASTREMOTE_NLA_LOG=$dir\server.log" >> $env:GITHUB_ENV
"FASTREMOTE_NLA_CERTIFICATE=$dir\target.cer" >> $env:GITHUB_ENV
