namespace SimulAudio.Services;

public class CommandLineParser : ICommandLineParser
{
    public CommandLineConfig Parse(string[] args)
    {
        var config = new CommandLineConfig();

        if (args == null || args.Length == 0)
            return config;

        for (int i = 0; i < args.Length; i++)
        {
            switch (args[i].ToLower())
            {
                case "--source-id":
                    if (i + 1 < args.Length)
                        config.SourceDeviceId = args[++i];
                    break;
                case "--dest-id":
                    if (i + 1 < args.Length)
                        config.DestinationDeviceIds.Add(args[++i]);
                    break;
            }
        }

        System.Diagnostics.Debug.WriteLine(
            $"Parsed command line: Source={config.SourceDeviceId}, Destinations=[{string.Join(",", config.DestinationDeviceIds)}]");

        return config;
    }
}
