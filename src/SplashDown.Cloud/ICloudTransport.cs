namespace SplashDown.Cloud;

public interface ICloudTransport
{
    Task<string> SendAsync(string requestBody, CancellationToken ct);

    /// <summary>
    /// Routed provider call. The default implementation keeps older transports
    /// working by forwarding the body only; transports that own routing should
    /// override it.
    /// </summary>
    Task<string> SendAsync(ProviderHttpRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        return SendAsync(request.Body, ct);
    }
}
