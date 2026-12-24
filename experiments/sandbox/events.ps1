# What the server side of this computer noted from the moment the attempt at low integrity began. At most 40 lines.
param([string]$Since)
$from = [datetime](Get-Content $Since -Raw).Trim()
$lines = @()
$lines += Get-WinEvent -FilterHashtable @{ LogName = 'Security'; Id = 4624, 4625; StartTime = $from } -ErrorAction SilentlyContinue |
    Sort-Object TimeCreated | ForEach-Object {
        $data = @{}
        ([xml]$_.ToXml()).Event.EventData.Data | ForEach-Object { $data[$_.Name] = $_.'#text' }
        if ($data.TargetUserName -eq $env:FASTREMOTE_TEST_USER) {
            $elevated = switch ($data.ElevatedToken) { '%%1842' { 'yes' } '%%1843' { 'no' } default { '-' } }
            "Security $($_.Id) level $($_.Level): logon type $($data.LogonType), status $($data.Status) $($data.SubStatus), elevated $elevated, package $($data.AuthenticationPackageName)"
        }
    } | Select-Object -First 10
foreach ($log in 'Microsoft-Windows-TerminalServices-RemoteConnectionManager/Operational',
    'Microsoft-Windows-TerminalServices-LocalSessionManager/Operational',
    'Microsoft-Windows-RemoteDesktopServices-RdpCoreTS/Operational') {
    $name = ($log -split '[-/]')[-2]
    $lines += Get-WinEvent -FilterHashtable @{ LogName = $log; StartTime = $from } -ErrorAction SilentlyContinue | Sort-Object TimeCreated |
        Select-Object -First 10 | ForEach-Object {
            $text = ("$($_.Message)" -replace '\s+', ' ')
            "$name $($_.Id) level $($_.Level): $($text.Substring(0, [Math]::Min(160, $text.Length)))"
        }
}
"events from $from on:"
$lines | Select-Object -First 40
