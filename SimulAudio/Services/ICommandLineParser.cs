namespace SimulAudio.Services;

/// <summary>
/// Configuration parsed from command line arguments
/// </summary>
public class CommandLineConfig
{
    public string? SourceDeviceId { get; set; }
    public List<string> DestinationDeviceIds { get; set; } = new();
}

public interface ICommandLineParser
{
    CommandLineConfig Parse(string[] args);
}
