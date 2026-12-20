using System.Data.Common;
using MasonLab.Vault.Database.Domain;
using MasonLab.Vault.Database.Infrastructure;
using MasonLab.Vault.Database.Npgsql;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace MasonLab.Vault.Database.Npgsql.Tests.Integration;

// The shared scenarios plus the Npgsql-only paths on real PostgreSQL and a real vault: the registered NpgsqlDataSource, a plain NpgsqlDataSourceBuilder
// recovering through Npgsql's own connect span, and AppRole with EF Core over the data source.
public sealed class VaultNpgsqlIntegrationTests(PostgresVaultFixture fixture)
    : ProviderScenarios<PostgresVaultFixture>(fixture), IClassFixture<PostgresVaultFixture>
{
    protected override DbDataSource CreateDataSource(string connectionString, VaultDatabaseCredentialProvider provider) =>
        VaultNpgsqlDataSource.Create(connectionString, provider);

    [Fact]
    public async Task A_static_role_connects_through_the_registered_NpgsqlDataSource()
    {
        Fixture.Require();
        var role = await Fixture.CreateStaticRoleAsync("static_di");
        await using var services = new ServiceCollection()
            .AddLogging()
            .AddVaultNpgsqlDataSource(Fixture.ConnectionString, o =>
            {
                o.Address = Fixture.VaultAddress;
                o.Token = VaultDatabaseFixture.RootToken;
                o.Role = role;
            })
            .BuildServiceProvider();

        var source = services.GetRequiredService<NpgsqlDataSource>();

        Assert.Equal(role, await Fixture.CurrentUserAsync(source));
        Assert.Same(source, services.GetRequiredService<VaultNpgsqlDataSource>().Current);
    }

    [Fact]
    public async Task A_plain_NpgsqlDataSource_recovers_on_the_next_open_after_a_rejection()
    {
        Fixture.Require();
        var role = await Fixture.CreateStaticRoleAsync("static_plain");
        using var provider = Fixture.NewProvider(role);
        await using var source = new NpgsqlDataSourceBuilder(Fixture.Unpooled).UseVaultCredentials(provider).Build();
        Assert.Equal(role, await Fixture.CurrentUserAsync(source));

        await Fixture.RotateAsync(role);

        // No retry here: the first open fails, Npgsql's connect span invalidates the login, and the next open works.
        var rejected = await Assert.ThrowsAsync<PostgresException>(() => Fixture.CurrentUserAsync(source));
        Assert.Equal(PostgresErrorCodes.InvalidPassword, rejected.SqlState);
        Assert.Equal(role, await Fixture.CurrentUserAsync(source));
    }

    [Fact]
    public async Task AppRole_and_EF_Core_work_end_to_end_on_a_dynamic_role()
    {
        Fixture.Require();
        await using var services = new ServiceCollection()
            .AddLogging()
            .AddVaultNpgsqlDataSource(Fixture.ConnectionString, o =>
            {
                o.Address = Fixture.VaultAddress;
                o.Role = VaultDatabaseFixture.DynamicRole;
                o.RoleKind = VaultRoleKind.Dynamic;
                o.AuthMethod = VaultAuthMethod.AppRole;
                o.RoleId = Fixture.AppRoleId;
                o.SecretId = Fixture.AppSecretId;
            })
            .AddDbContext<ProbeContext>((sp, o) => o.UseNpgsql(sp.GetRequiredService<VaultNpgsqlDataSource>()))
            .BuildServiceProvider();
        await using var scope = services.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<ProbeContext>();

        var user = await context.Database.SqlQueryRaw<string>("SELECT current_user::text AS \"Value\"").SingleAsync(Cancel);

        Assert.StartsWith("v-", user, StringComparison.Ordinal);
    }

    public sealed class ProbeContext(DbContextOptions<ProbeContext> options) : DbContext(options);
}
