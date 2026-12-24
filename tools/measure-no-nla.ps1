# Sets the Remote Desktop server of the test computer to sign-in without Network Level Authentication, measures what the
# program does with it, and puts the old values back. Only for the throwaway machines of GitHub.
param([Parameter(Mandatory)][string]$Check, [Parameter(Mandatory)][string]$Program, [Parameter(Mandatory)][string]$Results)
$ErrorActionPreference = 'Stop'
if ($env:GITHUB_ACTIONS -ne 'true' -or $env:RUNNER_ENVIRONMENT -ne 'github-hosted') { throw 'This changes the settings of the computer. It only runs on a throwaway computer of GitHub.' }

$key = 'HKLM:\SYSTEM\CurrentControlSet\Control\Terminal Server\WinStations\RDP-Tcp'
$names = 'SecurityLayer', 'UserAuthentication'
$null = New-Item -ItemType Directory -Force $Results

function Read-Values {
    $all = Get-ItemProperty $key
    $values = @{}
    foreach ($name in $names) { $values[$name] = $all.$name }
    $values
}

function Show-Values($values) { "SecurityLayer $($values.SecurityLayer), UserAuthentication $($values.UserAuthentication)" }

# The answer of the server to a connection request that asks for TLS or CredSSP (MS-RDPBCGR 2.2.1.1 and 2.2.1.2).
function Get-ServerAnswer {
    $client = [Net.Sockets.TcpClient]::new()
    try {
        $client.Connect('127.0.0.1', 3389)
        $stream = $client.GetStream()
        $stream.ReadTimeout = 5000
        [byte[]]$request = 3, 0, 0, 19, 14, 0xE0, 0, 0, 0, 0, 0, 1, 0, 8, 0, 3, 0, 0, 0
        $stream.Write($request, 0, $request.Length)
        $buffer = [byte[]]::new(64)
        $length = 0
        while ($length -lt 4 -or $length -lt $buffer[3]) {
            $count = $stream.Read($buffer, $length, $buffer.Length - $length)
            if ($count -eq 0) { break }
            $length += $count
        }
        if ($length -eq 0) { throw 'The server closed the connection without an answer.' }
        $hex = [Convert]::ToHexString($buffer, 0, $length)
        if ($length -lt 19) { return @{ Kind = 'none'; Value = 0; Text = "no negotiation data: $hex" } }
        $value = [BitConverter]::ToUInt32($buffer, 15)
        $kind = switch ($buffer[11]) { 2 { 'selected' } 3 { 'refused' } default { 'other' } }
        @{ Kind = $kind; Value = $value; Text = "$kind $value ($hex)" }
    }
    finally { $client.Dispose() }
}

# Restarts the server so that the values are in force, and waits until it answers.
function Restart-Server {
    $helper = Get-Service UmRdpService -ErrorAction SilentlyContinue
    $wasRunning = $helper -and $helper.Status -eq 'Running'
    Restart-Service TermService -Force
    if ($wasRunning) { Start-Service UmRdpService }
    $last = 'nothing'
    foreach ($i in 1..60) {
        try { return Get-ServerAnswer }
        catch { $last = $_.Exception.Message }
        Start-Sleep 1
    }
    throw "The server does not answer on port 3389 after the restart: $last"
}

function Set-Values($values) {
    foreach ($name in $names) {
        if ($null -eq $values[$name]) { Remove-ItemProperty $key $name -ErrorAction SilentlyContinue }
        else { Set-ItemProperty $key $name $values[$name] -Type DWord }
    }
}

$old = Read-Values
"Present values: $(Show-Values $old)"
try { "Present answer: $((Get-ServerAnswer).Text)" } catch { "Present answer: none, $($_.Exception.Message)" }
$failed = $false
# A count of no sign-ins only says something when a failed one is found: one with the server as it is, with NLA.
try {
    if ($old.UserAuthentication -ne 1) { throw "UserAuthentication is $($old.UserAuthentication), so this is not the server with NLA." }
    & $Check $Program $Results --no-nla 'the present settings (control)' control
    if ($LASTEXITCODE -ne 0) { "::error::NOT TESTED: the control failed."; $failed = $true }
}
catch {
    "::error::NOT TESTED control: $($_.Exception.Message)"
    $failed = $true
}
try {
    foreach ($case in @{ Layer = 0; Demand = 'require' }, @{ Layer = 1; Demand = 'print' }, @{ Layer = 2; Demand = 'print' }) {
        $setting = "SecurityLayer $($case.Layer), UserAuthentication 0"
        try {
            Set-Values @{ SecurityLayer = $case.Layer; UserAuthentication = 0 }
            $answer = Restart-Server
            $now = Read-Values
            "Set and read back: $(Show-Values $now)"
            "To a request for TLS or CredSSP the server says: $($answer.Text)"
            Add-Content "$Results/facts-no-nla.txt" "${setting}: read back $(Show-Values $now); the server says $($answer.Text)"
            if ($now.SecurityLayer -ne $case.Layer -or $now.UserAuthentication -ne 0) { throw 'The values did not stay.' }
            # With the old security layer a server cannot choose TLS or CredSSP. If this one does, the setting is not in force.
            if ($case.Layer -eq 0 -and $answer.Kind -eq 'selected' -and $answer.Value -ne 0) { throw "The server still chooses protocol $($answer.Value)." }
            & $Check $Program $Results --no-nla $setting $case.Demand
            if ($LASTEXITCODE -ne 0) { $failed = $true }
        }
        catch {
            "::error::NOT TESTED ${setting}: $($_.Exception.Message)"
            $failed = $true
        }
    }
}
finally {
    Set-Values $old
    $null = Restart-Server
    $now = Read-Values
    "Put back and read: $(Show-Values $now)"
    foreach ($name in $names) {
        if ($now[$name] -ne $old[$name]) { "::error::$name is $($now[$name]) and was $($old[$name])."; $failed = $true }
    }
}
if ($failed) { exit 1 }
