namespace SplashDown.Cloud;

/// <summary>
/// A fully routed provider call: endpoint, body and auth headers are resolved
/// by the adapter at call time. No API keys are ever stored in this type.
/// </summary>
public sealed record ProviderHttpRequest(
    string ProviderId,
    Uri Endpoint,
    string Body,
    IReadOnlyDictionary<string, string> Headers);
