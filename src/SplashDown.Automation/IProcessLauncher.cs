namespace SplashDown.Automation;

public interface IProcessLauncher
{
    Task<bool> LaunchAsync(string appName);
}
