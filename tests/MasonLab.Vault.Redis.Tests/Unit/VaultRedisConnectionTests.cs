using System.Net;
using MasonLab.Vault.Database.Domain;
using MasonLab.Vault.Redis;
using StackExchange.Redis;

namespace MasonLab.Vault.Redis.Tests.Unit;

// The holder over a fake vault, a fake clock and fake multiplexers: no Redis is reached. The tests look at the login the
// holder writes into the multiplexer's configuration, when it signs the open connections in again, when it checks a
// login with a second multiplexer, and when a replaced lease is revoked.
public sealed class VaultRedisConnectionTests
{
    private const string StaticCreds = "GET " + Harness.StaticPath;
    private const string DynamicCreds = "GET " + Harness.DynamicPath;
    private const string Revoke = "PUT /v1/sys/leases/revoke";
    private const string Renew = "PUT /v1/sys/leases/renew";

    private static readonly VaultRedisConnectionOptions Manual = new() { KeepLoginFresh = false };

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    private static Harness Dynamic() => new(o => o.RoleKind = VaultRoleKind.Dynamic);

    [Fact]
    public async Task The_first_use_connects_once_with_the_vault_login_and_the_multiplexer_is_kept()
    {
        using var h = new Harness();
        h.Vault.On(StaticCreds, FakeVault.StaticCreds("app", "pw-1", 3600));
        await using var rig = new Rig(h, Manual);

        var all = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => rig.Holder.GetMultiplexerAsync(Cancel).AsTask()));

        var redis = Assert.Single(rig.Opened);
        Assert.All(all, m => Assert.Same(redis.Multiplexer, m));
        Assert.Same(redis.Multiplexer, rig.Holder.GetMultiplexer());
        Assert.Equal("app", redis.OpenedAs);
        Assert.Equal(("app", "pw-1"), (redis.Configuration.User, redis.Configuration.Password));
        Assert.Equal(1, h.Vault.Count(StaticCreds));
    }

    [Fact]
    public async Task The_configuration_is_copied_and_set_up_and_its_own_login_is_never_used()
    {
        using var h = new Harness();
        h.Vault.On(StaticCreds, FakeVault.StaticCreds("app", "pw-1", 3600));
        var configuration = ConfigurationOptions.Parse("redis.test:6379,user=someone,password=hand-written");
        var refused = new List<string?>();
        await using var rig = new Rig(
            h,
            new VaultRedisConnectionOptions { KeepLoginFresh = false, ConfigureOptions = o => o.ClientName = "orders" },
            (user, _) =>
            {
                refused.Add(user);
                return false;
            },
            configuration);

        await rig.Holder.GetMultiplexerAsync(Cancel);

        Assert.Equal(("someone", "hand-written"), (configuration.User, configuration.Password));
        Assert.Null(configuration.ClientName);
        Assert.Equal("orders", rig.Holder.Configuration.ClientName);
        Assert.Equal(["app"], refused);
    }

    [Fact]
    public void Sentinel_configurations_and_out_of_range_options_are_refused()
    {
        using var h = new Harness();

        Assert.Throws<ArgumentException>(() => VaultRedisConnection.Create("sentinel.test:26379,serviceName=orders", h.Provider, null, null));
        Assert.Throws<ArgumentException>(() => VaultRedisConnection.Create("redis.test:6379", h.Provider, new VaultRedisConnectionOptions { RetiredLoginDrainTime = TimeSpan.FromSeconds(-1) }, null));
        Assert.Throws<ArgumentException>(() => VaultRedisConnection.Create("redis.test:6379", h.Provider, new VaultRedisConnectionOptions { RejectedLoginCheckDelay = TimeSpan.Zero }, null));
        Assert.Equal(["RetiredLoginDrainTime must not be negative.", "RejectedLoginCheckDelay must be positive."], new VaultRedisConnectionOptions
        {
            RetiredLoginDrainTime = TimeSpan.FromSeconds(-1),
            RejectedLoginCheckDelay = TimeSpan.FromSeconds(-1),
        }.Validate());
    }

    [Fact]
    public async Task A_rejected_login_at_the_first_connect_is_read_again_and_the_connect_retried_once()
    {
        using var h = new Harness();
        h.Vault.On(StaticCreds, FakeVault.StaticCreds("app", "pw-1", 3600));
        await h.Provider.GetCredentialsAsync(Cancel);
        h.Vault.On(StaticCreds, FakeVault.StaticCreds("app", "pw-2", 3600));
        await using var rig = new Rig(h, Manual, (_, password) => password == "pw-1");

        await rig.Holder.GetMultiplexerAsync(Cancel);

        Assert.Equal("pw-2", Assert.Single(rig.Opened).Configuration.Password);
        Assert.Equal(2, h.Vault.Count(StaticCreds));
    }

    [Fact]
    public async Task A_second_rejection_at_the_first_connect_is_thrown_and_the_next_use_tries_again()
    {
        using var h = new Harness();
        h.Vault.On(StaticCreds, FakeVault.StaticCreds("app", "pw-1", 3600));
        await using var rig = new Rig(h, Manual, (_, _) => true);

        var thrown = await Assert.ThrowsAsync<RedisConnectionException>(async () => await rig.Holder.GetMultiplexerAsync(Cancel));

        Assert.True(VaultRedisConnection.IsAuthenticationFailure(thrown));
        Assert.Equal(2, h.Vault.Count(StaticCreds));
        Assert.Empty(rig.Opened);

        rig.Refuse = null;
        await rig.Holder.GetMultiplexerAsync(Cancel);
        Assert.Single(rig.Opened);
    }

    [Fact]
    public async Task A_rotated_static_password_is_written_into_the_configuration_without_AUTH_or_a_revoke()
    {
        using var h = new Harness();
        h.Vault.On(StaticCreds, FakeVault.StaticCreds("app", "pw-1", 3600));
        await using var rig = new Rig(h, Manual);
        var redis = await rig.Holder.GetMultiplexerAsync(Cancel);

        h.Vault.On(StaticCreds, FakeVault.StaticCreds("app", "pw-2", 3600));
        h.Provider.Invalidate();

        Assert.Same(redis, await rig.Holder.GetMultiplexerAsync(Cancel));
        Assert.Equal(("app", "pw-2"), (rig.Holder.Configuration.User, rig.Holder.Configuration.Password));
        Assert.Empty(rig.Reauthenticated);
        Assert.Equal(0, rig.Holder.Retiring);
        Assert.Single(rig.Opened);
    }

    [Fact]
    public async Task A_new_dynamic_user_signs_in_the_open_connections_and_the_old_lease_is_revoked_after_the_drain_time()
    {
        using var h = Dynamic();
        h.Vault.On(DynamicCreds, FakeVault.DynamicCreds("token-1", "pw-1", "database/creds/app/1", 300));
        h.Vault.On(Revoke, _ => new HttpResponseMessage(HttpStatusCode.NoContent));
        await using var rig = new Rig(h, new VaultRedisConnectionOptions { KeepLoginFresh = false, RetiredLoginDrainTime = TimeSpan.FromSeconds(10) });
        var redis = await rig.Holder.GetMultiplexerAsync(Cancel);

        h.Vault.On(DynamicCreds, FakeVault.DynamicCreds("token-2", "pw-2", "database/creds/app/2", 300));
        h.Provider.Invalidate();

        Assert.Same(redis, await rig.Holder.GetMultiplexerAsync(Cancel));
        Assert.Equal(("token-2", "pw-2"), (rig.Holder.Configuration.User, rig.Holder.Configuration.Password));
        await Waits.ForAsync(() => rig.Holder.Retiring == 1);
        Assert.Equal(["token-2"], rig.Reauthenticated);
        Assert.Equal(0, h.Vault.Count(Revoke));

        h.Clock.Advance(TimeSpan.FromSeconds(11));
        await Waits.ForAsync(() => h.Vault.Count(Revoke) == 1);
        Assert.Contains("database/creds/app/1", h.Vault.Requests.Single(r => r.Route == Revoke).Body, StringComparison.Ordinal);
        Assert.False(rig.Opened[0].Closed);
    }

    [Fact]
    public async Task A_renewed_lease_keeps_the_user_without_AUTH()
    {
        using var h = Dynamic();
        h.Vault.On(DynamicCreds, FakeVault.DynamicCreds("token-1", "pw-1", "database/creds/app/1", 30));
        h.Vault.On(Renew, FakeVault.Lease("database/creds/app/1", 30));
        await using var rig = new Rig(h, Manual);
        await rig.Holder.GetMultiplexerAsync(Cancel);

        h.Clock.Advance(TimeSpan.FromSeconds(21));
        await rig.Holder.GetMultiplexerAsync(Cancel);
        await Waits.ForAsync(() => h.Vault.Count(Renew) == 1);
        await h.SettleAsync(c => c!.IssuedAt > h.Clock.GetUtcNow().AddSeconds(-1));
        await rig.Holder.GetMultiplexerAsync(Cancel);

        Assert.Empty(rig.Reauthenticated);
        Assert.Equal("token-1", rig.Holder.Configuration.User);
        Assert.Equal(0, rig.Holder.Retiring);
    }

    [Fact]
    public async Task In_the_background_the_lease_is_renewed_and_a_new_user_signed_in_without_any_read()
    {
        using var h = Dynamic();
        h.Vault.On(DynamicCreds, FakeVault.DynamicCreds("token-1", "pw-1", "database/creds/app/1", 30));
        h.Vault.On(Renew, FakeVault.Lease("database/creds/app/1", 30));
        h.Vault.On(Revoke, _ => new HttpResponseMessage(HttpStatusCode.NoContent));
        await using var rig = new Rig(h, new VaultRedisConnectionOptions { RetiredLoginDrainTime = TimeSpan.FromSeconds(5) });
        await rig.Holder.GetMultiplexerAsync(Cancel);

        // At the refresh time (2/3 of 30 s) the keeper reads the login, and the lease is renewed.
        await AdvanceUntilAsync(h, () => h.Vault.Count(Renew) >= 1);
        Assert.Empty(rig.Reauthenticated);

        // The max TTL caps the next renewal: a new user is issued and the open connections signed in as it.
        h.Vault.On(Renew, FakeVault.Lease("database/creds/app/1", 4));
        h.Vault.On(DynamicCreds, FakeVault.DynamicCreds("token-2", "pw-2", "database/creds/app/2", 30));
        await AdvanceUntilAsync(h, () => rig.Reauthenticated.Count == 1);
        Assert.Equal("token-2", rig.Holder.Configuration.User);
        await AdvanceUntilAsync(h, () => h.Vault.Count(Revoke) == 1);
        Assert.Single(rig.Opened);
    }

    [Fact]
    public async Task A_disconnected_multiplexer_whose_login_Redis_rejects_gets_the_login_read_again()
    {
        using var h = new Harness();
        h.Vault.On(StaticCreds, FakeVault.StaticCreds("app", "pw-1", 3600));
        await using var rig = new Rig(h, Manual);
        await rig.Holder.GetMultiplexerAsync(Cancel);

        // The vault rotated the password before the holder read it again, and the connection dropped.
        h.Vault.On(StaticCreds, FakeVault.StaticCreds("app", "pw-2", 3600));
        rig.Refuse = (_, password) => password == "pw-1";
        rig.Opened[0].Fail();
        Assert.Empty(rig.Probes);

        await AdvanceUntilAsync(h, () => rig.Holder.Configuration.Password == "pw-2");
        Assert.Equal(2, h.Vault.Count(StaticCreds));
        Assert.Contains(h.Logs, l => l.Message.StartsWith("The database rejected the password", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_disconnected_multiplexer_whose_login_Redis_accepts_is_left_to_reconnect_on_its_own()
    {
        using var h = new Harness();
        h.Vault.On(StaticCreds, FakeVault.StaticCreds("app", "pw-1", 3600));
        await using var rig = new Rig(h, Manual);
        await rig.Holder.GetMultiplexerAsync(Cancel);

        rig.Opened[0].Fail();
        await AdvanceUntilAsync(h, () => rig.Probes.Count == 1);
        Assert.True(rig.Probes[0].Disposed);

        // Still disconnected: checked again, at a doubled interval.
        h.Clock.Advance(TimeSpan.FromSeconds(3));
        await Task.Delay(100, Cancel);
        Assert.Single(rig.Probes);
        await AdvanceUntilAsync(h, () => rig.Probes.Count == 2);

        // Reconnected: no more checks.
        rig.Opened[0].Connected = true;
        h.Clock.Advance(TimeSpan.FromMinutes(2));
        await Task.Delay(100, Cancel);
        Assert.Equal(2, rig.Probes.Count);
        Assert.Equal(1, h.Vault.Count(StaticCreds));
    }

    [Fact]
    public async Task A_multiplexer_that_reconnects_before_the_check_delay_is_not_checked()
    {
        using var h = new Harness();
        h.Vault.On(StaticCreds, FakeVault.StaticCreds("app", "pw-1", 3600));
        await using var rig = new Rig(h, Manual);
        await rig.Holder.GetMultiplexerAsync(Cancel);

        rig.Opened[0].Fail();
        rig.Opened[0].Connected = true;
        h.Clock.Advance(TimeSpan.FromSeconds(5));
        await Task.Delay(100, Cancel);

        Assert.Empty(rig.Probes);
    }

    [Fact]
    public async Task A_multiplexer_opened_disconnected_is_checked()
    {
        using var h = new Harness();
        h.Vault.On(StaticCreds, FakeVault.StaticCreds("app", "pw-1", 3600));
        await using var rig = new Rig(h, Manual) { StartDisconnected = true };
        await rig.Holder.GetMultiplexerAsync(Cancel);

        await AdvanceUntilAsync(h, () => rig.Probes.Count == 1);
    }

    [Fact]
    public async Task ExecuteAsync_runs_once_more_after_a_rejected_login_was_replaced()
    {
        using var h = new Harness();
        h.Vault.On(StaticCreds, FakeVault.StaticCreds("app", "pw-1", 3600));
        await using var rig = new Rig(h, Manual);
        await rig.Holder.GetMultiplexerAsync(Cancel);
        h.Vault.On(StaticCreds, FakeVault.StaticCreds("app", "pw-2", 3600));
        rig.Refuse = (_, password) => password == "pw-1";
        var calls = 0;

        var result = await rig.Holder.ExecuteAsync(
            (_, _) => ++calls == 1
                ? throw new RedisConnectionException(ConnectionFailureType.AuthenticationFailure, CommandFlags.None, "No connection is available")
                : Task.FromResult("done"),
            Cancel);

        Assert.Equal("done", result);
        Assert.Equal(2, calls);
        Assert.Equal("pw-2", rig.Holder.Configuration.Password);
    }

    [Fact]
    public async Task ExecuteAsync_does_not_run_again_when_Redis_accepts_the_login()
    {
        using var h = new Harness();
        h.Vault.On(StaticCreds, FakeVault.StaticCreds("app", "pw-1", 3600));
        await using var rig = new Rig(h, Manual);
        var calls = 0;

        await Assert.ThrowsAsync<RedisConnectionException>(() => rig.Holder.ExecuteAsync(
            (_, _) =>
            {
                calls++;
                throw new RedisConnectionException(ConnectionFailureType.AuthenticationFailure, CommandFlags.None, "stale");
            },
            Cancel));

        Assert.Equal(1, calls);
        Assert.Single(rig.Probes);
        Assert.Equal(1, h.Vault.Count(StaticCreds));
    }

    [Fact]
    public async Task ExecuteAsync_runs_once_more_when_a_closed_connection_was_a_rejected_login()
    {
        using var h = new Harness();
        h.Vault.On(StaticCreds, FakeVault.StaticCreds("app", "pw-1", 3600));
        await using var rig = new Rig(h, Manual);
        await rig.Holder.GetMultiplexerAsync(Cancel);
        h.Vault.On(StaticCreds, FakeVault.StaticCreds("app", "pw-2", 3600));
        rig.Refuse = (_, password) => password == "pw-1";
        var calls = 0;

        var result = await rig.Holder.ExecuteAsync(
            (_, _) => ++calls == 1
                ? throw new RedisConnectionException(ConnectionFailureType.SocketClosed, CommandFlags.None, "SocketClosed")
                : Task.FromResult("done"),
            Cancel);

        Assert.Equal("done", result);
        Assert.Equal(2, calls);
        Assert.Equal("pw-2", rig.Holder.Configuration.Password);
    }

    [Fact]
    public async Task ExecuteAsync_does_not_run_again_after_a_closed_connection_when_the_login_is_accepted()
    {
        using var h = new Harness();
        h.Vault.On(StaticCreds, FakeVault.StaticCreds("app", "pw-1", 3600));
        await using var rig = new Rig(h, Manual);
        var calls = 0;

        await Assert.ThrowsAsync<RedisConnectionException>(() => rig.Holder.ExecuteAsync(
            (_, _) =>
            {
                calls++;
                throw new RedisConnectionException(ConnectionFailureType.SocketClosed, CommandFlags.None, "SocketClosed");
            },
            Cancel));

        Assert.Equal(1, calls);
        Assert.Single(rig.Probes);
    }

    [Fact]
    public async Task ExecuteAsync_does_not_run_again_after_other_failures()
    {
        using var h = new Harness();
        h.Vault.On(StaticCreds, FakeVault.StaticCreds("app", "pw-1", 3600));
        await using var rig = new Rig(h, Manual);
        var calls = 0;

        await Assert.ThrowsAsync<RedisServerException>(() => rig.Holder.ExecuteAsync(
            (_, _) =>
            {
                calls++;
                throw new RedisServerException(RedisErrorKind.NoPermission, CommandFlags.None, "NOPERM this user has no permissions to run the 'flushall' command");
            },
            Cancel));

        Assert.Equal(1, calls);
        Assert.Empty(rig.Probes);
    }

    [Fact]
    public void Rejected_logins_are_told_apart_from_other_failures()
    {
        Assert.True(VaultRedisConnection.IsAuthenticationFailure(new RedisConnectionException(ConnectionFailureType.AuthenticationFailure, CommandFlags.None, "auth")));
        Assert.True(VaultRedisConnection.IsAuthenticationFailure(new RedisServerException(RedisErrorKind.WrongPass, CommandFlags.None, "WRONGPASS invalid username-password pair or user is disabled.")));
        Assert.True(VaultRedisConnection.IsAuthenticationFailure(new RedisServerException(RedisErrorKind.NoAuth, CommandFlags.None, "NOAUTH Authentication required.")));
        Assert.True(VaultRedisConnection.IsAuthenticationFailure(new InvalidOperationException("outer", new RedisConnectionException(ConnectionFailureType.AuthenticationFailure, CommandFlags.None, "auth"))));
        Assert.True(VaultRedisConnection.IsAuthenticationFailure(new AggregateException(new TimeoutException(), new RedisServerException(RedisErrorKind.WrongPass, CommandFlags.None, "WRONGPASS"))));
        Assert.False(VaultRedisConnection.IsAuthenticationFailure(new RedisServerException(RedisErrorKind.NoPermission, CommandFlags.None, "NOPERM")));
        Assert.False(VaultRedisConnection.IsAuthenticationFailure(new RedisConnectionException(ConnectionFailureType.SocketClosed, CommandFlags.None, "closed")));
        Assert.False(VaultRedisConnection.IsAuthenticationFailure(new TimeoutException()));
    }

    [Fact]
    public async Task DisposeAsync_closes_the_multiplexer_and_revokes_the_lease()
    {
        using var h = Dynamic();
        h.Vault.On(DynamicCreds, FakeVault.DynamicCreds("token-1", "pw-1", "database/creds/app/1", 300));
        h.Vault.On(Revoke, _ => new HttpResponseMessage(HttpStatusCode.NoContent));
        var rig = new Rig(h, null);
        await rig.Holder.GetMultiplexerAsync(Cancel);

        await rig.Holder.DisposeAsync();
        await rig.Holder.DisposeAsync();

        Assert.True(rig.Opened[0].Disposed);
        Assert.Equal(1, h.Vault.Count(Revoke));
        await Assert.ThrowsAsync<ObjectDisposedException>(async () => await rig.Holder.GetMultiplexerAsync(Cancel));
    }

    [Fact]
    public async Task Dispose_closes_the_multiplexer_without_revoking()
    {
        using var h = Dynamic();
        h.Vault.On(DynamicCreds, FakeVault.DynamicCreds("token-1", "pw-1", "database/creds/app/1", 300));
        var rig = new Rig(h, null);
        await rig.Holder.GetMultiplexerAsync(Cancel);
        rig.Opened[0].Fail();

        rig.Holder.Dispose();

        Assert.True(rig.Opened[0].Disposed);
        Assert.Equal(0, h.Vault.Count(Revoke));
        Assert.Throws<ObjectDisposedException>(rig.Holder.GetMultiplexer);
    }

    private static async Task AdvanceUntilAsync(Harness h, Func<bool> condition)
    {
        for (var i = 0; i < 120 && !condition(); i++)
        {
            h.Clock.Advance(TimeSpan.FromSeconds(1));
            await Task.Delay(20, Cancel);
        }

        await Waits.ForAsync(condition);
    }
}
