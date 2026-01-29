using NAudio.Wave;

namespace SimulAudio.Services
{
    public interface IAudioPlaybackService
    {
        void Initialize(string deviceId, AudioRingBuffer ringBuffer, WaveFormat sourceFormat);
        void StartPlayback();
        void StopPlayback();
        bool IsPlaying { get; }
        string? DeviceId { get; }
        event EventHandler<Exception>? PlaybackError;
        event EventHandler? DeviceDisconnected;
    }
}
