# Builds WinNotch.exe with the C# compiler that ships with Windows (.NET Framework 4.x); no SDK needed.
#   .\build.ps1        build
#   .\build.ps1 run    build, stop a running copy, and start the new one
param([string]$Action = "")

$ErrorActionPreference = "Stop"
$here = Split-Path -Parent $MyInvocation.MyCommand.Path
$csc = Join-Path $env:WINDIR "Microsoft.NET\Framework64\v4.0.30319\csc.exe"

if ($Action -eq "run") {
    Get-Process WinNotch -ErrorAction SilentlyContinue | Stop-Process -Force
    Start-Sleep -Milliseconds 300
}

# x64: the ETW frame counter lays out native structs for 64-bit.
& $csc /nologo /target:winexe /platform:x64 /optimize+ /codepage:65001 `
    /out:"$here\WinNotch.exe" `
    /r:System.dll /r:System.Drawing.dll /r:System.Windows.Forms.dll `
    "$here\Notch.cs" "$here\Sensors.cs" "$here\Detail.cs" "$here\Activities.cs" "$here\Startup.cs" "$here\SettingsWindow.cs"
if ($LASTEXITCODE -ne 0) { throw "Build failed" }
Write-Host "Built $here\WinNotch.exe"

if ($Action -eq "run") {
    Start-Process "$here\WinNotch.exe"
}
