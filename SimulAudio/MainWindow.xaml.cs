using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Forms;
using SimulAudio.Models;
using SimulAudio.Services;
using SimulAudio.ViewModels;
using NAudio.CoreAudioApi;

namespace SimulAudio;

public partial class MainWindow : Window
{
    private SimulAudioViewModel? _viewModel;
    private ISystemTrayService? _systemTrayService;
    private IStartupManager? _startupManager;
    private ICommandLineParser? _commandLineParser;
    private ISingleInstanceManager? _singleInstanceManager;
    private NotifyIcon? _notifyIcon;
    private IAudioDeviceEnumerator? _deviceEnumerator;
    private readonly string[] _args;

    // True while LoadDevices is doing programmatic ItemsSource swaps. WPF fires
    // SelectionChanged when ItemsSource is replaced even if the user did nothing,
    // so without this guard a new BT device powering on would tear down and rebuild
    // the running worker (often 2-3 times per add, as Windows fires several
    // notifications per BT connect).
    private bool _suppressSelectionEvents;

    public MainWindow(string[] args)
    {
        try
        {
            _args = args ?? Array.Empty<string>();
            System.Diagnostics.Debug.WriteLine("MainWindow constructor called");

            InitializeComponent();
            InitializeServices();
            InitializeViewModel();
            ProcessCommandLine();
            InitializeSystemTray();
            CheckStartupStatus();
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Error in MainWindow constructor: {ex.Message}\n{ex.StackTrace}");
            System.Windows.MessageBox.Show($"Error initializing application: {ex.Message}", "Error", MessageBoxButton.OK, MessageBoxImage.Error);
            throw;
        }
    }

    private void InitializeServices()
    {
        _systemTrayService = new SystemTrayService();
        _startupManager = new StartupManager();
        _commandLineParser = new CommandLineParser();
        _singleInstanceManager = new SingleInstanceManager();
        _singleInstanceManager.Initialize();

        if (!_singleInstanceManager.IsFirstInstance)
        {
            _singleInstanceManager.SignalExistingInstance();
            System.Windows.Application.Current.Shutdown();
            return;
        }

        _singleInstanceManager.WaitForShowSignal(() =>
        {
            Dispatcher.Invoke(ShowWindow);
        });
    }

    private ISettingsStore? _settingsStore;

    private void InitializeViewModel()
    {
        _deviceEnumerator = new AudioDeviceEnumerator();
        var bluetoothReconnectWorker = new BluetoothReconnectWorker();
        _settingsStore = new SettingsStore();

        _viewModel = new SimulAudioViewModel(_deviceEnumerator, null, bluetoothReconnectWorker, _settingsStore);

        SourceDeviceComboBox.SelectionChanged += (s, e) =>
        {
            if (_suppressSelectionEvents) return;
            if (SourceDeviceComboBox.SelectedItem is AudioDeviceInfo device && _viewModel != null)
            {
                // Bail if the user "selected" the device that's already selected — this
                // can happen when WPF replaces ItemsSource and re-establishes the same
                // selection. Without this check we would rebuild the worker for nothing.
                if (_viewModel.SelectedSourceDevice?.Id == device.Id) return;

                _viewModel.SelectedSourceDevice = device;
                BindAvailableDestinations();
                UpdateDuplicationWorker();
                UpdateRunAtStartupCheckbox();
            }
        };

        DataContext = _viewModel;

        LoadDevices();
        _deviceEnumerator.SubscribeToDeviceChanges(LoadDevices);

        BufferConfigSlider.ValueChanged += (s, e) =>
        {
            var config = (int)BufferConfigSlider.Value;
            BufferConfigValue.Text = GetBufferConfigLabel(config);

            if (_viewModel != null) _viewModel.BufferConfig = config;

            if (_viewModel?.DuplicationWorker != null)
            {
                UpdateDuplicationWorker();
            }
        };

        AutoReconnectCheckBox.Checked += (s, e) => _viewModel.AutoReconnectEnabled = true;
        AutoReconnectCheckBox.Unchecked += (s, e) => _viewModel.AutoReconnectEnabled = false;

        _viewModel.SelectedDestinationDevices.CollectionChanged += (s, e) =>
        {
            Dispatcher.Invoke(() =>
            {
                SelectedDestinationsListBox.ItemsSource = null;
                SelectedDestinationsListBox.ItemsSource = _viewModel.SelectedDestinationDevices;
                BindAvailableDestinations();
                UpdateDuplicationWorker();
                UpdateRunAtStartupCheckbox();
            });
        };

        _viewModel.PropertyChanged += (s, e) =>
        {
            if (e.PropertyName == nameof(SimulAudioViewModel.Status))
            {
                Dispatcher.Invoke(() => StatusTextBlock.Text = $"Status: {_viewModel.Status}");
            }
            else if (e.PropertyName == nameof(SimulAudioViewModel.IsBluetoothConnected))
            {
                Dispatcher.Invoke(() => BluetoothStatusTextBlock.Text =
                    $"BT Status: {(_viewModel.IsBluetoothConnected ? "Connected" : "Disconnected")}");
            }
            else if (e.PropertyName == nameof(SimulAudioViewModel.IsRunning))
            {
                Dispatcher.Invoke(() =>
                {
                    UpdateRunAtStartupCheckbox();
                    UpdateWorkerUI(_viewModel?.IsRunning ?? false);
                });
            }
            else if (e.PropertyName == nameof(SimulAudioViewModel.AvailableDestinationDevices))
            {
                Dispatcher.Invoke(BindAvailableDestinations);
            }
        };

        // Apply persisted settings now that wiring is in place. UI bindings will
        // update as side effects of the property setters firing OnPropertyChanged.
        ApplyPersistedSettings();
    }

