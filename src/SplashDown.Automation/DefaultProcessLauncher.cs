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
}
