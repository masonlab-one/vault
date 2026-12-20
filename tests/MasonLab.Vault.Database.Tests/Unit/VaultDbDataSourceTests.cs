using System.Data.Common;
using System.Net;
using MasonLab.Vault.Database.Application;
using MasonLab.Vault.Database.Domain;
using MasonLab.Vault.Database.Infrastructure;

namespace MasonLab.Vault.Database.Tests.Unit;

public sealed class VaultDbDataSourceTests
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Opens_with_the_vaults_login_in_the_connection_string()
    {
        using var h = new Harness();
        h.Vault.On("GET " + Harness.StaticPath, FakeVault.StaticCreds("app_user", "pw-1", 300));
        var factory = new FakeDbFactory();
        await using var source = VaultDbDataSource.Create(factory, "Server=db;User ID=ignored;Password=ignored", h.Provider);

        await using var connection = await source.OpenConnectionAsync(Cancel);

        Assert.DoesNotContain("ignored", source.ConnectionString, StringComparison.Ordinal);
        var opened = new DbConnectionStringBuilder { ConnectionString = Assert.Single(factory.Opened) };
        Assert.Equal("app_user", opened["User ID"]);
        Assert.Equal("pw-1", opened["Password"]);
        Assert.Contains("pw-1", source.GetConnectionString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_rejected_login_is_read_again_and_the_open_retried_once()
    {
        using var h = new Harness();
        h.Vault.On("GET " + Harness.StaticPath, FakeVault.StaticCreds("app_user", "pw-1", 300));
        var factory = new FakeDbFactory { Accept = (_, password) => password == "pw-2" };
        await using var source = VaultDbDataSource.Create(factory, "Server=db", h.Provider);
        await h.Provider.GetCredentialsAsync(Cancel);
        h.Vault.On("GET " + Harness.StaticPath, FakeVault.StaticCreds("app_user", "pw-2", 300));

        await using var connection = await source.OpenConnectionAsync(Cancel);
        using var sync = source.OpenConnection();

        Assert.Equal("pw-2", h.Provider.Current!.Password);
        Assert.Equal(2, h.Vault.Count("GET " + Harness.StaticPath));
    }

    [Fact]
    public async Task A_login_rejected_again_after_the_retry_throws()
    {
        using var h = new Harness();
        h.Vault.On("GET " + Harness.StaticPath, FakeVault.StaticCreds("app_user", "pw-1", 300));
        var factory = new FakeDbFactory { Accept = (_, _) => false };
        await using var source = VaultDbDataSource.Create(factory, "Server=db", h.Provider);

        await Assert.ThrowsAsync<FakeLoginException>(async () => await source.OpenConnectionAsync(Cancel));
        Assert.Equal(2, h.Vault.Count("GET " + Harness.StaticPath));
    }

    [Fact]
    public async Task Other_failures_are_not_retried()
    {
        using var h = new Harness();
        h.Vault.On("GET " + Harness.StaticPath, FakeVault.StaticCreds("app_user", "pw-1", 300));
        var factory = new FakeDbFactory { Accept = (_, _) => false };
        await using var source = VaultDbDataSource.Create(factory, "Server=db", h.Provider, DbDriverHooks.Default with { IsAuthenticationFailure = _ => false });

        await Assert.ThrowsAsync<FakeLoginException>(async () => await source.OpenConnectionAsync(Cancel));
        Assert.Equal(1, h.Vault.Count("GET " + Harness.StaticPath));
    }

    [Fact]
    public async Task A_new_password_gets_a_new_pool_and_the_old_one_is_cleared_after_the_drain_time()
    {
        using var h = new Harness(o => o.RetiredPoolDrainTime = TimeSpan.FromSeconds(30));
        h.Vault.On("GET " + Harness.StaticPath, FakeVault.StaticCreds("app_user", "pw-1", 300));
        var factory = new FakeDbFactory();
        await using var source = VaultDbDataSource.Create(factory, "Server=db", h.Provider, DbDriverHooks.Default with { ClearPool = factory.ClearPool });
        (await source.OpenConnectionAsync(Cancel)).Dispose();

        h.Vault.On("GET " + Harness.StaticPath, FakeVault.StaticCreds("app_user", "pw-2", 300));
        h.Provider.Invalidate();
        (await source.OpenConnectionAsync(Cancel)).Dispose();

        Assert.Empty(factory.Cleared);
        Assert.Contains(h.Logs, l => l.Message.Contains("The password of the database login app_user changed", StringComparison.Ordinal));
        h.Clock.Advance(TimeSpan.FromSeconds(31));
        await Waits.ForAsync(() => !factory.Cleared.IsEmpty);
        Assert.Contains("pw-1", Assert.Single(factory.Cleared), StringComparison.Ordinal);
        Assert.Equal(0, h.Vault.Count("PUT /v1/sys/leases/revoke"));
    }

    [Fact]
    public async Task A_dynamic_login_is_replaced_its_pool_cleared_and_its_lease_revoked()
    {
        using var h = new Harness(o =>
        {
            o.RoleKind = VaultRoleKind.Dynamic;
            o.RetiredPoolDrainTime = TimeSpan.FromSeconds(10);
        });
        h.Vault.On("GET " + Harness.DynamicPath, FakeVault.DynamicCreds("v-app-1", "pw-1", "database/creds/app/1", 300));
        h.Vault.On("PUT /v1/sys/leases/revoke", _ => new HttpResponseMessage(HttpStatusCode.NoContent));
        var factory = new FakeDbFactory();
        await using var source = VaultDbDataSource.Create(factory, "Server=db", h.Provider, DbDriverHooks.Default with { ClearPool = factory.ClearPool });
        (await source.OpenConnectionAsync(Cancel)).Dispose();

        h.Vault.On("GET " + Harness.DynamicPath, FakeVault.DynamicCreds("v-app-2", "pw-2", "database/creds/app/2", 300));
        h.Provider.Invalidate();
        (await source.OpenConnectionAsync(Cancel)).Dispose();
        h.Clock.Advance(TimeSpan.FromSeconds(11));

        await Waits.ForAsync(() => h.Vault.Count("PUT /v1/sys/leases/revoke") == 1);
        Assert.Contains("v-app-1", Assert.Single(factory.Cleared), StringComparison.Ordinal);
        Assert.Contains("database/creds/app/1", h.Vault.Requests.Single(r => r.Route == "PUT /v1/sys/leases/revoke").Body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Disposing_asynchronously_revokes_the_current_dynamic_lease()
    {
        using var h = new Harness(o => o.RoleKind = VaultRoleKind.Dynamic);
        h.Vault.On("GET " + Harness.DynamicPath, FakeVault.DynamicCreds("v-app-1", "pw-1", "database/creds/app/1", 300));
        h.Vault.On("PUT /v1/sys/leases/revoke", _ => new HttpResponseMessage(HttpStatusCode.NoContent));
        var source = VaultDbDataSource.Create(new FakeDbFactory(), "Server=db", h.Provider);
        (await source.OpenConnectionAsync(Cancel)).Dispose();

        await source.DisposeAsync();

        Assert.Equal(1, h.Vault.Count("PUT /v1/sys/leases/revoke"));
        Assert.Throws<ObjectDisposedException>(() => source.OpenConnection());
    }
}
