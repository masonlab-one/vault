using MasonLab.Vault.Database.Domain;
using MasonLab.Vault.Database.Infrastructure;
using MySqlConnector;

namespace MasonLab.Vault.Database.MySqlConnector;

/// <summary>
/// Plugs a static role's rotating password, or a key-value secret's password, into a plain
/// <see cref="MySqlDataSourceBuilder"/>.
/// </summary>
public static class VaultMySqlDataSourceBuilderExtensions
{
    /// <summary>The default interval at which the data source asks the provider for the password again.</summary>
    public static readonly TimeSpan DefaultRefreshInterval = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Connects as the static role's login and takes the password from <paramref name="provider"/> through MySqlConnector's
    /// periodic password provider. The data source asks every <paramref name="refreshInterval"/> (the provider answers from
    /// its cache, so this costs no vault call), so a rotated password is used within that interval. Reads the login once
    /// now (blocking) to learn the user name. Sets the data source name to the options' data source name when none is
    /// set. Prefer <see cref="VaultMySqlDataSource"/>, which also retries an open the server rejects.
    /// </summary>
    /// <param name="builder">The data source builder.</param>
    /// <param name="provider">The provider of a static role or a key-value secret.</param>
    /// <param name="refreshInterval">How often the data source asks for the password; null uses <see cref="DefaultRefreshInterval"/>.</param>
    /// <returns>The builder.</returns>
    /// <exception cref="NotSupportedException">
    /// The provider reads a dynamic role, whose user name changes with every lease: a <see cref="MySqlDataSource"/> has
    /// one user name for its life. Use <see cref="VaultMySqlDataSource"/>.
    /// </exception>
    public static MySqlDataSourceBuilder UseVaultCredentials(this MySqlDataSourceBuilder builder, VaultDatabaseCredentialProvider provider, TimeSpan? refreshInterval = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(provider);
        if (provider.Options.RoleKind == VaultRoleKind.Dynamic)
        {
            throw new NotSupportedException(
                "A dynamic role issues a new user name with every lease, and a MySqlDataSource keeps one user name for its life. Use VaultMySqlDataSource, which builds a new pool for each login.");
        }

        var interval = refreshInterval ?? DefaultRefreshInterval;
        if (interval <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(refreshInterval), refreshInterval, "The refresh interval must be positive.");
        }
        builder.ConnectionStringBuilder.UserID = provider.GetCredentials().Username;
        builder.ConnectionStringBuilder.Password = string.Empty;
        builder.UseName(provider.Options.EffectiveDataSourceName);
        builder.UsePeriodicPasswordProvider(
            async (_, cancellationToken) => (await provider.GetCredentialsAsync(cancellationToken).ConfigureAwait(false)).Password,
            interval,
            provider.Options.FailureRetryDelay > TimeSpan.Zero ? provider.Options.FailureRetryDelay : interval);
        return builder;
    }
}
