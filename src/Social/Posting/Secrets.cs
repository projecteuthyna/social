using Azure;
using Azure.Core;
using Azure.Security.KeyVault.Secrets;
using Microsoft.Extensions.Options;

namespace Social.Posting;

/// <summary>A credential and when this version of it was stored.</summary>
public sealed record StoredSecret(string Value, DateTimeOffset StoredAt);

/// <summary>
/// The platforms' credentials. They are read when needed and kept in the
/// process; they never go into settings, a log or a tool's result.
/// </summary>
public interface ISecretStore
{
    Task<StoredSecret> GetAsync(string name, CancellationToken cancellationToken);

    /// <summary>Stores a new version, for a token the platform has refreshed.</summary>
    Task SetAsync(string name, string value, CancellationToken cancellationToken);
}

/// <summary>The key vault, read as the service's managed identity.</summary>
public sealed class KeyVaultSecrets(IOptions<PostingOptions> options, TokenCredential credential) : ISecretStore
{
    private readonly Lazy<SecretClient?> client = new(() =>
        options.Value.Vault is { } vault ? new SecretClient(vault, credential) : null);

    public async Task<StoredSecret> GetAsync(string name, CancellationToken cancellationToken)
    {
        try
        {
            var secret = (await Client(name).GetSecretAsync(name, cancellationToken: cancellationToken)).Value;
            return new StoredSecret(secret.Value, secret.Properties.CreatedOn ?? DateTimeOffset.MinValue);
        }
        catch (Exception e) when (Classify(e, "read") is { } failure)
        {
            throw failure;
        }
    }

    public async Task SetAsync(string name, string value, CancellationToken cancellationToken)
    {
        try
        {
            await Client(name).SetSecretAsync(name, value, cancellationToken);
        }
        catch (Exception e) when (Classify(e, "store") is { } failure)
        {
            throw failure;
        }
    }

    private SecretClient Client(string name)
    {
        if (string.IsNullOrWhiteSpace(name) || client.Value is null)
        {
            throw new SignInFailed(
                "The service hasn't been told where this account's credential is kept. That is a fault in how the " +
                "service is set up, and trying again won't help.");
        }
        return client.Value;
    }

    // The vault's own messages name the vault and the secret; ours don't.
    private static Exception? Classify(Exception e, string verb) => e switch
    {
        RequestFailedException { Status: 401 or 403 or 404 } => new SignInFailed(
            $"The service couldn't {verb} this account's credential in the key vault. That is a fault in how the " +
            "service is set up, and trying again won't help."),
        RequestFailedException => new PlatformBusy("The key vault didn't answer."),
        Azure.Identity.AuthenticationFailedException => new PlatformBusy("The service couldn't sign in to the key vault."),
        HttpRequestException => new PlatformBusy("The key vault didn't answer."),
        _ => null,
    };
}
