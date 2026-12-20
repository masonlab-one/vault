using System.Data.Common;
using System.Net;
using MasonLab.Vault.Database.Domain;
using MasonLab.Vault.Database.Infrastructure;
using MasonLab.Vault.Database.MySqlConnector;
using Microsoft.Extensions.DependencyInjection;
using MySqlConnector;

namespace MasonLab.Vault.Database.MySqlConnector.Tests.Unit;

public sealed class VaultMySqlConnectorTests
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Connections_carry_the_user_name_and_ask_for_the_password_at_open()
    {
        using var h = new Harness();
        h.Vault.On("GET " + Harness.StaticPath, FakeVault.StaticCreds("app_user", "pw-1", 300));
        await using var source = VaultMySqlDataSource.Create("Server=db;Database=app;User ID=old;Password=old", h.Provider);

        await using var connection = source.CreateConnection();

        Assert.DoesNotContain("old", source.ConnectionString, StringComparison.Ordinal);
        var settings = new MySqlConnectionStringBuilder(connection.ConnectionString);
        Assert.Equal("app_user", settings.UserID);
        Assert.Equal(string.Empty, settings.Password);
        Assert.NotNull(connection.ProvidePasswordCallback);
        Assert.Equal("pw-1", connection.ProvidePasswordCallback!(null!));
    }

    [Fact]
    public async Task A_rotated_static_password_keeps_the_pool_and_a_new_dynamic_login_gets_a_new_one()
    {
        using var h = new Harness(o =>
        {
            o.RoleKind = VaultRoleKind.Dynamic;
            o.RetiredPoolDrainTime = TimeSpan.FromSeconds(30);
        });
        h.Vault.On("GET " + Harness.DynamicPath, FakeVault.DynamicCreds("v-app-1", "pw-1", "database/creds/app/1", 300));
        h.Vault.On("PUT /v1/sys/leases/revoke", _ => new HttpResponseMessage(HttpStatusCode.NoContent));
        await using var source = VaultMySqlDataSource.Create("Server=db", h.Provider);
        var first = source.CreateConnection();

        h.Vault.On("GET " + Harness.DynamicPath, FakeVault.DynamicCreds("v-app-2", "pw-2", "database/creds/app/2", 300));
        h.Provider.Invalidate();
        var second = source.CreateConnection();

        Assert.Contains("v-app-1", first.ConnectionString, StringComparison.Ordinal);
        Assert.Contains("v-app-2", second.ConnectionString, StringComparison.Ordinal);
        Assert.Equal("pw-1", first.ProvidePasswordCallback!(null!));
        h.Clock.Advance(TimeSpan.FromSeconds(31));
        await Waits.ForAsync(() => h.Vault.Count("PUT /v1/sys/leases/revoke") == 1);
    }

    [Fact]
    public void UseVaultCredentials_sets_the_user_and_refuses_a_dynamic_role()
    {
        using var h = new Harness();
        h.Vault.On("GET " + Harness.StaticPath, FakeVault.StaticCreds("app_user", "pw-1", 300));
        var builder = new MySqlDataSourceBuilder("Server=db;Password=old");

        builder.UseVaultCredentials(h.Provider);

        Assert.Equal("app_user", builder.ConnectionStringBuilder.UserID);
        Assert.Equal(string.Empty, builder.ConnectionStringBuilder.Password);
        using var built = builder.Build();
        Assert.Throws<ArgumentOutOfRangeException>(() => new MySqlDataSourceBuilder("Server=db").UseVaultCredentials(h.Provider, TimeSpan.Zero));

        using var dynamic = new Harness(o => o.RoleKind = VaultRoleKind.Dynamic);
        Assert.Throws<NotSupportedException>(() => new MySqlDataSourceBuilder("Server=db").UseVaultCredentials(dynamic.Provider));
    }

    [Fact]
    public void The_hooks_name_MySqlConnectors_failure_and_registration_works()
    {
        Assert.Equal("User ID", VaultMySqlConnector.Hooks.UsernameKey);
        Assert.False(VaultMySqlConnector.IsAuthenticationFailure(new FakeLoginException()));
        using var connection = new MySqlConnection("Server=db;User ID=u;Password=p");
        VaultMySqlConnector.Hooks.ClearPool!(connection);

        using var services = new ServiceCollection()
            .AddVaultMySqlDataSource("Server=db", o =>
            {
                o.Address = new Uri("http://vault.test");
                o.Role = "app";
                o.Token = "t";
            })
            .BuildServiceProvider();

        Assert.Same(services.GetRequiredService<VaultMySqlDataSource>(), services.GetRequiredService<DbDataSource>());
    }
}
