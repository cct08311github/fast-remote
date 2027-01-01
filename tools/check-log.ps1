# Starts the real program, ends it by force, and looks whether the next start says so in the log of errors. Then closes
# it as a person does, after which nothing may be left to say.
param([Parameter(Mandatory)][string]$Program)
$ErrorActionPreference = 'Stop'
$props = [xml](Get-Content -LiteralPath (Join-Path $PSScriptRoot '../Directory.Build.props') -Raw)
$version = $props.SelectSingleNode('/Project/PropertyGroup/Version').InnerText
if ($version -cnotmatch '^[0-9]+(?:\.[0-9]+){3}\z') { throw 'Expected a four-part version.' }
$data = Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) 'FastRemote'
$logs = Join-Path $data 'Logs'
# Use a fresh profile. The self-tests before this check must not have started the real log.
if (Test-Path -LiteralPath $data) { throw 'This check needs a fresh FastRemote profile.' }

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
    if (Read-Log) { throw 'Errors at a plain start.' }
    $first.Kill()
    if (-not $first.WaitForExit(30000)) { throw 'The first instance did not exit.' }

    $second = Start-Process $Program -PassThru
    Wait-For 'a second window' { $second.Refresh(); $second.MainWindowHandle -ne 0 }
    if ((Get-Item "$logs\running").Length -eq 0) { throw 'The second start left no mark.' }
    $text = Read-Log
    if (@($text.Trim() -split "`n").Count -ne 1 -or $text -notmatch ' kind=interrupted previousStart=\d{4}-') { throw 'The end by force was not noted, or more than that was.' }
    if (-not $text.Contains(" version=$version kind=interrupted ")) { throw 'The log did not keep the full build version.' }
    if (-not $second.CloseMainWindow() -or -not $second.WaitForExit(30000)) { throw 'The second instance did not close normally.' }
    if ($second.ExitCode -ne 0 -or (Get-Item "$logs\running").Length -ne 0) { throw 'A plain end counts as interrupted.' }
    if ((Read-Log) -cne $text) { throw 'A plain end added an error.' }
}
finally {
    foreach ($one in $first, $second) {
        if ($one) {
            try { if (-not $one.HasExited) { $one.Kill() } } finally { $one.Dispose() }
        }
    }
}
'The log says what it should.'
