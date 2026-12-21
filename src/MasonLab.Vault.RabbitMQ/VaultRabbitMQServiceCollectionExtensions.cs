using MasonLab.Vault.Database.Application;
using MasonLab.Vault.Database.Domain;
using MasonLab.Vault.Database.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using RabbitMQ.Client;

namespace MasonLab.Vault.RabbitMQ;

/// <summary>Registers a vault-backed RabbitMQ connection holder with Microsoft.Extensions.DependencyInjection.</summary>
public static class VaultRabbitMQServiceCollectionExtensions
{
    private static readonly Action<VaultDatabaseOptions> Defaults = options =>
    {
        options.Mount = VaultRabbitMQConnection.DefaultMount;
        options.RoleKind = VaultRoleKind.Dynamic;
    };

    /// <summary>
    /// Registers a <see cref="VaultRabbitMQConnection"/> singleton over its own vault credential provider, built from the
    /// <see cref="VaultDatabaseOptions"/> named <see cref="VaultRabbitMQConnection.OptionsName"/> (mount
    /// <c>rabbitmq</c> and a dynamic role unless configured otherwise), the container's <see cref="TimeProvider"/> when
    /// there is one, and logging. The named options keep it apart from a database login registered with the other
    /// packages. <see cref="IConnection"/> is deliberately not registered: a singleton would never follow a new user,
    /// and the container would dispose it. Resolve <see cref="VaultRabbitMQConnection"/> and call
    /// <see cref="VaultRabbitMQConnection.GetConnectionAsync"/> per unit of work, or set up consumers in
    /// <see cref="VaultRabbitMQConnectionOptions.ConnectionOpened"/>. The container's disposal closes the connections and
    /// revokes their leases.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="connectionString">
    /// An <c>amqp://</c> or <c>amqps://</c> URI (host, port, virtual host) without a user name or password; the user
    /// comes from the vault.
    /// </param>
    /// <param name="configureOptions">
    /// Sets the vault options; null leaves them to other configuration, such as
    /// <c>services.Configure&lt;VaultDatabaseOptions&gt;(VaultRabbitMQConnection.OptionsName, configuration.GetSection("VaultRabbitMQ"))</c>.
    /// </param>
    /// <param name="configureConnection">Sets how connections are opened and retired; null uses the defaults.</param>
    /// <returns>The service collection.</returns>
    public static IServiceCollection AddVaultRabbitMQ(
        this IServiceCollection services,
        string connectionString,
        Action<VaultDatabaseOptions>? configureOptions = null,
        Action<VaultRabbitMQConnectionOptions>? configureConnection = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        var uri = new Uri(connectionString);

        // The defaults go first, so configuration bound before this call is applied over them, not replaced by them.
        if (!services.Any(d => d.ImplementationInstance is ConfigureNamedOptions<VaultDatabaseOptions> { Action: var action } && action == Defaults))
        {
            services.Insert(0, ServiceDescriptor.Singleton<IConfigureOptions<VaultDatabaseOptions>>(
                new ConfigureNamedOptions<VaultDatabaseOptions>(VaultRabbitMQConnection.OptionsName, Defaults)));
        }

        var options = services.AddOptions<VaultDatabaseOptions>(VaultRabbitMQConnection.OptionsName);
        if (configureOptions is not null)
        {
            options.Configure(configureOptions);
        }

        services.TryAddSingleton(sp =>
        {
            var provider = new VaultDatabaseCredentialProvider(
                sp.GetRequiredService<IOptionsMonitor<VaultDatabaseOptions>>().Get(VaultRabbitMQConnection.OptionsName),
                null,
                sp.GetService<TimeProvider>(),
                sp.GetService<ILogger<VaultDatabaseCredentialProvider>>());
            try
            {
                var connection = new VaultRabbitMQConnectionOptions();
                configureConnection?.Invoke(connection);
                return VaultRabbitMQConnection.Create(
                    new ConnectionFactory { Uri = uri },
                    provider,
                    connection,
                    sp.GetService<ILogger<VaultRabbitMQConnection>>(),
                    ownsProvider: true);
            }
            catch
            {
                provider.Dispose();
                throw;
            }
        });
        return services;
    }
}
