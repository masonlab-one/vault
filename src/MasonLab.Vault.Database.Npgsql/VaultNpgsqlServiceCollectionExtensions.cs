using System.Data.Common;
using MasonLab.Vault.Database.Application;
using MasonLab.Vault.Database.Domain;
using MasonLab.Vault.Database.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace MasonLab.Vault.Database.Npgsql;

/// <summary>Registers a vault-backed Npgsql data source with Microsoft.Extensions.DependencyInjection.</summary>
public static class VaultNpgsqlServiceCollectionExtensions
{
    /// <summary>
    /// Registers, as singletons, a <see cref="VaultDatabaseCredentialProvider"/> (from <see cref="VaultDatabaseOptions"/>,
    /// the container's <see cref="TimeProvider"/> when there is one, and logging), a <see cref="VaultNpgsqlDataSource"/>,
    /// <see cref="DbDataSource"/> pointing at it, and <see cref="NpgsqlDataSource"/> for static roles and key-value secrets (resolving it for a
    /// dynamic role throws, since its user name changes). For EF Core, pass the <see cref="VaultNpgsqlDataSource"/> to
    /// <c>UseNpgsql</c>.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="connectionString">Host, database and other settings, without a user name or password.</param>
    /// <param name="configureOptions">
    /// Sets the options; null leaves them to other configuration, such as
    /// <c>services.Configure&lt;VaultDatabaseOptions&gt;(configuration.GetSection("VaultDatabase"))</c>.
    /// </param>
    /// <param name="configureDataSource">Further set-up of each Npgsql data source built.</param>
    /// <returns>The service collection.</returns>
    public static IServiceCollection AddVaultNpgsqlDataSource(
        this IServiceCollection services,
        string connectionString,
        Action<VaultDatabaseOptions>? configureOptions = null,
        Action<NpgsqlDataSourceBuilder>? configureDataSource = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        services.AddVaultDatabaseCredentials(configureOptions);
        services.TryAddSingleton(sp => VaultNpgsqlDataSource.Create(
            connectionString,
            sp.GetRequiredService<VaultDatabaseCredentialProvider>(),
            configureDataSource,
            sp.GetService<ILoggerFactory>()));
        services.TryAddSingleton<DbDataSource>(sp => sp.GetRequiredService<VaultNpgsqlDataSource>());
        services.TryAddSingleton(sp =>
        {
            var source = sp.GetRequiredService<VaultNpgsqlDataSource>();
            return source.Provider.Options.RoleKind != VaultRoleKind.Dynamic
                ? source.Current
                : throw new InvalidOperationException(
                    "NpgsqlDataSource is registered for static roles and key-value secrets only: a dynamic role's user name changes with every lease. Resolve VaultNpgsqlDataSource or DbDataSource instead.");
        });
        return services;
    }
}
