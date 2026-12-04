# WinNotch

A notch for Windows: a small black island at the top of your screen that shows what your PC is
doing, opens when you point at it, and tucks away into a tiny bump when you don't.

![The open notch with bar meters](docs/notch-bars.png)

Rest the pointer on it for a moment and it drops open into live charts:

![The detail view with Task Manager-style charts](docs/detail.png)

## Features

- **Bump, notch, detail.** Normally just a small ledge on the screen edge. Push the pointer
  against it and it springs open; keep it there for 2.5 s and it opens into cards with a
  Task Manager-style chart for each reading, over the last 1, 5 or 15 minutes (click a chart to
  switch). The CPU, memory and GPU cards list their three busiest processes (a click opens Task
  Manager); the GPU card shows video memory in use; the network chart draws download above and
  upload below the line, each with its peak marked.
- **Your choice of readings:** CPU usage, temperature, clock and power; memory; GPU usage
  (measured the way Task Manager does); NVIDIA GPU temperature, clock, power, fan and video
  memory; disk activity; frame rate and 1% low of the app in front; network speed; clock, date
  and battery.
- **Now Playing** for any app in Windows' media controls (Spotify, QQ Music, NetEase, a video
  in the browser): cover, scrolling title, previous / play-pause / next and level bars that move
  with the sound. Click the cover or title for the **music view**, a page of its own: a large
  cover, title, artist and album, progress (drag to seek where the player allows it), large
  controls, a volume bar, the other apps' covers when several have media, and a **visualizer**
  of what's playing (bars, mirrored bars, a wave, LED dots or an oscilloscope line; click it for
  the next style). With the charts open, Now Playing is a card among them; click it (or the
  small stroke in its corner) and it grows
  over the whole row into the music view. **Synced lyrics** (optional, from lrclib.net) scroll
  in the music view, show on the card, and can replace the title in the notch. When the song changes, a popup animates the new cover
  and title in.
- **File shelf:** drag files or folders onto the notch and drop them to keep them there for
  later; drag one out again to drop it anywhere, or click it to open it. A small tray at the
  notch's left edge shows how many it holds. The shelf keeps references, not copies, and
  survives a restart.
- **Timer, Pomodoro and stopwatch:** a countdown (5, 10, 15, 30 or 60 minutes, or any length up
  to three hours: turn the dial, a minute a tick, by dragging round it or with the mouse wheel),
  Pomodoro rounds (25 minutes of focus, 5 of break, a long break every fourth) or a stopwatch
  whose laps list under it, the page growing to show several (scroll for the rest). One runs
  at a time: while it does, the other choices step aside, so a running timer can't be cut short
  by a stray click. Its ring and time sit at the left of the notch; when a countdown is up, a
  chime plays and the notch pops up to say so.
- **Quick terminal:** Ctrl+Alt+T drops a small dark PowerShell terminal under the notch; the
  same keys, Esc or clicking elsewhere hide it. One session lasts while WinNotch runs, so the
  folder you're in and your variables are still there next time. Ordinary commands and scripts
  work; programs that need a real console (claude, vim, ssh, python or node on their own) open
  in a Windows Terminal window in the same folder (a PowerShell window where Windows Terminal
  isn't installed). Typing while a command runs answers it.
- **Notifications to your phone** (optional): the pop-ups Windows shows at the bottom right are
  passed on through ntfy (Android, iPhone), Bark (iPhone) or a webhook of your own; by default
  only while you're away (locked, or no input for 5 minutes). [How to set it up](#notifications-to-your-phone).
- **Arrange by dragging:** long-press a group in the open notch and drag it where you want it
  (the clock stays in the middle); long-press a chart card to reorder the cards.
- **Bars or rings** for usage meters.
- **Live activities:** the notch pops up on its own for a moment when the volume or
  brightness changes, the song changes, the charger is plugged in or out, a Bluetooth device
  connects, or Caps Lock or the microphone mute is switched.
- **Five modes:** opens when pointed at (default); Auto; always open; always open with charts;
  always open with music.
  In the always-open modes clicks pass through the notch to what's behind it (hold Ctrl to use
  it), and popups come out in a small island below the notch instead of replacing it. Pointing
  at the notch there brings out that island with "Hold Ctrl to use it" and an opacity slider
  (the slider works without Ctrl); with the charts or music held open, the notch also fades to 40%
  while the pointer is on it, so you can see what it covers.
