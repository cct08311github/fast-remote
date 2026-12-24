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

"Windows: $([Environment]::OSVersion.Version), $((Get-CimInstance Win32_OperatingSystem).Caption)"
"PowerShell $($PSVersionTable.PSVersion), session $((Get-Process -Id $PID).SessionId), user $env:USERNAME"
"Bopomofo library before: $(Get-Bopomofo)"
"CHT folder: $(Test-Path "$env:windir\System32\InputMethod\CHT")"
"Legacy .ime files in System32: $((Get-ChildItem "$env:windir\System32\*.ime" -ErrorAction SilentlyContinue).Name -join ', ')"

if (-not (Get-Bopomofo) -or -not (Test-Path "$env:windir\System32\InputMethod\CHT")) {
    'Installing the basic language feature for zh-TW, at most 10 minutes'
    $job = Start-Job { Add-WindowsCapability -Online -Name 'Language.Basic~~~zh-TW~0.0.1.0' }
    if (Wait-Job $job -Timeout 600) {
        try { Receive-Job $job | Out-String } catch { "The installation failed: $_" }
    } else {
        'The installation did not finish in time.'
        Stop-Job $job
    }
    "Bopomofo library after: $(Get-Bopomofo)"
}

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

if (-not (Get-Process ctfmon -ErrorAction SilentlyContinue)) { Start-Process "$env:windir\System32\ctfmon.exe"; Start-Sleep 3 }
"ctfmon running: $([bool](Get-Process ctfmon -ErrorAction SilentlyContinue))"

try { Get-WinUserLanguageList | ForEach-Object { "Language $($_.LanguageTag): $($_.InputMethodTips -join ', ')" } } catch { "No language list: $_" }
try { Get-WindowsCapability -Online -Name 'Language.*zh-TW*' | Format-Table Name, State -AutoSize | Out-String -Width 200 } catch { "No list of features: $_" }
