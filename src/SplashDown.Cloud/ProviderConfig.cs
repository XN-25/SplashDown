namespace SplashDown.Cloud;

/// <summary>
/// One planner provider: stable id, model id and API base url. API keys are
/// never stored here; adapters read them from <c>ISecretStore</c> per call.
/// </summary>
public sealed record ProviderEndpoint(string ProviderId, string Model, string BaseUrl);

/// <summary>
/// Ordered provider configuration. Order is the fallback order used by
/// <see cref="ProviderRouter"/>: first entry is the preferred planner.
/// </summary>
public sealed class ProviderConfig
{
    private static readonly ProviderEndpoint[] DefaultProviders =
    [
        new("gemini", "gemini-4-helium", "https://generativelanguage.googleapis.com/v1beta/models"),
        new("openrouter", "openrouter/auto", "https://openrouter.ai/api/v1"),
        new("nemotron", "nvidia/llama-3.1-nemotron-70b-instruct", "https://integrate.api.nvidia.com/v1")
    ];

    public static ProviderConfig Default { get; } = new();

    public ProviderConfig()
        : this(DefaultProviders)
    {
    }

    public ProviderConfig(IReadOnlyList<ProviderEndpoint> providers)
    {
        ArgumentNullException.ThrowIfNull(providers);

        if (providers.Count == 0)
        {
            throw new ArgumentException("At least one provider must be configured.", nameof(providers));
        }

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var provider in providers)
        {
            if (provider is null)
            {
                throw new ArgumentException("Provider entries must not be null.", nameof(providers));
            }

            if (string.IsNullOrWhiteSpace(provider.ProviderId))
            {
                throw new ArgumentException("Provider id must not be empty.", nameof(providers));
            }

            if (string.IsNullOrWhiteSpace(provider.Model))
            {
                throw new ArgumentException(
                    $"Provider '{provider.ProviderId}' must declare a model id.",
                    nameof(providers));
            }

            if (string.IsNullOrWhiteSpace(provider.BaseUrl))
            {
                throw new ArgumentException(
                    $"Provider '{provider.ProviderId}' must declare a base url.",
                    nameof(providers));
            }

            if (!seen.Add(provider.ProviderId))
            {
                throw new ArgumentException(
                    $"Provider '{provider.ProviderId}' is configured more than once.",
                    nameof(providers));
            }
        }

        Providers = providers.ToArray();
    }

    public IReadOnlyList<ProviderEndpoint> Providers { get; }

    public string FirstProviderId => Providers[0].ProviderId;

    public ProviderEndpoint? Find(string providerId)
    {
        ArgumentNullException.ThrowIfNull(providerId);

        return Providers.FirstOrDefault(provider =>
            string.Equals(provider.ProviderId, providerId, StringComparison.OrdinalIgnoreCase));
    }

    public ProviderEndpoint Get(string providerId)
    {
        return Find(providerId)
            ?? throw new ArgumentException($"Unknown provider '{providerId}'.", nameof(providerId));
    }
}
