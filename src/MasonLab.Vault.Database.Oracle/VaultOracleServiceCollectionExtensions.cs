using System.Data.Common;
using MasonLab.Vault.Database.Application;
using MasonLab.Vault.Database.Infrastructure;
using Oracle.ManagedDataAccess.Client;
using Microsoft.Extensions.DependencyInjection;

namespace MasonLab.Vault.Database.Oracle;

/// <summary>Registers a vault-backed Oracle data source with Microsoft.Extensions.DependencyInjection.</summary>
public static class VaultOracleServiceCollectionExtensions
{
    /// <summary>
    /// Registers, as singletons, a <see cref="VaultDatabaseCredentialProvider"/>, a <see cref="VaultDbDataSource"/> over
    /// <see cref="OracleClientFactory"/> with <see cref="VaultOracle.Hooks"/>, and <see cref="DbDataSource"/> pointing at it.
    /// For EF Core, use <c>UseVaultCredentials</c> from MasonLab.Vault.Database.EntityFrameworkCore with
    /// <see cref="VaultOracle.Hooks"/>.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="connectionString">Data source and other settings, without a user name or password.</param>
    /// <param name="configureOptions">Sets the options; null leaves them to other configuration.</param>
    /// <returns>The service collection.</returns>
    public static IServiceCollection AddVaultOracleDataSource(
        this IServiceCollection services,
        string connectionString,
        Action<VaultDatabaseOptions>? configureOptions = null) =>
        services.AddVaultDbDataSource(OracleClientFactory.Instance, connectionString, configureOptions, VaultOracle.Hooks);
}
