namespace SimulAudio.Services;

public interface IStartupManager
{
    bool IsInStartup();

    /// <summary>
    /// Adds a no-args shortcut to the user's Windows Startup folder.
    /// Device selection and "was running" state are read from the persisted
    /// user settings on launch, so no command-line arguments are needed.
    /// </summary>
    void AddToStartup();

    void RemoveFromStartup();
}
