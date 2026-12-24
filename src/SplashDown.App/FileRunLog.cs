using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using SplashDown.Orchestration;

namespace SplashDown.App;

/// <summary>
/// Append-only diagnostics log written to
/// <c>%LOCALAPPDATA%/SplashDown/logs/run.log</c>. Every line is timestamped
/// and tagged with its pipeline phase. API keys are registered as secrets and
/// redacted before anything is persisted, so the file can be copied/shared for
/// diagnostics without leaking credentials.
/// </summary>
public sealed class FileRunLog : IRunLog
{
    public const int MaxRawResponseLength = 2000;
    public const int DefaultTailLines = 50;
    private const string Redacted = "[redacted]";

    private static readonly Regex[] SecretPatterns =
    [
        new(@"(?i)(Bearer\s+)[A-Za-z0-9._\-]+", RegexOptions.Compiled),
        new(@"(?i)(x-goog-api-key[""']?\s*[:=]\s*[""']?)[^""'\s,}]+", RegexOptions.Compiled),
        new(@"(?i)(api[_-]?key[""']?\s*[:=]\s*[""']?)[^""'\s,}]+", RegexOptions.Compiled),
        new(@"sk-[A-Za-z0-9_\-]{6,}", RegexOptions.Compiled),
        new(@"AIza[0-9A-Za-z_\-]{10,}", RegexOptions.Compiled),
    ];

    private readonly object _sync = new();
    private readonly string _logDirectory;
    private readonly string _logFilePath;
    private readonly List<string> _secrets = [];
    private string? _lastRawResponse;
    private string? _lastError;

    public FileRunLog(string? logDirectory = null)
    {
        _logDirectory = string.IsNullOrWhiteSpace(logDirectory)
            ? DefaultLogDirectory
            : logDirectory;
        _logFilePath = Path.Combine(_logDirectory, "run.log");
    }

    public static string DefaultLogDirectory =>
        Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "SplashDown",
            "logs");

    public string LogDirectory => _logDirectory;

    public string LogFilePath => _logFilePath;

    public string? LastRawResponse
    {
        get
        {
            lock (_sync)
            {
                return _lastRawResponse;
            }
        }
    }

    public string? LastError
    {
        get
        {
            lock (_sync)
            {
                return _lastError;
            }
        }
    }

    public void ClearLastError()
    {
        lock (_sync)
        {
            _lastError = null;
        }
    }

    public void RegisterSecret(string? secret)
    {
        if (string.IsNullOrWhiteSpace(secret))
        {
            return;
        }

        var trimmed = secret.Trim();
        if (trimmed.Length < 4)
        {
            return;
        }

        lock (_sync)
        {
            if (!_secrets.Contains(trimmed, StringComparer.Ordinal))
            {
                _secrets.Add(trimmed);
                _secrets.Sort((left, right) => right.Length.CompareTo(left.Length));
            }
        }
    }

    public void Log(string phase, string message)
    {
        var line = FormatLine(phase, message);
        lock (_sync)
        {
            AppendLineCore(SanitizeCore(line));
        }
    }

    public void LogException(string phase, Exception exception, string? context = null)
    {
        ArgumentNullException.ThrowIfNull(exception);

        var summary = FormatException(exception);
        var detail = string.IsNullOrWhiteSpace(context)
            ? summary
            : $"{summary} ({context})";

        var line = FormatLine(phase, $"exception: {detail}");
        lock (_sync)
        {
            var sanitizedLine = SanitizeCore(line);
            _lastError = SanitizeCore(detail);
            AppendLineCore(sanitizedLine);
        }
    }

    public void LogRawResponse(string provider, string model, string? rawText)
    {
        var raw = rawText ?? string.Empty;
        var line = FormatLine(
            "response",
            $"provider={provider} model={model} length={raw.Length} raw={SingleLine(raw)}");

        lock (_sync)
        {
            var sanitizedRaw = SanitizeCore(raw);
            _lastRawResponse = Truncate(sanitizedRaw, MaxRawResponseLength);
            AppendLineCore(SanitizeCore(line));
        }
    }

    public string ReadTail(int maxLines = DefaultTailLines)
    {
        if (maxLines <= 0)
        {
            return string.Empty;
        }

        lock (_sync)
        {
            try
            {
                if (!File.Exists(_logFilePath))
                {
                    return string.Empty;
                }

                var lines = File.ReadAllLines(_logFilePath);
                if (lines.Length == 0)
                {
                    return string.Empty;
                }

                var start = Math.Max(0, lines.Length - maxLines);
                return string.Join(Environment.NewLine, lines[start..]);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return string.Empty;
            }
        }
    }

    private void AppendLineCore(string line)
    {
        try
        {
            Directory.CreateDirectory(_logDirectory);
            File.AppendAllText(_logFilePath, line + Environment.NewLine, Encoding.UTF8);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Diagnostics must never break the pipeline.
        }
    }

    private static string FormatLine(string phase, string message)
    {
        var tag = string.IsNullOrWhiteSpace(phase) ? "run" : phase.Trim();
        return $"{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss.fff zzz} [{tag}] {SingleLine(message)}";
    }

    private static string FormatException(Exception exception)
    {
        var builder = new StringBuilder();
        for (var current = exception; current is not null; current = current.InnerException)
        {
            if (builder.Length > 0)
            {
                builder.Append(" <- ");
            }

            builder.Append(current.GetType().Name);
            if (!string.IsNullOrWhiteSpace(current.Message))
            {
                builder.Append(": ").Append(current.Message);
            }
        }

        return builder.ToString();
    }

    private static string SingleLine(string? value)
    {
        return string.IsNullOrEmpty(value)
            ? string.Empty
            : value.Replace("\r", "\\r", StringComparison.Ordinal)
                .Replace("\n", "\\n", StringComparison.Ordinal);
    }

    private string SanitizeCore(string value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return string.Empty;
        }

        var sanitized = value;
        foreach (var secret in _secrets)
        {
            if (secret.Length > 0 && sanitized.Contains(secret, StringComparison.Ordinal))
            {
                sanitized = sanitized.Replace(secret, Redacted, StringComparison.Ordinal);
            }
        }

        sanitized = SecretPatterns[0].Replace(sanitized, match => match.Groups[1].Value + Redacted);
        sanitized = SecretPatterns[1].Replace(sanitized, match => match.Groups[1].Value + Redacted);
        sanitized = SecretPatterns[2].Replace(sanitized, match => match.Groups[1].Value + Redacted);
        sanitized = SecretPatterns[3].Replace(sanitized, Redacted);
        sanitized = SecretPatterns[4].Replace(sanitized, Redacted);
        return sanitized;
    }

    private static string Truncate(string value, int maxLength)
    {
        if (value.Length <= maxLength)
        {
            return value;
        }

        return value[..maxLength] + "…";
    }
}
