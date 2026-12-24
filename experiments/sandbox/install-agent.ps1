# Lets remote-agent.ps1 run at the sign-in of the test user. After tools/prepare-loopback.ps1, only on the throwaway
# machines of GitHub.
$ErrorActionPreference = 'Stop'
if ($env:GITHUB_ACTIONS -ne 'true') { throw 'This changes the settings of the computer. It only runs on GitHub.' }
$agent = "$env:ProgramData\fastremote-sandbox-agent.ps1"
Copy-Item "$PSScriptRoot\remote-agent.ps1" $agent
Set-ItemProperty 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Run' FastRemoteSandbox "powershell.exe -STA -NoProfile -WindowStyle Hidden -ExecutionPolicy Bypass -File `"$agent`""
