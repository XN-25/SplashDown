using System.Diagnostics;

namespace SplashDown.Automation;

public class DefaultProcessLauncher : IProcessLauncher
{
    public Task<bool> LaunchAsync(string appName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(appName);

        var startInfo = new ProcessStartInfo
        {
            FileName = appName,
            UseShellExecute = true
        };

        var process = Process.Start(startInfo);
        return Task.FromResult(process is not null);
    }

    public Task<bool> LaunchAsync(string appName, IReadOnlyList<string> args)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(appName);
        ArgumentNullException.ThrowIfNull(args);

        // No shell: the executable is started directly and arguments are passed
        // as discrete entries, never concatenated into a command line by us.
        var startInfo = new ProcessStartInfo
        {
            FileName = appName,
            UseShellExecute = false
        };

        foreach (var arg in args)
        {
            startInfo.ArgumentList.Add(arg);
        }

        var process = Process.Start(startInfo);
        return Task.FromResult(process is not null);
    }
}
