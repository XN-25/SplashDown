using System.Text.RegularExpressions;
using SplashDown.App;
using SplashDown.Cloud;

namespace SplashDown.App.Tests;

public class RunLogTests : IDisposable
{
    private readonly string _directory;

    public RunLogTests()
    {
        _directory = Path.Combine(
            Path.GetTempPath(),
            "SplashDown.App.Tests",
            Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_directory);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_directory))
            {
                Directory.Delete(_directory, recursive: true);
            }
        }
        catch
        {
            // Best-effort temp cleanup.
        }
    }

    [Fact]
    public void Log_AppendsTimestampedPhaseLines_AndReadTailReturnsLastLines()
    {
        var log = new FileRunLog(_directory);

        log.Log("capture", "first line");
        log.Log("plan", "second line");
        log.Log("verify", "third line");

        Assert.True(File.Exists(log.LogFilePath));
        var tail = log.ReadTail(2);
        var lines = tail.Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(2, lines.Length);
        Assert.Contains("[plan] second line", lines[0], StringComparison.Ordinal);
        Assert.Contains("[verify] third line", lines[1], StringComparison.Ordinal);
        Assert.DoesNotContain("first line", tail, StringComparison.Ordinal);

        var all = File.ReadAllLines(log.LogFilePath);
        Assert.Equal(3, all.Length);
        Assert.All(
            all,
            line => Assert.Matches(
                new Regex(@"^\d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2}\.\d{3} [+-]\d{2}:\d{2} \[[^\]]+\] "),
                line));
    }

    [Fact]
    public void ReadTail_MissingFile_ReturnsEmpty()
    {
        var log = new FileRunLog(Path.Combine(_directory, "missing"));

        Assert.Equal(string.Empty, log.ReadTail());
    }

    [Fact]
    public void LogException_RecordsExceptionTypeAndMessage_AndLastError()
    {
        var log = new FileRunLog(_directory);

        log.LogException(
            "plan",
            new CloudPlannerException(
                "Provider 'gemini' request failed with status 401.",
                new HttpRequestException("unauthorized")),
            "provider=gemini model=gemini-3.8-flash");

        Assert.Contains("CloudPlannerException", log.LastError, StringComparison.Ordinal);
        Assert.Contains("status 401", log.LastError, StringComparison.Ordinal);
        Assert.Contains("HttpRequestException", log.LastError, StringComparison.Ordinal);

        var tail = log.ReadTail();
        Assert.Contains("[plan] exception:", tail, StringComparison.Ordinal);
        Assert.Contains("CloudPlannerException", tail, StringComparison.Ordinal);
        Assert.Contains("Provider 'gemini' request failed with status 401.", tail, StringComparison.Ordinal);
        Assert.Contains("provider=gemini model=gemini-3.8-flash", tail, StringComparison.Ordinal);
    }

    [Fact]
    public void LogRawResponse_TruncatesToAbout2000Chars_AndTracksLastRawResponse()
    {
        var log = new FileRunLog(_directory);
        var raw = new string('a', 3500);

        log.LogRawResponse("gemini", "gemini-3.8-flash", raw);

        Assert.NotNull(log.LastRawResponse);
        Assert.True(log.LastRawResponse!.Length <= FileRunLog.MaxRawResponseLength + 1);
        Assert.StartsWith(new string('a', 2000), log.LastRawResponse, StringComparison.Ordinal);
        Assert.Contains("provider=gemini model=gemini-3.8-flash", log.ReadTail(), StringComparison.Ordinal);
        Assert.Contains("[response]", log.ReadTail(), StringComparison.Ordinal);
    }

    [Fact]
    public void Log_NeverContainsApiKey_EvenInExceptionOrRawResponse()
    {
        const string key = "sk-super-secret-never-logged";
        var log = new FileRunLog(_directory);
        log.RegisterSecret(key);

        log.Log("settings", $"saved with key {key}");
        log.LogException("http", new InvalidOperationException($"request failed for {key}"), $"key={key}");
        log.LogRawResponse("gemini", "gemini-3.8-flash", $"{{\"echo\":\"{key}\"}}");

        var tail = log.ReadTail(50);
        Assert.DoesNotContain(key, tail, StringComparison.Ordinal);
        Assert.DoesNotContain(key, log.LastError ?? string.Empty, StringComparison.Ordinal);
        Assert.DoesNotContain(key, log.LastRawResponse ?? string.Empty, StringComparison.Ordinal);
        Assert.Contains("[redacted]", tail, StringComparison.Ordinal);
    }

    [Fact]
    public void Log_RedactsBearerAndCommonKeyPatterns()
    {
        var log = new FileRunLog(_directory);

        log.Log("http", "Authorization: Bearer sk-pattern-secret-12345");
        log.Log("http", "x-goog-api-key: AIzaSyExampleKeyValue123456");

        var tail = log.ReadTail();
        Assert.DoesNotContain("sk-pattern-secret-12345", tail, StringComparison.Ordinal);
        Assert.DoesNotContain("AIzaSyExampleKeyValue123456", tail, StringComparison.Ordinal);
        Assert.Contains("[redacted]", tail, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Bootstrapper_FailureLogsExceptionTypeAndStatus_WithoutApiKey()
    {
        const string key = "sk-bootstrapper-secret-999";
        var log = new FileRunLog(_directory);
        var settings = new SettingsStore(Path.Combine(_directory, "settings.json"));
        settings.Load();
        var secrets = new FakeSecrets();
        secrets.Save("gemini", key);
        var bootstrapper = OrchestratorBootstrapper.CreateForTesting(
            secrets,
            settings,
            transport: new FailingTransport(),
            runLog: log);

        var result = await bootstrapper.TestConnectionAsync("gemini", "gemini-3.8-flash", string.Empty);

        Assert.False(result.Success);
        var tail = log.ReadTail(50);
        Assert.Contains("CloudPlannerException", tail, StringComparison.Ordinal);
        Assert.Contains("status 401", tail, StringComparison.Ordinal);
        Assert.Contains("gemini-3.8-flash", tail, StringComparison.Ordinal);
        Assert.DoesNotContain(key, tail, StringComparison.Ordinal);
        Assert.DoesNotContain(key, log.LastError ?? string.Empty, StringComparison.Ordinal);
    }

    private sealed class FakeSecrets : IProviderSecretStore
    {
        private readonly Dictionary<string, string> _keys = new(StringComparer.OrdinalIgnoreCase);

        public void Save(string providerId, string apiKey) => _keys[providerId] = apiKey;

        public bool TryRead(string providerId, out string apiKey)
        {
            return _keys.TryGetValue(providerId, out apiKey!);
        }

        public bool Delete(string providerId) => _keys.Remove(providerId);
    }

    private sealed class FailingTransport : ICloudTransport
    {
        public Task<string> SendAsync(string requestBody, CancellationToken ct)
        {
            throw new NotSupportedException("Routed requests expected.");
        }

        public Task<string> SendAsync(ProviderHttpRequest request, CancellationToken ct)
        {
            return Task.FromException<string>(
                new CloudPlannerException("Provider 'gemini' request failed with status 401."));
        }
    }
}
