using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using System.Runtime.CompilerServices;
using SimulAudio.Models;
using SimulAudio.Services;

namespace SimulAudio.ViewModels
{
    public class SimulAudioViewModel : INotifyPropertyChanged
    {
        private readonly IAudioDeviceEnumerator _deviceEnumerator;
        private IAudioDuplicationWorker? _duplicationWorker;
        private readonly IBluetoothReconnectWorker? _bluetoothReconnectWorker;
        private readonly ISettingsStore? _settingsStore;

        private List<AudioDeviceInfo> _allOutputDevices = new();
        private List<AudioDeviceInfo> _sourceDevices = new();
        private List<AudioDeviceInfo> _availableDestinationDevices = new();
        private AudioDeviceInfo? _selectedSourceDevice;
        private AudioDeviceInfo? _pendingDestinationDevice;
        private bool _isRunning;
        private string _status = "Idle";
        private bool _autoReconnectEnabled;
        private bool _isBluetoothConnected;
        private bool _runAtStartup;
        private bool _isMinimizedToTray;
        private int _bufferConfig = 3;

        // While true, settings-changing setters skip Save() — used during the
        // initial load so we don't immediately re-save what we just read.
        private bool _suppressSave;

        public ObservableCollection<AudioDeviceInfo> SelectedDestinationDevices { get; } = new();

        public SimulAudioViewModel(
            IAudioDeviceEnumerator deviceEnumerator,
            IAudioDuplicationWorker? duplicationWorker,
            IBluetoothReconnectWorker? bluetoothReconnectWorker = null,
            ISettingsStore? settingsStore = null)
        {
            _deviceEnumerator = deviceEnumerator;
            _duplicationWorker = duplicationWorker;
            _bluetoothReconnectWorker = bluetoothReconnectWorker;
            _settingsStore = settingsStore;

            if (_duplicationWorker != null)
            {
                _duplicationWorker.StatusChanged += OnDuplicationStatusChanged;
                _duplicationWorker.ErrorOccurred += OnDuplicationError;
            }

            if (_bluetoothReconnectWorker != null)
            {
                _bluetoothReconnectWorker.ConnectionStatusChanged += OnBluetoothConnectionChanged;
            }

            SelectedDestinationDevices.CollectionChanged += (s, e) =>
            {
                RefreshAvailableDestinationDevices();
                OnPropertyChanged(nameof(HasValidSelection));
                if (_autoReconnectEnabled) RestartBluetoothMonitoring();
                SaveSettings();
            };

            LoadDevices();
        }

        private void OnBluetoothConnectionChanged(object? sender, DeviceConnectionEventArgs e)
        {
            // Aggregate flag: true iff every selected destination is currently connected.
            if (_bluetoothReconnectWorker == null) return;
            var allConnected = SelectedDestinationDevices.All(d => _bluetoothReconnectWorker.IsDeviceConnected(d.Id));
            IsBluetoothConnected = allConnected;
            BluetoothDeviceConnectionChanged?.Invoke(this, e);
        }

        /// <summary>
        /// Forwarded from the BT reconnect worker so callers (e.g. MainWindow's
        /// auto-start logic) can react to individual destinations becoming available.
        /// </summary>
        public event EventHandler<DeviceConnectionEventArgs>? BluetoothDeviceConnectionChanged;

        private void OnDuplicationError(object? sender, Exception ex)
        {
            Status = $"Error: {ex.Message}";
            IsRunning = false;
        }

        private void OnDuplicationStatusChanged(object? sender, string status)
        {
            Status = status;
        }

        public IAudioDuplicationWorker? DuplicationWorker
        {
            get => _duplicationWorker;
            set
            {
                var previous = _duplicationWorker;
                if (previous != null)
                {
                    previous.StatusChanged -= OnDuplicationStatusChanged;
                    previous.ErrorOccurred -= OnDuplicationError;
                    previous.RunningChanged -= OnWorkerRunningChanged;
                }

                _duplicationWorker = value;

                if (_duplicationWorker != null)
                {
                    _duplicationWorker.StatusChanged += OnDuplicationStatusChanged;
                    _duplicationWorker.ErrorOccurred += OnDuplicationError;
                    _duplicationWorker.RunningChanged += OnWorkerRunningChanged;
                }

                // Dispose the old worker AFTER swapping the field so any stale events
                // arriving during disposal don't re-enter the now-orphaned worker.
                previous?.Dispose();

                OnPropertyChanged();
            }
        }

