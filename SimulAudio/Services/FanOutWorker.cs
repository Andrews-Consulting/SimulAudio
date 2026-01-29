using System.Threading;
using System.Threading.Tasks;

namespace SimulAudio.Services
{
    /// <summary>
    /// Captures audio from one source device and fans it out to N destination playback services.
    /// Each destination has its own ring buffer so a slow output cannot stall a fast one.
    /// </summary>
    public class FanOutWorker : IAudioDuplicationWorker
    {
        private readonly IAudioCaptureService _captureService;
        private readonly IReadOnlyList<IAudioPlaybackService> _playbackServices;
        private readonly IReadOnlyList<AudioRingBuffer> _ringBuffers;
        private readonly IAudioDeviceEnumerator? _deviceEnumerator;
        private bool _isRunning;
        private CancellationTokenSource? _prefillCts;
        private System.Threading.Timer? _statsTimer;
        private readonly long[] _discardedBytes;
        private readonly object _lockObject = new();

        // Bluetooth WASAPI engines often pull ~1s of audio per call. Pre-fill the ring
        // buffer to half its capacity (or the cap below, whichever is smaller) before
        // starting playback so the first big pull doesn't underrun into silence.
        private const int PrefillTimeoutMs = 4000;
        private const int PrefillPollMs = 20;

        // Periodic buffer-fill diagnostic. If the buffer level steadily rises or
        // periodically spikes, the destination is consuming slower than capture is
        // producing (clock drift) or pausing entirely (BT codec re-sync).
        private const int StatsIntervalMs = 1000;

        public bool IsRunning
        {
            get => _isRunning;
            private set
            {
                if (_isRunning == value) return;
                _isRunning = value;
                RunningChanged?.Invoke(this, value);
            }
        }

        public IReadOnlyList<string> DestinationDeviceIds =>
            _playbackServices.Select(p => p.DeviceId ?? string.Empty).ToList();

        public event EventHandler<string>? StatusChanged;
        public event EventHandler<bool>? RunningChanged;
        public event EventHandler<Exception>? ErrorOccurred;

        public FanOutWorker(
            IAudioCaptureService captureService,
            IReadOnlyList<IAudioPlaybackService> playbackServices,
            IReadOnlyList<AudioRingBuffer> ringBuffers,
            IAudioDeviceEnumerator? deviceEnumerator = null)
        {
            _captureService = captureService ?? throw new ArgumentNullException(nameof(captureService));
            _playbackServices = playbackServices ?? throw new ArgumentNullException(nameof(playbackServices));
            _ringBuffers = ringBuffers ?? throw new ArgumentNullException(nameof(ringBuffers));
            _deviceEnumerator = deviceEnumerator;
            _discardedBytes = new long[playbackServices.Count];

            if (_playbackServices.Count == 0)
                throw new ArgumentException("At least one playback service is required.", nameof(playbackServices));
            if (_playbackServices.Count != _ringBuffers.Count)
                throw new ArgumentException("Playback service count must match ring buffer count.");

            _captureService.DataAvailable += OnCaptureDataAvailable;
            _captureService.CaptureError += OnCaptureError;
            _captureService.DeviceDisconnected += OnDeviceDisconnected;
            foreach (var playback in _playbackServices)
            {
                playback.PlaybackError += OnPlaybackError;
                playback.DeviceDisconnected += OnDeviceDisconnected;
            }

            if (_deviceEnumerator != null)
                _deviceEnumerator.DeviceStateChanged += OnDeviceStateChanged;
        }

        /// <summary>
        /// WASAPI tells us via IMMNotificationClient when an endpoint transitions
        /// (e.g. BT power-off → Disabled/NotPresent). We must stop the matching
        /// WasapiOut FAST — before its next render iteration touches the dead
        /// device — to avoid a CLR fatal in COM marshaling (0x80131506).
        ///
        /// This handler runs on the WASAPI notification thread; we offload the
        /// actual stop to the thread pool to keep that thread non-blocking.
        /// </summary>
        private void OnDeviceStateChanged(object? sender, DeviceStateChangedEventArgs e)
        {
            // Only "device is going away" transitions are dangerous.
            bool dying = e.NewState == NAudio.CoreAudioApi.DeviceState.Disabled
                      || e.NewState == NAudio.CoreAudioApi.DeviceState.NotPresent
                      || e.NewState == NAudio.CoreAudioApi.DeviceState.Unplugged;
            if (!dying) return;

            // Match the transition against any of our active destinations.
            var match = _playbackServices.FirstOrDefault(p =>
                string.Equals(p.DeviceId, e.DeviceId, StringComparison.Ordinal));
            if (match == null || !match.IsPlaying) return;

            System.Diagnostics.Debug.WriteLine(
                $"DeviceStateChanged: destination {e.DeviceId} -> {e.NewState}; preemptively stopping its playback");

            // Off-thread stop. StopPlayback blocks on WasapiOut.Stop() which can take
            // tens of ms; we do not want to hold the COM notification thread.
            Task.Run(() =>
            {
                try { match.StopPlayback(); }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine($"Preemptive StopPlayback error: {ex.Message}");
                }
                StatusChanged?.Invoke(this, $"Destination disconnected: {e.DeviceId}");

                // If this was the last live destination, tear the worker down.
                if (!_playbackServices.Any(p => p.IsPlaying))
                {
                    System.Diagnostics.Debug.WriteLine("Last destination gone; stopping worker.");
                    Stop();
                }
            });
        }

