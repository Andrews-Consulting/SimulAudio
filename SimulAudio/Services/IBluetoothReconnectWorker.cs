namespace SimulAudio.Services
{
    public interface IBluetoothReconnectWorker : IDisposable
    {
        void StartMonitoring(IEnumerable<string> deviceIds);
        void StopMonitoring();
        bool IsMonitoring { get; }
        bool IsDeviceConnected(string deviceId);

        /// <summary>
        /// Fires when an individual destination's connection state flips.
        /// </summary>
        event EventHandler<DeviceConnectionEventArgs>? ConnectionStatusChanged;

        event EventHandler<string>? ReconnectAttempted;
    }

    public class DeviceConnectionEventArgs : EventArgs
    {
        public string DeviceId { get; }
        public bool Connected { get; }

        public DeviceConnectionEventArgs(string deviceId, bool connected)
        {
            DeviceId = deviceId;
            Connected = connected;
        }
    }
}
