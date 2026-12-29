# For the experiment about windows, after tools/prepare-loopback.ps1, only on a throwaway computer of GitHub. The
# certificate of Remote Desktop is taken out of Root, so that it is not trusted, as the self-signed one of a company
# server; and a script is added that prints inside the remote session when a scene asks for it.
$ErrorActionPreference = 'Stop'
if ($env:GITHUB_ACTIONS -ne 'true') { throw 'This changes the settings of the computer. It only runs on GitHub.' }

$store = [Security.Cryptography.X509Certificates.X509Store]::new('Root', 'LocalMachine')
$store.Open('ReadWrite')
$found = @($store.Certificates | Where-Object Subject -eq 'CN=loopback.test')
foreach ($certificate in $found) { $store.Remove($certificate) }
$store.Close()
if (-not $found) { throw 'the certificate of prepare-loopback.ps1 is not in Root' }
"Taken out of Root: $($found.Count) certificate(s) of loopback.test"

# Runs in the remote session from the sign-in on. A flag file holds the number of one request.
$print = "$env:ProgramData\fastremote-print.ps1"
@'
$flag = "$env:PUBLIC\fastremote-print.flag"
$out = "$env:PUBLIC\fastremote-print.txt"
$done = ''
while ($true) {
    Start-Sleep -Seconds 1
    $id = "$(Get-Content $flag -ErrorAction Ignore)"
    if (-not $id -or $id -eq $done) { continue }
    $done = $id
    $printer = $null
    foreach ($i in 1..60) {
        $printer = Get-Printer | Where-Object Name -like '*Print to PDF*redirected*' | Select-Object -First 1
        if ($printer) { break }
        Start-Sleep -Seconds 1
    }
    $lines = @("id=$id", "printers: $((Get-Printer).Name -join '; ')")
    if (-not $printer) { $lines += 'done: no redirected printer' }
    else {
        $lines | Set-Content $out
        try { 'One made-up line to print.' | Out-Printer -Name $printer.Name; $lines += "done: printed to $($printer.Name)" }
        catch { $lines += "done: printing failed: $("$_" -replace '\s+', ' ')" }
    }
    $lines | Set-Content $out
}
'@ | Set-Content $print
Set-ItemProperty 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Run' FastRemotePrint "powershell.exe -NoProfile -WindowStyle Hidden -ExecutionPolicy Bypass -File `"$print`""
"The script for printing is added"
