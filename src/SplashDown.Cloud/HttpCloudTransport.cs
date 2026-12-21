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
    private readonly IRunLogSink? _runLog;

    public HttpCloudTransport(HttpClient httpClient, IRunLogSink? runLog = null)
    {
        _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        _runLog = runLog;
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
            _runLog?.LogException("http", ex, $"provider={request.ProviderId}");
            throw new CloudPlannerException(
                $"Provider '{request.ProviderId}' HTTP request failed.",
                ex);
        }

        using (response)
        {
            _runLog?.Log(
                "http",
                $"provider={request.ProviderId} status={(int)response.StatusCode}");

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
                _runLog?.LogException("http", ex, $"provider={request.ProviderId}");
                throw new CloudPlannerException(
                    $"Failed to read the '{request.ProviderId}' response.",
                    ex);
            }

            if (response.StatusCode == HttpStatusCode.TooManyRequests)
            {
                _runLog?.LogRawResponse(request.ProviderId, string.Empty, responseBody);
                throw new CloudPlannerRateLimitException(
                    $"Provider '{request.ProviderId}' rate-limited the request.");
            }

            if (!response.IsSuccessStatusCode)
            {
                _runLog?.LogRawResponse(request.ProviderId, string.Empty, responseBody);
                throw new CloudPlannerHttpException(
                    (int)response.StatusCode,
                    $"Provider '{request.ProviderId}' request failed with status {(int)response.StatusCode}.");
            }

            return responseBody;
        }
    }
}