- **Three global shortcuts:** Ctrl+Alt+N cycles the modes; Ctrl+Alt+M shows only the music
  view; Ctrl+Alt+T opens the quick terminal. If another app already has one of them (and you
  haven't picked your own), the next free combination is used instead (for music
  Ctrl+Alt+Shift+M, then Ctrl+Alt+K) and shown in Settings.
- **Launch at login**, a **settings window**, an **opacity** setting, a tray icon, and support
  for **any display** you pick.
- **Light:** under 1% of one CPU core and about 75 MB while idle; animations run at your
  display's refresh rate, Now Playing's scrolling and level bars at 30 fps and the visualizer at
  60 fps, only while they're on screen.

![Ring meters](docs/notch-rings.png)

![The music view](docs/now-playing.png)

![The timer, running a Pomodoro on its dial](docs/timer.png)

![A popup in the island below an always-open notch](docs/island.png)

![Live activities: volume, charging, Bluetooth, Caps Lock, microphone, on battery](docs/activities.png)

## Requirements

- Windows 10 (2004 or later) or Windows 11, 64-bit.
- .NET Framework 4.8, which Windows already includes. No SDK or Visual Studio needed.
- Optional: an NVIDIA GPU for GPU readings (read through the driver's `nvml.dll`).
- Optional: for frame rates, an administrator account or membership in the
  *Performance Log Users* group (frame rates are counted with Event Tracing for Windows).

## Download

Get `WinNotch.exe` from the [latest release](https://github.com/windknows-ai/WinNotch/releases/latest),
put it in a folder of your own (it runs from wherever it is; nothing to install) and open it.
The notch appears at the top of your screen; right-click it for the menu and Settings.

The exe isn't signed, so the first time Windows SmartScreen may say it "protected your PC":
click **More info → Run anyway**. If you'd rather not trust a downloaded exe, build it yourself
from the source below; it takes a few seconds.

## Build from source

WinNotch is built with the C# compiler that ships with Windows. Get the code with Git, or
without it: **Code → Download ZIP** on GitHub, then extract it. In PowerShell, in that folder:

```powershell
git clone https://github.com/windknows-ai/WinNotch.git   # or extract the ZIP instead
cd WinNotch
.\build.ps1 run
```

`build.ps1` compiles `WinNotch.exe` next to the sources; `run` also stops a running copy and
starts the new one. If PowerShell refuses to run the script, allow it for this window first:

```powershell
Set-ExecutionPolicy -Scope Process Bypass
```

To start WinNotch when you sign in, turn on **Launch at login** in the right-click menu or in
Settings (it adds an entry under `HKCU\Software\Microsoft\Windows\CurrentVersion\Run`; no admin
rights needed).

## Using it

| Do this | And |
| --- | --- |
| Push the pointer against the bump | The notch opens; move away and it tucks back |
| Keep the pointer on the open notch for 2.5 s | The detail view opens with charts (and a Now Playing card) |
| Click a chart | All charts switch between the last 1, 5 and 15 minutes |
| Click a card's process list | Open Task Manager |
| Click the Now Playing card (or the stroke in its corner) | It grows over the charts into the music view; the grid button in its corner shrinks it back |
| Long-press a group, then drag | Move it; drop it anywhere, including across the clock |
| Long-press a chart card, then drag | Reorder the cards |
| Right-click the notch, the bump or the tray icon | Mode, Show, Display, Launch at login, Settings, Quit; click anywhere else or press Esc to close it |
| Click the Media item's cover or title | Open the music view (it closes when you move away) |
| Click previous / play-pause / next in the header | Control the player |
| In the music view | Click the cover to bring the player forward; previous / play / next; drag the progress bar to seek or the volume bar to set the volume; pick another app's cover; click the visualizer for the next style |
| Drag files onto the notch or the bump | It opens on the shelf; drop them to keep them there |
| On the shelf | Drag a file out to drop it anywhere (the target copies or moves it); click it to open it; its × (on hover) or Clear takes files off the shelf, never off the disk |
| Click the tray at the notch's left edge | Open the shelf (it stays until you click the tray again) |
| Right-click → Timer… | Open the timer: pick a countdown, Pomodoro or the stopwatch (or turn the dial for a countdown of your own), then start it. It stays until you point at it, then tucks away when you move off; while it runs, click its ring in the notch to open or close it |
| Click the pin at the notch's right edge | Hold the notch open as it is now (open, with charts, or with music: the matching always-open mode); click again to go back to your default. It takes clicks even while the rest passes them through |
| Ctrl+Alt+N | Next mode: your default → Always open → with charts → with music → your default |
| Ctrl+Alt+M | Show only the music view (or grow the Now Playing card, with the charts open); press again to close it |
| Ctrl+Alt+T | Open the quick terminal; press again or Esc to hide it. Up/Down for history, Ctrl+L clears, Ctrl+C stops what's running |
| Hold Ctrl (always-open modes) | Use the notch; otherwise clicks pass through it. Pointed at, the notch's island shows an opacity slider, which works without Ctrl |

**Modes** (right-click menu or Settings → General):

| Mode | Behavior |
| --- | --- |
| **Default** | The bump, opening when you point at it |
| **Auto** | The notch while nothing covers its spot, the bump while a window does |
| **Always open** | Always the notch; clicks pass through; popups show in the island below |
| **Always open with charts** | The notch and its charts; clicks pass through; popups show in the island below |
| **Always open with music** | The notch and the music view (the Now Playing card grown over the charts, coming from them); clicks pass through; the music key goes back to your default |

The shortcut's cycle returns to Default or Auto, whichever you picked last.

**What it shows** (right-click → Show, or Settings → Content). Items your PC can't read are
greyed out with the reason.

| Group | Items | Read from |
| --- | --- | --- |
| CPU | Usage, temperature, clock speed, power | System times; performance counters (Thermal Zone, Processor Information, Energy Meter) |
| Memory | Usage | `GlobalMemoryStatusEx` |
| Disk | Active time, read and write rates | The "PhysicalDisk" performance counters, all disks |
| GPU | Usage, temperature, clock speed, power, fan speed (and video memory on its card) | Usage: the "GPU Engine" performance counters of the NVIDIA adapter, busiest engine (as Task Manager), else NVML. The rest: NVML. While the notch is open or background GPU monitoring is enabled |
| Frame rate | FPS, 1% low | DXGI and D3D9 present events of the app in front (or the child process that draws for it, as browsers do) |
| Network | Download and upload speed | Wi-Fi and Ethernet adapters |
| Busiest processes (charts) | CPU, memory (private working set) and GPU per app | `NtQuerySystemInformation`, once a second while the charts are open; GPU from the "GPU Engine" counters; processes with the same name are added up |
| Now Playing | Cover, title, level bars, visualizer | Windows' media sessions (System Media Transport Controls); levels from the output's Core Audio peak meter; the visualizer from a WASAPI loopback capture of the default output (FFT into 64 bands) |
| | Clock, date, battery | |

**Live activities** (Settings → Activities, each can be turned off):

| Activity | Shows | Read from |
| --- | --- | --- |
| Volume | Level bar, or Muted | Core Audio volume notifications of the default output |
| Song changes | Cover, title and artist, animated in | Windows' media sessions |
| Brightness | Level bar | The display driver's brightness event (the laptop's own screen only) |
| Charger | Charging, or On battery with the time left | Windows power status |
| Bluetooth | Device name, and its battery when Windows knows it | A WinRT device watcher over paired devices |
| Caps Lock | On or off | Keyboard state |
| Microphone | Muted or on | Core Audio mute notifications of the default input |

Volume, brightness, Caps Lock and the microphone show right away or not at all; the others wait
their turn if something else is on screen.
Windows' own volume popup still appears: Windows offers no way to turn it off. While the music
view is open, volume changes show on its own volume bar instead of a popup.

Notes:
- CPU temperature is the hottest ACPI thermal zone, which follows the CPU on laptops.
- 1% low is the average rate of the slowest 1% of frames over the last 10 seconds.
- Lyrics: Windows' media sessions don't carry them, so they come from LRCLIB (lrclib.net) when
  they're on: the lyrics button in the music view (by the volume) turns them on and off, as
  does **Show synced lyrics** in Settings → Music (on by default). Only time-synced lyrics
  are used (word-by-word timings are dropped). They run along one line under the visualizer,
  right to left, the current line bright and the next one coming in; for songs LRCLIB doesn't
  have, the music view shows just the visualizer. Simplified Chinese titles are also looked
  up in traditional characters.
- The visualizer style is under Settings → Music or right-click → Show → Visualizer (or Off).
  It reads the sound only while it's on screen and something plays.
- GPU voltage isn't shown: NVML doesn't provide it. Laptop GPUs usually don't report a fan.
- Enable **Watch the GPU in the background** in Settings → Activities to fill the GPU chart
  while the notch is closed. This can keep a laptop's GPU awake.

## Notifications to your phone

WinNotch can pass the notifications Windows shows at the bottom right on to your phone. It sends
them to a push service; an app for that service on your phone shows them. Set it up once, in
Settings → Phone.

**With ntfy** (iPhone or Android, free, no account):

1. Install **ntfy** on your phone (App Store or Google Play).
2. On the PC: Settings → Phone → Service: **ntfy**. A random topic name is filled in for you
   (or type your own: long and random, since anyone who knows it can read it on ntfy.sh).
3. On the phone: in ntfy, tap **+** and subscribe to **exactly that topic**, on the default
   server (ntfy.sh). Allow notifications when it asks. Without this step nothing arrives: ntfy
   only shows topics you've subscribed to.
4. On the PC: press **Send a test**. It should show on the phone within seconds.

Leave Server and Token empty unless you run your own ntfy server (then enter its address, and an
access token if it needs one).

**With Bark** (iPhone only, free, no account):

1. Install **Bark** from the App Store, open it and allow notifications.
2. It shows an address like `https://api.day.app/AbCdEf123/...`; copy the key, the part after
   `api.day.app/`.
3. On the PC: Settings → Phone → Service: **Bark**, paste it as the **Device key**, leave Server
   empty.
4. Press **Send a test**.

**With a webhook:** enter a URL; each notification is POSTed to it as JSON
(`app`, `title`, `body`, `time`), for your own scripts or a home server.

Then:

- **When it sends:** by default only while you're away (the PC is locked, or there's been no
  mouse or keyboard input for 5 minutes); at the PC you've already seen them. Untick **Only while
  I'm away** to get them all the time (also handy to try it out with a real notification).
