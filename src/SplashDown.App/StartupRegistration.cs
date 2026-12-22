using Microsoft.Win32;

namespace SplashDown.App;

/// <summary>
/// Windows "Open at login" boundary. Tests use an in-memory fake so the real
/// HKCU Run key is never touched by <c>dotnet test</c>.
/// </summary>
public interface IStartupRegistration
{
    bool IsEnabled();

    bool TrySetEnabled(bool enabled, out string? error);
}

/// <summary>
/// Registers SplashDown under
/// <c>HKCU\Software\Microsoft\Windows\CurrentVersion\Run</c> with a quoted
/// executable path. Registry failures are reported, never thrown.
/// </summary>
public sealed class WindowsStartupRegistration : IStartupRegistration
{
    public const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    public const string ValueName = "SplashDown";

    private readonly string _executablePath;

    public WindowsStartupRegistration(string? executablePath = null)
    {
        _executablePath = string.IsNullOrWhiteSpace(executablePath)
            ? Environment.ProcessPath ??
              System.Diagnostics.Process.GetCurrentProcess().MainModule?.FileName ??
              string.Empty
            : executablePath.Trim();
    }

    public string ExecutablePath => _executablePath;

    /// <summary>Command stored in the Run value: the path, fully quoted.</summary>
    public static string BuildCommand(string executablePath)
    {
        return $"\"{executablePath?.Trim() ?? string.Empty}\"";
    }

    public bool IsEnabled()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: false);
            return key?.GetValue(ValueName) is string value &&
                   !string.IsNullOrWhiteSpace(value);
        }
        catch
        {
            return false;
        }
    }

    public bool TrySetEnabled(bool enabled, out string? error)
    {
        error = null;
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(RunKeyPath, writable: true);
            if (key is null)
            {
                error = "Couldn't update Windows startup.";
                return false;
            }

            if (enabled)
            {
                if (string.IsNullOrWhiteSpace(_executablePath))
                {
                    error = "Couldn't find the app path.";
                    return false;
                }

                key.SetValue(ValueName, BuildCommand(_executablePath), RegistryValueKind.String);
            }
            else
            {
                key.DeleteValue(ValueName, throwOnMissingValue: false);
            }

            return true;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException
                                       or IOException
                                       or System.Security.SecurityException
                                       or ArgumentException)
        {
            error = "Couldn't update Windows startup.";
            return false;
        }
    }
}
