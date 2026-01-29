using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;

namespace SimulAudio.Services;

/// <summary>
/// Implementation for managing Windows startup folder
/// </summary>
public class StartupManager : IStartupManager
{
    private const string ShortcutName = "SimulAudio.lnk";

    /// <summary>
    /// Check if application is currently in Windows startup folder
    /// </summary>
    public bool IsInStartup()
    {
        var shortcutPath = GetShortcutPath();
        return File.Exists(shortcutPath);
    }

    public void AddToStartup()
    {
        try
        {
            var exePath = Process.GetCurrentProcess().MainModule?.FileName;
            if (string.IsNullOrEmpty(exePath))
                throw new InvalidOperationException("Could not determine executable path");

            var shortcutPath = GetShortcutPath();

            // No arguments — device selection and run-state are loaded from the
            // persisted UserSettings on startup.
            Type? shellType = Type.GetTypeFromProgID("WScript.Shell");
            if (shellType == null)
                throw new InvalidOperationException("Could not create WScript.Shell type");
            dynamic shell = Activator.CreateInstance(shellType) ?? throw new InvalidOperationException("Could not create WScript.Shell instance");
            dynamic shortcut = shell.CreateShortcut(shortcutPath);
            shortcut.TargetPath = exePath;
            shortcut.Arguments = string.Empty;
            shortcut.Description = "SimulAudio Application";
            shortcut.Save();

            System.Diagnostics.Debug.WriteLine($"Added to startup: {shortcutPath}");
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Error adding to startup: {ex.Message}");
            throw;
        }
    }

    /// <summary>
    /// Remove application from Windows startup folder
    /// </summary>
    public void RemoveFromStartup()
    {
        try
        {
            var shortcutPath = GetShortcutPath();
            if (File.Exists(shortcutPath))
            {
                File.Delete(shortcutPath);
                System.Diagnostics.Debug.WriteLine($"Removed from startup: {shortcutPath}");
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Error removing from startup: {ex.Message}");
            throw;
        }
    }

    /// <summary>
    /// Get the full path to the startup shortcut
    /// </summary>
    private string GetShortcutPath()
    {
        var startupFolder = Environment.GetFolderPath(Environment.SpecialFolder.Startup);
        return Path.Combine(startupFolder, ShortcutName);
    }

    #region COM Interop for WScript.Shell

    [ComImport]
    [Guid("F935DC20-1CF0-11D0-ADB9-00C04FD58A0B")]
    private class WshShell { }

    [ComImport]
    [InterfaceType(ComInterfaceType.InterfaceIsIDispatch)]
    [Guid("F935DC21-1CF0-11D0-ADB9-00C04FD58A0B")]
    private interface IWshShortcut
    {
        string TargetPath { get; set; }
        string Arguments { get; set; }
        string Description { get; set; }
        string WorkingDirectory { get; set; }
        string IconLocation { get; set; }
        void Save();
    }

    #endregion
}
