# Only the disposable windows-2025 worker of the GitHub Actions input method job.
$ErrorActionPreference = 'Stop'
if ($env:GITHUB_ACTIONS -ne 'true' -or $env:FASTREMOTE_IME_RUNNER -ne 'github-hosted' -or $env:RUNNER_OS -ne 'Windows') {
    throw 'Input method setup requires a GitHub-hosted Windows runner.'
}
$caption = (Get-CimInstance Win32_OperatingSystem).Caption
if ($caption -notmatch '\bWindows Server 2025\b') { throw 'Expected the Windows Server 2025 runner.' }

$clsid = '{B115690A-EA02-48D5-A231-E3578D2FDF80}'
$tip = "0404:$clsid{B2F9C502-1742-11D4-9790-0080C882687E}"

"Windows: $([Environment]::OSVersion.Version), $caption"
$feature = 'Language.Basic~~~zh-TW~0.0.1.0'
$before = (Get-WindowsCapability -Online -Name $feature -ErrorAction Stop).State
"Before $($feature): $before"
if ($before -ne 'Installed') {
    $clock = [Diagnostics.Stopwatch]::StartNew()
    $result = Add-WindowsCapability -Online -Name $feature -ErrorAction Stop
    "Time taken: $([int]$clock.Elapsed.TotalSeconds) s"
    if ($result.RestartNeeded) { throw 'Language.Basic would require a restart.' }
}
$state = (Get-WindowsCapability -Online -Name $feature -ErrorAction Stop).State
"Feature $($feature): $state"
if ($state -ne 'Installed') { throw 'Traditional Chinese is not installed on this worker.' }
"IME_FEATURE=$($feature): $state" | Out-File -FilePath $env:GITHUB_ENV -Append -Encoding utf8

try {
    # Added to the languages that are there, so that the others stay.
    $languages = Get-WinUserLanguageList
    if (-not ($languages | Where-Object LanguageTag -like 'zh-Hant*')) { $languages.Add('zh-Hant-TW') }
    $chinese = $languages | Where-Object LanguageTag -like 'zh-Hant*' | Select-Object -First 1
    $chinese.InputMethodTips.Clear()
    $chinese.InputMethodTips.Add($tip)
    Set-WinUserLanguageList $languages -Force
    Set-WinDefaultInputMethodOverride $tip
} catch { "The language list could not be changed: $_" }

"ctfmon running: $([bool](Get-Process ctfmon -ErrorAction SilentlyContinue))"

try { Get-WinUserLanguageList | ForEach-Object { "Language $($_.LanguageTag): $($_.InputMethodTips -join ', ')" } } catch { "No language list: $_" }
