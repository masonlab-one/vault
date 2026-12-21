using MasonLab.Vault.Database.Application;
using MasonLab.Vault.Database.Domain;
using MasonLab.Vault.Database.Infrastructure;
using MasonLab.Vault.RabbitMQ;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using RabbitMQ.Client;

namespace MasonLab.Vault.RabbitMQ.Tests.Unit;

public sealed class RegistrationTests
{
    private static readonly Uri Vault = new("http://vault.test:8200");

    [Fact]
    public async Task The_holder_is_registered_with_a_dynamic_role_on_the_rabbitmq_mount_but_not_a_fixed_connection()
    {
        var services = new ServiceCollection().AddVaultRabbitMQ(
            "amqp://localhost:1/orders",
            o =>
            {
                o.Address = Vault;
                o.Token = "t";
                o.Role = "app";
            },
            o => o.RetiredConnectionDrainTime = TimeSpan.FromSeconds(5));

        await using var provider = services.BuildServiceProvider();

        var holder = provider.GetRequiredService<VaultRabbitMQConnection>();
        Assert.Same(holder, provider.GetRequiredService<VaultRabbitMQConnection>());
        Assert.Equal("rabbitmq", holder.Provider.Options.Mount);
        Assert.Equal(VaultRoleKind.Dynamic, holder.Provider.Options.RoleKind);
        Assert.Equal(TimeSpan.FromSeconds(5), holder.Options.RetiredConnectionDrainTime);
        Assert.Null(provider.GetService<IConnection>());
        Assert.Null(provider.GetService<VaultDatabaseCredentialProvider>());
    }

    [Fact]
    public async Task Configuration_bound_before_the_call_is_applied_over_the_defaults()
    {
        var services = new ServiceCollection()
            .Configure<VaultDatabaseOptions>(VaultRabbitMQConnection.OptionsName, o =>
            {
                o.Address = Vault;
                o.Token = "t";
                o.Role = "app";
                o.Mount = "brokers/rabbitmq";
            })
            .AddVaultRabbitMQ("amqp://localhost:1/");

        await using var provider = services.BuildServiceProvider();

        Assert.Equal("brokers/rabbitmq", provider.GetRequiredService<VaultRabbitMQConnection>().Provider.Options.Mount);
    }

    [Fact]
    public async Task A_database_login_and_a_RabbitMQ_user_are_registered_side_by_side()
    {
        var services = new ServiceCollection()
            .AddVaultDatabaseCredentials(o =>
            {
                o.Address = Vault;
                o.Token = "t";
                o.Role = "orders-db";
            })
            .AddVaultRabbitMQ("amqp://localhost:1/", o =>
            {
                o.Address = Vault;
                o.Token = "t";
                o.Role = "orders-bus";
            })
            .AddVaultRabbitMQ("amqp://localhost:2/");

        await using var provider = services.BuildServiceProvider();

        var database = provider.GetRequiredService<VaultDatabaseCredentialProvider>();
        var bus = provider.GetRequiredService<VaultRabbitMQConnection>().Provider;
        Assert.NotSame(database, bus);
        Assert.Equal(("database", "orders-db", VaultRoleKind.Static), (database.Options.Mount, database.Options.Role, database.Options.RoleKind));
        Assert.Equal(("rabbitmq", "orders-bus", VaultRoleKind.Dynamic), (bus.Options.Mount, bus.Options.Role, bus.Options.RoleKind));
        Assert.Single(services, d => d.ServiceType == typeof(VaultRabbitMQConnection));
        // The defaults once, and the one configuration given.
        Assert.Equal(2, services.Count(d => d.ImplementationInstance is ConfigureNamedOptions<VaultDatabaseOptions> { Name: VaultRabbitMQConnection.OptionsName }));
    }
}
