namespace SimulAudio.Services
{
    public interface IAudioDuplicationWorker : IDisposable
    {
        void Start();
        void Stop();
        bool IsRunning { get; }
        IReadOnlyList<string> DestinationDeviceIds { get; }
        event EventHandler<string>? StatusChanged;
        event EventHandler<Exception>? ErrorOccurred;

        /// <summary>
        /// Fires whenever IsRunning transitions. Lets the ViewModel keep its own
        /// IsRunning property in sync when the worker self-terminates (e.g. all
        /// destinations failed to start, or a fatal capture error).
        /// </summary>
        event EventHandler<bool>? RunningChanged;
    }
}