    private void ApplyPersistedSettings()
    {
        if (_viewModel == null || _settingsStore == null) return;

        var settings = _settingsStore.Load();
        _viewModel.RecordLoadDiagnostics(settings);
        _viewModel.LoadFromSettings(settings);

        // Sync UI controls that aren't directly bound.
        BufferConfigSlider.Value = _viewModel.BufferConfig;
        BufferConfigValue.Text = GetBufferConfigLabel(_viewModel.BufferConfig);
        AutoReconnectCheckBox.IsChecked = _viewModel.AutoReconnectEnabled;
        SelectedDestinationsListBox.ItemsSource = null;
        SelectedDestinationsListBox.ItemsSource = _viewModel.SelectedDestinationDevices;
        if (_viewModel.SelectedSourceDevice != null)
        {
            SourceDeviceComboBox.SelectedItem = _viewModel.SourceDevices
                .FirstOrDefault(d => d.Id == _viewModel.SelectedSourceDevice.Id);
        }

        // Build the worker to match the loaded selection (no auto-start yet —
        // see TryAutoStartFromSettings below).
        UpdateDuplicationWorker();

        if (_viewModel.WasRunningPersisted && _viewModel.HasValidSelection)
        {
            TryAutoStartFromSettings();
        }
    }

    private CancellationTokenSource? _autoStartCts;

