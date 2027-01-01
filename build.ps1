# Builds "Phone Screens" with the C# compiler that is part of Windows, and fetches the official scrcpy release.
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
[Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12
$version = '5.2'
$sha256 = 'f5f70ed1f7fa09577f1b6d79743623bfd52f325c5e4d3c37eec6771d8234e0fa'
$src = Join-Path $PSScriptRoot 'src'
$out = Join-Path $PSScriptRoot 'dist\Phone Screens'
New-Item -ItemType Directory -Force $out | Out-Null

& "$env:WINDIR\Microsoft.NET\Framework64\v4.0.30319\csc.exe" /nologo /target:winexe /platform:x64 "/out:$out\Phone Screens.exe" `
    "/win32icon:$src\app.ico" "/resource:$src\ui.html,ui.html" "/resource:$src\font.woff2,font.woff2" "/resource:$src\icon.svg,icon.svg" `
    /r:System.Windows.Forms.dll /r:System.Drawing.dll /r:System.Core.dll "$src\PhoneScreens.cs"
if ($LASTEXITCODE -ne 0) { throw 'The build failed.' }

if (-not (Test-Path "$out\scrcpy\scrcpy.exe")) {
    $zip = Join-Path $PSScriptRoot "dist\scrcpy-win64-v$version.zip"
    Invoke-WebRequest "https://github.com/Genymobile/scrcpy/releases/download/v$version/scrcpy-win64-v$version.zip" -OutFile $zip
    if ((Get-FileHash $zip -Algorithm SHA256).Hash -ne $sha256) { Remove-Item $zip; throw 'The scrcpy download does not match its published checksum.' }
    Expand-Archive $zip (Join-Path $PSScriptRoot 'dist') -Force
    Move-Item (Join-Path $PSScriptRoot "dist\scrcpy-win64-v$version") "$out\scrcpy"
    Remove-Item $zip
}
Copy-Item "$PSScriptRoot\LICENSE", "$PSScriptRoot\THIRD_PARTY_NOTICES.md", "$src\font-OFL.txt" $out
Write-Host "Done: $out"
