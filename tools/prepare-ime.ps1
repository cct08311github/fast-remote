# Makes Traditional Chinese with Microsoft Bopomofo usable for the current user. Only for the throwaway machines of GitHub.
# A part that is missing is not an error here: the check then says that it could not test.
$ErrorActionPreference = 'Stop'
if ($env:GITHUB_ACTIONS -ne 'true') { throw 'This changes the settings of the computer. It only runs on GitHub.' }

$clsid = '{B115690A-EA02-48D5-A231-E3578D2FDF80}'
$tip = "0404:$clsid{B2F9C502-1742-11D4-9790-0080C882687E}"

# Nothing is installed: in run 51571997308 installing Language.Basic for zh-TW took about 20 minutes, the feature stayed
# "Staged", and a plain edit box still got only letters. Its state is told to the check, which puts it in its answer.
"Windows: $([Environment]::OSVersion.Version), $((Get-CimInstance Win32_OperatingSystem).Caption)"
$feature = 'Language.Basic~~~zh-TW~0.0.1.0'
try { $state = "$((Get-WindowsCapability -Online -Name $feature).State)" } catch { $state = "unknown: $($_.Exception.Message -replace '\s+', ' ')" }
"Feature $($feature): $state"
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