    /// <summary>
    /// On startup, if persisted state had us running, try to start duplication. If
    /// any persisted destinations are not yet enumerated (BT speaker still waking
    /// up), poll for them for up to AutoStartTimeoutSec seconds before either
    /// starting with what's present or surfacing an error.
    /// </summary>
    private void TryAutoStartFromSettings()
    {
        if (_viewModel == null) return;

        const int autoStartTimeoutSec = 60;
        const int pollIntervalMs = 2000;

        // If everything is already present, just start now.
        if (_viewModel.MissingDestinationIdsAtLoad.Count == 0)
        {
            _viewModel.StartDuplication();
            UpdateWorkerUI(_viewModel.IsRunning);
            return;
        }

        _viewModel.Status = $"Waiting for {_viewModel.MissingDestinationIdsAtLoad.Count} destination device(s)...";

        var missing = _viewModel.MissingDestinationIdsAtLoad.ToList();
        _autoStartCts?.Cancel();
        _autoStartCts = new CancellationTokenSource();
        var token = _autoStartCts.Token;

        Task.Run(async () =>
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            while (sw.Elapsed.TotalSeconds < autoStartTimeoutSec && !token.IsCancellationRequested)
            {
                await Task.Delay(pollIntervalMs, token).ConfigureAwait(false);
                if (token.IsCancellationRequested) return;

                bool allHere = false;
                Dispatcher.Invoke(() =>
                {
                    if (_viewModel == null) return;
                    _viewModel.ReloadDevices();
                    allHere = missing.All(id => _viewModel.SourceDevices.Any(d => d.Id == id));
                    if (allHere)
                    {
                        // Re-add the previously-missing destinations now that they're back.
                        foreach (var id in missing)
                        {
                            if (_viewModel.SelectedDestinationDevices.All(d => d.Id != id))
                            {
                                var dev = _viewModel.SourceDevices.FirstOrDefault(d => d.Id == id);
                                if (dev != null) _viewModel.AddDestinationDevice(dev);
                            }
                        }
                    }
                });

                if (allHere) break;
            }

            if (token.IsCancellationRequested) return;

            Dispatcher.Invoke(() =>
            {
                if (_viewModel == null) return;
                if (_viewModel.HasValidSelection)
                {
                    UpdateDuplicationWorker();
                    _viewModel.StartDuplication();
                    UpdateWorkerUI(_viewModel.IsRunning);
                }
                else
                {
                    _viewModel.Status = "Auto-start timed out: no destination devices available.";
                }
            });
        }, token);
    }

    private void InitializeSystemTray()
    {
        _notifyIcon = new NotifyIcon
        {
            Icon = SystemIcons.Application,
            Visible = false,
            Text = "SimulAudio"
        };

        _systemTrayService?.Initialize(_notifyIcon);
        _systemTrayService?.SetOnClickAction(ShowWindow);
    }

    private void ShowWindow()
    {
        Show();
        WindowState = WindowState.Normal;
        Activate();
        _systemTrayService?.Hide();
    }

    private void HideToTray()
    {
        Hide();
        _systemTrayService?.Show();
    }

    private void OnWindowClosing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (_viewModel?.IsRunning == true)
        {
            e.Cancel = true;
            HideToTray();
        }
        else
        {
            _autoStartCts?.Cancel();
            _systemTrayService?.Dispose();
        }
    }

    private void ProcessCommandLine()
    {
        var config = _commandLineParser?.Parse(_args);

        if (config?.SourceDeviceId != null && config.DestinationDeviceIds != null && config.DestinationDeviceIds.Count > 0)
        {
            LoadDevicesAndSelect(config.SourceDeviceId, config.DestinationDeviceIds);
        }
    }

    private void LoadDevicesAndSelect(string sourceId, IReadOnlyList<string> destinationIds)
    {
        if (_viewModel == null) return;

        try
        {
            _viewModel.ReloadDevices();

            var sourceDevice = _viewModel.SourceDevices.FirstOrDefault(d => d.Id == sourceId);
            if (sourceDevice == null)
            {
                _viewModel.Status = "Error: Configured source device not found.";
                ShowWindow();
                return;
            }

            _viewModel.SelectedSourceDevice = sourceDevice;
            SourceDeviceComboBox.ItemsSource = _viewModel.SourceDevices;
            SourceDeviceComboBox.SelectedItem = sourceDevice;

            // Reset destinations from CLI list.
            var existing = _viewModel.SelectedDestinationDevices.ToList();
            foreach (var d in existing) _viewModel.RemoveDestinationDevice(d);

            int found = 0;
            foreach (var id in destinationIds)
            {
                var dest = _viewModel.SourceDevices.FirstOrDefault(d => d.Id == id);
                if (dest != null)
                {
                    _viewModel.AddDestinationDevice(dest);
                    found++;
                }
            }

            if (found == 0)
            {
                _viewModel.Status = "Error: No configured destination devices found.";
                ShowWindow();
                return;
            }

            UpdateDuplicationWorker();
            _viewModel.StartDuplication();
            UpdateWorkerUI(_viewModel.IsRunning);

            if (_viewModel.IsRunning)
            {
                HideToTray();
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Error loading devices from command line: {ex.Message}");
            _viewModel.Status = $"Error loading devices: {ex.Message}";
            ShowWindow();
        }
    }

    private void CheckStartupStatus()
    {
        var isInStartup = _startupManager?.IsInStartup() ?? false;
        RunAtStartupCheckBox.IsChecked = isInStartup;
        UpdateRunAtStartupCheckbox();
    }

    private void OnRunAtStartupChecked(object? sender, RoutedEventArgs e)
    {
        try
        {
            // Shortcut takes no arguments; persisted UserSettings drive device
            // selection and auto-resume on next launch.
            _startupManager?.AddToStartup();
            if (_viewModel != null) _viewModel.RunAtStartup = true;
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Error adding to startup: {ex.Message}");
            if (_viewModel != null) _viewModel.Status = $"Error adding to startup: {ex.Message}";
            RunAtStartupCheckBox.IsChecked = false;
        }
    }

    private void OnRunAtStartupUnchecked(object? sender, RoutedEventArgs e)
    {
        try
        {
            _startupManager?.RemoveFromStartup();
            if (_viewModel != null) _viewModel.RunAtStartup = false;
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Error removing from startup: {ex.Message}");
            if (_viewModel != null) _viewModel.Status = $"Error removing from startup: {ex.Message}";
        }
    }

    private void UpdateRunAtStartupCheckbox()
    {
        // Always enabled now: the shortcut is no-args, and the launched app
        // restores persisted device selection + run state on its own.
        RunAtStartupCheckBox.IsEnabled = true;
    }

    private void LoadDevices()
    {
        Dispatcher.Invoke(() =>
        {
            if (_viewModel == null) return;

            var currentSourceId = (SourceDeviceComboBox.SelectedItem as AudioDeviceInfo)?.Id;

            _viewModel.ReloadDevices();

            // Programmatic rebinding triggers WPF SelectionChanged events that look
            // identical to user-initiated selection. Suppress the source handler so we
            // don't tear down and rebuild a happily-running worker just because Windows
            // detected a new audio endpoint.
            _suppressSelectionEvents = true;
            try
            {
                SourceDeviceComboBox.ItemsSource = _viewModel.SourceDevices;
                if (currentSourceId != null)
                {
                    SourceDeviceComboBox.SelectedItem = _viewModel.SourceDevices.FirstOrDefault(d => d.Id == currentSourceId);
                }
                else if (_viewModel.SelectedSourceDevice != null)
                {
                    SourceDeviceComboBox.SelectedItem = _viewModel.SourceDevices.FirstOrDefault(d => d.Id == _viewModel.SelectedSourceDevice.Id);
                }

                BindAvailableDestinations();
                SelectedDestinationsListBox.ItemsSource = _viewModel.SelectedDestinationDevices;
            }
            finally
            {
                _suppressSelectionEvents = false;
            }
        });
    }

    private void BindAvailableDestinations()
    {
        if (_viewModel == null) return;
        AvailableDestinationComboBox.ItemsSource = _viewModel.AvailableDestinationDevices;
    }

    private void OnAddDestinationClick(object? sender, RoutedEventArgs e)
    {
        if (_viewModel == null) return;
        if (AvailableDestinationComboBox.SelectedItem is AudioDeviceInfo device)
        {
            _viewModel.AddDestinationDevice(device);
        }
    }

    private void OnRemoveDestinationClick(object? sender, RoutedEventArgs e)
    {
        if (_viewModel == null) return;
        if (sender is System.Windows.Controls.Button btn && btn.Tag is string id)
        {
            var match = _viewModel.SelectedDestinationDevices.FirstOrDefault(d => d.Id == id);
            if (match != null) _viewModel.RemoveDestinationDevice(match);
        }
    }

    /// <summary>
    /// Builds a fresh fan-out worker for the current source + destinations.
    /// Called whenever the source, destination list, or buffer config changes.
    /// </summary>
    private void UpdateDuplicationWorker()
    {
        if (_viewModel?.SelectedSourceDevice == null || _viewModel.SelectedDestinationDevices.Count == 0)
            return;

        try
        {
            // Remember whether we were running so we can resume after rebuild.
            bool wasRunning = _viewModel.IsRunning;

            _viewModel.StopDuplication();

            // Probe the source device's mix format up front so we can size buffers
            // and configure resamplers without a chicken-and-egg with capture.
            var sourceFormat = ProbeMixFormat(_viewModel.SelectedSourceDevice.Id);
            int bufferDurationMs = GetBufferDurationForConfig((int)BufferConfigSlider.Value);
            int bufferSize = (int)((long)sourceFormat.AverageBytesPerSecond * bufferDurationMs / 1000);

            var captureService = new AudioCaptureService();
            captureService.Initialize(_viewModel.SelectedSourceDevice.Id);

            var playbacks = new List<IAudioPlaybackService>();
            var buffers = new List<AudioRingBuffer>();
            foreach (var dest in _viewModel.SelectedDestinationDevices)
            {
                var ringBuffer = new AudioRingBuffer(bufferSize);
                var playback = new AudioPlaybackService();
                playback.Initialize(dest.Id, ringBuffer, sourceFormat);
                playbacks.Add(playback);
                buffers.Add(ringBuffer);
            }

            var worker = new FanOutWorker(captureService, playbacks, buffers, _deviceEnumerator);
            _viewModel.SetDuplicationWorker(worker);

            System.Diagnostics.Debug.WriteLine(
                $"Fan-out worker ready: source={_viewModel.SelectedSourceDevice.Name}, destinations={_viewModel.SelectedDestinationDevices.Count}, buffer={bufferDurationMs}ms ({bufferSize} bytes)");

            // If duplication was running before this rebuild (e.g. user added/removed a
            // destination while playing), resume automatically so audio continues.
            if (wasRunning)
            {
                _viewModel.StartDuplication();
                UpdateWorkerUI(_viewModel.IsRunning);
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Error creating duplication worker: {ex.Message}");
            _viewModel.Status = $"Error initializing worker: {ex.Message}";
        }
    }

    private static NAudio.Wave.WaveFormat ProbeMixFormat(string deviceId)
    {
        var enumerator = new MMDeviceEnumerator();
        var device = enumerator.GetDevice(deviceId);
        return device.AudioClient.MixFormat;
    }

    private int GetBufferDurationForConfig(int config)
    {
        // Bluetooth WASAPI drivers pull audio in large infrequent chunks (often ~1s);
        // the ring buffer must comfortably exceed that to avoid over/underflow stutter.
        return config switch
        {
            1 => 500,
            2 => 1000,
            3 => 2000,
            4 => 3000,
            5 => 5000,
            _ => 2000
        };
    }

    private void OnToggleWorkerButtonClick(object? sender, RoutedEventArgs e)
    {
        try
        {
            if (_viewModel == null) return;

            if (_viewModel.IsRunning)
            {
                _viewModel.StopDuplication();
                UpdateWorkerUI(false);
            }
            else
            {
                _viewModel.StartDuplication();
                UpdateWorkerUI(_viewModel.IsRunning);
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Error in OnToggleWorkerButtonClick: {ex.Message}");
            if (_viewModel != null) _viewModel.Status = $"Error: {ex.Message}";
        }
    }

    private void UpdateWorkerUI(bool isRunning)
    {
        Dispatcher.Invoke(() =>
        {
            if (isRunning)
            {
                ToggleWorkerButton.Content = "Stop Worker Task";
                ToggleWorkerButton.Background = System.Windows.Media.Brushes.LightCoral;
                WorkerStatusTextBlock.Text = "Worker Status: Running";
                WorkerStatusBorder.Background = System.Windows.Media.Brushes.LightGreen;
            }
            else
            {
                ToggleWorkerButton.Content = "Start Worker Task";
                ToggleWorkerButton.Background = System.Windows.Media.Brushes.LightGreen;
                WorkerStatusTextBlock.Text = "Worker Status: Stopped";
                WorkerStatusBorder.Background = System.Windows.Media.Brushes.LightGray;
            }
        });
    }

    private void OnAboutClick(object? sender, RoutedEventArgs e)
    {
        var bufferConfig = (int)BufferConfigSlider.Value;
        var aboutWindow = new AboutWindow(bufferConfig);
        aboutWindow.Owner = this;
        aboutWindow.Show();
    }

    private string GetBufferConfigLabel(int config)
    {
        return config switch
        {
            1 => "Low Latency",
            2 => "Low-Medium",
            3 => "Balanced",
            4 => "Medium-High",
            5 => "High Stability",
            _ => "Balanced"
        };
    }
}
