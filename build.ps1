# Builds WinNotch.exe with the C# compiler that ships with Windows (.NET Framework 4.x); no SDK needed.
# The WebView2 files in lib\ and the full screen page in immersive\ are built into the exe.
#   .\build.ps1        build
#   .\build.ps1 run    build, stop a running copy, and start the new one
param([string]$Action = "", [string]$Out = "")

$ErrorActionPreference = "Stop"
$here = Split-Path -Parent $MyInvocation.MyCommand.Path
$framework = Join-Path $env:WINDIR "Microsoft.NET\Framework64\v4.0.30319"
$csc = Join-Path $framework "csc.exe"
# -Out: built elsewhere (the promo's scripted copy, while your own WinNotch keeps running).
$exe = if ($Out) { $Out } else { Join-Path $here "WinNotch.exe" }
# WinRT (Bluetooth, media sessions): Windows' own metadata, plus the .NET facades that project it.
$winmd = Join-Path $env:WINDIR "System32\WinMetadata"

if ($Action -eq "run") {
    Get-Process WinNotch -ErrorAction SilentlyContinue | Stop-Process -Force
    Start-Sleep -Milliseconds 300
}

$sources = "Notch.cs", "Sensors.cs", "Detail.cs", "Activities.cs", "LiveActivities.cs", "Audio.cs", "Watchers.cs", "Media.cs", "NowPlaying.cs", "MusicView.cs", "Layers.cs", "Pixels.cs", "Ready.cs", "Visualizer.cs", "Immersive.cs", "Processes.cs", "Lyrics.cs", "WordLyrics.cs", "Shelf.cs", "Timer.cs", "Privacy.cs", "Agents.cs", "AgentHook.cs", "Usage.cs","Screenshots.cs", "Mixer.cs", "Terminal.cs", "PhoneRelay.cs", "Startup.cs", "Modes.cs", "SettingsWindow.cs", "SettingsControls.cs", "Record.cs", "Script.cs" |
    ForEach-Object { Join-Path $here $_ }

# x64: the ETW frame counter lays out native structs for 64-bit.
& $csc /nologo /target:winexe /platform:x64 /optimize+ /unsafe /codepage:65001 `
    /out:"$exe" /win32icon:"$here\WinNotch.ico" `
    /r:System.dll /r:System.Drawing.dll /r:System.Windows.Forms.dll /r:System.Management.dll /r:System.Web.Extensions.dll /r:System.Security.dll `
    /r:"$here\lib\Microsoft.Web.WebView2.Core.dll" `
    /resource:"$here\lib\Microsoft.Web.WebView2.Core.dll",WebView2.Core.dll /resource:"$here\lib\WebView2Loader.dll",WebView2Loader.dll `
    /resource:"$here\immersive\index.html",Immersive.index.html /resource:"$here\immersive\app.js",Immersive.app.js `
    /r:"$framework\System.Runtime.dll" /r:"$framework\System.Runtime.InteropServices.WindowsRuntime.dll" `
    /r:"$winmd\Windows.Foundation.winmd" /r:"$winmd\Windows.Devices.winmd" /r:"$winmd\Windows.Media.winmd" /r:"$winmd\Windows.Storage.winmd" `
    /r:"$winmd\Windows.UI.winmd" /r:"$winmd\Windows.ApplicationModel.winmd" `
    $sources
if ($LASTEXITCODE -ne 0) { throw "Build failed" }
Write-Host "Built $exe"

if ($Action -eq "run") {
    Start-Process $exe
}
