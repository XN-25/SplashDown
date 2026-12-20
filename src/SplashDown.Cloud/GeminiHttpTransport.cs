using System.Net.Http;
using System.Text;
using System.Text.Json;
using SplashDown.Core.Interfaces;

namespace SplashDown.Cloud;

public sealed class GeminiHttpTransport : ICloudTransport
{
    private readonly HttpClient _httpClient;
    private readonly ISecretStore _secretStore;
    private readonly GeminiSettings _settings;

    public GeminiHttpTransport(HttpClient httpClient, ISecretStore secretStore, GeminiSettings? settings = null)
    {
        _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        _secretStore = secretStore ?? throw new ArgumentNullException(nameof(secretStore));
        _settings = settings ?? new GeminiSettings();

        if (string.IsNullOrWhiteSpace(_settings.Endpoint))
        {
            throw new ArgumentException("Gemini endpoint must not be empty.", nameof(settings));
        }

        if (string.IsNullOrWhiteSpace(_settings.Model))
        {
            throw new ArgumentException("Gemini model must not be empty.", nameof(settings));
        }
    }

    public async Task<string> SendAsync(string requestBody, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(requestBody);

        var apiKey = _secretStore.GetApiKey();
        if (string.IsNullOrWhiteSpace(apiKey))
        {
            throw new CloudPlannerException("Gemini API key is not configured.");
        }

        var endpoint = _settings.Endpoint.TrimEnd('/');
        var requestUri =
            $"{endpoint}/{Uri.EscapeDataString(_settings.Model)}:generateContent?key={Uri.EscapeDataString(apiKey)}";

        using var request = new HttpRequestMessage(HttpMethod.Post, requestUri);
        request.Content = new StringContent(requestBody, Encoding.UTF8, "application/json");

        HttpResponseMessage response;
        try
        {
            response = await _httpClient.SendAsync(request, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException)
        {
            throw new CloudPlannerException("Gemini HTTP request failed.", ex);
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
                throw new CloudPlannerException("Failed to read the Gemini response.", ex);
            }

            if (!response.IsSuccessStatusCode)
            {
                throw new CloudPlannerException(
                    $"Gemini request failed with status {(int)response.StatusCode}.");
            }

            return ExtractModelText(responseBody);
        }
    }

    private static string ExtractModelText(string responseBody)
    {
        try
        {
            using var document = JsonDocument.Parse(responseBody);
            if (document.RootElement.ValueKind == JsonValueKind.Object &&
                document.RootElement.TryGetProperty("candidates", out var candidates) &&
                candidates.ValueKind == JsonValueKind.Array &&
                candidates.GetArrayLength() > 0)
            {
                var candidate = candidates[0];
                if (candidate.ValueKind == JsonValueKind.Object &&
                    candidate.TryGetProperty("content", out var content) &&
                    content.ValueKind == JsonValueKind.Object &&
                    content.TryGetProperty("parts", out var parts) &&
                    parts.ValueKind == JsonValueKind.Array)
                {
                    var builder = new StringBuilder();
                    foreach (var part in parts.EnumerateArray())
                    {
                        if (part.ValueKind == JsonValueKind.Object &&
                            part.TryGetProperty("text", out var text) &&
                            text.ValueKind == JsonValueKind.String)
                        {
                            builder.Append(text.GetString());
                        }
                    }

                    if (builder.Length > 0)
                    {
                        return builder.ToString();
                    }
                }
            }
        }
        catch (JsonException ex)
        {
            throw new CloudPlannerException("Gemini returned malformed JSON.", ex);
        }

        throw new CloudPlannerException("Gemini response did not contain model text.");
    }
}
