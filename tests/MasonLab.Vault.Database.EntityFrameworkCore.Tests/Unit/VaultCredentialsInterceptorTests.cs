using System.Data;
using System.Data.Common;
using System.Net;
using MasonLab.Vault.Database.Application;
using MasonLab.Vault.Database.Domain;
using MasonLab.Vault.Database.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace MasonLab.Vault.Database.EntityFrameworkCore.Tests.Unit;

public sealed class VaultCredentialsInterceptorTests
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Writes_the_login_into_the_connection_and_opens_it_itself()
    {
        using var h = StaticHarness("pw-1");
        var factory = new FakeDbFactory();
        var interceptor = new VaultCredentialsInterceptor(h.Provider);
        using var connection = Connection(factory);

        var result = interceptor.ConnectionOpening(connection, null!, default);

        Assert.True(result.IsSuppressed);
        Assert.Equal(ConnectionState.Open, connection.State);
        var opened = new DbConnectionStringBuilder { ConnectionString = Assert.Single(factory.Opened) };
        Assert.Equal("app_user", opened["User ID"]);
        Assert.Equal("pw-1", opened["Password"]);
        Assert.Equal("db", opened["Server"]);
        await interceptor.DisposeAsync();
    }

    [Fact]
    public async Task A_rejected_login_is_read_again_and_the_open_retried_once()
    {
        using var h = StaticHarness("pw-1");
        var factory = new FakeDbFactory { Accept = (_, password) => password == "pw-2" };
        var interceptor = new VaultCredentialsInterceptor(h.Provider);
        await h.Provider.GetCredentialsAsync(Cancel);
        h.Vault.On("GET " + Harness.StaticPath, FakeVault.StaticCreds("app_user", "pw-2", 300));
        await using var connection = Connection(factory);

        var result = await interceptor.ConnectionOpeningAsync(connection, null!, default, Cancel);

        Assert.True(result.IsSuppressed);
        Assert.Equal(ConnectionState.Open, connection.State);
        Assert.Equal("pw-2", h.Provider.Current!.Password);
    }

    [Fact]
    public void A_login_rejected_again_throws_and_other_failures_are_not_retried()
    {
        using var h = StaticHarness("pw-1");
        var factory = new FakeDbFactory { Accept = (_, _) => false };
        using var connection = Connection(factory);

        Assert.Throws<FakeLoginException>(() => new VaultCredentialsInterceptor(h.Provider).ConnectionOpening(connection, null!, default));
        Assert.Equal(2, h.Vault.Count("GET " + Harness.StaticPath));

        var noRetry = new VaultCredentialsInterceptor(h.Provider, DbDriverHooks.Default with { IsAuthenticationFailure = _ => false });
        Assert.Throws<FakeLoginException>(() => noRetry.ConnectionOpening(connection, null!, default));
        Assert.Equal(2, h.Vault.Count("GET " + Harness.StaticPath));
    }

    [Fact]
    public void A_suppressed_result_or_an_open_connection_is_left_alone()
    {
        using var h = StaticHarness("pw-1");
        var factory = new FakeDbFactory();
        var interceptor = new VaultCredentialsInterceptor(h.Provider);
        using var connection = Connection(factory);

        var suppressed = interceptor.ConnectionOpening(connection, null!, InterceptionResult.Suppress());
        connection.Open();
        var open = interceptor.ConnectionOpening(connection, null!, default);

        Assert.True(suppressed.IsSuppressed);
        Assert.False(open.IsSuppressed);
        Assert.Equal(0, h.Vault.Count("GET " + Harness.StaticPath));
    }

    [Fact]
    public async Task A_replaced_dynamic_login_has_its_pool_cleared_and_lease_revoked_after_the_drain_time()
    {
        using var h = new Harness(o =>
        {
            o.RoleKind = VaultRoleKind.Dynamic;
            o.RetiredPoolDrainTime = TimeSpan.FromSeconds(10);
        });
        h.Vault.On("GET " + Harness.DynamicPath, FakeVault.DynamicCreds("v-app-1", "pw-1", "database/creds/app/1", 300));
        h.Vault.On("PUT /v1/sys/leases/revoke", _ => new HttpResponseMessage(HttpStatusCode.NoContent));
        var factory = new FakeDbFactory();
        await using var interceptor = new VaultCredentialsInterceptor(h.Provider, DbDriverHooks.Default with { ClearPool = factory.ClearPool });
        using (var first = Connection(factory))
        {
            interceptor.ConnectionOpening(first, null!, default);
        }

        h.Vault.On("GET " + Harness.DynamicPath, FakeVault.DynamicCreds("v-app-2", "pw-2", "database/creds/app/2", 300));
        h.Provider.Invalidate();
        using (var second = Connection(factory))
        {
            interceptor.ConnectionOpening(second, null!, default);
        }

        Assert.Empty(factory.Cleared);
        h.Clock.Advance(TimeSpan.FromSeconds(11));
        await Waits.ForAsync(() => h.Vault.Count("PUT /v1/sys/leases/revoke") == 1);
        Assert.Contains("v-app-1", Assert.Single(factory.Cleared), StringComparison.Ordinal);
    }

    [Fact]
    public void UseVaultCredentials_shares_one_interceptor_per_provider_and_hooks()
    {
        using var h = StaticHarness("pw-1");
        var other = DbDriverHooks.Default with { PasswordKey = "pwd" };

        var first = new DbContextOptionsBuilder().UseVaultCredentials(h.Provider).Options;
        var second = new DbContextOptionsBuilder().UseVaultCredentials(h.Provider, DbDriverHooks.Default).Options;

        Assert.Same(Interceptor(first), Interceptor(second));
        Assert.Same(VaultCredentialsInterceptor.For(h.Provider), Interceptor(first));
        Assert.NotSame(VaultCredentialsInterceptor.For(h.Provider), VaultCredentialsInterceptor.For(h.Provider, other));
        Assert.Same(other, VaultCredentialsInterceptor.For(h.Provider, other).Hooks);
    }

    private static VaultCredentialsInterceptor Interceptor(DbContextOptions options) =>
        Assert.Single(options.FindExtension<Microsoft.EntityFrameworkCore.Infrastructure.CoreOptionsExtension>()!.Interceptors!.OfType<VaultCredentialsInterceptor>());

    private static Harness StaticHarness(string password)
    {
        var h = new Harness();
        h.Vault.On("GET " + Harness.StaticPath, FakeVault.StaticCreds("app_user", password, 300));
        return h;
    }

    private static DbConnection Connection(FakeDbFactory factory)
    {
        var connection = factory.CreateConnection();
        connection.ConnectionString = "Server=db";
        return connection;
    }
}
