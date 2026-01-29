# SimulAudio — Current Design

This document describes how SimulAudio is built and behaves as of its current
release. 


## Purpose

Capture the audio stream Windows is rendering to a chosen output device, and
fan it out in parallel to **N** other output devices — primarily two or more
Bluetooth speakers playing the same content together. The original 1:1
duplication design forced one of the BT speakers to act as the capture source,
which added that speaker's BT codec latency to every other destination.
SimulAudio puts the source on a non-Bluetooth device (typically the system
default output) so all BT destinations have matching, parallel latency.

## Platform and dependencies

- **OS**: Windows 10 / Windows 11
- **Runtime**: .NET 9 (framework-dependent install)
- **UI**: WPF (MVVM)
- **Audio**: NAudio, with a small local fork (`SimulAudio/Naudio/`) that adds
  `IDisposable` to `WaveInEventArgs` to address GC-pressure crashes seen in
  long-running capture loops with stock NAudio
- **Resampling**: WDL resampler (built into NAudio) driven directly with sinc
  filtering enabled — see `HighQualityResamplingSampleProvider`
- **Installer**: Inno Setup 6 (`SimulAudioInstaller.iss`)
- **Persistence**: JSON file at `%LOCALAPPDATA%\SimulAudio\settings.json`

The single-instance check is implemented with a named mutex
(`SimulAudio_SingleInstance_Mutex`); a second launch signals the existing
instance via a named event (`SimulAudio_ShowWindow`) and exits.

## Audio pipeline

```
[Source output device]
        |
        | WasapiLoopbackCapture
        v
AudioCaptureService  ── DataAvailable event ──┐
                                              |
                                              v
                                      FanOutWorker
                              writes the captured chunk
                              to N independent ring buffers
        ┌──────────────────────────────┼──────────────────────────────┐
        v                              v                              v
  AudioRingBuffer #1            AudioRingBuffer #2              AudioRingBuffer #N
        |                              |                              |
        v                              v                              v
RingBufferWaveProvider         RingBufferWaveProvider         RingBufferWaveProvider
        |                              |                              |
        | (sample-rate or              |                              |
        |  encoding mismatch?)         |                              |
        v                              v                              v
HighQualityResamplingSampleProvider (sinc, 256 taps)  — only when needed
        |                              |                              |
        v                              v                              v
  WasapiOut #1                    WasapiOut #2                   WasapiOut #N
  (event-driven, 100 ms)
        |                              |                              |
        v                              v                              v
   BT speaker A                    BT speaker B                  BT speaker N
```

Key properties of the pipeline:

- **One capture, many playbacks.** The source is read once. The same
  `byte[]` reference is handed to each destination's ring buffer; each ring
  buffer does its own `BlockCopy` so per-destination memory use scales with
  buffer size, not with copies of the source data.
- **Per-destination ring buffer.** A slow or stalling destination cannot
  back-pressure the capture or any other destination.
- **Per-destination resampler.** Built only if the source and destination
  mix-formats differ. Each destination's `WasapiOut` is told the
  destination-side mix format directly.
- **Pure-managed render path.** No `MediaFoundationResampler` and no other
  COM/MFT in the per-sample path. Earlier versions used MFT and were prone
  to native fast-fail crashes (`0x80131506`, `0xc0000005`, `0xc0000409`)
  when devices changed state mid-render.
- **Event-driven WASAPI output.** `WasapiOut` is constructed with
  `useEventSync: true` and `latency: 100 ms`. WASAPI itself signals when a
  buffer is ready to be filled, instead of NAudio polling on a timer.
  Polling-mode jitter was a measurable source of small clicks/pops on BT
  destinations in shared mode.

## Format handling

- **Capture format** is whatever the source device's WASAPI loopback reports
  via `WasapiLoopbackCapture.WaveFormat` — typically `WaveFormatExtensible`
  carrying 32-bit IEEE float, 2 channels, the source's mix sample rate.
- **Destination format** is read from
  `MMDevice.AudioClient.MixFormat` and is similarly Extensible.
- **Normalization for the SampleProvider chain.** NAudio's
  `ToSampleProvider()` rejects `WaveFormatEncoding.Extensible` because it
  keys off the encoding enum and doesn't introspect the SubFormat GUID.
  `AudioPlaybackService.NormalizeForSampleProvider` unwraps Extensible into
  plain `IeeeFloat` or `Pcm` when the SubFormat indicates one of those
  standard layouts. The byte data is unchanged; only the encoding label
  that the rest of the pipeline sees changes. Non-standard SubFormats
  (e.g. compressed) are passed through unchanged and would surface a clear
  "Unsupported source encoding" error at the destination level.
