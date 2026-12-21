namespace SplashDown.Cloud;

/// <summary>
/// Provider signalled a rate limit (HTTP 429). The router treats this as a
/// fallback signal rather than a hard failure.
/// </summary>
public sealed class CloudPlannerRateLimitException : CloudPlannerException
{
    public CloudPlannerRateLimitException(string message)
        : base(message)
    {
    }

    public CloudPlannerRateLimitException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
