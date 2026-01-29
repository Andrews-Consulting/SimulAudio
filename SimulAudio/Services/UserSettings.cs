namespace SimulAudio.Services;

/// <summary>
/// Persisted user state. Loaded at startup, saved on every relevant change.
/// </summary>
public class UserSettings
{
    public string? SourceDeviceId { get; set; }
    public List<string> DestinationDeviceIds { get; set; } = new();
    public bool AutoReconnectEnabled { get; set; }
    public int BufferConfig { get; set; } = 3;

    /// <summary>
    /// True if duplication was running when the app last exited (or last toggled).
    /// Used to auto-resume on next launch.
    /// </summary>
    public bool WasRunning { get; set; }
}
