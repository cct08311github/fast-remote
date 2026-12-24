# Makes Traditional Chinese with Microsoft Bopomofo usable for the current user. Only for the throwaway machines of GitHub.
# A part that is missing is not an error here: the check then says that it could not test.
$ErrorActionPreference = 'Stop'
if ($env:GITHUB_ACTIONS -ne 'true') { throw 'This changes the settings of the computer. It only runs on GitHub.' }

$clsid = '{B115690A-EA02-48D5-A231-E3578D2FDF80}'
$tip = "0404:$clsid{B2F9C502-1742-11D4-9790-0080C882687E}"

# The library of the input method, or nothing when it is not registered or the file is not there.
function Get-Bopomofo {
    $key = "Registry::HKEY_LOCAL_MACHINE\SOFTWARE\Classes\CLSID\$clsid\InprocServer32"
    if (-not (Test-Path -LiteralPath $key)) { return }
    $file = [Environment]::ExpandEnvironmentVariables((Get-Item -LiteralPath $key).GetValue(''))
    if ($file -and (Test-Path -LiteralPath $file)) { $file }
}

# The files of the input method and its dictionaries: how many there are and how large they are.
function Show-Files {
    foreach ($folder in "$env:windir\System32\IME\IMETC", "$env:windir\IME\IMETC", "$env:windir\System32\InputMethod\CHT", "$env:windir\InputMethod\CHT") {
        $files = @(Get-ChildItem -LiteralPath $folder -File -Recurse -ErrorAction SilentlyContinue)
        "  $folder : $($files.Count) files, $([long]($files | Measure-Object Length -Sum).Sum) bytes"
    }
}

"Windows: $([Environment]::OSVersion.Version), $((Get-CimInstance Win32_OperatingSystem).Caption)"
"PowerShell $($PSVersionTable.PSVersion), session $((Get-Process -Id $PID).SessionId), user $env:USERNAME"
"Bopomofo library before: $(Get-Bopomofo)"
"CHT folder: $(Test-Path "$env:windir\System32\InputMethod\CHT")"
Show-Files
"Legacy .ime files in System32: $((Get-ChildItem "$env:windir\System32\*.ime" -ErrorAction SilentlyContinue).Name -join ', ')"

# Without this service ctfmon cannot start the input methods, says Microsoft. TabletInputService is its older name.
$services = @(Get-Service TextInputManagementService, TabletInputService -ErrorAction SilentlyContinue)
if (-not $services) { 'Text Input Management Service: not on this computer' }
foreach ($service in $services) {
    "Service $($service.Name) before: $($service.Status), $($service.StartType)"
    try {
        if ($service.StartType -eq 'Disabled') { Set-Service $service.Name -StartupType Manual }
        if ($service.Status -ne 'Running') { Start-Service $service.Name }
    } catch { "The service could not be started: $_" }
    $after = Get-Service $service.Name
    "Service $($after.Name) after: $($after.Status), $($after.StartType)"
}

# The library can be there without the language feature that belongs to it, so the feature itself is asked.
foreach ($feature in 'Language.Basic~~~zh-TW~0.0.1.0', 'Language.Fonts.Hant~~~und-HANT~0.0.1.0') {
    try { $state = (Get-WindowsCapability -Online -Name $feature).State } catch { $state = "unknown: $_" }
    "Feature $feature before: $state"
    if ("$state" -eq 'Installed') { continue }
    "Installing $feature, at most 8 minutes"
    $job = Start-Job { param($name) Add-WindowsCapability -Online -Name $name } -ArgumentList $feature
    if (Wait-Job $job -Timeout 480) {
        try { Receive-Job $job | Out-String } catch { "The installation failed: $_" }
    } else {
        'The installation did not finish in time.'
        Stop-Job $job
    }
    try { "Feature $feature after: $((Get-WindowsCapability -Online -Name $feature).State)" } catch { "No state of the feature: $_" }
}
"Bopomofo library after: $(Get-Bopomofo)"
Show-Files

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

# Started again, so that it sees what was installed and set.
Get-Process ctfmon -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
Start-Sleep 1
if (-not (Get-Process ctfmon -ErrorAction SilentlyContinue)) { Start-Process "$env:windir\System32\ctfmon.exe" }
Start-Sleep 3
Get-Process ctfmon, TextInputHost, ChtIME -ErrorAction SilentlyContinue | ForEach-Object { "Process $($_.Name), session $($_.SessionId)" }
"ctfmon running: $([bool](Get-Process ctfmon -ErrorAction SilentlyContinue))"

try { Get-WinUserLanguageList | ForEach-Object { "Language $($_.LanguageTag): $($_.InputMethodTips -join ', ')" } } catch { "No language list: $_" }
try { Get-WindowsCapability -Online -Name 'Language.*zh-TW*' | Format-Table Name, State -AutoSize | Out-String -Width 200 } catch { "No list of features: $_" }