- **Resampling** runs only when source and destination differ in sample
  rate, channel count, or bit depth. The WDL resampler is configured with
  sinc filtering at 256 taps (`HighQualityResamplingSampleProvider`),
  which is comparable to `MediaFoundationResampler` quality 50–60.

## Buffering and drift compensation

The user picks a buffer-headroom setting via a slider (1–5):

| Slider | Buffer | Notes |
|--------|--------|-------|
| 1      | 500 ms | minimum |
| 2      | 1 s    | |
| 3      | 2 s    | default |
| 4      | 3 s    | |
| 5      | 5 s    | maximum |

Buffer size is computed as
`sourceFormat.AverageBytesPerSecond × bufferDurationMs / 1000`.

### Pre-fill

`FanOutWorker.Start` does:

1. Clear all ring buffers.
2. Start capture (so the buffers begin filling immediately).
3. Mark `IsRunning = true` and emit `Status = "Buffering..."`.
4. On a background `Task`, wait until every ring buffer reaches **33% of
   capacity** (or 4 s timeout, whichever comes first). For a 2 s buffer
   that's ~660 ms; for 5 s, ~1.66 s.
5. Start each destination's `WasapiOut.Play()`, in isolation. A failure on
   one destination does not abort the others.
6. Emit `Status = "Active"` (or `"Active (X/N destinations)"` if some
   failed to start).

The 33% target was chosen to absorb the resampler's warm-up draw and the
BT engine's first pull (~1 s combined) without preloading the buffer so
high that drift compensation has no headroom to work in.

### Drift compensation

Even when capture (e.g. 48 kHz USB) and destination (e.g. 44.1 kHz BT)
nominally agree on rates after resampling, observed steady-state drift in
shared-mode WASAPI is **~0.5–3 %**: the destination consumes slightly slower
than capture produces. Without intervention the ring buffer fills monotonically
and eventually overflows in catastrophic ~500 ms chunks, audible as long
silences or jumps.

`FanOutWorker.OnCaptureDataAvailable` keeps this bounded by **discarding the
oldest data** when the new chunk wouldn't otherwise fit:

```
if (newData.Bytes > buffer.AvailableSpace):
    buffer.DiscardOldest(diff)
buffer.Write(newData)
```

So new (live) capture data always lands. The oldest queued audio is the
casualty of drift. Audible result: very brief, frequent skips at the natural
drift rate (~5–20 ms per second of playback) instead of a long catastrophic
gap every ~30 seconds. The audio also stays in real-time sync with the
source (no growing latency).

Per-destination discarded-byte counters are visible in the diagnostic stats
log line so the actual drift rate can be observed at runtime.

## Device-disappearance handling

Three independent mechanisms cooperate:

1. **WASAPI capture stop event.** `WasapiCapture.RecordingStopped` fires
   on the capture thread when the source ends, cleanly or otherwise.
   `AudioCaptureService` re-raises this as `CaptureError` and (on patterns
   matching device-removal) `DeviceDisconnected`. The worker treats
   capture loss as fatal and stops.
2. **WASAPI render stop event.** `WasapiOut.PlaybackStopped` fires per
   destination when its render thread exits. `AudioPlaybackService`
   re-raises this as `PlaybackError` and `DeviceDisconnected`. The
   worker treats per-destination loss as non-fatal — the other
   destinations keep playing.
3. **OS endpoint state notifications.** `AudioDeviceEnumerator` registers
   an `IMMNotificationClient` and re-raises `OnDeviceStateChanged` /
   `OnDeviceAdded` / `OnDeviceRemoved` as a typed
   `DeviceStateChanged(deviceId, newState)` event. `FanOutWorker`
   subscribes; when one of its destinations transitions to
   `Disabled / NotPresent / Unplugged`, it dispatches a `StopPlayback()`
   on a thread-pool task to halt that destination's `WasapiOut` *before*
   its render thread next reads from the dying device. This is the
   defensive measure against fast-fail crashes — the OS notification
   typically arrives within a few ms of the BT teardown, faster than the
   next render iteration.

`StopPlayback` always tears down the `WasapiOut` and cleans up the chain.
`FanOutWorker.Dispose` explicitly disposes the underlying capture and
playback services rather than waiting for GC, because NAudio's WASAPI
internals own native handles that the GC's lazy finalization was
implicated in the historical `0x80131506` crashes.

