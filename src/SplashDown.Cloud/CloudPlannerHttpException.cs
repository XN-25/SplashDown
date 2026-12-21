namespace SplashDown.Cloud;

/// <summary>
/// Non-success HTTP response from a provider. Carries the status code so the
/// router and orchestrator can fail fast on client errors (400/401/403/404)
/// and retry only rate limits or server errors (429/5xx).
/// </summary>
public sealed class CloudPlannerHttpException : CloudPlannerException
{
    public CloudPlannerHttpException(int statusCode, string message)
        : base(message)
    {
        StatusCode = statusCode;
    }

    public CloudPlannerHttpException(int statusCode, string message, Exception innerException)
        : base(message, innerException)
    {
        StatusCode = statusCode;
    }

    public int StatusCode { get; }

    /// <summary>
    /// Only rate limits and server errors are worth another attempt. Auth,
    /// missing model and bad-request errors fail the same way every time.
    /// </summary>
    public bool IsRetryable => StatusCode == 429 || StatusCode >= 500;
}
