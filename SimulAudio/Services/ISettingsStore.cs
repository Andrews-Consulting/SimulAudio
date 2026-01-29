namespace SimulAudio.Services;

public interface ISettingsStore
{
    UserSettings Load();
    void Save(UserSettings settings);
}
