namespace SplashDown.Cloud;

public sealed class CloudPlannerException : Exception
{
    public CloudPlannerException(string message)
        : base(message)
    {
    }

    public CloudPlannerException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
