using MasonLab.Vault.Database.Domain;

namespace MasonLab.Vault.Database.Application;

/// <summary>
/// The vault calls the credential lifecycle needs. Failures throw <see cref="VaultCredentialException"/>; a refused token
/// carries status 403.
/// </summary>
internal interface IVaultApi
{
    /// <summary>Signs in with the configured method: the token, whether it renews, and its TTL (null when it has none).</summary>
    Task<(string Token, bool Renewable, TimeSpan? Ttl)> LoginAsync(CancellationToken cancellationToken);

    /// <summary>Renews the token: whether it still renews, and the TTL granted.</summary>
    Task<(bool Renewable, TimeSpan? Ttl)> RenewTokenAsync(string token, CancellationToken cancellationToken);

    /// <summary>Reads the role's login.</summary>
    Task<VaultSecret> ReadCredentialsAsync(string token, CancellationToken cancellationToken);

    /// <summary>Renews a lease by <paramref name="increment"/> and returns the duration granted.</summary>
    Task<TimeSpan> RenewLeaseAsync(string token, string leaseId, TimeSpan increment, CancellationToken cancellationToken);

    /// <summary>Revokes a lease.</summary>
    Task RevokeLeaseAsync(string token, string leaseId, CancellationToken cancellationToken);
}
