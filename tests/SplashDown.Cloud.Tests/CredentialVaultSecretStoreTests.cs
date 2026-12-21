namespace SplashDown.Cloud.Tests;

public class CredentialVaultSecretStoreTests
{
    [Fact]
    public void ResourceFor_UsesSplashDownPrefixAndProviderId()
    {
        Assert.Equal("SplashDown.gemini", CredentialVaultSecretStore.ResourceFor("gemini"));
        Assert.Equal("SplashDown.openrouter", CredentialVaultSecretStore.ResourceFor(" OpenRouter "));
    }

    [Fact]
    public void SaveReadDelete_RoundTripsExpectedResourceAndUserName()
    {
        var vault = new FakeCredentialVault();
        var store = new CredentialVaultSecretStore(vault);

        store.Save("gemini", "sk-test-key");

        var entry = Assert.Single(vault.Entries);
        Assert.Equal("SplashDown.gemini", entry.Resource);
        Assert.Equal("gemini", entry.UserName);
        Assert.Equal("sk-test-key", entry.Password);

        Assert.True(store.TryRead("gemini", out var readKey));
        Assert.Equal("sk-test-key", readKey);

        Assert.True(store.Delete("gemini"));
        Assert.False(store.TryRead("gemini", out var deletedKey));
        Assert.Equal(string.Empty, deletedKey);
        Assert.False(store.Delete("gemini"));
    }

    [Fact]
    public void Save_TrimsKeyAndNormalizesProviderId()
    {
        var vault = new FakeCredentialVault();
        var store = new CredentialVaultSecretStore(vault);

        store.Save(" OpenRouter ", "  sk-or-key  ");

        var entry = Assert.Single(vault.Entries);
        Assert.Equal("SplashDown.openrouter", entry.Resource);
        Assert.Equal("openrouter", entry.UserName);
        Assert.Equal("sk-or-key", entry.Password);
    }

    [Fact]
    public void Save_OverwritesExistingKeyForSameProvider()
    {
        var vault = new FakeCredentialVault();
        var store = new CredentialVaultSecretStore(vault);

        store.Save("gemini", "sk-old");
        store.Save("gemini", "sk-new");

        Assert.Single(vault.Entries);
        Assert.True(store.TryRead("gemini", out var key));
        Assert.Equal("sk-new", key);
    }

    [Fact]
    public void Save_WrapsVaultException_AndNeverIncludesKey()
    {
        var vault = new FakeCredentialVault { ThrowOnSave = true };
        var store = new CredentialVaultSecretStore(vault);
        const string secret = "sk-super-secret-value";

        var ex = Assert.Throws<InvalidOperationException>(() => store.Save("gemini", secret));

        Assert.DoesNotContain(secret, ex.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(secret, ex.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void TryReadAndDelete_WrapVaultExceptions_Safely()
    {
        var vault = new FakeCredentialVault { ThrowOnRead = true, ThrowOnDelete = true };
        var store = new CredentialVaultSecretStore(vault);

        Assert.False(store.TryRead("gemini", out var key));
        Assert.Equal(string.Empty, key);
        Assert.False(store.Delete("gemini"));
    }

    [Fact]
    public void ScopedSecretStore_ReadsOnlyBoundProvider()
    {
        var vault = new FakeCredentialVault();
        var store = new CredentialVaultSecretStore(vault);
        store.Save("gemini", "sk-gemini");
        store.Save("openrouter", "sk-openrouter");

        var gemini = new ProviderScopedSecretStore(store, "gemini");
        var openRouter = new ProviderScopedSecretStore(store, "openrouter");
        var nemotron = new ProviderScopedSecretStore(store, "nemotron");

        Assert.Equal("sk-gemini", gemini.GetApiKey());
        Assert.Equal("sk-openrouter", openRouter.GetApiKey());
        Assert.Equal(string.Empty, nemotron.GetApiKey());
    }

    private sealed class FakeCredentialVault : ICredentialVault
    {
        public List<Entry> Entries { get; } = [];

        public bool ThrowOnSave { get; init; }

        public bool ThrowOnRead { get; init; }

        public bool ThrowOnDelete { get; init; }

        public void Save(string resource, string userName, string password)
        {
            if (ThrowOnSave)
            {
                throw new InvalidOperationException("vault save failed");
            }

            Entries.RemoveAll(entry =>
                entry.Resource == resource && entry.UserName == userName);
            Entries.Add(new Entry(resource, userName, password));
        }

        public bool TryRead(string resource, string userName, out string password)
        {
            if (ThrowOnRead)
            {
                throw new InvalidOperationException("vault read failed");
            }

            var match = Entries.FirstOrDefault(entry =>
                entry.Resource == resource && entry.UserName == userName);
            password = match?.Password ?? string.Empty;
            return match is not null;
        }

        public bool Delete(string resource, string userName)
        {
            if (ThrowOnDelete)
            {
                throw new InvalidOperationException("vault delete failed");
            }

            return Entries.RemoveAll(entry =>
                entry.Resource == resource && entry.UserName == userName) > 0;
        }
    }

    private sealed record Entry(string Resource, string UserName, string Password);
}