        private void OnWorkerRunningChanged(object? sender, bool running)
        {
            // Worker self-stopped (e.g. all destinations failed to start, source
            // device disconnect). Sync our IsRunning so UI/button reflect reality.
            IsRunning = running;
            if (!running) SaveSettings();
        }

        public List<AudioDeviceInfo> SourceDevices
        {
            get => _sourceDevices;
            set
            {
                _sourceDevices = value;
                OnPropertyChanged();
            }
        }

        public List<AudioDeviceInfo> AvailableDestinationDevices
        {
            get => _availableDestinationDevices;
            private set
            {
                _availableDestinationDevices = value;
                OnPropertyChanged();
            }
        }

        public AudioDeviceInfo? SelectedSourceDevice
        {
            get => _selectedSourceDevice;
            set
            {
                _selectedSourceDevice = value;
                OnPropertyChanged();
                RefreshAvailableDestinationDevices();
                // Drop any destinations that match the new source.
                var conflicts = SelectedDestinationDevices.Where(d => d.Id == value?.Id).ToList();
                foreach (var c in conflicts) SelectedDestinationDevices.Remove(c);
                OnPropertyChanged(nameof(HasValidSelection));
                SaveSettings();
            }
        }

        public AudioDeviceInfo? PendingDestinationDevice
        {
            get => _pendingDestinationDevice;
            set
            {
                _pendingDestinationDevice = value;
                OnPropertyChanged();
            }
        }

        public bool HasValidSelection =>
            SelectedSourceDevice != null && SelectedDestinationDevices.Count >= 1;

        public bool IsRunning
        {
            get => _isRunning;
            set
            {
                _isRunning = value;
                OnPropertyChanged();
            }
        }

        public string Status
        {
            get => _status;
            set
            {
                _status = value;
                OnPropertyChanged();
            }
        }

        public bool AutoReconnectEnabled
        {
            get => _autoReconnectEnabled;
            set
            {
                _autoReconnectEnabled = value;
                OnPropertyChanged();
                OnAutoReconnectChanged();
                SaveSettings();
            }
        }

        public int BufferConfig
        {
            get => _bufferConfig;
            set
            {
                if (_bufferConfig == value) return;
                _bufferConfig = value;
                OnPropertyChanged();
                SaveSettings();
            }
        }

        public bool IsBluetoothConnected
        {
            get => _isBluetoothConnected;
            set
            {
                _isBluetoothConnected = value;
                OnPropertyChanged();
            }
        }

        public bool RunAtStartup
        {
            get => _runAtStartup;
            set
            {
                _runAtStartup = value;
                OnPropertyChanged();
            }
        }

        public bool IsMinimizedToTray
        {
            get => _isMinimizedToTray;
            set
            {
                _isMinimizedToTray = value;
                OnPropertyChanged();
            }
        }

        public void AddDestinationDevice(AudioDeviceInfo device)
        {
            if (device == null) return;
            if (_selectedSourceDevice != null && device.Id == _selectedSourceDevice.Id) return;
            if (SelectedDestinationDevices.Any(d => d.Id == device.Id)) return;
            SelectedDestinationDevices.Add(device);
        }

        public void RemoveDestinationDevice(AudioDeviceInfo device)
        {
            if (device == null) return;
            var match = SelectedDestinationDevices.FirstOrDefault(d => d.Id == device.Id);
            if (match != null) SelectedDestinationDevices.Remove(match);
        }

        public void StartDuplication()
        {
            if (SelectedSourceDevice == null || SelectedDestinationDevices.Count == 0)
            {
                Status = "Error: Select a source and at least one destination device";
                return;
            }

            if (_duplicationWorker == null)
            {
                Status = "Error: Duplication worker not initialized";
                return;
            }

            try
            {
                _duplicationWorker.Start();
                IsRunning = _duplicationWorker.IsRunning;
                Status = "Active";
                SaveSettings();
            }
            catch (Exception ex)
            {
                Status = $"Error: {ex.Message}";
                IsRunning = false;
            }
        }

        public void StopDuplication()
        {
            if (_duplicationWorker == null)
            {
                Status = "Idle";
                return;
            }

            try
            {
                _duplicationWorker.Stop();
                IsRunning = _duplicationWorker.IsRunning;
                Status = "Idle";
                SaveSettings();
            }
            catch (Exception ex)
            {
                Status = $"Error stopping: {ex.Message}";
                IsRunning = false;
            }
        }

