using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace SimulAudio.Services
{
    public class AudioCaptureService : IAudioCaptureService, IDisposable
    {
        private WasapiCapture? _capture;
        private string? _deviceId;
        private bool _isCapturing;
        private bool _isDisposed;

        public bool IsCapturing => _isCapturing;
        public WaveFormat? CaptureFormat { get; private set; }

        public event EventHandler<AudioDataEventArgs>? DataAvailable;
        public event EventHandler<Exception>? CaptureError;
        public event EventHandler? DeviceDisconnected;

        public void Initialize(string deviceId)
        {
            _deviceId = deviceId ?? throw new ArgumentNullException(nameof(deviceId));
        }

        public void StartCapture()
        {
            if (string.IsNullOrEmpty(_deviceId))
                throw new InvalidOperationException("Device not initialized. Call Initialize() first.");

            if (_isCapturing)
                return;

            try
            {
                var enumerator = new MMDeviceEnumerator();
                var device = enumerator.GetDevice(_deviceId);

                if (device.State == DeviceState.NotPresent || device.State == DeviceState.Disabled)
                {
                    throw new InvalidOperationException($"Device is not available. State: {device.State}");
                }

                // Loopback capture taps the audio Windows is sending to this output device.
                _capture = new WasapiLoopbackCapture(device);
                CaptureFormat = _capture.WaveFormat;

                _capture.DataAvailable += OnDataAvailable;
                _capture.RecordingStopped += OnRecordingStopped;

                _capture.StartRecording();
                _isCapturing = true;

                System.Diagnostics.Debug.WriteLine($"Capture started successfully for device: {_deviceId}");
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"Failed to start capture: {ex.Message}");
                CaptureError?.Invoke(this, ex);
                throw new InvalidOperationException($"Failed to start capture: {ex.Message}", ex);
            }
        }

        public void StopCapture()
        {
            if (!_isCapturing || _capture == null)
                return;

            try
            {
                _capture.StopRecording();
                _isCapturing = false;
                System.Diagnostics.Debug.WriteLine("Capture stopped successfully");
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"Error stopping capture: {ex.Message}");
                CaptureError?.Invoke(this, ex);
            }
        }

        private void OnDataAvailable(object? sender, WaveInEventArgs e)
        {
            if (e.BytesRecorded <= 0 || e.Buffer == null)
            {
                e.Dispose();
                return;
            }

            if (e.BytesRecorded > e.Buffer.Length)
            {
                System.Diagnostics.Debug.WriteLine($"Warning: BytesRecorded ({e.BytesRecorded}) exceeds buffer length ({e.Buffer.Length})");
                e.Dispose();
                return;
            }

            const int maxBufferSize = 1024 * 1024;
            if (e.BytesRecorded > maxBufferSize)
            {
                System.Diagnostics.Debug.WriteLine($"Warning: Buffer size ({e.BytesRecorded}) exceeds maximum ({maxBufferSize})");
                e.Dispose();
                return;
            }

            try
            {
                DataAvailable?.Invoke(this, new AudioDataEventArgs(e.Buffer, e.BytesRecorded));
            }
            finally
            {
                // Local NAudio fork makes WaveInEventArgs IDisposable to fix GC pressure;
                // see plans/Errors.md.
                e.Dispose();
            }
        }

        private void OnRecordingStopped(object? sender, StoppedEventArgs e)
        {
            _isCapturing = false;

            if (e.Exception != null)
            {
                System.Diagnostics.Debug.WriteLine($"Recording stopped with error: {e.Exception.Message}");
                CaptureError?.Invoke(this, e.Exception);

                if (IsDeviceDisconnectionError(e.Exception))
                {
                    System.Diagnostics.Debug.WriteLine("Device disconnected detected");
                    DeviceDisconnected?.Invoke(this, EventArgs.Empty);
                }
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
            if (_isDisposed) return;

            StopCapture();

            if (_capture != null)
            {
                _capture.DataAvailable -= OnDataAvailable;
                _capture.RecordingStopped -= OnRecordingStopped;
                _capture.Dispose();
                _capture = null;
            }

            _isDisposed = true;
        }
    }
}
