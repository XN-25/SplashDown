namespace SplashDown.Cloud;

public interface ICloudTransport
{
    Task<string> SendAsync(string requestBody, CancellationToken ct);
}
