using System.Data.Common;
using MasonLab.Vault.Database.Application;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace MasonLab.Vault.Database.Infrastructure;

/// <summary>Registers vault database credentials and the generic data source with Microsoft.Extensions.DependencyInjection.</summary>
public static class VaultDatabaseServiceCollectionExtensions
{
    /// <summary>
    /// Registers a <see cref="VaultDatabaseCredentialProvider"/> singleton built from <see cref="VaultDatabaseOptions"/>, the
    /// container's <see cref="TimeProvider"/> when there is one, and logging. The provider packages and the EF Core
    /// interceptor build on it.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="configureOptions">
    /// Sets the options; null leaves them to other configuration, such as
    /// <c>services.Configure&lt;VaultDatabaseOptions&gt;(configuration.GetSection("VaultDatabase"))</c>.
    /// </param>
    /// <returns>The service collection.</returns>
    public static IServiceCollection AddVaultDatabaseCredentials(this IServiceCollection services, Action<VaultDatabaseOptions>? configureOptions = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        var options = services.AddOptions<VaultDatabaseOptions>();
        if (configureOptions is not null)
        {
            options.Configure(configureOptions);
        }

        services.TryAddSingleton(sp => new VaultDatabaseCredentialProvider(
            sp.GetRequiredService<IOptions<VaultDatabaseOptions>>().Value,
            null,
            sp.GetService<TimeProvider>(),
            sp.GetService<ILogger<VaultDatabaseCredentialProvider>>()));
        return services;
    }

    /// <summary>
    /// Registers the credentials (see <see cref="AddVaultDatabaseCredentials"/>), a <see cref="VaultDbDataSource"/> for any
    /// ADO.NET driver, and <see cref="DbDataSource"/> pointing at it, as singletons.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="factory">The driver's factory, for example <c>SqlClientFactory.Instance</c>.</param>
    /// <param name="connectionString">Host, database and other settings, without a user name or password.</param>
    /// <param name="configureOptions">Sets the options; null leaves them to other configuration.</param>
    /// <param name="hooks">The driver hooks; null uses <see cref="DbDriverHooks.Default"/>.</param>
    /// <returns>The service collection.</returns>
    public static IServiceCollection AddVaultDbDataSource(
        this IServiceCollection services,
        DbProviderFactory factory,
        string connectionString,
        Action<VaultDatabaseOptions>? configureOptions = null,
        DbDriverHooks? hooks = null)
    {
        ArgumentNullException.ThrowIfNull(factory);
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        services.AddVaultDatabaseCredentials(configureOptions);
        services.TryAddSingleton(sp => VaultDbDataSource.Create(factory, connectionString, sp.GetRequiredService<VaultDatabaseCredentialProvider>(), hooks));
        services.TryAddSingleton<DbDataSource>(sp => sp.GetRequiredService<VaultDbDataSource>());
        return services;
    }
}
