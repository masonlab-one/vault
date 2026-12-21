using MasonLab.Vault.Database.Domain;
using MasonLab.Vault.Database.Infrastructure;
using Npgsql;

namespace MasonLab.Vault.Database.Npgsql;

/// <summary>
/// Plugs a static role's rotating password, or a key-value secret's password, into a plain
/// <see cref="NpgsqlDataSourceBuilder"/>.
/// </summary>
public static class VaultNpgsqlDataSourceBuilderExtensions
{
    /// <summary>
    /// Connects as the static role's (or key-value secret's) login and asks <paramref name="provider"/> for the password
    /// at each physical open, so a rotated or changed password is used without a restart. Reads the login once now (blocking) to learn the user name. A
    /// password PostgreSQL rejects (28P01) makes the next open read the vault again. Sets the data source name to
    /// <see cref="Application.VaultDatabaseOptions.DataSourceName"/> when none is set.
    /// </summary>
    /// <param name="builder">The data source builder; its connection string must not hold a password.</param>
    /// <param name="provider">The provider of a static role or a key-value secret.</param>
    /// <returns>The builder.</returns>
    /// <exception cref="NotSupportedException">
    /// The provider reads a dynamic role, whose user name changes with every lease: an <see cref="NpgsqlDataSource"/> has
    /// one user name for its life. Use <see cref="VaultNpgsqlDataSource"/>.
    /// </exception>
    public static NpgsqlDataSourceBuilder UseVaultCredentials(this NpgsqlDataSourceBuilder builder, VaultDatabaseCredentialProvider provider)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(provider);
        if (provider.Options.RoleKind == VaultRoleKind.Dynamic)
        {
            throw new NotSupportedException(
                "A dynamic role issues a new user name with every lease, and an NpgsqlDataSource keeps one user name for its life. Use VaultNpgsqlDataSource, which builds a new pool for each login.");
        }

        Configure(builder, provider, provider.GetCredentials());
        return builder;
    }

    /// <summary>Sets the login's user name and a password provider that follows the provider's rotations.</summary>
    internal static void Configure(NpgsqlDataSourceBuilder builder, VaultDatabaseCredentialProvider provider, DatabaseCredentials login)
    {
        builder.ConnectionStringBuilder.Username = login.Username;

        // Npgsql refuses a password beside a password provider.
        builder.ConnectionStringBuilder.Password = null;
        builder.UsePasswordProvider(
            _ => PasswordFor(provider.GetCredentials(), login),
            async (_, cancellationToken) => PasswordFor(await provider.GetCredentialsAsync(cancellationToken).ConfigureAwait(false), login));
        builder.Name ??= provider.Options.EffectiveDataSourceName;
        RejectedLoginListener.Watch(builder.Name, provider);
    }

    // A pool built for an earlier dynamic login keeps that login's password until it is drained.
    private static string PasswordFor(DatabaseCredentials current, DatabaseCredentials login) =>
        string.Equals(current.Username, login.Username, StringComparison.Ordinal) ? current.Password : login.Password;
}
