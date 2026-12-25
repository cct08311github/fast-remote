# Issue 21, experiment 2: an identity of its own for each connection process. One command, on a throwaway computer of
# GitHub only, from the root of the repository: pwsh experiments/identity/run.ps1
# Writes experiments/identity/results/table.md and log.txt.
$ErrorActionPreference = 'Stop'
if ($env:GITHUB_ACTIONS -ne 'true') { throw 'This changes the settings of the computer. It only runs on GitHub.' }
$root = (Resolve-Path "$PSScriptRoot/../..").Path
$results = (New-Item "$PSScriptRoot/results" -ItemType Directory -Force).FullName
$published = "$root/artifacts/identity"
dotnet publish "$PSScriptRoot/Identity.csproj" -c Release -r win-x64 -o $published
if ($LASTEXITCODE) { throw "publish: $LASTEXITCODE" }
# Read and run for a restricted token (Users) and for an AppContainer (ALL APPLICATION PACKAGES), and the parent, a
# normal user, writes its pictures.
icacls $published /grant '*S-1-5-32-545:(OI)(CI)RX' '*S-1-15-2-1:(OI)(CI)RX' /Q
if ($LASTEXITCODE) { throw "icacls program: $LASTEXITCODE" }
icacls $results /grant '*S-1-5-32-545:(OI)(CI)M' /Q
if ($LASTEXITCODE) { throw "icacls results: $LASTEXITCODE" }

# The server with accounts of its own, unless an earlier step of the job has set it up. What the script leaves for
# later steps is taken over here.
if (-not $env:FASTREMOTE_NLA_SERVER) {
    $before = @(Get-Content $env:GITHUB_ENV -ErrorAction Ignore).Count
    & "$root/tools/prepare-nla-server.ps1"
    foreach ($line in @(Get-Content $env:GITHUB_ENV) | Select-Object -Skip $before) {
        $name, $value = $line -split '=', 2
        Set-Item "env:$name" $value
    }
}
# The name of the server leads straight to it: an AppContainer may not connect to the computer's own loopback address.
$address = ($env:FASTREMOTE_NLA_SERVER -split ':')[0]
$hosts = "$env:windir\System32\drivers\etc\hosts"
$kept = @(Get-Content $hosts) | Where-Object { $_ -notmatch '\btarget\.test\b' }
Set-Content $hosts ($kept + "$address target.test")
Clear-DnsClientCache

& "$published/Identity.exe" outer $results
exit $LASTEXITCODE