        public void Start()
        {
            lock (_lockObject)
            {
                if (_isRunning)
                    return;

                try
                {
                    foreach (var buffer in _ringBuffers) buffer.Clear();

                    // Start capture first so the ring buffers fill with real audio
                    // BEFORE WasapiOut does its first (typically 1-second-sized) pull.
                    _captureService.StartCapture();
                    IsRunning = true;
                    StatusChanged?.Invoke(this, "Buffering...");

                    StartStatsTimer();

                    _prefillCts?.Dispose();
                    _prefillCts = new CancellationTokenSource();
                    var token = _prefillCts.Token;
                    Task.Run(() => WaitForPrefillThenStartPlayback(token));
                }
                catch (Exception ex)
                {
                    Stop();
                    throw new InvalidOperationException($"Failed to start duplication: {ex.Message}", ex);
                }
            }
        }

        private void WaitForPrefillThenStartPlayback(CancellationToken token)
        {
            // Need enough prefill to absorb the resampler warmup (~500ms) plus the
            // BT engine's first big pull (~1s). Earlier we used 75% of capacity,
            // but at large buffer settings (e.g. 5s) that meant 3.75s of prefill,
            // leaving the buffer parked dangerously close to overflow and giving
            // drift compensation almost no headroom. Cap at a fixed 33% target -
            // works out to ~660ms (2s buffer) up to ~1660ms (5s buffer), which is
            // enough warmup without preloading the buffer to its eyebrows.
            int targetFill = (int)((long)_ringBuffers[0].Capacity / 3);
            var sw = System.Diagnostics.Stopwatch.StartNew();

            while (sw.ElapsedMilliseconds < PrefillTimeoutMs && !token.IsCancellationRequested)
            {
                bool allReady = true;
                for (int i = 0; i < _ringBuffers.Count; i++)
                {
                    if (_ringBuffers[i].AvailableBytes < targetFill) { allReady = false; break; }
                }
                if (allReady) break;
                Thread.Sleep(PrefillPollMs);
            }

            if (token.IsCancellationRequested) return;

            System.Diagnostics.Debug.WriteLine(
                $"Prefill complete after {sw.ElapsedMilliseconds}ms (target {targetFill} bytes); starting playback");

            // Start each playback in isolation. A single dying BT device should not
            // prevent the other destinations from playing.
            int started = 0, failed = 0;
            Exception? lastError = null;
            foreach (var playback in _playbackServices)
            {
                try
                {
                    playback.StartPlayback();
                    started++;
                }
                catch (Exception ex)
                {
                    failed++;
                    lastError = ex;
                    System.Diagnostics.Debug.WriteLine(
                        $"Destination {playback.DeviceId} failed to start: {ex.GetType().Name}: {ex.Message}");
                    ErrorOccurred?.Invoke(this, ex);
                }
            }

            if (started == 0)
            {
                System.Diagnostics.Debug.WriteLine("No destinations started; stopping worker.");
                Stop();
                // Fired AFTER Stop so this stays as the last status the UI sees,
                // overriding the "Idle" Stop emits.
                var reason = lastError != null
                    ? $"Stopped: {ExtractRootMessage(lastError)}"
                    : "Stopped: no destinations could start";
                StatusChanged?.Invoke(this, reason);
                return;
            }

            StatusChanged?.Invoke(this,
                failed == 0 ? "Active" : $"Active ({started}/{started + failed} destinations)");
        }

        private static string ExtractRootMessage(Exception ex)
        {
            var cur = ex;
            while (cur.InnerException != null) cur = cur.InnerException;
            return cur.Message;
        }

        public void Stop()
        {
            lock (_lockObject)
            {
                if (!_isRunning && !_captureService.IsCapturing &&
                    !_playbackServices.Any(p => p.IsPlaying))
                    return;

                _prefillCts?.Cancel();
                StopStatsTimer();

                try { _captureService.StopCapture(); }
                catch (Exception ex) { System.Diagnostics.Debug.WriteLine($"Error stopping capture: {ex.Message}"); }

                foreach (var playback in _playbackServices)
                {
                    try { playback.StopPlayback(); }
                    catch (Exception ex) { System.Diagnostics.Debug.WriteLine($"Error stopping playback {playback.DeviceId}: {ex.Message}"); }
                }

                IsRunning = false;
                StatusChanged?.Invoke(this, "Idle");
            }
        }

