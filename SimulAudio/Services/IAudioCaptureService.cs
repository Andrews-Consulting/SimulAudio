using NAudio.Wave;

namespace SimulAudio.Services
{
    public interface IAudioCaptureService
    {
        void Initialize(string deviceId);
        void StartCapture();
        void StopCapture();
        bool IsCapturing { get; }

        /// <summary>
        /// The wave format the source device is producing. Available after StartCapture.
        /// </summary>
        WaveFormat? CaptureFormat { get; }

        event EventHandler<AudioDataEventArgs>? DataAvailable;
        event EventHandler<Exception>? CaptureError;
        event EventHandler? DeviceDisconnected;
    }
}
