namespace SplashDown.Orchestration;

/// <summary>
/// Push-to-talk microphone boundary. Captures 16 kHz mono 16-bit PCM so it can
/// be streamed to Gemini Live without resampling. Implementations must fail
/// gracefully (friendly error, no crash) when no microphone exists.
/// </summary>
public interface IAudioRecorder
{
    bool IsRecording { get; }

    bool TryStart(out string? error);

    byte[] StopAndGetPcm16k();

    void Cancel();
}

/// <summary>
/// Speaker boundary for Gemini Live's 24 kHz mono 16-bit PCM reply audio.
/// Implementations must degrade silently when no output device exists.
/// </summary>
public interface IAudioPlayer
{
    void EnqueuePcm24k(byte[] pcmBytes);

    void Stop();
}

/// <summary>When agent replies are spoken out loud.</summary>
public static class SpeakRepliesMode
{
    public const string WhenSpokenTo = "When spoken to";
    public const string Always = "Always";
    public const string Off = "Off";

    public static IReadOnlyList<string> All { get; } = [WhenSpokenTo, Always, Off];

    public static string Normalize(string? mode)
    {
        var trimmed = mode?.Trim();
        return All.FirstOrDefault(option =>
                   string.Equals(option, trimmed, StringComparison.OrdinalIgnoreCase)) ??
               WhenSpokenTo;
    }
}