        private void StartStatsTimer()
        {
            _statsTimer?.Dispose();
            _statsTimer = new System.Threading.Timer(LogBufferStats, null, StatsIntervalMs, StatsIntervalMs);
        }

        private void StopStatsTimer()
        {
            _statsTimer?.Dispose();
            _statsTimer = null;
        }

        private void LogBufferStats(object? state)
        {
            for (int i = 0; i < _ringBuffers.Count; i++)
            {
                var buf = _ringBuffers[i];
                int avail = buf.AvailableBytes;
                int cap = buf.Capacity;
                double pct = 100.0 * avail / cap;
                long ovf = buf.OverflowCount;
                long disc = _discardedBytes[i];
                System.Diagnostics.Debug.WriteLine(
                    $"[Stats {_playbackServices[i].DeviceId}] buf={avail}/{cap} bytes ({pct:F1}%) overflows={ovf} discarded={disc}");
            }
        }

        private void OnCaptureDataAvailable(object? sender, AudioDataEventArgs e)
        {
            // AudioRingBuffer.Write does its own BlockCopy, so the same source array
            // is shared by all destinations - no extra allocation per destination.
            for (int i = 0; i < _ringBuffers.Count; i++)
            {
                var buf = _ringBuffers[i];

                // Drift compensation: if WasapiOut consumes slightly slower than
                // capture produces (which we routinely see at 1-3% on shared mode),
                // the buffer accumulates and eventually overflows in catastrophic
                // ~500ms chunks. Instead, when the new data won't fit, drop OLDEST
                // first to make room. The new (live) data always lands; the oldest
                // queued audio is sacrificed. Audible result: tiny skips spread
                // over time instead of one big gap. Crucially, this also keeps
                // playback in real-time sync with the source.
                int spaceNeeded = e.BytesRecorded - buf.AvailableSpace;
                if (spaceNeeded > 0)
                {
                    int discarded = buf.DiscardOldest(spaceNeeded);
                    _discardedBytes[i] += discarded;
                }

                int written = buf.Write(e.Buffer, 0, e.BytesRecorded);
                if (written < e.BytesRecorded)
                {
                    // Should be rare now (only if DiscardOldest couldn't free enough,
                    // which would mean the incoming chunk is larger than the buffer).
                    System.Diagnostics.Debug.WriteLine(
                        $"Ring buffer overflow on destination {i} ({_playbackServices[i].DeviceId}): wrote {written}/{e.BytesRecorded}");
                }
            }
        }

        private void OnCaptureError(object? sender, Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Capture error: {ex.Message}");
            ErrorOccurred?.Invoke(this, ex);

            if (IsDeviceDisconnectionError(ex))
            {
                System.Diagnostics.Debug.WriteLine("Device disconnected detected in capture service");
                Stop();
            }
        }

        private void OnPlaybackError(object? sender, Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Playback error: {ex.Message}");
            ErrorOccurred?.Invoke(this, ex);

            // A single destination failing should not tear down the whole fan-out.
            // Surface the error; user/UI decides whether to stop.
            if (IsDeviceDisconnectionError(ex))
            {
                System.Diagnostics.Debug.WriteLine("Destination device disconnected");
            }
        }

        private void OnDeviceDisconnected(object? sender, EventArgs e)
        {
            System.Diagnostics.Debug.WriteLine("Device disconnected event received");
            // Only the source disconnecting forces a full stop; destinations are reported but not fatal.
            if (sender == _captureService)
            {
                StatusChanged?.Invoke(this, "Error: Source device disconnected");
                Stop();
            }
            else
            {
                StatusChanged?.Invoke(this, "Warning: A destination device disconnected");
            }
        }

        private bool IsDeviceDisconnectionError(Exception ex)
        {
            if (ex == null) return false;

            var errorMessage = ex.Message.ToLower();
            return errorMessage.Contains("device") &&
                   (errorMessage.Contains("disconnected") ||
                    errorMessage.Contains("not available") ||
                    errorMessage.Contains("not present") ||
                    errorMessage.Contains("invalid"));
        }

        public void Dispose()
        {
            Stop();
            _captureService.DataAvailable -= OnCaptureDataAvailable;
            _captureService.CaptureError -= OnCaptureError;
            _captureService.DeviceDisconnected -= OnDeviceDisconnected;
            foreach (var playback in _playbackServices)
            {
                playback.PlaybackError -= OnPlaybackError;
                playback.DeviceDisconnected -= OnDeviceDisconnected;
            }
            if (_deviceEnumerator != null)
                _deviceEnumerator.DeviceStateChanged -= OnDeviceStateChanged;

            // Capture and playback services own native WASAPI/MFT handles. Releasing them
            // here (rather than waiting for GC) avoids the 0x80131506 fatal CLR error
            // documented in plans/Errors.md when workers are rebuilt rapidly.
            (_captureService as IDisposable)?.Dispose();
            foreach (var playback in _playbackServices)
                (playback as IDisposable)?.Dispose();

            _prefillCts?.Dispose();
            _prefillCts = null;
        }
    }
}
