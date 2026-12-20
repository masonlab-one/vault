using System.Net;

namespace MasonLab.Vault.Database.Tests.Unit;

public sealed class DynamicRoleTests
{
    private const string Renew = "PUT /v1/sys/leases/renew";

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Issues_a_login_and_refreshes_at_the_ratio_of_its_lease()
    {
        using var h = DynamicHarness();
        h.Vault.On("GET " + Harness.DynamicPath, FakeVault.DynamicCreds("v-app-1", "pw-1", "database/creds/app/1", 300));

        var login = await h.Provider.GetCredentialsAsync(Cancel);

        Assert.Equal("v-app-1", login.Username);
        Assert.Equal("database/creds/app/1", login.LeaseId);
        Assert.True(login.Renewable);
        Assert.Equal(h.Clock.GetUtcNow() + TimeSpan.FromSeconds(200), login.RefreshAt);
        Assert.Equal(h.Clock.GetUtcNow() + TimeSpan.FromSeconds(300), login.ExpiresAt);
        Assert.Contains(h.Logs, l => l.Message.Contains("issued the database login v-app-1", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Renews_the_lease_and_keeps_the_login()
    {
        using var h = DynamicHarness();
        h.Vault.On("GET " + Harness.DynamicPath, FakeVault.DynamicCreds("v-app-1", "pw-1", "database/creds/app/1", 300));
        h.Vault.On(Renew, FakeVault.Lease("database/creds/app/1", 300));
        await h.Provider.GetCredentialsAsync(Cancel);

        h.Clock.Advance(TimeSpan.FromSeconds(201));
        await h.Provider.GetCredentialsAsync(Cancel);
        var renewed = await h.SettleAsync(c => c!.IssuedAt == h.Clock.GetUtcNow());

        Assert.Equal("v-app-1", renewed.Username);
        Assert.Equal(h.Clock.GetUtcNow() + TimeSpan.FromSeconds(300), renewed.ExpiresAt);
        Assert.Equal(1, h.Vault.Count("GET " + Harness.DynamicPath));
        var renewal = Assert.Single(h.Vault.Requests, r => r.Route == Renew);
        Assert.Contains("\"lease_id\":\"database/creds/app/1\"", renewal.Body, StringComparison.Ordinal);
        Assert.Contains("\"increment\":300", renewal.Body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Issues_a_new_login_when_the_max_ttl_caps_the_renewal()
    {
        using var h = DynamicHarness();
        h.Vault.On("GET " + Harness.DynamicPath, FakeVault.DynamicCreds("v-app-1", "pw-1", "database/creds/app/1", 300));
        h.Vault.On(Renew, FakeVault.Lease("database/creds/app/1", 40));
        await h.Provider.GetCredentialsAsync(Cancel);
        h.Vault.On("GET " + Harness.DynamicPath, FakeVault.DynamicCreds("v-app-2", "pw-2", "database/creds/app/2", 300));

        h.Clock.Advance(TimeSpan.FromSeconds(201));
        Assert.Equal("v-app-1", (await h.Provider.GetCredentialsAsync(Cancel)).Username);
        var next = await h.SettleAsync(c => c!.Username == "v-app-2");

        Assert.Equal("database/creds/app/2", next.LeaseId);
        Assert.Contains(h.Logs, l => l.Message.Contains("reached its maximum TTL", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Issues_a_new_login_when_renewal_is_refused()
    {
        using var h = DynamicHarness();
        h.Vault.On("GET " + Harness.DynamicPath, FakeVault.DynamicCreds("v-app-1", "pw-1", "database/creds/app/1", 300));
        h.Vault.On(Renew, """{"errors":["lease not found"]}""", HttpStatusCode.BadRequest);
        await h.Provider.GetCredentialsAsync(Cancel);
        h.Vault.On("GET " + Harness.DynamicPath, FakeVault.DynamicCreds("v-app-2", "pw-2", "database/creds/app/2", 300));

        h.Clock.Advance(TimeSpan.FromSeconds(201));
        await h.Provider.GetCredentialsAsync(Cancel);

        Assert.Equal("v-app-2", (await h.SettleAsync(c => c!.Username == "v-app-2")).Username);
    }

    [Fact]
    public async Task Invalidate_issues_a_new_login_instead_of_renewing()
    {
        using var h = DynamicHarness();
        h.Vault.On("GET " + Harness.DynamicPath, FakeVault.DynamicCreds("v-app-1", "pw-1", "database/creds/app/1", 300));
        h.Vault.On(Renew, FakeVault.Lease("database/creds/app/1", 300));
        await h.Provider.GetCredentialsAsync(Cancel);
        h.Vault.On("GET " + Harness.DynamicPath, FakeVault.DynamicCreds("v-app-2", "pw-2", "database/creds/app/2", 300));

        Assert.True(h.Provider.Invalidate());
        var next = await h.Provider.GetCredentialsAsync(Cancel);

        Assert.Equal("v-app-2", next.Username);
        Assert.Equal(0, h.Vault.Count(Renew));
    }

    [Fact]
    public async Task A_lease_is_bounded_by_the_token_that_created_it()
    {
        using var h = new Harness(o =>
        {
            o.RoleKind = Domain.VaultRoleKind.Dynamic;
            o.AuthMethod = Domain.VaultAuthMethod.AppRole;
            o.Token = null;
            o.RoleId = "role";
            o.SecretId = "secret";
        });
        h.Vault.On("POST /v1/auth/approle/login", FakeVault.Login("t-1", 60, renewable: false));
        h.Vault.On("GET " + Harness.DynamicPath, FakeVault.DynamicCreds("v-app-1", "pw-1", "database/creds/app/1", 3600));

        var login = await h.Provider.GetCredentialsAsync(Cancel);

        Assert.Equal(h.Clock.GetUtcNow() + TimeSpan.FromSeconds(60), login.ExpiresAt);
        Assert.Equal(h.Clock.GetUtcNow() + TimeSpan.FromSeconds(40), login.RefreshAt);

        // At refresh the token is not renewable, so a new sign-in follows and the lease of the old token is not renewed.
        h.Vault.On("POST /v1/auth/approle/login", FakeVault.Login("t-2", 60, renewable: false));
        h.Vault.On("GET " + Harness.DynamicPath, FakeVault.DynamicCreds("v-app-2", "pw-2", "database/creds/app/2", 3600));
        h.Clock.Advance(TimeSpan.FromSeconds(41));
        await h.Provider.GetCredentialsAsync(Cancel);

        Assert.Equal("v-app-2", (await h.SettleAsync(c => c!.Username == "v-app-2")).Username);
        Assert.Equal(0, h.Vault.Count("PUT /v1/sys/leases/renew"));
    }

    [Fact]
    public async Task RevokeAsync_revokes_the_lease_and_logs_a_failure_without_throwing()
    {
        using var h = DynamicHarness();
        h.Vault.On("GET " + Harness.DynamicPath, FakeVault.DynamicCreds("v-app-1", "pw-1", "database/creds/app/1", 300));
        var login = await h.Provider.GetCredentialsAsync(Cancel);
        h.Vault.On("PUT /v1/sys/leases/revoke", _ => new HttpResponseMessage(HttpStatusCode.NoContent));

        await h.Provider.RevokeAsync(login, Cancel);
        Assert.Contains("database/creds/app/1", Assert.Single(h.Vault.Requests, r => r.Route == "PUT /v1/sys/leases/revoke").Body, StringComparison.Ordinal);

        h.Vault.On("PUT /v1/sys/leases/revoke", """{"errors":["permission denied"]}""", HttpStatusCode.Forbidden);
        await h.Provider.RevokeAsync(login, Cancel);
        Assert.Contains(h.Logs, l => l.Message.Contains("Revoking the lease of the retired database login v-app-1 failed", StringComparison.Ordinal));
    }

    private static Harness DynamicHarness() => new(o => o.RoleKind = Domain.VaultRoleKind.Dynamic);
}
