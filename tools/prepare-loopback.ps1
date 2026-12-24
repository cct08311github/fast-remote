# Makes the test computer accept Remote Desktop connections from itself. Only for the throwaway machines of GitHub.
$ErrorActionPreference = 'Stop'
if ($env:GITHUB_ACTIONS -ne 'true') { throw 'This changes the settings of the computer. It only runs on GitHub.' }

"Windows: $([Environment]::OSVersion.Version), $((Get-CimInstance Win32_OperatingSystem).Caption)"
"mstscax: $((Get-Item $env:windir/System32/mstscax.dll).VersionInfo.FileVersionRaw)"
"Session: $((Get-Process -Id $PID).SessionId), user $env:USERNAME"
query user 2>&1 | Out-String
Get-WindowsCapability -Online -Name 'OpenSSH*' | Format-Table Name, State | Out-String
Get-Service sshd, TermService -ErrorAction SilentlyContinue | Format-Table Name, Status, StartType | Out-String

$user = 'fastremote'
$bytes = [byte[]]::new(24)
[Security.Cryptography.RandomNumberGenerator]::Fill($bytes)
$password = 'Aa1!' + [Convert]::ToBase64String($bytes)
"::add-mask::$password"
New-LocalUser $user -Password (ConvertTo-SecureString $password -AsPlainText -Force) -PasswordNeverExpires | Out-Null
# By their fixed numbers, because the names depend on the language of Windows.
Add-LocalGroupMember -SID 'S-1-5-32-555' -Member $user
# Newer versions of Windows only let this group and administrators in over SSH.
if (Get-LocalGroup 'OpenSSH Users' -ErrorAction SilentlyContinue) { Add-LocalGroupMember 'OpenSSH Users' -Member $user; 'Added to OpenSSH Users' }
"FASTREMOTE_TEST_USER=$user" >> $env:GITHUB_ENV
"FASTREMOTE_TEST_PASSWORD=$password" >> $env:GITHUB_ENV

# Users that must not get in, for what the program says then. Their passwords are random too.
foreach ($kind in 'expired', 'disabled') {
    $name = "fr-$kind"
    $bytes = [byte[]]::new(24)
    [Security.Cryptography.RandomNumberGenerator]::Fill($bytes)
    $secret = 'Aa1!' + [Convert]::ToBase64String($bytes)
    "::add-mask::$secret"
    New-LocalUser $name -Password (ConvertTo-SecureString $secret -AsPlainText -Force) | Out-Null
    Add-LocalGroupMember -SID 'S-1-5-32-555' -Member $name
    if ($kind -eq 'expired') { net user $name /logonpasswordchg:yes | Out-Null } else { Disable-LocalUser $name }
    "FASTREMOTE_TEST_$($kind.ToUpper())_USER=$name" >> $env:GITHUB_ENV
    "FASTREMOTE_TEST_$($kind.ToUpper())_PASSWORD=$secret" >> $env:GITHUB_ENV
}

$server = 'HKLM:\SYSTEM\CurrentControlSet\Control\Terminal Server'
Set-ItemProperty $server fDenyTSConnections 0
Set-ItemProperty "$server\WinStations\RDP-Tcp" UserAuthentication 1
Start-Service TermService
auditpol /set /subcategory:'{0CCE9215-69AE-11D9-BED3-505054503030}' /failure:enable | Out-Null
# The first sign-in of a user asks about privacy on some versions of Windows.
New-Item 'HKLM:\SOFTWARE\Policies\Microsoft\Windows\OOBE' -Force | Set-ItemProperty -Name DisablePrivacyExperience -Value 1

# The checks ask the remote session itself how large its screen is. This runs there from the sign-in on.
$watch = "$env:ProgramData\fastremote-screen.ps1"
$screen = "$env:PUBLIC\fastremote-screen.txt"
@'
Add-Type -Namespace Check -Name Screen -MemberDefinition '[DllImport("user32.dll")] public static extern int GetSystemMetrics(int index); [DllImport("user32.dll")] public static extern bool SetProcessDPIAware();'
$null = [Check.Screen]::SetProcessDPIAware()
while ($true) {
    "$([Check.Screen]::GetSystemMetrics(0)) $([Check.Screen]::GetSystemMetrics(1))" | Set-Content "$env:PUBLIC\fastremote-screen.txt"
    Start-Sleep -Milliseconds 500
}
'@ | Set-Content $watch
Set-ItemProperty 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Run' FastRemoteScreen "powershell.exe -NoProfile -WindowStyle Hidden -ExecutionPolicy Bypass -File `"$watch`""
"FASTREMOTE_TEST_SIZE_FILE=$screen" >> $env:GITHUB_ENV

$listening = $false
foreach ($i in 1..30) {
    if (Get-NetTCPConnection -LocalPort 3389 -State Listen -ErrorAction SilentlyContinue) { $listening = $true; break }
    Start-Sleep 1
}
"Listening on 3389: $listening"

# A name and a certificate for it that this machine trusts, as a company does for its servers. Without this the program
# shows the warning of Windows, which is right but needs a person.
$name = 'loopback.test'
Add-Content "$env:windir\System32\drivers\etc\hosts" "`n127.0.0.2 $name"
# Windows refuses a sign-in to itself under another name, unless the name is on this list.
Set-ItemProperty 'HKLM:\SYSTEM\CurrentControlSet\Control\Lsa\MSV1_0' BackConnectionHostNames -Type MultiString -Value @($name)
Set-ItemProperty 'HKLM:\SYSTEM\CurrentControlSet\Control\Lsa' DisableLoopbackCheck -Type DWord -Value 1
$certificate = New-SelfSignedCertificate -DnsName $name -CertStoreLocation Cert:\LocalMachine\My -KeyExportPolicy NonExportable `
    -Provider 'Microsoft Software Key Storage Provider' -TextExtension @('2.5.29.37={text}1.3.6.1.5.5.7.3.1')
$key = [Security.Cryptography.X509Certificates.RSACertificateExtensions]::GetRSAPrivateKey($certificate).Key.UniqueName
icacls "$env:ProgramData\Microsoft\Crypto\Keys\$key" /grant '*S-1-5-20:R' | Out-Null
$trusted = [Security.Cryptography.X509Certificates.X509Store]::new('Root', 'LocalMachine')
$trusted.Open('ReadWrite')
$trusted.Add([Security.Cryptography.X509Certificates.X509Certificate2]::new($certificate.RawData))
$trusted.Close()
Get-CimInstance -Namespace root/cimv2/TerminalServices -ClassName Win32_TSGeneralSetting |
    Set-CimInstance -Property @{ SSLCertificateSHA1Hash = $certificate.Thumbprint }
"FASTREMOTE_TEST_HOST=$name" >> $env:GITHUB_ENV
"Certificate: $($certificate.Subject)"
Start-Service sshd
Select-String -Path "$env:ProgramData\ssh\sshd_config" -Pattern '^\s*(AllowGroups|PasswordAuthentication)' | ForEach-Object Line
