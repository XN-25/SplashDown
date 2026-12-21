namespace SplashDown.Automation;

public interface IProcessLauncher
{
    /// <summary>Shell-activate a vetted executable name or http/https URL.</summary>
    Task<bool> LaunchAsync(string appName);

    /// <summary>
    /// Vetted parameterized launch. Implementations pass <paramref name="args"/>
    /// as an argument list without any shell interpretation.
    /// </summary>
    Task<bool> LaunchAsync(string appName, IReadOnlyList<string> args) => LaunchAsync(appName);
}
