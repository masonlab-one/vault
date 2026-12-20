using System.Data.Common;
using MasonLab.Vault.Database.Application;
using MasonLab.Vault.Database.Infrastructure;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;

namespace MasonLab.Vault.Database.SqlClient;

/// <summary>Registers a vault-backed SqlClient data source with Microsoft.Extensions.DependencyInjection.</summary>
public static class VaultSqlClientServiceCollectionExtensions
{
    /// <summary>
    /// Registers, as singletons, a <see cref="VaultDatabaseCredentialProvider"/>, a <see cref="VaultDbDataSource"/> over
    /// <see cref="SqlClientFactory"/> with <see cref="VaultSqlClient.Hooks"/>, and <see cref="DbDataSource"/> pointing at it.
    /// For EF Core, use <c>UseVaultCredentials</c> from MasonLab.Vault.Database.EntityFrameworkCore with
    /// <see cref="VaultSqlClient.Hooks"/>.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="connectionString">Server, database and other settings, without a user name or password.</param>
    /// <param name="configureOptions">Sets the options; null leaves them to other configuration.</param>
    /// <returns>The service collection.</returns>
    public static IServiceCollection AddVaultSqlClientDataSource(
        this IServiceCollection services,
        string connectionString,
        Action<VaultDatabaseOptions>? configureOptions = null) =>
        services.AddVaultDbDataSource(SqlClientFactory.Instance, connectionString, configureOptions, VaultSqlClient.Hooks);
}
