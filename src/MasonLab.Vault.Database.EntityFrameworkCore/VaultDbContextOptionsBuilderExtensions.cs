using MasonLab.Vault.Database.Application;
using MasonLab.Vault.Database.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace MasonLab.Vault.Database.EntityFrameworkCore;

/// <summary>Adds the vault's rotating login to an EF Core context.</summary>
public static class VaultDbContextOptionsBuilderExtensions
{
    /// <summary>
    /// Connects with <paramref name="provider"/>'s current login: adds the <see cref="VaultCredentialsInterceptor"/> shared
    /// by every context using this provider and hooks. Configure the database provider with a connection string that has
    /// no user name or password. With dependency injection, resolve the provider registered by
    /// <c>AddVaultDatabaseCredentials</c>: <c>o.UseVaultCredentials(sp.GetRequiredService&lt;VaultDatabaseCredentialProvider&gt;())</c>.
    /// </summary>
    /// <param name="builder">The options builder.</param>
    /// <param name="provider">The provider of the login.</param>
    /// <param name="hooks">
    /// The driver hooks, for example a provider package's preset (<c>VaultSqlClient.Hooks</c>); null uses
    /// <see cref="DbDriverHooks.Default"/>.
    /// </param>
    /// <returns>The builder.</returns>
    public static DbContextOptionsBuilder UseVaultCredentials(this DbContextOptionsBuilder builder, VaultDatabaseCredentialProvider provider, DbDriverHooks? hooks = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        return builder.AddInterceptors(VaultCredentialsInterceptor.For(provider, hooks));
    }
}
