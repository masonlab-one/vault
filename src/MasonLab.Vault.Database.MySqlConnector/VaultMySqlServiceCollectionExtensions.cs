using System.Data.Common;
using MasonLab.Vault.Database.Application;
using MasonLab.Vault.Database.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using MySqlConnector;

namespace MasonLab.Vault.Database.MySqlConnector;

/// <summary>Registers a vault-backed MySqlConnector data source with Microsoft.Extensions.DependencyInjection.</summary>
public static class VaultMySqlServiceCollectionExtensions
{
    /// <summary>
    /// Registers, as singletons, a <see cref="VaultDatabaseCredentialProvider"/>, a <see cref="VaultMySqlDataSource"/>, and
    /// <see cref="DbDataSource"/> pointing at it.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="connectionString">Server, database and other settings, without a user name or password.</param>
    /// <param name="configureOptions">Sets the options; null leaves them to other configuration.</param>
    /// <param name="configureDataSource">Further set-up of each MySqlConnector data source built.</param>
    /// <returns>The service collection.</returns>
    public static IServiceCollection AddVaultMySqlDataSource(
        this IServiceCollection services,
        string connectionString,
        Action<VaultDatabaseOptions>? configureOptions = null,
        Action<MySqlDataSourceBuilder>? configureDataSource = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        services.AddVaultDatabaseCredentials(configureOptions);
        services.TryAddSingleton(sp => VaultMySqlDataSource.Create(
            connectionString,
            sp.GetRequiredService<VaultDatabaseCredentialProvider>(),
            configureDataSource,
            sp.GetService<ILoggerFactory>()));
        services.TryAddSingleton<DbDataSource>(sp => sp.GetRequiredService<VaultMySqlDataSource>());
        return services;
    }
}
