# Starts the real program, ends it by force, and looks whether the next start says so in the log of errors. Then closes
# it as a person does, after which nothing may be left to say.
param([Parameter(Mandatory)][string]$Program)
$ErrorActionPreference = 'Stop'
$logs = "$env:LOCALAPPDATA\FastRemote\Logs"
if (Test-Path $logs) { Remove-Item $logs -Recurse }

function Wait-For([string]$what, [scriptblock]$so) {
    $until = (Get-Date).AddSeconds(30)
    while (-not (& $so)) {
        if ((Get-Date) -gt $until) { throw "Waited in vain: $what" }
        Start-Sleep -Milliseconds 100
    }
}
# The program keeps the file open.
function Read-Log {
    $file = [IO.File]::Open("$logs\errors.log", 'Open', 'Read', 'ReadWrite, Delete')
    try { [IO.StreamReader]::new($file).ReadToEnd() } finally { $file.Dispose() }
}

$first = Start-Process $Program -PassThru
$second = $null
try {
    Wait-For 'a window' { $first.Refresh(); $first.MainWindowHandle -ne 0 }
    if ((Get-Item "$logs\running").Length -eq 0) { throw 'The log was not started.' }
    if ($text = Read-Log) { throw "Errors at a plain start: $text" }
    $first.Kill(); $first.WaitForExit()

    $second = Start-Process $Program -PassThru
    Wait-For 'a second window' { $second.Refresh(); $second.MainWindowHandle -ne 0 }
    $text = Read-Log
    $text
    if (@($text.Trim() -split "`n").Count -ne 1 -or $text -notmatch ' kind=interrupted previousStart=\d{4}-') { throw 'The end by force was not noted, or more than that was.' }
    Wait-For 'the end' { [void]$second.CloseMainWindow(); $second.WaitForExit(500) }
    if ((Get-Item "$logs\running").Length -ne 0) { throw 'A plain end counts as interrupted.' }
}
finally {
    foreach ($one in $first, $second) { if ($one -and -not $one.HasExited) { $one.Kill() } }
}
'The log says what it should.'
