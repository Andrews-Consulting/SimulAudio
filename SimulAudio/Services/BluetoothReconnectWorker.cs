using System.Timers;
using NAudio.CoreAudioApi;

namespace SimulAudio.Services
{
    /// <summary>
    /// Polls active audio endpoints every few seconds to detect when monitored
    /// Bluetooth devices reconnect. Windows handles the actual BT pairing — we
    /// just wait for the endpoint to reappear and notify subscribers.
    /// </summary>
    public class BluetoothReconnectWorker : IBluetoothReconnectWorker
    {
        private readonly Dictionary<string, bool> _deviceState = new();
        private readonly Dictionary<string, string?> _deviceFriendlyName = new();
        private System.Timers.Timer? _monitorTimer;
        private readonly MMDeviceEnumerator _enumerator;
        private bool _isMonitoring;
        private readonly object _lockObject = new();

        public bool IsMonitoring => _isMonitoring;

        public event EventHandler<DeviceConnectionEventArgs>? ConnectionStatusChanged;
        public event EventHandler<string>? ReconnectAttempted;

        public BluetoothReconnectWorker()
        {
            _enumerator = new MMDeviceEnumerator();
        }

        public bool IsDeviceConnected(string deviceId)
        {
            lock (_lockObject)
            {
                return _deviceState.TryGetValue(deviceId, out var connected) && connected;
            }
        }

        public void StartMonitoring(IEnumerable<string> deviceIds)
        {
            lock (_lockObject)
            {
                if (_isMonitoring) StopMonitoringInternal();

                foreach (var id in deviceIds)
                {
                    if (string.IsNullOrEmpty(id)) continue;
                    _deviceState[id] = false;
                    _deviceFriendlyName[id] = GetDeviceNameFromHistory(id);
                }

                if (_deviceState.Count == 0) return;

                CheckAllDevices();

                _monitorTimer = new System.Timers.Timer(5000);
                _monitorTimer.Elapsed += OnTimerElapsed;
                _monitorTimer.AutoReset = true;
                _monitorTimer.Start();

                _isMonitoring = true;
            }
        }

        public void StopMonitoring()
        {
            lock (_lockObject)
            {
                StopMonitoringInternal();
            }
        }

        private void StopMonitoringInternal()
        {
            if (_monitorTimer != null)
            {
                _monitorTimer.Stop();
                _monitorTimer.Dispose();
                _monitorTimer = null;
            }
            _deviceState.Clear();
            _deviceFriendlyName.Clear();
            _isMonitoring = false;
        }

        private void OnTimerElapsed(object? sender, ElapsedEventArgs e)
        {
            CheckAllDevices();
        }

        private void CheckAllDevices()
        {
            try
            {
                var active = _enumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active);
                var activeIds = active.Select(d => d.ID).ToHashSet();
                // FriendlyName is NOT unique - users can have e.g. two identical monitors with
                // identical labels but distinct IDs. Use a list of names so duplicates don't crash.
                var activeNames = active.Select(d => d.FriendlyName).ToList();

                List<DeviceConnectionEventArgs> changes;
                lock (_lockObject)
                {
                    changes = new List<DeviceConnectionEventArgs>();
                    var ids = _deviceState.Keys.ToList();
                    foreach (var id in ids)
                    {
                        bool nowConnected = activeIds.Contains(id);

                        // ID may have changed across reconnect; fall back to friendly-name match.
                        if (!nowConnected && _deviceFriendlyName.TryGetValue(id, out var name) && !string.IsNullOrEmpty(name))
                        {
                            if (activeNames.Any(n => n.Contains(name, StringComparison.OrdinalIgnoreCase)))
                                nowConnected = true;
                        }

                        if (_deviceState[id] != nowConnected)
                        {
                            _deviceState[id] = nowConnected;
                            changes.Add(new DeviceConnectionEventArgs(id, nowConnected));
                            if (nowConnected)
                            {
                                ReconnectAttempted?.Invoke(this, $"Device available: {id}");
                            }
                        }
                    }
                }

                foreach (var change in changes)
                    ConnectionStatusChanged?.Invoke(this, change);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"BT monitor check failed: {ex.Message}");
            }
        }

        private string? GetDeviceNameFromHistory(string deviceId)
        {
            try
            {
                var allDevices = _enumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.All);
                return allDevices.FirstOrDefault(d => d.ID == deviceId)?.FriendlyName;
            }
            catch
            {
                return null;
            }
        }

        public void Dispose()
        {
            StopMonitoring();
            _enumerator?.Dispose();
        }
    }
}
