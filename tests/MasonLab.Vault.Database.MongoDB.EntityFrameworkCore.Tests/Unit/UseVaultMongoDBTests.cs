using MasonLab.Vault.Database.MongoDB.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection;

namespace MasonLab.Vault.Database.MongoDB.EntityFrameworkCore.Tests.Unit;

// Contexts over a fake vault: nothing reaches a MongoDB server, the tests look at which client each context was given and
// how many EF Core internal service providers that takes.
public sealed class UseVaultMongoDBTests
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Each_new_context_gets_the_current_client_and_rotations_share_one_internal_service_provider()
    {
        using var h = new Harness();
        await using var holder = VaultMongoClient.Create("mongodb://localhost:1/", h.Provider, null);
        var clients = new HashSet<object>(ReferenceEqualityComparer.Instance);
        var internalProviders = new HashSet<object>(ReferenceEqualityComparer.Instance);

        // Past twenty, a new internal service provider per client would fail with ManyServiceProvidersCreatedWarning.
        for (var i = 0; i < 25; i++)
        {
            h.Vault.On("GET " + Harness.StaticPath, FakeVault.StaticCreds("app_user", $"pw-{i}", 300));
            h.Clock.Advance(TimeSpan.FromSeconds(6));
            Assert.True(h.Provider.Invalidate() || i == 0);
            var current = await holder.GetClientAsync(Cancel);
            await using var context = new ProbeContext(new DbContextOptionsBuilder<ProbeContext>().UseVaultMongoDB(holder, "app").Options);

            _ = context.Model;
            Assert.Same(current, context.Client);
            clients.Add(context.Client!);
            internalProviders.Add(context.GetService<IServiceProvider>().GetRequiredService<IServiceScopeFactory>());
        }

        Assert.Equal(25, clients.Count);
        Assert.Single(internalProviders);
    }

    [Fact]
    public async Task An_internal_service_provider_set_by_the_app_is_kept()
    {
        using var h = new Harness();
        h.Vault.On("GET " + Harness.StaticPath, FakeVault.StaticCreds("app_user", "pw-1", 300));
        await using var holder = VaultMongoClient.Create("mongodb://localhost:1/", h.Provider, null);
        await using var own = new ServiceCollection().AddEntityFrameworkMongoDB().BuildServiceProvider();

        var options = new DbContextOptionsBuilder<ProbeContext>().UseInternalServiceProvider(own).UseVaultMongoDB(holder, "app").Options;

        Assert.Same(own, options.FindExtension<Microsoft.EntityFrameworkCore.Infrastructure.CoreOptionsExtension>()!.InternalServiceProvider);
        Assert.Same(holder.Current, options.FindExtension<MongoOptionsExtension>()!.MongoClient);
    }
}