## Settings persistence

`SettingsStore` reads/writes JSON at
`%LOCALAPPDATA%\SimulAudio\settings.json`. The schema:

```json
{
  "SourceDeviceId":     "{0.0.0...}",
  "DestinationDeviceIds": ["{...}", "{...}"],
  "AutoReconnectEnabled": true,
  "BufferConfig": 3,
  "WasRunning": true
}
```

The ViewModel saves on any user-driven change (source selected, destination
added/removed, auto-reconnect toggled, buffer slider moved, run-state
transition). A `_suppressSave` flag is set during the initial load so the
re-applied settings don't immediately re-save what was just read.

## Startup behavior

On launch:

1. Load persisted settings.
2. Enumerate available output devices.
3. Apply the persisted source if it's currently active; otherwise default
   to the system default output.
4. For each persisted destination ID, add it to the selection if it's
   currently active. Missing destinations are remembered but not added —
   the BT auto-reconnect monitor will surface them later when they appear.
5. Apply the persisted buffer slider position and auto-reconnect state.
6. If `WasRunning == true` and the selection is valid, automatically build
   the worker and start it. If some persisted destinations were missing,
   the worker starts with whatever subset is available; a small polling
   task waits for additional destinations to come back online (timeout
   ~30 s) and rebuilds with the full set when they do.

The "Run at Startup" feature creates a Start Menu shortcut to
`SimulAudio.exe` with **no command-line arguments**. All persistence is
driven by the settings file, not by baked-in CLI args. (Earlier the
shortcut embedded `--source-id` / `--dest-id` flags; that path still
parses via `CommandLineParser` for headless/debug invocation, but isn't
used by the install or the toggle.)

## UI

The main window (`MainWindow.xaml`) shows:

- **Source Device** combo box. Defaults to system default output. Treated
  as the "what audio is being routed here is what gets duplicated" knob.
- **Destination Devices** list with an add-from-dropdown / remove-per-row
  pattern. The available-destinations dropdown excludes the currently
  selected source and any already-selected destination.
- **Buffer Configuration** slider (1–5) with current label
  (`Low Latency` / `Low-Medium` / `Balanced` / `Medium-High` /
  `High Stability`).
- **Toggle Worker Task** button. Reflects worker state: `Start Worker
  Task` (green) when stopped, `Stop Worker Task` (coral) when running.
  Updates reactively from `IAudioDuplicationWorker.RunningChanged` so
  the button stays correct when the worker self-stops (e.g. a destination
  failed to start, source disconnect).
- **Worker Status** banner and **Status** text. Status carries
  `Buffering...`, `Active`, `Active (X/N destinations)`, `Idle`,
  `Stopped: <reason>`, etc. — explicitly emitted by the worker so the
  user sees the actual reason rather than a generic "Idle" after a
  failure.
- **Auto-Reconnect Bluetooth** check box. When on, the BT reconnect
  worker polls every 5 s and surfaces per-device connection state.
- **Bluetooth Status** text — aggregate "Connected" if every selected
  destination is currently active, else "Disconnected".
- **Run at Startup** check box. Creates / removes the no-args Start Menu
  shortcut.

A `SystemTrayService` (NotifyIcon) hides the window to the tray on close
when the worker is running; otherwise the close button exits.

The `AboutWindow` and `DiagnosticsWindow` are auxiliary surfaces from
earlier iterations. They still build but aren't on the critical path.

## File layout

```
SimulAudio/
├── App.xaml(.cs)                 # WPF app + global crash handlers + crash.log
├── MainWindow.xaml(.cs)          # composition root + UI
├── AboutWindow.xaml(.cs)
├── DiagnosticsWindow.xaml(.cs)
├── AssemblyInfo.cs
├── Models/
│   └── AudioDeviceInfo.cs
├── ViewModels/
│   └── SimulAudioViewModel.cs
├── Services/
│   ├── AudioCaptureService.cs                # WasapiLoopbackCapture
│   ├── AudioDataEventArgs.cs                 # event payload
│   ├── AudioDeviceEnumerator.cs              # MMDevice + IMMNotificationClient
│   ├── AudioPlaybackService.cs               # WasapiOut + resampler chain
│   ├── AudioRingBuffer.cs                    # thread-safe circular byte buffer
│   ├── BluetoothReconnectWorker.cs           # multi-device polling
│   ├── CommandLineParser.cs
│   ├── FanOutWorker.cs                       # 1 capture -> N playbacks
│   ├── HighQualityResamplingSampleProvider.cs# WDL sinc, 256 taps
│   ├── RingBufferWaveProvider.cs             # IWaveProvider over the ring
│   ├── SettingsStore.cs                      # JSON load/save
│   ├── SingleInstanceManager.cs              # named mutex/event
│   ├── StartupManager.cs                     # Start Menu .lnk
│   ├── SystemTrayService.cs                  # NotifyIcon
│   ├── UserSettings.cs                       # persistence model
│   └── I*.cs                                 # interfaces
├── Naudio/                                   # local NAudio fork (DLLs)
└── Resources/
```

