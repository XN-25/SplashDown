namespace SplashDown.Automation;

public interface IProcessLauncher
{
    /// <summary>Shell-activate a vetted executable name or http/https URL.</summary>
    Task<bool> LaunchAsync(string appName);

    /// <summary>
    /// Vetted parameterized launch. Implementations pass <paramref name="args"/>
    /// as an argument list without any shell interpretation.
    /// </summary>
    /// <summary>Vetted shell activation of a catalog-validated file path.</summary>
    Task<bool> OpenFileAsync(string filePath) => Task.FromResult(false);

    Task<bool> LaunchAsync(string appName, IReadOnlyList<string> args) => LaunchAsync(appName);
}