        /// <summary>
        /// Applies persisted settings to the view-model state without firing settings saves.
        /// </summary>
        public void LoadFromSettings(UserSettings settings)
        {
            _suppressSave = true;
            try
            {
                BufferConfig = settings.BufferConfig <= 0 ? 3 : settings.BufferConfig;

                if (!string.IsNullOrEmpty(settings.SourceDeviceId))
                {
                    var src = _allOutputDevices.FirstOrDefault(d => d.Id == settings.SourceDeviceId);
                    if (src != null) SelectedSourceDevice = src;
                }

                // Clear and re-populate destinations from settings (skipping any not currently
                // present in enumeration — they may be powered off).
                while (SelectedDestinationDevices.Count > 0)
                    SelectedDestinationDevices.RemoveAt(SelectedDestinationDevices.Count - 1);
                foreach (var id in settings.DestinationDeviceIds)
                {
                    var dest = _allOutputDevices.FirstOrDefault(d => d.Id == id);
                    if (dest != null && (_selectedSourceDevice == null || dest.Id != _selectedSourceDevice.Id))
                        SelectedDestinationDevices.Add(dest);
                }

                AutoReconnectEnabled = settings.AutoReconnectEnabled;
            }
            finally
            {
                _suppressSave = false;
            }
        }

        public bool WasRunningPersisted { get; private set; }
        public List<string> MissingDestinationIdsAtLoad { get; private set; } = new();

        /// <summary>
        /// Records what the persisted state said about WasRunning and which destination
        /// IDs from settings were not in the device enumeration at load time.
        /// MainWindow uses these to decide whether to auto-start and whether to wait for
        /// devices to come online.
        /// </summary>
        public void RecordLoadDiagnostics(UserSettings settings)
        {
            WasRunningPersisted = settings.WasRunning;
            MissingDestinationIdsAtLoad = settings.DestinationDeviceIds
                .Where(id => _allOutputDevices.All(d => d.Id != id))
                .ToList();
        }

        private void SaveSettings()
        {
            if (_suppressSave || _settingsStore == null) return;
            try
            {
                _settingsStore.Save(new UserSettings
                {
                    SourceDeviceId = _selectedSourceDevice?.Id,
                    DestinationDeviceIds = SelectedDestinationDevices.Select(d => d.Id).ToList(),
                    AutoReconnectEnabled = _autoReconnectEnabled,
                    BufferConfig = _bufferConfig,
                    WasRunning = _isRunning
                });
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"SaveSettings failed: {ex.Message}");
            }
        }

        private void RestartBluetoothMonitoring()
        {
            if (_bluetoothReconnectWorker == null) return;
            _bluetoothReconnectWorker.StopMonitoring();
            if (_autoReconnectEnabled && SelectedDestinationDevices.Count > 0)
            {
                _bluetoothReconnectWorker.StartMonitoring(
                    SelectedDestinationDevices.Select(d => d.Id).ToList());
            }
        }

        public void SetDuplicationWorker(IAudioDuplicationWorker worker)
        {
            DuplicationWorker = worker;
        }

        private void LoadDevices()
        {
            _allOutputDevices = _deviceEnumerator.GetOutputDevices();
            SourceDevices = _allOutputDevices.ToList();
            RefreshAvailableDestinationDevices();

            if (_selectedSourceDevice == null)
            {
                _selectedSourceDevice = _allOutputDevices.FirstOrDefault(d => d.IsDefault);
                OnPropertyChanged(nameof(SelectedSourceDevice));
                RefreshAvailableDestinationDevices();
            }
        }

        public void ReloadDevices()
        {
            LoadDevices();
        }

        private void RefreshAvailableDestinationDevices()
        {
            var sourceId = _selectedSourceDevice?.Id;
            var pickedIds = SelectedDestinationDevices.Select(d => d.Id).ToHashSet();
            AvailableDestinationDevices = _allOutputDevices
                .Where(d => d.Id != sourceId && !pickedIds.Contains(d.Id))
                .ToList();
        }

        private void OnAutoReconnectChanged()
        {
            RestartBluetoothMonitoring();
        }

        public event PropertyChangedEventHandler? PropertyChanged;

        protected virtual void OnPropertyChanged([CallerMemberName] string? propertyName = null)
        {
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
        }
    }
}