- **What it sends:** the app's name, the title and the text. Untick **Include the message text**
  to send only the app and the title. **Skip apps** takes app names, comma-separated, as Windows
  shows them (e.g. `Outlook, Teams`).
- The same notification within a minute is sent once, and at most 20 go out a minute.
- **Nothing arrives?** Check that the phone is subscribed to the same topic (ntfy) or has the
  right key (Bark), and that notifications are allowed for the app in the phone's settings. In
  the ntfy app, tap the topic: if the tests are listed there but didn't pop up, it's the phone's
  notification settings. On the PC, Windows has to let apps read notifications: Settings →
  Privacy & security → Notifications → **Let apps access your notifications** (Send a test says
  so if it's off).

## Privacy

WinNotch collects nothing. Everything it reads stays on your PC, and it writes only
`%APPDATA%\WinNotch\settings.ini` (your choices, and the paths of the files on the shelf). The one exception is lyrics, on unless you
turn them off: while they're on, for each new song, its title, artist, album and length are sent to
lrclib.net, and what comes back is kept in `%APPDATA%\WinNotch\lyrics`. The visualizer
analyzes the sound in memory as it plays; nothing is recorded or saved.

Notifications to your phone are off until you pick a service in Settings → Phone. Then each
new Windows notification (by default only while you're away) sends its app's name, title and,
unless you untick it, its text to that service: ntfy.sh, api.day.app (Bark), or the server or
webhook you enter. On ntfy.sh anyone who knows a topic's name can read it, so pick a long,
random one, or run your own server with an access token. The token is stored encrypted for your
Windows account (DPAPI).

## Project layout

| File | What's in it |
| --- | --- |
| `Notch.cs` | Program entry, the notch window: shape, animation, layout, header, dragging, menu |
| `Detail.cs` | The detail view: 15 minutes of history, cards, charts and their ranges |
| `Processes.cs` | The busiest processes for the CPU, memory and GPU cards |
| `Activities.cs` | The live-activity framework: queue, priorities, crossfade, tint, the island |
| `LiveActivities.cs` | The activities themselves (volume, charger, Bluetooth, alerts...) and their drawing |
| `Audio.cs` | Core Audio: output volume and mute, input mute, default-device changes |
| `Watchers.cs` | Brightness (WMI) and Bluetooth (WinRT device watcher) |
| `Media.cs` | Windows' media sessions: tracks, covers, timeline, play/pause/skip/seek |
| `NowPlaying.cs` | The Media item, its controls and the song-change popup |
| `MusicView.cs` | The music view and the Now Playing card: layout, growing over the charts, controls, seeking and volume |
| `Lyrics.cs` | Synced lyrics: LRCLIB lookup, cache, LRC parsing, scrolling display |
| `Visualizer.cs` | The visualizer: WASAPI loopback capture, FFT, and its styles |
| `Shelf.cs` | The file shelf: dropping in, tiles with shell icons, dragging out, opening |
| `Timer.cs` | The timer, Pomodoro and stopwatch: the page and its dial, the ring in the header, the chime |
| `Terminal.cs` | The quick terminal: its window and the PowerShell session behind it |
| `PhoneRelay.cs` | Notifications to your phone: reading Windows' notifications, ntfy, Bark, webhook |
| `Modes.cs` | The modes and their shortcut, click-through, opacity and its slider, the tray icon |
| `Sensors.cs` | CPU, GPU and disk sensors (NVML, GPU Engine and PhysicalDisk counters), and the ETW frame counter |
| `Startup.cs` | Launch at login and the global shortcuts |
| `SettingsWindow.cs` | The settings window |
| `Record.cs` | `--record`: saving each frame for videos, and the demo lyrics and dial turn used in them |
| `build.ps1` | Builds `WinNotch.exe` with the system C# compiler |
| `docs/` | Images for this README (made with `--snapshot`) |

## Command-line options

| Option | Does |
| --- | --- |
| `--bump`, `--auto`, `--notch`, `--charts` | Use that mode for this run, without saving it |
| `--settings [general\|content\|activities\|music\|phone]` | Open the settings window at launch |
| `--autostart on\|off` | Turn launch at login on or off, then exit |
| `--detail` | Open the detail view after a few seconds and keep it open |
| `--music` | Open the music view shortly after launch (as Ctrl+Alt+M does) |
| `--timer [stopwatch\|laps\|turn\|open]` | Open the timer shortly after launch and start it (`stopwatch`: the stopwatch; `laps`: the stopwatch, taking nine laps; `turn`: turn the dial to 45 minutes first; `open`: just open the page) |
| `--media-demo` | Use made-up players instead of the real ones (for screenshots) |
| `--activity-test [name]` | Show a sample live activity: `volume`, `burst` (15 volume changes, like holding the key), `muted`, `brightness`, `charging`, `unplugged`, `bluetooth`, `caps`, `mic`, `song`, `timer`; several, comma-separated, play one after another. With `--debug`, every frame's shape is logged |
| `--snapshot file.png` | Save just the notch (transparent background) once it settles, then exit |
| `--record folder [seconds]` | Save every frame the notch draws (just the notch, transparent background) as PNGs named by the millisecond, for making videos; exit after the seconds (default 12). With `--media-demo` the demo song has lyrics |
| `--demo` | Flip between bump and notch a few times |
| `--debug` | Write `WinNotch.log` next to the exe |

## How it works

- **Smooth frames:** a helper thread waits on `DwmFlush` (the compositor's frame), so the
  morph runs at the display's refresh rate. Each frame draws into one persistent premultiplied
  bitmap that goes straight to `UpdateLayeredWindow`; nothing is allocated per frame.
- **Low latency:** window moves, focus changes, minimize/restore and show/hide arrive as
  WinEvents, so "is the notch covered?" is checked the moment it can change, not on a timer.
- **Sharp text:** ClearType needs an opaque background, so text is drawn with GDI ClearType onto
  an opaque black buffer and copied into the (solid black) notch.
- **Shape:** concave fillets flare into the screen edge and the sides drop into rounded bottom
  corners; springs morph the width, height and corners between bump, notch and detail.
- **Frame rate:** a real-time ETW session receives only the DXGI and D3D9 "present" events
  (an event-ID filter drops the rest), and frames are counted per process.

## Credits

Inspired by [Bubble](https://github.com/Vasiniks/bubble) for macOS and
[boring.notch](https://github.com/TheBoredTeam/boring.notch). The code here is WinNotch's own.

## License

[MIT](LICENSE)
