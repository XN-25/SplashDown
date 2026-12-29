using System.Diagnostics;

namespace SplashDown.Automation;

public class DefaultProcessLauncher : IProcessLauncher
{
    private readonly AppPathResolver _resolver;
    private readonly Func<ProcessStartInfo, Process?> _start;

    public DefaultProcessLauncher(
        AppPathResolver? resolver = null,
        Func<ProcessStartInfo, Process?>? start = null)
    {
        _resolver = resolver ?? new AppPathResolver();
        _start = start ?? (startInfo => Process.Start(startInfo));
    }

    public Task<bool> LaunchAsync(string appName)
    {
        return LaunchCoreAsync(appName, Array.Empty<string>());
    }

    public Task<bool> LaunchAsync(string appName, IReadOnlyList<string> args)
    {
        ArgumentNullException.ThrowIfNull(args);
        return LaunchCoreAsync(appName, args);
    }

    public Task<bool> OpenFileAsync(string filePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);

        try
        {
            var startInfo = new ProcessStartInfo(filePath.Trim())
            {
                UseShellExecute = true,
                Arguments = string.Empty
            };
            var process = _start(startInfo);
            return Task.FromResult(process is not null);
        }
        catch (Exception ex) when (ex is InvalidOperationException
                                       or System.ComponentModel.Win32Exception
                                       or IOException
                                       or UnauthorizedAccessException
                                       or NotSupportedException)
        {
            return Task.FromResult(false);
        }
    }

    private Task<bool> LaunchCoreAsync(string appName, IReadOnlyList<string> args)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(appName);
        var trimmed = appName.Trim();

        ProcessStartInfo startInfo;
        if (args.Count == 0 && IsVettedProtocolUri(trimmed))
        {
            // Shell activation is restricted to vetted protocol URIs with no
            // arguments (for example ms-settings: or https://). No raw shell
            // command string is ever constructed.
            startInfo = new ProcessStartInfo
            {
                FileName = trimmed,
                UseShellExecute = true
            };
        }
        else
        {
            // Resolve executable names through App Paths (Office and other
            // apps not on PATH) and Start Menu .lnk shortcuts for PWAs and
            // installed apps. Executables start directly with discrete
            // arguments, never through a shell; matched .lnk shortcuts use
            // shell activation with no arguments.
            var resolved = _resolver.TryResolve(trimmed, out var resolvedPath);
            if (resolved && IsShortcutPath(resolvedPath))
            {
                startInfo = new ProcessStartInfo
                {
                    FileName = resolvedPath,
                    UseShellExecute = true,
                    Arguments = string.Empty
                };
            }
            else
            {
                var fileName = resolved ? resolvedPath : trimmed;
                startInfo = new ProcessStartInfo
                {
                    FileName = fileName,
                    UseShellExecute = false
                };

                foreach (var arg in args)
                {
                    startInfo.ArgumentList.Add(arg);
                }
            }
        }

        var process = _start(startInfo);
        return Task.FromResult(process is not null);
    }

    private static bool IsShortcutPath(string path)
    {
        return string.Equals(
            Path.GetExtension(path),
            ".lnk",
            StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Only the fixed built-in Windows app protocols and absolute http(s)://
    /// URIs may use shell activation.
    /// </summary>
    public static bool IsVettedProtocolUri(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        var trimmed = value.Trim();
        if (trimmed.Length > 2048 ||
            trimmed.Any(char.IsWhiteSpace) ||
            trimmed.Any(char.IsControl))
        {
            return false;
        }

        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri))
        {
            return false;
        }

        if (string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            return !string.IsNullOrEmpty(uri.Host);
        }

        return uri.Scheme.ToLowerInvariant() is
            "ms-settings" or
            "ms-clock" or
            "ms-windows-store" or
            "microsoft.windows.camera" or
            "ms-photos";
    }
}
