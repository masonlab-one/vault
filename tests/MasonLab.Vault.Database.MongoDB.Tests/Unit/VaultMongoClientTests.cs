using System.Net;
using MasonLab.Vault.Database.Domain;
using MasonLab.Vault.Database.MongoDB;
using MongoDB.Bson;
using MongoDB.Driver;
using MongoDB.Driver.Core.Clusters;
using MongoDB.Driver.Core.Connections;
using MongoDB.Driver.Core.Servers;

namespace MasonLab.Vault.Database.MongoDB.Tests.Unit;

// The holder over a fake vault and a fake clock. Nothing here reaches a MongoDB server: clients are built for an address
// nobody listens on, and the tests look at which client is handed out, with which credential, and when it is disposed.
public sealed class VaultMongoClientTests
{
    private const string Address = "mongodb://localhost:1/";
    private const string Renew = "PUT /v1/sys/leases/renew";

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Fact]
    public async Task One_client_serves_a_login_and_carries_its_credential()
    {
        using var h = new Harness();
        h.Vault.On("GET " + Harness.StaticPath, FakeVault.StaticCreds("app_user", "pw-1", 300));
        await using var holder = VaultMongoClient.Create(Address, h.Provider, null);

        var first = await holder.GetClientAsync(Cancel);

        Assert.Same(first, holder.Current);
        var credential = first.Settings.Credential;
        Assert.Equal("app_user", credential.Username);
        Assert.Equal("admin", credential.Source);
        Assert.Equal(1, h.Vault.Count("GET " + Harness.StaticPath));
    }

    [Fact]
    public async Task A_login_in_the_connection_string_is_replaced_and_its_auth_source_kept()
    {
        using var h = new Harness();
        h.Vault.On("GET " + Harness.StaticPath, FakeVault.StaticCreds("app_user", "pw-1", 300));
        await using var holder = VaultMongoClient.Create("mongodb://someone:secret@localhost:1/app?authSource=users", h.Provider, null);

        var credential = (await holder.GetClientAsync(Cancel)).Settings.Credential;

        Assert.Equal("app_user", credential.Username);
        Assert.Equal("users", credential.Source);
    }

    [Fact]
    public async Task The_auth_source_option_wins_and_settings_are_configured_on_a_copy()
    {
        using var h = new Harness();
        h.Vault.On("GET " + Harness.StaticPath, FakeVault.StaticCreds("app_user", "pw-1", 300));
        var settings = MongoClientSettings.FromConnectionString(Address);
        await using var holder = VaultMongoClient.Create(settings, h.Provider, new VaultMongoClientOptions
        {
            AuthSource = "tenants",
            ConfigureSettings = s => s.ApplicationName = "probe",
        });

        var client = await holder.GetClientAsync(Cancel);

        Assert.Equal("tenants", client.Settings.Credential.Source);
        Assert.Equal("probe", client.Settings.ApplicationName);
        Assert.Null(settings.ApplicationName);
        Assert.Null(settings.Credential);
    }

    [Fact]
    public void Options_out_of_range_are_refused()
    {
        using var h = new Harness();

        var refused = Assert.Throws<ArgumentException>(() => VaultMongoClient.Create(Address, h.Provider, new VaultMongoClientOptions
        {
            AuthSource = " ",
            RetiredClientDrainTime = TimeSpan.FromSeconds(-1),
        }));

        Assert.Contains("AuthSource", refused.Message, StringComparison.Ordinal);
        Assert.Contains("RetiredClientDrainTime", refused.Message, StringComparison.Ordinal);
        Assert.Equal(TimeSpan.FromMinutes(2), new VaultMongoClientOptions().RetiredClientDrainTime);
    }

    [Fact]
    public async Task A_static_rotation_builds_a_new_client_and_disposes_the_old_one_after_the_drain_time()
    {
        using var h = new Harness(o => o.StaticRecheckInterval = TimeSpan.FromSeconds(30));
        h.Vault.On("GET " + Harness.StaticPath, FakeVault.StaticCreds("app_user", "pw-1", 300));
        await using var holder = VaultMongoClient.Create(Address, h.Provider, null);
        var old = await holder.GetClientAsync(Cancel);

        h.Vault.On("GET " + Harness.StaticPath, FakeVault.StaticCreds("app_user", "pw-2", 300));
        h.Clock.Advance(TimeSpan.FromSeconds(31));
        await h.Provider.GetCredentialsAsync(Cancel);
        await h.SettleAsync(c => c!.Password == "pw-2");
        var fresh = holder.Current;

        Assert.NotSame(old, fresh);
        Assert.Equal(1, holder.Retiring);
        h.Clock.Advance(TimeSpan.FromSeconds(119));
        Assert.Equal(1, holder.Retiring);
        _ = old.GetDatabase("app");

        h.Clock.Advance(TimeSpan.FromSeconds(2));
        await Waits.ForAsync(() => holder.Retiring == 0);
        Assert.Throws<ObjectDisposedException>(() => old.GetDatabase("app"));
        _ = fresh.GetDatabase("app");
        Assert.Equal(0, h.Vault.Count("PUT /v1/sys/leases/revoke"));
    }

    [Fact]
    public async Task A_new_dynamic_login_retires_the_old_client_and_revokes_its_lease()
    {
        using var h = new Harness(o => o.RoleKind = VaultRoleKind.Dynamic);
        h.Vault.On("GET " + Harness.DynamicPath, FakeVault.DynamicCreds("v-app-1", "pw-1", "database/creds/app/1", 300));
        h.Vault.On("PUT /v1/sys/leases/revoke", _ => new HttpResponseMessage(HttpStatusCode.NoContent));
        await using var holder = VaultMongoClient.Create(Address, h.Provider, new VaultMongoClientOptions { RetiredClientDrainTime = TimeSpan.FromSeconds(10) });
        var old = await holder.GetClientAsync(Cancel);

        h.Vault.On("GET " + Harness.DynamicPath, FakeVault.DynamicCreds("v-app-2", "pw-2", "database/creds/app/2", 300));
        h.Provider.Invalidate();
        var fresh = await holder.GetClientAsync(Cancel);

        Assert.Equal("v-app-2", fresh.Settings.Credential.Username);
        h.Clock.Advance(TimeSpan.FromSeconds(11));
        await Waits.ForAsync(() => h.Vault.Count("PUT /v1/sys/leases/revoke") == 1);
        Assert.Contains("database/creds/app/1", h.Vault.Requests.Single(r => r.Route == "PUT /v1/sys/leases/revoke").Body, StringComparison.Ordinal);
        Assert.Throws<ObjectDisposedException>(() => old.GetDatabase("app"));
    }

    [Fact]
    public async Task A_rejected_login_is_read_again_and_the_operation_retried_once_on_a_new_client()
    {
        using var h = new Harness();
        h.Vault.On("GET " + Harness.StaticPath, FakeVault.StaticCreds("app_user", "pw-1", 300));
        await using var holder = VaultMongoClient.Create(Address, h.Provider, null);
        await holder.GetClientAsync(Cancel);
        h.Vault.On("GET " + Harness.StaticPath, FakeVault.StaticCreds("app_user", "pw-2", 300));
        var used = new List<IMongoClient>();

        var password = await holder.ExecuteAsync(
            (client, _) =>
            {
                used.Add(client);
                return used.Count == 1 ? throw Rejected() : Task.FromResult(h.Provider.Current!.Password);
            },
            Cancel);

        Assert.Equal("pw-2", password);
        Assert.Equal(2, used.Count);
        Assert.NotSame(used[0], used[1]);
        Assert.Same(used[1], holder.Current);
    }

    [Fact]
    public async Task A_second_rejection_is_thrown_and_other_failures_are_not_retried()
    {
        using var h = new Harness();
        h.Vault.On("GET " + Harness.StaticPath, FakeVault.StaticCreds("app_user", "pw-1", 300));
        await using var holder = VaultMongoClient.Create(Address, h.Provider, null);
        var calls = 0;

        await Assert.ThrowsAsync<MongoAuthenticationException>(() => holder.ExecuteAsync((_, _) => { calls++; throw Rejected(); }, Cancel));
        Assert.Equal(2, calls);

        calls = 0;
        await Assert.ThrowsAsync<TimeoutException>(() => holder.ExecuteAsync((_, _) => { calls++; throw new TimeoutException(); }, Cancel));
        Assert.Equal(1, calls);
    }

    [Fact]
    public void Rejections_are_recognised_anywhere_in_the_exception_chain()
    {
        Assert.True(VaultMongoClient.IsAuthenticationFailure(Rejected()));
        Assert.True(VaultMongoClient.IsAuthenticationFailure(new InvalidOperationException("outer", Rejected())));
        Assert.True(VaultMongoClient.IsAuthenticationFailure(ServerError(VaultMongoClient.AuthenticationFailedCode)));
        Assert.True(VaultMongoClient.IsAuthenticationFailure(ServerError(VaultMongoClient.UnauthorizedCode, "Command find requires authentication")));
        Assert.False(VaultMongoClient.IsAuthenticationFailure(ServerError(VaultMongoClient.UnauthorizedCode, "not authorized on app to execute command { find: \"orders\" }")));
        Assert.False(VaultMongoClient.IsAuthenticationFailure(new TimeoutException()));
    }

    [Fact]
    public async Task Disposing_disposes_the_client_and_revokes_a_dynamic_lease()
    {
        using var h = new Harness(o => o.RoleKind = VaultRoleKind.Dynamic);
        h.Vault.On("GET " + Harness.DynamicPath, FakeVault.DynamicCreds("v-app-1", "pw-1", "database/creds/app/1", 300));
        h.Vault.On("PUT /v1/sys/leases/revoke", _ => new HttpResponseMessage(HttpStatusCode.NoContent));
        var holder = VaultMongoClient.Create(Address, h.Provider, null);
        var client = await holder.GetClientAsync(Cancel);

        await holder.DisposeAsync();

        Assert.Throws<ObjectDisposedException>(() => client.GetDatabase("app"));
        Assert.Throws<ObjectDisposedException>(() => holder.Current);
        Assert.Equal(1, h.Vault.Count("PUT /v1/sys/leases/revoke"));
    }

    [Fact]
    public async Task Without_KeepLoginFresh_an_idle_holder_reads_nothing_in_the_background()
    {
        using var h = new Harness(o => o.RoleKind = VaultRoleKind.Dynamic);
        h.Vault.On("GET " + Harness.DynamicPath, FakeVault.DynamicCreds("v-app-1", "pw-1", "database/creds/app/1", 300));
        h.Vault.On(Renew, FakeVault.Lease("database/creds/app/1", 300));
        await using var holder = VaultMongoClient.Create(Address, h.Provider, null);
        await holder.GetClientAsync(Cancel);

        for (var i = 0; i < 60; i++)
        {
            h.Clock.Advance(TimeSpan.FromSeconds(10));
            await Task.Delay(5, Cancel);
        }

        Assert.False(new VaultMongoClientOptions().KeepLoginFresh);
        Assert.Equal(1, h.Vault.Count("GET " + Harness.DynamicPath));
        Assert.Equal(0, h.Vault.Count(Renew));
    }

    [Fact]
    public async Task KeepLoginFresh_renews_the_lease_of_an_idle_holder_and_keeps_its_client()
    {
        using var h = new Harness(o => o.RoleKind = VaultRoleKind.Dynamic);
        h.Vault.On("GET " + Harness.DynamicPath, FakeVault.DynamicCreds("v-app-1", "pw-1", "database/creds/app/1", 300));
        h.Vault.On(Renew, FakeVault.Lease("database/creds/app/1", 300));
        await using var holder = VaultMongoClient.Create(Address, h.Provider, new VaultMongoClientOptions { KeepLoginFresh = true });
        var client = await holder.GetClientAsync(Cancel);

        await AdvanceUntilAsync(h, TimeSpan.FromSeconds(10), () => h.Vault.Count(Renew) == 2);

        Assert.Equal(1, h.Vault.Count("GET " + Harness.DynamicPath));
        Assert.Equal(0, holder.Retiring);
        Assert.Same(client, await holder.GetClientAsync(Cancel));
    }

    [Fact]
    public async Task KeepLoginFresh_moves_an_idle_holder_to_a_reissued_login_and_retires_the_old_client()
    {
        using var h = new Harness(o => o.RoleKind = VaultRoleKind.Dynamic);
        h.Vault.On("GET " + Harness.DynamicPath, FakeVault.DynamicCreds("v-app-1", "pw-1", "database/creds/app/1", 300));
        h.Vault.On(Renew, """{"errors":["lease not found"]}""", HttpStatusCode.BadRequest);
        h.Vault.On("PUT /v1/sys/leases/revoke", _ => new HttpResponseMessage(HttpStatusCode.NoContent));
        await using var holder = VaultMongoClient.Create(Address, h.Provider, new VaultMongoClientOptions
        {
            KeepLoginFresh = true,
            RetiredClientDrainTime = TimeSpan.FromSeconds(10),
        });
        var old = await holder.GetClientAsync(Cancel);
        h.Vault.On("GET " + Harness.DynamicPath, FakeVault.DynamicCreds("v-app-2", "pw-2", "database/creds/app/2", 300));

        // Nothing but the keeper reads the login here: the old client is retired only when the keeper moves the holder.
        await AdvanceUntilAsync(h, TimeSpan.FromSeconds(10), () => holder.Retiring == 1);
        await AdvanceUntilAsync(h, TimeSpan.FromSeconds(5), () => h.Vault.Count("PUT /v1/sys/leases/revoke") == 1);

        Assert.Equal(2, h.Vault.Count("GET " + Harness.DynamicPath));
        Assert.Contains("database/creds/app/1", h.Vault.Requests.Single(r => r.Route == "PUT /v1/sys/leases/revoke").Body, StringComparison.Ordinal);
        Assert.Throws<ObjectDisposedException>(() => old.GetDatabase("app"));
        Assert.Equal("v-app-2", (await holder.GetClientAsync(Cancel)).Settings.Credential.Username);
    }

    [Fact]
    public async Task KeepLoginFresh_starts_at_the_first_use_and_disposing_stops_it()
    {
        using var h = new Harness(o => o.RoleKind = VaultRoleKind.Dynamic);
        h.Vault.On("GET " + Harness.DynamicPath, FakeVault.DynamicCreds("v-app-1", "pw-1", "database/creds/app/1", 300));
        h.Vault.On(Renew, FakeVault.Lease("database/creds/app/1", 300));
        h.Vault.On("PUT /v1/sys/leases/revoke", _ => new HttpResponseMessage(HttpStatusCode.NoContent));
        var holder = VaultMongoClient.Create(Address, h.Provider, new VaultMongoClientOptions { KeepLoginFresh = true });

        h.Clock.Advance(TimeSpan.FromMinutes(10));
        await Task.Delay(100, Cancel);
        Assert.DoesNotContain(h.Vault.Requests, r => r.Route.Contains("/database/", StringComparison.Ordinal));

        await holder.GetClientAsync(Cancel);
        await AdvanceUntilAsync(h, TimeSpan.FromSeconds(10), () => h.Vault.Count(Renew) == 1);
        await holder.DisposeAsync();
        for (var i = 0; i < 60; i++)
        {
            h.Clock.Advance(TimeSpan.FromSeconds(10));
            await Task.Delay(5, Cancel);
        }

        Assert.Equal(1, h.Vault.Count("GET " + Harness.DynamicPath));
        Assert.Equal(1, h.Vault.Count(Renew));
        Assert.Equal(1, h.Vault.Count("PUT /v1/sys/leases/revoke"));
    }

    [Fact]
    public async Task The_synchronous_Dispose_stops_KeepLoginFresh_too()
    {
        using var h = new Harness(o => o.RoleKind = VaultRoleKind.Dynamic);
        h.Vault.On("GET " + Harness.DynamicPath, FakeVault.DynamicCreds("v-app-1", "pw-1", "database/creds/app/1", 300));
        h.Vault.On(Renew, FakeVault.Lease("database/creds/app/1", 300));
        var holder = VaultMongoClient.Create(Address, h.Provider, new VaultMongoClientOptions { KeepLoginFresh = true });
        await holder.GetClientAsync(Cancel);

        holder.Dispose();
        for (var i = 0; i < 60; i++)
        {
            h.Clock.Advance(TimeSpan.FromSeconds(10));
            await Task.Delay(5, Cancel);
        }

        Assert.Equal(1, h.Vault.Count("GET " + Harness.DynamicPath));
        Assert.Equal(0, h.Vault.Count(Renew));
        Assert.Equal(0, h.Vault.Count("PUT /v1/sys/leases/revoke"));
    }

    // The keeper's wait may start a moment after a read lands, so the clock moves in steps until the condition holds.
    private static async Task AdvanceUntilAsync(Harness h, TimeSpan step, Func<bool> condition)
    {
        for (var i = 0; i < 500; i++)
        {
            for (var poll = 0; poll < 5; poll++)
            {
                if (condition())
                {
                    return;
                }

                await Task.Delay(10, Cancel);
            }

            h.Clock.Advance(step);
        }

        throw new TimeoutException("The condition did not hold in time.");
    }

    internal static MongoAuthenticationException Rejected() => new(Connection(), "Unable to authenticate using sasl protocol mechanism SCRAM-SHA-256.");

    private static MongoCommandException ServerError(int code, string message = "Authentication failed.") =>
        new(Connection(), "Command failed: " + message, new BsonDocument("ping", 1), new BsonDocument { { "ok", 0 }, { "code", code }, { "errmsg", message } });

    private static ConnectionId Connection() => new(new ServerId(new ClusterId(), new DnsEndPoint("localhost", 1)));
}
