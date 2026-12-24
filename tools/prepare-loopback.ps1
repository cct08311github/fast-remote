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
"FASTREMOTE_TEST_USER=$user" >> $env:GITHUB_ENV
"FASTREMOTE_TEST_PASSWORD=$password" >> $env:GITHUB_ENV

$server = 'HKLM:\SYSTEM\CurrentControlSet\Control\Terminal Server'
Set-ItemProperty $server fDenyTSConnections 0
Set-ItemProperty "$server\WinStations\RDP-Tcp" UserAuthentication 1
Start-Service TermService
auditpol /set /subcategory:'{0CCE9215-69AE-11D9-BED3-505054503030}' /failure:enable | Out-Null
# The first sign-in of a user asks about privacy on some versions of Windows.
New-Item 'HKLM:\SOFTWARE\Policies\Microsoft\Windows\OOBE' -Force | Set-ItemProperty -Name DisablePrivacyExperience -Value 1

$listening = $false
foreach ($i in 1..30) {
    if (Get-NetTCPConnection -LocalPort 3389 -State Listen -ErrorAction SilentlyContinue) { $listening = $true; break }
    Start-Sleep 1
}
"Listening on 3389: $listening"

# Trust the certificate that this machine made for itself, as a company does for its servers. Without this the program
# shows the warning of Windows, which is right but needs a person.
$print = (Get-CimInstance -Namespace root/cimv2/TerminalServices -ClassName Win32_TSGeneralSetting).SSLCertificateSHA1Hash
$certificate = Get-Item "Cert:\LocalMachine\Remote Desktop\$print"
$trusted = [Security.Cryptography.X509Certificates.X509Store]::new('Root', 'LocalMachine')
$trusted.Open('ReadWrite')
$trusted.Add([Security.Cryptography.X509Certificates.X509Certificate2]::new($certificate.RawData))
$trusted.Close()
"Trusted: $($certificate.Subject)"
