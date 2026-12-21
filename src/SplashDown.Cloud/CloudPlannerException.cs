namespace SplashDown.Cloud;

public class CloudPlannerException : Exception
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
