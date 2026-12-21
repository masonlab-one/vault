using MasonLab.Vault.Database.Application;
using MasonLab.Vault.Database.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using StackExchange.Redis;

namespace MasonLab.Vault.Redis;

/// <summary>Registers a vault-backed Redis connection with Microsoft.Extensions.DependencyInjection.</summary>
public static class VaultRedisServiceCollectionExtensions
{
    /// <summary>
    /// Registers, as singletons, a <see cref="VaultRedisConnection"/> over its own vault credential provider, built from
    /// the <see cref="VaultDatabaseOptions"/> named <see cref="VaultRedisConnection.OptionsName"/>, the container's
    /// <see cref="TimeProvider"/> when there is one, and logging; and the <see cref="IConnectionMultiplexer"/> it holds,
    /// connected at its first resolution. The multiplexer stays the same instance through every rotation, so it can be
    /// injected and kept like any other. The named options keep the role apart from a database login registered with the
    /// other packages. The container's disposal closes the multiplexer and revokes the lease of a dynamic role.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="configuration">
    /// A StackExchange.Redis configuration string (<c>host:port,ssl=true,...</c>) without a user name or password; the
    /// login comes from the vault.
    /// </param>
    /// <param name="configureOptions">
    /// Sets the vault options; null leaves them to other configuration, such as
    /// <c>services.Configure&lt;VaultDatabaseOptions&gt;(VaultRedisConnection.OptionsName, configuration.GetSection("VaultRedis"))</c>.
    /// </param>
    /// <param name="configureConnection">Sets how the login is followed and retired; null uses the defaults.</param>
    /// <returns>The service collection.</returns>
    public static IServiceCollection AddVaultRedis(
        this IServiceCollection services,
        string configuration,
        Action<VaultDatabaseOptions>? configureOptions = null,
        Action<VaultRedisConnectionOptions>? configureConnection = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentException.ThrowIfNullOrWhiteSpace(configuration);
        var parsed = ConfigurationOptions.Parse(configuration);
        var options = services.AddOptions<VaultDatabaseOptions>(VaultRedisConnection.OptionsName);
        if (configureOptions is not null)
        {
            options.Configure(configureOptions);
        }

        services.TryAddSingleton(sp =>
        {
            var provider = new VaultDatabaseCredentialProvider(
                sp.GetRequiredService<IOptionsMonitor<VaultDatabaseOptions>>().Get(VaultRedisConnection.OptionsName),
                null,
                sp.GetService<TimeProvider>(),
                sp.GetService<ILogger<VaultDatabaseCredentialProvider>>());
            try
            {
                var connection = new VaultRedisConnectionOptions();
                configureConnection?.Invoke(connection);
                return VaultRedisConnection.Create(parsed, provider, connection, sp.GetService<ILogger<VaultRedisConnection>>(), ownsProvider: true);
            }
            catch
            {
                provider.Dispose();
                throw;
            }
        });
        services.TryAddSingleton(sp => sp.GetRequiredService<VaultRedisConnection>().GetMultiplexer());
        return services;
    }
}
