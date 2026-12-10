namespace Nds.Integrations;

/// <summary>OS-backed store for a UniFi Network Integration API key.</summary>
public interface IUniFiCredentialStore
{
    ValueTask<string?> GetApiKeyAsync(CancellationToken cancellationToken = default);

    ValueTask SetApiKeyAsync(string apiKey, CancellationToken cancellationToken = default);

    ValueTask DeleteApiKeyAsync(CancellationToken cancellationToken = default);
}

