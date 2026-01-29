using System.IO;
using System.Windows;

namespace SimulAudio;

/// <summary>
/// Interaction logic for App.xaml
/// </summary>
public partial class App : System.Windows.Application
{
    private static readonly string CrashLogPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "SimulAudio", "crash.log");

    public App()
    {
        AppDomain.CurrentDomain.UnhandledException += OnUnhandledException;
        DispatcherUnhandledException += OnDispatcherUnhandledException;
        TaskScheduler.UnobservedTaskException += OnUnobservedTaskException;
    }

    private void OnUnhandledException(object sender, UnhandledExceptionEventArgs e)
    {
        var ex = e.ExceptionObject as Exception;
        WriteCrashLog("AppDomain.UnhandledException", ex, terminating: e.IsTerminating);
        if (ex != null && !e.IsTerminating)
        {
            System.Windows.MessageBox.Show(
                $"An unexpected error occurred: {ex.Message}\n\nThe application will continue running.",
                "Error", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void OnDispatcherUnhandledException(object sender, System.Windows.Threading.DispatcherUnhandledExceptionEventArgs e)
    {
        WriteCrashLog("Dispatcher.UnhandledException", e.Exception, terminating: false);
        System.Windows.MessageBox.Show(
            $"An unexpected error occurred: {e.Exception.Message}\n\nThe application will continue running.",
            "Error", MessageBoxButton.OK, MessageBoxImage.Warning);
        e.Handled = true;
    }

    private void OnUnobservedTaskException(object? sender, UnobservedTaskExceptionEventArgs e)
    {
        WriteCrashLog("TaskScheduler.UnobservedTaskException", e.Exception, terminating: false);
        e.SetObserved();
    }

    private static void WriteCrashLog(string source, Exception? ex, bool terminating)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(CrashLogPath)!);
            using var writer = File.AppendText(CrashLogPath);
            writer.WriteLine($"[{DateTime.Now:O}] {source} (terminating={terminating})");
            if (ex != null)
            {
                writer.WriteLine(ex.GetType().FullName + ": " + ex.Message);
                writer.WriteLine(ex.StackTrace);
                if (ex.InnerException != null)
                {
                    writer.WriteLine("--- Inner ---");
                    writer.WriteLine(ex.InnerException.GetType().FullName + ": " + ex.InnerException.Message);
                    writer.WriteLine(ex.InnerException.StackTrace);
                }
            }
            writer.WriteLine();
        }
        catch
        {
            // Don't let crash logging itself crash.
        }

        if (ex != null) System.Diagnostics.Debug.WriteLine($"{source}: {ex.Message}\n{ex.StackTrace}");
    }

    protected override void OnStartup(StartupEventArgs e)
    {
        try
        {
            System.Diagnostics.Debug.WriteLine("App.OnStartup called");
            base.OnStartup(e);
            System.Diagnostics.Debug.WriteLine("base.OnStartup completed");

            // Get command line arguments
            var args = Environment.GetCommandLineArgs();
            System.Diagnostics.Debug.WriteLine($"Command line args: {string.Join(", ", args)}");

            // Pass command line arguments to MainWindow
            System.Diagnostics.Debug.WriteLine("Creating MainWindow...");
            var mainWindow = new MainWindow(args);
            System.Diagnostics.Debug.WriteLine("MainWindow created successfully");

            mainWindow.Show();
            System.Diagnostics.Debug.WriteLine("MainWindow.Show() completed");
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Error in App.OnStartup: {ex.Message}\n{ex.StackTrace}");
            System.Windows.MessageBox.Show($"Error starting application: {ex.Message}", "Error", MessageBoxButton.OK, MessageBoxImage.Error);
            throw;
        }
    }
}

