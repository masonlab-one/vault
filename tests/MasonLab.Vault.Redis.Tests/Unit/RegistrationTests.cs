using MasonLab.Vault.Database.Application;
using MasonLab.Vault.Database.Domain;
using MasonLab.Vault.Database.Infrastructure;
using MasonLab.Vault.Redis;
using Microsoft.Extensions.DependencyInjection;
using StackExchange.Redis;

namespace MasonLab.Vault.Redis.Tests.Unit;

public sealed class RegistrationTests
{
    private static readonly Uri Vault = new("http://vault.test:8200");

    [Fact]
    public async Task The_holder_and_its_multiplexer_are_registered_over_a_provider_of_their_own()
    {
        var services = new ServiceCollection().AddVaultRedis(
            "redis.test:6379,ssl=true",
            o =>
            {
                o.Address = Vault;
                o.Token = "t";
                o.Role = "cache";
                o.RoleKind = VaultRoleKind.Dynamic;
            },
            o => o.RetiredLoginDrainTime = TimeSpan.FromSeconds(5));

        await using var provider = services.BuildServiceProvider();

        var holder = provider.GetRequiredService<VaultRedisConnection>();
        Assert.Same(holder, provider.GetRequiredService<VaultRedisConnection>());
        Assert.Equal(("database", "cache", VaultRoleKind.Dynamic), (holder.Provider.Options.Mount, holder.Provider.Options.Role, holder.Provider.Options.RoleKind));
        Assert.Equal(TimeSpan.FromSeconds(5), holder.Options.RetiredLoginDrainTime);
        Assert.True(holder.Configuration.Ssl);
        Assert.Single(services, d => d.ServiceType == typeof(IConnectionMultiplexer) && d.Lifetime == ServiceLifetime.Singleton);
        Assert.Null(provider.GetService<VaultDatabaseCredentialProvider>());
    }

    [Fact]
    public async Task Configuration_bound_before_the_call_is_used()
    {
        var services = new ServiceCollection()
            .Configure<VaultDatabaseOptions>(VaultRedisConnection.OptionsName, o =>
            {
                o.Address = Vault;
                o.Token = "t";
                o.Role = "cache";
                o.Mount = "stores/redis";
            })
            .AddVaultRedis("redis.test:6379");

        await using var provider = services.BuildServiceProvider();

        Assert.Equal("stores/redis", provider.GetRequiredService<VaultRedisConnection>().Provider.Options.Mount);
    }

    [Fact]
    public async Task A_database_login_and_a_Redis_user_are_registered_side_by_side()
    {
        var services = new ServiceCollection()
            .AddVaultDatabaseCredentials(o =>
            {
                o.Address = Vault;
                o.Token = "t";
                o.Role = "orders-db";
            })
            .AddVaultRedis("redis.test:6379", o =>
            {
                o.Address = Vault;
                o.Token = "t";
                o.Role = "orders-cache";
            })
            .AddVaultRedis("redis.test:6380");

        await using var provider = services.BuildServiceProvider();

        var database = provider.GetRequiredService<VaultDatabaseCredentialProvider>();
        var holder = provider.GetRequiredService<VaultRedisConnection>();
        Assert.NotSame(database, holder.Provider);
        Assert.Equal("orders-db", database.Options.Role);
        Assert.Equal("orders-cache", holder.Provider.Options.Role);
        Assert.Single(services, d => d.ServiceType == typeof(VaultRedisConnection));
        Assert.Single(services, d => d.ServiceType == typeof(IConnectionMultiplexer));
    }

    [Fact]
    public async Task A_configuration_the_holder_cannot_use_is_refused()
    {
        Assert.Throws<ArgumentException>(() => new ServiceCollection().AddVaultRedis(" "));
        Assert.ThrowsAny<ArgumentException>(() => new ServiceCollection().AddVaultRedis("redis.test:6379,notAnOption=1"));

        await using var provider = new ServiceCollection()
            .AddVaultRedis("sentinel.test:26379,serviceName=orders", o =>
            {
                o.Address = Vault;
                o.Token = "t";
                o.Role = "cache";
            })
            .BuildServiceProvider();
        Assert.Throws<ArgumentException>(() => provider.GetRequiredService<VaultRedisConnection>());
    }
}
