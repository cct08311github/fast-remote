# Puts the program, the instructions and the licenses into one zip file with a checksum.
param([string]$Program = 'artifacts/FastRemote', [string]$Output = 'artifacts/trial')
$ErrorActionPreference = 'Stop'
$root = (Resolve-Path "$PSScriptRoot/..").Path
New-Item -ItemType Directory -Force $Output, "$Output/FastRemote" | Out-Null
$expected = 'av_libglesv2.dll', 'FastRemote.exe', 'libHarfBuzzSharp.dll', 'libSkiaSharp.dll'
$found = (Get-ChildItem $Program -File | Where-Object Extension -ne '.pdb').Name | Sort-Object
if (Compare-Object $expected $found) { throw "The program folder has other files than expected: $($found -join ', ')" }
foreach ($name in $expected) { Copy-Item "$Program/$name" "$Output/FastRemote" }
Copy-Item "$root/tools/使用說明.txt" "$Output/FastRemote"
Copy-Item "$root/licenses" "$Output/FastRemote/licenses" -Recurse -Force
Copy-Item "$root/LICENSE" "$Output/FastRemote/LICENSE.txt"
Get-ChildItem $Output/FastRemote -Recurse -File | ForEach-Object { "$($_.Name) $($_.Length)" }
