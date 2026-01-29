# SimulAudio — User Guide

## Table of Contents
1. [What SimulAudio Does](#what-simulaudio-does)
2. [First Launch](#first-launch)
3. [Basic Use](#basic-use)
4. [Controls Reference](#controls-reference)
5. [Use Cases](#use-cases)
6. [Tips](#tips)
7. [FAQ](#faq)

## What SimulAudio Does

SimulAudio captures the audio Windows is rendering to one output device
and plays it on **one or more** other output devices in parallel. The
typical setup is a non-Bluetooth source (your default speakers / USB
DAC / dock) feeding two or more Bluetooth speakers in different rooms,
so the same music plays everywhere at once with closely matched
latency.

This is different from picking a single output in Windows: the audio
keeps playing on the original source device too, and on every
additional destination you've added.

## First Launch

1. Run **SimulAudio.exe**.
2. The window opens with the **Source Device** combo defaulted to your
   system default output, and an empty **Destination Devices** list.
3. From the "Add destination" combo at the top of the destinations
   section, pick a destination and click **Add**. Repeat for each
   destination you want.
4. Click **Start Worker Task**.

That's it. Selections are persisted automatically — next time you
launch, your source, destinations, buffer setting, and auto-reconnect
state are all restored, and if the worker was running when you last
stopped, it'll start automatically.

## Basic Use

### Source Device
The output device whose audio gets captured. The app captures whatever
Windows is currently rendering to this device — music apps, browser
audio, games, system sounds, anything that ends up there.

For best results, **leave the source on a non-Bluetooth device**.
Capturing from a BT device adds that device's codec latency to the
front of the pipeline, which is exactly the problem this app is
designed to avoid. Speakers, your laptop's built-in audio, a USB DAC,
or a dock's analog output are all good choices. The defaults will
usually do the right thing.

### Destination Devices
Each destination receives its own independent stream of the captured
audio. Most users will pick one or two BT speakers. Add destinations
from the "Add destination" combo and the **Add** button; remove
individual destinations with the **Remove** button on each row.

You can add or remove destinations while the worker is running — the
worker rebuilds itself and (if it was running) restarts automatically
without you needing to click Start again.

### Starting and Stopping
Click **Start Worker Task** to begin. The status text shows
`Buffering...` for ~1 second while the ring buffers prefill, then
flips to `Active`. Click again (the button now reads **Stop Worker
Task**) to stop.

## Controls Reference

| Control | What it does |
|---------|--------------|
| Source Device | The output device to capture from. |
| Destination Devices | List of outputs to fan the captured stream to. Add via the dropdown + button; remove per-row. |
| Buffer Configuration slider | How many seconds of headroom each destination's ring buffer has. Higher = more resilient to BT jitter and codec re-syncs, longer startup delay. Settings: 1=500 ms, 2=1 s, 3=2 s (default), 4=3 s, 5=5 s. |
| Start / Stop Worker Task | Toggles capture + playback. |
| Worker Status | Banner showing `Stopped` / `Running`. |
| Status | Detailed message: `Idle`, `Buffering...`, `Active`, `Active (X/N destinations)`, `Stopped: <reason>`. |
| Auto-Reconnect Bluetooth | When on, polls every 5 s for any selected destination that's currently disconnected and reattaches when it reappears. |
| BT Status | Aggregate connection state — `Connected` if every selected destination is currently active, otherwise `Disconnected`. |
| Run at Startup | Adds (or removes) a Start Menu shortcut so the app launches with Windows. The shortcut takes no arguments — your saved settings drive everything. |

When the worker is running, closing the window minimizes the app to
the system tray rather than exiting. Click the tray icon to bring it
back.

## Use Cases

### Two BT speakers in two rooms
Source: system default output (Speakers, etc.). Destinations: BT
speaker A, BT speaker B. Start. Both rooms get the same music. The two
BT speakers will be within ~75–150 ms of each other, which is close
enough that hearing them simultaneously isn't jarring.

### Listen on speakers and a Bluetooth speaker outside
Source: system default. Destination: outdoor BT speaker. The speakers
keep playing as normal (because that's the source), and the outdoor
speaker plays the same audio.

### Adjust BT-jitter resilience
If a particular BT speaker glitches frequently, bump the Buffer
Configuration slider one notch up. Higher buffer = more headroom for
the BT engine to catch up after a hiccup, in exchange for a longer
"Buffering..." pause when starting.

## Tips

### Avoid feedback loops
Don't set a destination to be the same device as your source. Audio
played to that device gets re-captured by the loopback, and the loop
amplifies on every pass. The available-destinations dropdown
automatically excludes the currently selected source, so you can't
make this mistake by accident.

### Volume
SimulAudio doesn't have a volume control. Use the per-device sliders
in Windows Volume Mixer or the speaker's own volume.

Mid-playback volume changes in the Windows Volume Mixer for a BT
destination have historically been a source of WASAPI driver bugs.
The app has defenses (it detects and handles device state changes
gracefully) but the underlying behavior is fragile across BT drivers.
If you have a flaky BT device, prefer adjusting volume on the speaker
itself.

### Pre-fill / startup delay
The "Buffering..." period at start is ~1 s on default settings. This
gives the resampler and the WASAPI engine enough buffered audio to
start cleanly. With a 5-second buffer the wait is closer to 1.7 s.

### Drift compensation
Even with the audio playing cleanly, a small but consistent drift
between the source and BT destination clocks (~0.5–3 % in shared
mode) means the buffer fills slowly over time. The app silently
discards the oldest queued audio when the buffer is full, so
playback stays in real-time sync with the source. Audible result:
very brief skips at the natural drift rate (often imperceptible).

## FAQ

### Q: Can I pick more than one destination?
Yes — that's the headline feature. Add as many as you want from the
"Add destination" combo.

### Q: Why can't I see my BT speaker in the dropdown?
Possible reasons:
- The speaker isn't powered on / paired.
- The speaker is paired but not connected (check Windows Bluetooth
  settings).
- The speaker is set to "Disabled" in Sound Settings → Output devices.
Once it's an active output endpoint in Windows, it'll appear here.

### Q: Why is one destination behind the other?
Bluetooth codec latency varies between speakers, sometimes by 100 ms
or more. SimulAudio drives each destination independently for
smoothness, so the per-destination latency is whatever each speaker's
own codec produces. For most use (one room at a time) this isn't
noticeable; for matched listening of two speakers in the same room,
two of the same model usually align well.

### Q: Why is there a delay between the source and destinations?
Bluetooth has inherent codec latency (often 150–300 ms). On top of
that, SimulAudio adds its own buffer (default 2 s, but the prefill
target is ~660 ms) so there's a deliberate delay from "audio starts
to play on the source" to "audio starts to play on the destinations."
This is unavoidable for BT — wired destinations would be much closer.

### Q: Can I use a microphone as the source?
No. SimulAudio uses WASAPI loopback capture, which only works on
output devices. For mic monitoring or routing, use a dedicated tool.

### Q: Does this work with Zoom/Teams/Discord audio?
The app captures whatever Windows renders to the selected source
device. If your meeting app's audio plays to the same device, it
gets fanned out too. (You probably don't want this for calls — the
delay between source and destinations would feed back if anyone
near the destinations is also on the call.)

### Q: Can the app start automatically with Windows?
Yes. Check **Run at Startup**. The Start Menu shortcut launches the
app with no arguments; saved settings handle the rest. If
Auto-Reconnect Bluetooth was on, the app waits up to ~30 s after
launch for missing BT destinations to come back, then starts the
worker if previously running.

### Q: Why is the audio sometimes glitchy on a particular speaker?
BT audio quality depends heavily on signal strength, codec, and the
speaker's own buffering behavior. Bump the Buffer Configuration
slider one notch — that gives more room to absorb the speaker's
bursty consumption. If a single speaker is consistently bad,
removing it from the destination list won't affect the others.

### Q: How do I uninstall?
Use Add/Remove Programs (the installer registered under
`SimulAudio` with a unique app ID). The persisted settings file at
`%LOCALAPPDATA%\SimulAudio\settings.json` is left in place after
uninstall — delete it manually if you want a fully clean removal.

## Getting Help

- **Status messages** in the main window are the first place to look.
  `Stopped: <reason>` will tell you which destination failed and why.
- The **Output window** in Visual Studio (when running under the
  debugger) shows per-stage logs prefixed with the device ID:
  `[Playback {id}]`, `[Stats {id}]`, `[Resampler]`.
- The **crash log** at `%LOCALAPPDATA%\SimulAudio\crash.log` captures
  unhandled .NET exceptions with timestamps and stack traces. (Native
  fast-fail crashes from buggy audio drivers don't go through the
  managed crash handler and won't appear here.)
