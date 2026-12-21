using MasonLab.Vault.Database.Infrastructure;
using MasonLab.Vault.Database.MongoDB;
using Microsoft.Extensions.DependencyInjection;
using MongoDB.Driver;

namespace MasonLab.Vault.Database.MongoDB.Tests.Unit;

public sealed class RegistrationTests
{
    [Fact]
    public void The_holder_and_the_named_database_are_registered_but_not_a_fixed_client()
    {
        var services = new ServiceCollection().AddVaultMongoClient(
            "mongodb://localhost:1/orders",
            o =>
            {
                o.Address = new Uri("http://vault.test:8200");
                o.Token = "t";
                o.Role = "app";
            },
            o =>
            {
                o.RetiredClientDrainTime = TimeSpan.FromSeconds(5);
                o.KeepLoginFresh = true;
            });

        using var provider = services.BuildServiceProvider();

        var holder = provider.GetRequiredService<VaultMongoClient>();
        Assert.Same(holder, provider.GetRequiredService<VaultMongoClient>());
        Assert.Same(provider.GetRequiredService<VaultDatabaseCredentialProvider>(), holder.Provider);
        Assert.Equal(TimeSpan.FromSeconds(5), holder.Options.RetiredClientDrainTime);
        Assert.True(holder.Options.KeepLoginFresh);
        Assert.Null(provider.GetService<IMongoClient>());
        var database = Assert.Single(services, d => d.ServiceType == typeof(IMongoDatabase));
        Assert.Equal(ServiceLifetime.Transient, database.Lifetime);
    }

    [Fact]
    public void Without_a_database_in_the_connection_string_no_database_is_registered()
    {
        var services = new ServiceCollection().AddVaultMongoClient("mongodb://localhost:1");

        Assert.DoesNotContain(services, d => d.ServiceType == typeof(IMongoDatabase));
        Assert.Contains(services, d => d.ServiceType == typeof(VaultMongoClient));
    }

    [Fact]
    public async Task A_database_resolved_in_a_scope_is_read_from_the_current_client_and_the_scope_does_not_dispose_it()
    {
        using var h = new Harness();
        h.Vault.On("GET " + Harness.StaticPath, FakeVault.StaticCreds("app_user", "pw-1", 300));
        await using var holder = VaultMongoClient.Create("mongodb://localhost:1/orders", h.Provider, null);
        var services = new ServiceCollection().AddSingleton(holder).AddVaultMongoClient("mongodb://localhost:1/orders");
        await using var provider = services.BuildServiceProvider();

        await using (var scope = provider.CreateAsyncScope())
        {
            var database = scope.ServiceProvider.GetRequiredService<IMongoDatabase>();
            Assert.Equal("orders", database.DatabaseNamespace.DatabaseName);
            Assert.Same(holder.Current, database.Client);
        }

        _ = holder.Current.GetDatabase("orders");
    }
}
