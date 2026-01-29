using NAudio.CoreAudioApi;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace SimulAudio.Services
{
    public class AudioPlaybackService : IAudioPlaybackService, IDisposable
    {
        private WasapiOut? _wasapiOut;
        private RingBufferWaveProvider? _ringBufferWaveProvider;
        private AudioRingBuffer? _ringBuffer;
        private WaveFormat? _sourceFormat;
        private string? _deviceId;
        private bool _isPlaying;
        private readonly object _lockObject = new();
        private bool _isDisposed;

        public bool IsPlaying => _isPlaying;
        public string? DeviceId => _deviceId;

        public event EventHandler<Exception>? PlaybackError;
        public event EventHandler? DeviceDisconnected;

        public void Initialize(string deviceId, AudioRingBuffer ringBuffer, WaveFormat sourceFormat)
        {
            _deviceId = deviceId ?? throw new ArgumentNullException(nameof(deviceId));
            _ringBuffer = ringBuffer ?? throw new ArgumentNullException(nameof(ringBuffer));
            _sourceFormat = sourceFormat ?? throw new ArgumentNullException(nameof(sourceFormat));
        }

        public void StartPlayback()
        {
            if (string.IsNullOrEmpty(_deviceId) || _ringBuffer == null || _sourceFormat == null)
                throw new InvalidOperationException("Device not initialized. Call Initialize() first.");

            if (_isPlaying)
                return;

            try
            {
                System.Diagnostics.Debug.WriteLine($"[Playback {_deviceId}] StartPlayback: enumerating device");
                var enumerator = new MMDeviceEnumerator();
                var device = enumerator.GetDevice(_deviceId);

                if (device.State == DeviceState.NotPresent || device.State == DeviceState.Disabled)
                {
                    throw new InvalidOperationException($"Device is not available. State: {device.State}");
                }

                System.Diagnostics.Debug.WriteLine($"[Playback {_deviceId}] reading mix format");
                var deviceFormat = device.AudioClient.MixFormat;

                // WASAPI typically reports formats as WaveFormatExtensible. NAudio's
                // ToSampleProvider() rejects Extensible because it only keys off the
                // encoding enum. The byte layout is identical to plain IeeeFloat/Pcm
                // when the SubFormat GUID matches, so unwrap it for the pipeline.
                var pipelineSourceFormat = NormalizeForSampleProvider(_sourceFormat);
                var pipelineDeviceFormat = NormalizeForSampleProvider(deviceFormat);

                _ringBufferWaveProvider = new RingBufferWaveProvider(_ringBuffer, pipelineSourceFormat);

                IWaveProvider input = _ringBufferWaveProvider;
                if (!FormatsMatch(pipelineSourceFormat, pipelineDeviceFormat))
                {
                    System.Diagnostics.Debug.WriteLine(
                        $"[Playback {_deviceId}] Format mismatch: source={DescribeFormat(pipelineSourceFormat)} device={DescribeFormat(pipelineDeviceFormat)} - building WDL-sinc resampler");

                    // HighQualityResamplingSampleProvider uses the WDL resampler with sinc
                    // filtering enabled (NAudio's stock WdlResamplingSampleProvider uses
                    // linear interpolation, which sounds noticeably worse on music).
                    // Pure managed code, so the render path doesn't cross COM/MFT boundaries
                    // - the source of the 0x80131506 / 0xc0000005 / 0xc0000409 fast-fails
                    // we hit with MediaFoundationResampler.
                    var sampleProvider = _ringBufferWaveProvider.ToSampleProvider();
                    if (pipelineSourceFormat.SampleRate != pipelineDeviceFormat.SampleRate)
                    {
                        sampleProvider = new HighQualityResamplingSampleProvider(sampleProvider, pipelineDeviceFormat.SampleRate);
                    }
                    input = sampleProvider.ToWaveProvider();
                    System.Diagnostics.Debug.WriteLine($"[Playback {_deviceId}] resampler chain built (output {input.WaveFormat.SampleRate}Hz/{input.WaveFormat.Channels}ch/{input.WaveFormat.BitsPerSample}bit/{input.WaveFormat.Encoding})");
                }

                // Event-driven mode (useEventSync: true) lets WASAPI signal exactly
                // when its buffer needs filling, instead of NAudio polling on a timer.
                // For shared-mode BT this is significantly smoother - polling-mode
                // jitter was the most likely cause of the small pops/clicks heard
                // even with a healthy ring buffer.
                //
                // Latency=100ms is realistic for shared-mode BT. The earlier 20ms
                // was being ignored or rounded up by the BT driver anyway, but
                // setting it tight made WASAPI's own buffer too small to absorb
                // any timing jitter, which compounded the polling-mode problem.
                const int latency = 100;
                System.Diagnostics.Debug.WriteLine($"[Playback {_deviceId}] creating WasapiOut (event-driven, latency={latency}ms)");
                _wasapiOut = new WasapiOut(device, AudioClientShareMode.Shared, useEventSync: true, latency);

                // PlaybackStopped fires from the WASAPI render thread when it exits, either
                // cleanly (Stop()) or because the device went away. Without this hook we never
                // notice a destination dying mid-playback - which can leave the native side
                // running on a half-dead handle and tripping driver fast-fail (0xc0000409).
                _wasapiOut.PlaybackStopped += OnWasapiPlaybackStopped;

                System.Diagnostics.Debug.WriteLine($"[Playback {_deviceId}] WasapiOut.Init");
                _wasapiOut.Init(input);
                System.Diagnostics.Debug.WriteLine($"[Playback {_deviceId}] WasapiOut.Play");
                _wasapiOut.Play();

                _isPlaying = true;
                System.Diagnostics.Debug.WriteLine($"[Playback {_deviceId}] Playback started successfully");
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[Playback {_deviceId}] StartPlayback failed: {ex.GetType().Name}: {ex.Message}");
                PlaybackError?.Invoke(this, ex);
                CleanupPlaybackChain();
                throw new InvalidOperationException($"Failed to start playback on {_deviceId}: {ex.Message}", ex);
            }
        }

        private void OnWasapiPlaybackStopped(object? sender, StoppedEventArgs e)
        {
            if (e.Exception != null)
            {
                System.Diagnostics.Debug.WriteLine(
                    $"[Playback {_deviceId}] PlaybackStopped with exception: {e.Exception.GetType().Name}: {e.Exception.Message}");
                PlaybackError?.Invoke(this, e.Exception);
                if (IsLikelyDeviceDisconnect(e.Exception))
                {
                    System.Diagnostics.Debug.WriteLine($"[Playback {_deviceId}] interpreting as device disconnect");
                    DeviceDisconnected?.Invoke(this, EventArgs.Empty);
                }
            }
            else
            {
                System.Diagnostics.Debug.WriteLine($"[Playback {_deviceId}] PlaybackStopped (clean)");
            }

            _isPlaying = false;
        }

        private static bool IsLikelyDeviceDisconnect(Exception ex)
        {
            if (ex == null) return false;
            // WASAPI surfaces device removal via specific HRESULTs (AUDCLNT_E_DEVICE_INVALIDATED
            // 0x88890004, AUDCLNT_E_RESOURCES_INVALIDATED 0x88890026) but NAudio wraps them in
            // a generic COMException. String-match the common phrasings.
            var msg = ex.Message?.ToLowerInvariant() ?? string.Empty;
            return msg.Contains("invalidated") || msg.Contains("device") &&
                   (msg.Contains("disconnected") || msg.Contains("not available") || msg.Contains("not present"));
        }

        public void StopPlayback()
        {
            lock (_lockObject)
            {
                if (!_isPlaying && _wasapiOut == null)
                    return;

                try
                {
                    System.Diagnostics.Debug.WriteLine($"[Playback {_deviceId}] StopPlayback");
                    if (_wasapiOut != null)
                        _wasapiOut.PlaybackStopped -= OnWasapiPlaybackStopped;
                    _wasapiOut?.Stop();
                    CleanupPlaybackChain();
                    _isPlaying = false;
                    System.Diagnostics.Debug.WriteLine($"[Playback {_deviceId}] Playback stopped");
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine($"[Playback {_deviceId}] Error stopping: {ex.Message}");
                    PlaybackError?.Invoke(this, ex);
                }
            }
        }

        private void CleanupPlaybackChain()
        {
            _wasapiOut?.Dispose();
            _wasapiOut = null;
            _ringBufferWaveProvider = null;
        }

        private static bool FormatsMatch(WaveFormat a, WaveFormat b)
        {
            return a.SampleRate == b.SampleRate
                && a.Channels == b.Channels
                && a.BitsPerSample == b.BitsPerSample
                && a.Encoding == b.Encoding;
        }

        private static string DescribeFormat(WaveFormat f) =>
            $"{f.SampleRate}Hz/{f.Channels}ch/{f.BitsPerSample}bit/{f.Encoding}";

        // Standard WASAPI SubFormat GUIDs.
        private static readonly Guid SubtypeIeeeFloat = new("00000003-0000-0010-8000-00aa00389b71");
        private static readonly Guid SubtypePcm       = new("00000001-0000-0010-8000-00aa00389b71");

        /// <summary>
        /// Unwraps WaveFormatExtensible into the equivalent plain encoding when the
        /// SubFormat indicates a standard layout. NAudio's ToSampleProvider() rejects
        /// Extensible because its converters check the encoding enum and don't look
        /// at the SubFormat GUID. The byte data is identical for the same rate /
        /// channels / bit-depth — only the encoding label changes.
        /// </summary>
        private static WaveFormat NormalizeForSampleProvider(WaveFormat fmt)
        {
            if (fmt is WaveFormatExtensible ext)
            {
                if (ext.SubFormat == SubtypeIeeeFloat)
                    return WaveFormat.CreateIeeeFloatWaveFormat(fmt.SampleRate, fmt.Channels);
                if (ext.SubFormat == SubtypePcm)
                    return new WaveFormat(fmt.SampleRate, fmt.BitsPerSample, fmt.Channels);
            }
            return fmt;
        }

        public void Dispose()
        {
            if (_isDisposed) return;

            StopPlayback();
            _isDisposed = true;
        }
    }
}
