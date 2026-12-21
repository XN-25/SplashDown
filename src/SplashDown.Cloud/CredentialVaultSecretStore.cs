using System.Diagnostics;
using SplashDown.Core.Interfaces;
using Windows.Security.Credentials;

namespace SplashDown.Cloud;

/// <summary>
/// Provider-scoped secret persistence. API keys are stored in the Windows
/// Credential Manager and are never written to settings files or logs.
/// </summary>
public interface IProviderSecretStore
{
    void Save(string providerId, string apiKey);

    bool TryRead(string providerId, out string apiKey);

    bool Delete(string providerId);
}

/// <summary>
/// Thin abstraction over the Windows credential vault so <see cref="CredentialVaultSecretStore"/>
/// can be unit-tested without touching the real Credential Manager.
/// </summary>
public interface ICredentialVault
{
    void Save(string resource, string userName, string password);

    bool TryRead(string resource, string userName, out string password);

    bool Delete(string resource, string userName);
}

/// <summary>
/// Real Windows Credential Manager adapter using
/// <see cref="PasswordVault"/>. Keys are never logged or included in
/// exception messages.
/// </summary>
public sealed class PasswordVaultCredentialVault : ICredentialVault
{
    private readonly PasswordVault _vault = new();

    public void Save(string resource, string userName, string password)
    {
        var existing = Find(resource, userName);
        if (existing is not null)
        {
            _vault.Remove(existing);
        }

        _vault.Add(new PasswordCredential(resource, userName, password));
    }

    public bool TryRead(string resource, string userName, out string password)
    {
        try
        {
            var credential = _vault.Retrieve(resource, userName);
            credential.RetrievePassword();
            password = credential.Password ?? string.Empty;
            return true;
        }
        catch (Exception)
        {
            password = string.Empty;
            return false;
        }
    }

    public bool Delete(string resource, string userName)
    {
        var existing = Find(resource, userName);
        if (existing is null)
        {
            return false;
        }

        _vault.Remove(existing);
        return true;
    }

    private PasswordCredential? Find(string resource, string userName)
    {
        try
        {
            var credentials = _vault.FindAllByResource(resource);
            return credentials.FirstOrDefault(credential =>
                string.Equals(credential.UserName, userName, StringComparison.OrdinalIgnoreCase));
        }
        catch (Exception)
        {
            return null;
        }
    }
}

/// <summary>
/// Stores one API key per provider in the Windows Credential Manager.
/// Resource is <c>SplashDown.&lt;providerId&gt;</c>, user name is the provider
/// id, and the password is the API key. Vault failures are wrapped and the key
/// value is never logged.
/// </summary>
public sealed class CredentialVaultSecretStore : IProviderSecretStore, ISecretStore
{
    public const string ResourcePrefix = "SplashDown.";

    private readonly ICredentialVault _vault;
    private readonly string _defaultProviderId;

    public CredentialVaultSecretStore()
        : this(new PasswordVaultCredentialVault(), "gemini")
    {
    }

    public CredentialVaultSecretStore(ICredentialVault vault, string defaultProviderId = "gemini")
    {
        _vault = vault ?? throw new ArgumentNullException(nameof(vault));
        _defaultProviderId = NormalizeProviderId(defaultProviderId);
    }

    public static string ResourceFor(string providerId)
    {
        return ResourcePrefix + NormalizeProviderId(providerId);
    }

    /// <summary>
    /// Compatibility read for <see cref="ISecretStore"/>; returns the key for
    /// the provider selected at construction time (or empty when absent).
    /// </summary>
    public string GetApiKey()
    {
        return TryRead(_defaultProviderId, out var apiKey) ? apiKey : string.Empty;
    }

    public void Save(string providerId, string apiKey)
    {
        var id = NormalizeProviderId(providerId);
        if (string.IsNullOrWhiteSpace(apiKey))
        {
            throw new ArgumentException("API key must not be empty.", nameof(apiKey));
        }

        try
        {
            _vault.Save(ResourceFor(id), id, apiKey.Trim());
        }
        catch (Exception ex)
        {
            // Never include the key value in logs or exception text.
            Debug.WriteLine(
                $"SplashDown credential save failed for provider '{id}': {ex.GetType().Name}");
            throw new InvalidOperationException(
                "Couldn't save the API key in Credential Manager.",
                ex);
        }
    }

    public bool TryRead(string providerId, out string apiKey)
    {
        apiKey = string.Empty;
        string id;
        try
        {
            id = NormalizeProviderId(providerId);
        }
        catch (ArgumentException)
        {
            return false;
        }

        try
        {
            if (!_vault.TryRead(ResourceFor(id), id, out var stored) ||
                string.IsNullOrWhiteSpace(stored))
            {
                apiKey = string.Empty;
                return false;
            }

            apiKey = stored;
            return true;
        }
        catch (Exception ex)
        {
            Debug.WriteLine(
                $"SplashDown credential read failed for provider '{id}': {ex.GetType().Name}");
            apiKey = string.Empty;
            return false;
        }
    }

    public bool Delete(string providerId)
    {
        string id;
        try
        {
            id = NormalizeProviderId(providerId);
        }
        catch (ArgumentException)
        {
            return false;
        }

        try
        {
            return _vault.Delete(ResourceFor(id), id);
        }
        catch (Exception ex)
        {
            Debug.WriteLine(
                $"SplashDown credential delete failed for provider '{id}': {ex.GetType().Name}");
            return false;
        }
    }

    private static string NormalizeProviderId(string? providerId)
    {
        if (string.IsNullOrWhiteSpace(providerId))
        {
            throw new ArgumentException("Provider id must not be empty.", nameof(providerId));
        }

        return providerId.Trim().ToLowerInvariant();
    }
}

/// <summary>
/// Binds a provider id to an <see cref="IProviderSecretStore"/> so provider
/// adapters can keep reading through the existing <see cref="ISecretStore"/>
/// contract without changing it.
/// </summary>
public sealed class ProviderScopedSecretStore : ISecretStore
{
    private readonly IProviderSecretStore _store;
    private readonly string _providerId;

    public ProviderScopedSecretStore(IProviderSecretStore store, string providerId)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        if (string.IsNullOrWhiteSpace(providerId))
        {
            throw new ArgumentException("Provider id must not be empty.", nameof(providerId));
        }

        _providerId = providerId.Trim();
    }

    public string GetApiKey()
    {
        return _store.TryRead(_providerId, out var apiKey) ? apiKey : string.Empty;
    }
}
