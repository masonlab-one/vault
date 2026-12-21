using MasonLab.Vault.Database.Application;
using MasonLab.Vault.Database.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using MongoDB.Driver;

namespace MasonLab.Vault.Database.MongoDB;

/// <summary>Registers a vault-backed MongoDB client holder with Microsoft.Extensions.DependencyInjection.</summary>
public static class VaultMongoServiceCollectionExtensions
{
    /// <summary>
    /// Registers, as singletons, a <see cref="VaultDatabaseCredentialProvider"/> (from <see cref="VaultDatabaseOptions"/>,
    /// the container's <see cref="TimeProvider"/> when there is one, and logging) and a <see cref="VaultMongoClient"/>.
    /// When the connection string names a database, <see cref="IMongoDatabase"/> is registered too, as transient, so each
    /// resolution comes from the current login's client. <see cref="IMongoClient"/> is deliberately not registered: the
    /// container would dispose the shared client at the end of a scope, and a singleton would never follow a rotation.
    /// Resolve <see cref="VaultMongoClient"/> and read <see cref="VaultMongoClient.Current"/> per operation instead.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="connectionString">
    /// A <c>mongodb://</c> or <c>mongodb+srv://</c> connection string without a user name or password; the login comes
    /// from the vault.
    /// </param>
    /// <param name="configureOptions">
    /// Sets the vault options; null leaves them to other configuration, such as
    /// <c>services.Configure&lt;VaultDatabaseOptions&gt;(configuration.GetSection("VaultDatabase"))</c>.
    /// </param>
    /// <param name="configureClient">
    /// Sets how clients are built and retired, and <see cref="VaultMongoClientOptions.KeepLoginFresh"/>; null uses the
    /// defaults. Failed background reads are logged by <c>ILogger&lt;VaultMongoClient&gt;</c> when logging is registered.
    /// </param>
    /// <returns>The service collection.</returns>
    public static IServiceCollection AddVaultMongoClient(
        this IServiceCollection services,
        string connectionString,
        Action<VaultDatabaseOptions>? configureOptions = null,
        Action<VaultMongoClientOptions>? configureClient = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        var databaseName = new MongoUrl(connectionString).DatabaseName;
        services.AddVaultDatabaseCredentials(configureOptions);
        services.TryAddSingleton(sp =>
        {
            var options = new VaultMongoClientOptions();
            configureClient?.Invoke(options);
            return VaultMongoClient.Create(
                connectionString,
                sp.GetRequiredService<VaultDatabaseCredentialProvider>(),
                options,
                sp.GetService<ILogger<VaultMongoClient>>());
        });
        if (databaseName is not null)
        {
            services.TryAddTransient(sp => sp.GetRequiredService<VaultMongoClient>().GetDatabase(databaseName));
        }

        return services;
    }
}
