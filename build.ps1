# Builds WinNotch.exe with the C# compiler that ships with Windows (.NET Framework 4.x); no SDK needed.
#   .\build.ps1        build
#   .\build.ps1 run    build, stop a running copy, and start the new one
param([string]$Action = "")

$ErrorActionPreference = "Stop"
$here = Split-Path -Parent $MyInvocation.MyCommand.Path
$framework = Join-Path $env:WINDIR "Microsoft.NET\Framework64\v4.0.30319"
$csc = Join-Path $framework "csc.exe"
# WinRT (Bluetooth, media sessions): Windows' own metadata, plus the .NET facades that project it.
$winmd = Join-Path $env:WINDIR "System32\WinMetadata"

if ($Action -eq "run") {
    Get-Process WinNotch -ErrorAction SilentlyContinue | Stop-Process -Force
    Start-Sleep -Milliseconds 300
}

$sources = "Notch.cs", "Sensors.cs", "Detail.cs", "Activities.cs", "LiveActivities.cs", "Audio.cs", "Watchers.cs", "Media.cs", "NowPlaying.cs", "MusicView.cs", "Visualizer.cs", "Processes.cs", "Lyrics.cs", "Shelf.cs", "Timer.cs", "Terminal.cs", "PhoneRelay.cs", "Startup.cs", "Modes.cs", "SettingsWindow.cs", "Record.cs" |
    ForEach-Object { Join-Path $here $_ }

# x64: the ETW frame counter lays out native structs for 64-bit.
& $csc /nologo /target:winexe /platform:x64 /optimize+ /codepage:65001 `
    /out:"$here\WinNotch.exe" `
    /r:System.dll /r:System.Drawing.dll /r:System.Windows.Forms.dll /r:System.Management.dll /r:System.Web.Extensions.dll /r:System.Security.dll `
    /r:"$framework\System.Runtime.dll" /r:"$framework\System.Runtime.InteropServices.WindowsRuntime.dll" `
    /r:"$winmd\Windows.Foundation.winmd" /r:"$winmd\Windows.Devices.winmd" /r:"$winmd\Windows.Media.winmd" /r:"$winmd\Windows.Storage.winmd" `
    /r:"$winmd\Windows.UI.winmd" /r:"$winmd\Windows.ApplicationModel.winmd" `
    $sources
if ($LASTEXITCODE -ne 0) { throw "Build failed" }
Write-Host "Built $here\WinNotch.exe"

if ($Action -eq "run") {
    Start-Process "$here\WinNotch.exe"
}
