using System.Net;
using System.Net.Http;
using System.Text;

namespace SplashDown.Cloud;

/// <summary>
/// Real network transport for routed provider calls. Adapters supply endpoint
/// and auth headers; this class never resolves or stores API keys itself.
/// </summary>
public sealed class HttpCloudTransport : ICloudTransport
{
    private readonly HttpClient _httpClient;

    public HttpCloudTransport(HttpClient httpClient)
    {
        _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
    }

    public Task<string> SendAsync(string requestBody, CancellationToken ct)
    {
        throw new CloudPlannerException("HttpCloudTransport requires a routed provider request.");
    }

    public async Task<string> SendAsync(ProviderHttpRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        using var message = new HttpRequestMessage(HttpMethod.Post, request.Endpoint)
        {
            Content = new StringContent(request.Body, Encoding.UTF8, "application/json")
        };

        foreach (var header in request.Headers)
        {
            message.Headers.TryAddWithoutValidation(header.Key, header.Value);
        }

        HttpResponseMessage response;
        try
        {
            response = await _httpClient.SendAsync(message, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException)
        {
            throw new CloudPlannerException(
                $"Provider '{request.ProviderId}' HTTP request failed.",
                ex);
        }

        using (response)
        {
            string responseBody;
            try
            {
                responseBody = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException)
            {
                throw new CloudPlannerException(
                    $"Failed to read the '{request.ProviderId}' response.",
                    ex);
            }

            if (response.StatusCode == HttpStatusCode.TooManyRequests)
            {
                throw new CloudPlannerRateLimitException(
                    $"Provider '{request.ProviderId}' rate-limited the request.");
            }

            if (!response.IsSuccessStatusCode)
            {
                throw new CloudPlannerException(
                    $"Provider '{request.ProviderId}' request failed with status {(int)response.StatusCode}.");
            }

            return responseBody;
        }
    }
}