## Build and distribution

See `build-steps.md` for the exact commands. Summary:

- `dotnet publish SimulAudio/SimulAudio.csproj -c Release -r win-x64 --self-contained false -o publish`
  produces a framework-dependent build (~13 files) under `publish/`.
- `ISCC.exe SimulAudioInstaller.iss` wraps `publish/` into a single
  `installer/SimulAudio-Setup.exe` (~2.3 MB). The installer:
  - Requires admin (installs to `Program Files\SimulAudio\`).
  - Checks for .NET 9 Runtime via `dotnet --list-runtimes`; offers a
    download link if missing.
  - Optionally creates a desktop icon.

## Known limitations and accepted trade-offs

- **Inter-destination sync drift** is ~75–150 ms between two BT
  destinations. Each destination's `WasapiOut` runs event-driven against
  its own device's clock, so they're individually smooth but not in
  lockstep with each other. This is the trade-off for eliminating the
  polling-mode pops/clicks. Acceptable for single-room or
  one-room-at-a-time listening; would require a per-destination latency
  trim slider (deferred) to align two speakers in the same room.
- **Audible drift-compensation skips.** With the typical 1–3% rate drift
  in shared-mode WASAPI, the drop-oldest mechanism produces brief,
  frequent skips. Less obtrusive than the prior 500 ms gaps, but not
  invisible. Eliminating them entirely would require asynchronous sample
  rate conversion (continuous fractional rate adjustment driven by
  buffer fill feedback) — substantially more complex than the current
  approach.
- **Source must be a non-BT device** for clean operation. Routing system
  audio to "Speakers" (or any wired/USB device) and capturing from there
  is the supported pattern. Capturing from a BT device adds that
  device's codec latency to the start of the pipeline and reintroduces
  the original 1:1 latency stacking the architecture was designed to
  avoid.
- **No virtual audio endpoint.** Earlier discussion considered bundling a
  signed virtual audio driver so users could route apps to a "SimulAudio"
  device shown in Sound Settings. Decided against it for v1: requires
  kernel-mode signing and a more involved installer. The system-default
  loopback approach gets ~95% of the same outcome without that cost.
- **Per-destination volume / mute / latency-trim controls** are not
  implemented. The OS volume slider per device works but isn't exposed
  in-app. Adjusting volume in the Windows Volume Mixer mid-playback is
  still a known driver-side hazard on some BT devices; the OS
  notification preemptive-stop mechanism mitigates the worst of it but
  doesn't eliminate the underlying WASAPI fragility.

## Logs and diagnostics

- **Debug output** (Visual Studio Output window) carries per-stage logs
  prefixed `[Playback {device-id}] ...`, `[Stats {device-id}] ...`,
  `[Resampler] ...`, plus pre-fill and worker lifecycle messages.
- **Crash log** at `%LOCALAPPDATA%\SimulAudio\crash.log`. Captures
  `AppDomain.UnhandledException`, `Dispatcher.UnhandledException`, and
  `TaskScheduler.UnobservedTaskException` with timestamps and stack
  traces. Note that native fast-fail terminations (`0x80131506` etc.)
  bypass managed handlers and won't appear here — those rely on the
  `IMMNotificationClient` preemptive-stop defense to avoid happening
  in the first place.
- **Stats log line** (one per destination per second while running):
  `[Stats {id}] buf=X/Y bytes (Z%) overflows=N discarded=M`. The
  `discarded` counter rising at a steady rate is the signature of
  drift compensation working; rapid growth indicates a destination
  consuming much slower than capture is producing.

## Out of scope

The following were considered and explicitly deferred:

- Bundled virtual audio driver / dedicated SimulAudio endpoint.
- Per-destination latency trim and volume controls.
- Asynchronous sample-rate conversion for true clock-drift cancellation.
- 5.1 / 7.1 multi-channel destination support.
- Mac / Linux ports.
