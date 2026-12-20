using MasonLab.Vault.Database.Domain;
using MasonLab.Vault.Database.Infrastructure;
using MasonLab.Vault.Database.MongoDB.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace MasonLab.Vault.Database.MongoDB.EntityFrameworkCore.Tests.Integration;

// The MongoDB EF Core provider over VaultMongoClient, on MongoDB 8 and HashiCorp Vault's mongodb-database-plugin.
public sealed class EfMongoTests(MongoVaultFixture fixture) : IClassFixture<MongoVaultFixture>
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Contexts_on_a_static_role_write_and_read_and_a_new_scope_follows_a_rotation()
    {
        fixture.Require();
        var role = await fixture.CreateStaticRoleAsync("ef_static");
        await using var services = Services(role, VaultRoleKind.Static, o => o.StaticRecheckInterval = TimeSpan.FromSeconds(1))
            .AddDbContext<ProbeContext>((sp, o) => o.UseVaultMongoDB(sp.GetRequiredService<VaultMongoClient>(), MongoVaultFixture.AppDatabase))
            .BuildServiceProvider();
        var provider = services.GetRequiredService<VaultDatabaseCredentialProvider>();
        global::MongoDB.Driver.IMongoClient? before;
        await using (var scope = services.CreateAsyncScope())
        {
            var context = scope.ServiceProvider.GetRequiredService<ProbeContext>();
            context.Probes.Add(new ProbeContext.Probe { Name = "before" });
            await context.SaveChangesAsync(Cancel);
            before = context.Client;
        }

        var password = provider.Current!.Password;
        await fixture.RotateAsync(role);
        await Task.Delay(1200, Cancel);
        await provider.GetCredentialsAsync(Cancel);
        await Waits.ForAsync(() => provider.Current!.Password != password);

        await using (var scope = services.CreateAsyncScope())
        {
            var context = scope.ServiceProvider.GetRequiredService<ProbeContext>();
            Assert.NotSame(before, context.Client);
            context.Probes.Add(new ProbeContext.Probe { Name = "after" });
            await context.SaveChangesAsync(Cancel);
            Assert.Equal(2, await context.Probes.CountAsync(p => p.Name == "before" || p.Name == "after", Cancel));
        }
    }

    [Fact]
    public async Task A_scoped_context_factory_on_a_dynamic_role_moves_to_new_logins()
    {
        fixture.Require();
        await using var services = Services(MongoVaultFixture.DynamicRole, VaultRoleKind.Dynamic, o => o.RefreshRatio = 0.5)
            .AddDbContextFactory<ProbeContext>((sp, o) => o.UseVaultMongoDB(sp.GetRequiredService<VaultMongoClient>(), MongoVaultFixture.AppDatabase), ServiceLifetime.Scoped)
            .BuildServiceProvider();
        var provider = services.GetRequiredService<VaultDatabaseCredentialProvider>();
        var users = new List<string>();

        var until = DateTime.UtcNow.AddSeconds(16);
        while (DateTime.UtcNow < until)
        {
            await using var scope = services.CreateAsyncScope();
            await using var context = await scope.ServiceProvider.GetRequiredService<IDbContextFactory<ProbeContext>>().CreateDbContextAsync(Cancel);
            context.Probes.Add(new ProbeContext.Probe { Name = "dynamic" });
            await context.SaveChangesAsync(Cancel);
            users.Add(context.Client!.Settings.Credential.Username);
            await Task.Delay(250, Cancel);
        }

        var distinct = users.Distinct(StringComparer.Ordinal).ToList();
        Assert.True(distinct.Count >= 2, $"Expected a new login, saw {string.Join(", ", distinct)}");
        Assert.All(distinct, u => Assert.StartsWith("v-", u, StringComparison.Ordinal));
        Assert.Equal(provider.Current!.Username, users[^1]);
    }

    [Fact]
    public async Task A_rejected_password_is_recovered_by_running_the_unit_of_work_through_ExecuteAsync()
    {
        fixture.Require();
        var role = await fixture.CreateStaticRoleAsync("ef_reject");
        await using var services = Services(role, VaultRoleKind.Static, configureClient: o => o.ConfigureSettings = s => s.MaxConnectionLifeTime = TimeSpan.FromMilliseconds(1))
            .AddDbContext<ProbeContext>((sp, o) => o.UseVaultMongoDB(sp.GetRequiredService<VaultMongoClient>(), MongoVaultFixture.AppDatabase))
            .BuildServiceProvider();
        var holder = services.GetRequiredService<VaultMongoClient>();
        await using (var scope = services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<ProbeContext>().Probes.CountAsync(Cancel);
        }

        await fixture.RotateAsync(role);

        // The retry runs the whole unit of work again in a new scope, so its context is built over the fresh client.
        var count = await holder.ExecuteAsync(
            async (_, token) =>
            {
                await using var scope = services.CreateAsyncScope();
                return await scope.ServiceProvider.GetRequiredService<ProbeContext>().Probes.CountAsync(token);
            },
            Cancel);

        Assert.True(count >= 0);
    }

    private ServiceCollection Services(string role, VaultRoleKind kind, Action<Application.VaultDatabaseOptions>? configure = null, Action<VaultMongoClientOptions>? configureClient = null)
    {
        var services = new ServiceCollection();
        services.AddVaultMongoClient(
            fixture.ConnectionString,
            o =>
            {
                o.Address = fixture.VaultAddress;
                o.Token = VaultDatabaseFixture.RootToken;
                o.Role = role;
                o.RoleKind = kind;
                configure?.Invoke(o);
            },
            o =>
            {
                o.RetiredClientDrainTime = TimeSpan.FromSeconds(1);
                configureClient?.Invoke(o);
            });
        return services;
    }
}
