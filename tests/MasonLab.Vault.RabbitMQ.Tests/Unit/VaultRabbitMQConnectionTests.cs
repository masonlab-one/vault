using System.Net;
using MasonLab.Vault.Database.Domain;
using MasonLab.Vault.RabbitMQ;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;
using RabbitMQ.Client.Exceptions;

namespace MasonLab.Vault.RabbitMQ.Tests.Unit;

// The holder over a fake vault, a fake clock and fake connections: no broker is reached. The tests look at which
// connection is handed out, which user its handshake signed in with, and when it is closed and its lease revoked.
public sealed class VaultRabbitMQConnectionTests
{
    public const string CredsPath = "/v1/rabbitmq/creds/app";
    private const string Revoke = "PUT /v1/sys/leases/revoke";
    private const string Renew = "PUT /v1/sys/leases/renew";
    private const string Address = "amqp://localhost:1/";

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    public static Harness NewHarness() => new(o =>
    {
        o.Mount = VaultRabbitMQConnection.DefaultMount;
        o.RoleKind = VaultRoleKind.Dynamic;
    });

    [Fact]
    public async Task One_connection_serves_a_user_and_signs_in_with_it()
    {
        using var h = NewHarness();
        h.Vault.On("GET " + CredsPath, FakeVault.DynamicCreds("token-1", "pw-1", "rabbitmq/creds/app/1", 300));
        var opened = new List<FakeConnection>();
        await using var holder = Holder(h, opened, new VaultRabbitMQConnectionOptions { KeepLoginFresh = false });

        var first = await holder.GetConnectionAsync(Cancel);

        Assert.Same(first, await holder.GetConnectionAsync(Cancel));
        Assert.Equal("token-1", Assert.Single(opened).User);
        Assert.Equal(1, h.Vault.Count("GET " + CredsPath));
    }

    [Fact]
    public async Task A_new_user_opens_a_new_connection_runs_ConnectionOpened_and_retires_the_old_one()
    {
        using var h = NewHarness();
        h.Vault.On("GET " + CredsPath, FakeVault.DynamicCreds("token-1", "pw-1", "rabbitmq/creds/app/1", 300));
        h.Vault.On(Revoke, _ => new HttpResponseMessage(HttpStatusCode.NoContent));
        var opened = new List<FakeConnection>();
        var setUp = new List<IConnection>();
        await using var holder = Holder(h, opened, new VaultRabbitMQConnectionOptions
        {
            KeepLoginFresh = false,
            RetiredConnectionDrainTime = TimeSpan.FromSeconds(10),
            ConnectionOpened = (connection, _) =>
            {
                setUp.Add(connection);
                return Task.CompletedTask;
            },
        });
        var old = await holder.GetConnectionAsync(Cancel);

        h.Vault.On("GET " + CredsPath, FakeVault.DynamicCreds("token-2", "pw-2", "rabbitmq/creds/app/2", 300));
        h.Provider.Invalidate();
        var fresh = await holder.GetConnectionAsync(Cancel);

        Assert.NotSame(old, fresh);
        Assert.Equal(["token-1", "token-2"], opened.Select(c => c.User));
        Assert.Equal([old, fresh], setUp);
        Assert.Equal(1, holder.Retiring);
        Assert.True(old.IsOpen);

        h.Clock.Advance(TimeSpan.FromSeconds(11));
        await Waits.ForAsync(() => h.Vault.Count(Revoke) == 1);
        Assert.True(opened[0].Disposed);
        Assert.False(opened[1].Closed);
        Assert.Contains("rabbitmq/creds/app/1", h.Vault.Requests.Single(r => r.Route == Revoke).Body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_failing_ConnectionOpened_closes_the_new_connection_and_keeps_the_old_one()
    {
        using var h = NewHarness();
        h.Vault.On("GET " + CredsPath, FakeVault.DynamicCreds("token-1", "pw-1", "rabbitmq/creds/app/1", 300));
        var opened = new List<FakeConnection>();
        var fail = false;
        await using var holder = Holder(h, opened, new VaultRabbitMQConnectionOptions
        {
            KeepLoginFresh = false,
            ConnectionOpened = (_, _) => fail ? throw new InvalidOperationException("topology") : Task.CompletedTask,
        });
        var old = await holder.GetConnectionAsync(Cancel);

        h.Vault.On("GET " + CredsPath, FakeVault.DynamicCreds("token-2", "pw-2", "rabbitmq/creds/app/2", 300));
        h.Provider.Invalidate();
        fail = true;

        await Assert.ThrowsAsync<InvalidOperationException>(async () => await holder.GetConnectionAsync(Cancel));
        Assert.True(opened[1].Disposed);
        Assert.Equal(0, holder.Retiring);
        Assert.True(old.IsOpen);
    }

    [Fact]
    public async Task A_renewed_lease_keeps_the_connection()
    {
        using var h = NewHarness();
        h.Vault.On("GET " + CredsPath, FakeVault.DynamicCreds("token-1", "pw-1", "rabbitmq/creds/app/1", 30));
        h.Vault.On(Renew, FakeVault.Lease("rabbitmq/creds/app/1", 30));
        var opened = new List<FakeConnection>();
        await using var holder = Holder(h, opened, new VaultRabbitMQConnectionOptions { KeepLoginFresh = false });
        var first = await holder.GetConnectionAsync(Cancel);

        h.Clock.Advance(TimeSpan.FromSeconds(21));
        await holder.GetConnectionAsync(Cancel);
        await Waits.ForAsync(() => h.Vault.Count(Renew) == 1);
        await h.SettleAsync(c => c!.IssuedAt > h.Clock.GetUtcNow().AddSeconds(-1));

        Assert.Same(first, await holder.GetConnectionAsync(Cancel));
        Assert.Single(opened);
    }

    [Fact]
    public async Task A_refused_user_on_open_is_read_again_and_the_open_retried_once()
    {
        using var h = NewHarness();
        h.Vault.On("GET " + CredsPath, FakeVault.DynamicCreds("token-1", "pw-1", "rabbitmq/creds/app/1", 300));
        await h.Provider.GetCredentialsAsync(Cancel);
        h.Vault.On("GET " + CredsPath, FakeVault.DynamicCreds("token-2", "pw-2", "rabbitmq/creds/app/2", 300));
        var opened = new List<FakeConnection>();
        await using var holder = Holder(h, opened, new VaultRabbitMQConnectionOptions { KeepLoginFresh = false }, refuse: user => user == "token-1");

        await holder.GetConnectionAsync(Cancel);

        Assert.Equal("token-2", Assert.Single(opened).User);
        Assert.Equal(2, h.Vault.Count("GET " + CredsPath));
    }

    [Fact]
    public async Task A_second_refusal_on_open_is_thrown()
    {
        using var h = NewHarness();
        h.Vault.On("GET " + CredsPath, FakeVault.DynamicCreds("token-1", "pw-1", "rabbitmq/creds/app/1", 300));
        var opened = new List<FakeConnection>();
        await using var holder = Holder(h, opened, new VaultRabbitMQConnectionOptions { KeepLoginFresh = false }, refuse: _ => true);

        var refused = await Assert.ThrowsAsync<BrokerUnreachableException>(async () => await holder.GetConnectionAsync(Cancel));

        Assert.True(VaultRabbitMQConnection.IsAuthenticationFailure(refused));
        Assert.Empty(opened);
        Assert.Equal(2, h.Vault.Count("GET " + CredsPath));
    }

    [Fact]
    public async Task A_deleted_user_is_replaced_and_the_operation_retried_once_on_a_new_connection()
    {
        using var h = NewHarness();
        h.Vault.On("GET " + CredsPath, FakeVault.DynamicCreds("token-1", "pw-1", "rabbitmq/creds/app/1", 300));
        h.Vault.On(Revoke, _ => new HttpResponseMessage(HttpStatusCode.NoContent));
        var opened = new List<FakeConnection>();
        await using var holder = Holder(h, opened, new VaultRabbitMQConnectionOptions { KeepLoginFresh = false });
        await holder.GetConnectionAsync(Cancel);
        h.Vault.On("GET " + CredsPath, FakeVault.DynamicCreds("token-2", "pw-2", "rabbitmq/creds/app/2", 300));
        var used = new List<IConnection>();

        var result = await holder.ExecuteAsync(
            (connection, _) =>
            {
                used.Add(connection);
                return used.Count == 1 ? throw Deleted("token-1") : Task.FromResult("published");
            },
            Cancel);

        Assert.Equal("published", result);
        Assert.Equal(2, used.Count);
        Assert.NotSame(used[0], used[1]);
        Assert.Equal(["token-1", "token-2"], opened.Select(c => c.User));
    }

    [Fact]
    public async Task A_second_failure_is_thrown_and_other_failures_are_not_retried()
    {
        using var h = NewHarness();
        h.Vault.On("GET " + CredsPath, FakeVault.DynamicCreds("token-1", "pw-1", "rabbitmq/creds/app/1", 300));
        var opened = new List<FakeConnection>();
        await using var holder = Holder(h, opened, new VaultRabbitMQConnectionOptions { KeepLoginFresh = false });
        var calls = 0;

        await Assert.ThrowsAsync<AlreadyClosedException>(() => holder.ExecuteAsync((_, _) => { calls++; throw Deleted("token-1"); }, Cancel));
        Assert.Equal(2, calls);

        calls = 0;
        await Assert.ThrowsAsync<TimeoutException>(() => holder.ExecuteAsync((_, _) => { calls++; throw new TimeoutException(); }, Cancel));
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task A_connection_closed_because_its_user_was_deleted_marks_the_login_so_the_next_read_opens_a_new_connection()
    {
        using var h = NewHarness();
        h.Vault.On("GET " + CredsPath, FakeVault.DynamicCreds("token-1", "pw-1", "rabbitmq/creds/app/1", 300));
        var opened = new List<FakeConnection>();
        await using var holder = Holder(h, opened, new VaultRabbitMQConnectionOptions { KeepLoginFresh = false });
        await holder.GetConnectionAsync(Cancel);
        h.Vault.On("GET " + CredsPath, FakeVault.DynamicCreds("token-2", "pw-2", "rabbitmq/creds/app/2", 300));

        // A connection closed by an operator (320 without "is deleted") is not a lost user.
        await opened[0].RaiseShutdownAsync(new ShutdownEventArgs(ShutdownInitiator.Peer, 320, "CONNECTION_FORCED - Closed via management plugin"));
        Assert.Equal("token-1", h.Provider.Current!.Username);

        await opened[0].RaiseShutdownAsync(DeletedReason("token-1"));
        await holder.GetConnectionAsync(Cancel);

        Assert.Equal("token-2", opened[^1].User);
    }

    [Fact]
    public async Task A_refused_recovery_marks_the_login_and_the_next_recovery_signs_in_with_a_fresh_user()
    {
        using var h = NewHarness();
        h.Vault.On("GET " + CredsPath, FakeVault.DynamicCreds("token-1", "pw-1", "rabbitmq/creds/app/1", 300));
        var factory = new ConnectionFactory { Uri = new Uri(Address) };
        await using var holder = VaultRabbitMQConnection.Create(factory, h.Provider, new VaultRabbitMQConnectionOptions { KeepLoginFresh = false }, null);
        var opened = new List<FakeConnection>();
        holder.Connect = async (f, token) =>
        {
            var fake = await FakeConnection.OpenAsync(f, token);
            opened.Add(fake);
            return fake.Connection;
        };
        await holder.GetConnectionAsync(Cancel);
        var handshake = factory.CredentialsProvider!;
        h.Vault.On("GET " + CredsPath, FakeVault.DynamicCreds("token-2", "pw-2", "rabbitmq/creds/app/2", 300));

        // Automatic recovery after the user was deleted: the first attempt reuses the held login and is refused.
        Assert.Equal("token-1", (await handshake.GetCredentialsAsync(Cancel)).UserName);
        await opened[0].RaiseRecoveryErrorAsync(new AuthenticationFailureException("ACCESS_REFUSED - Login was refused using authentication mechanism PLAIN."));
        var next = await handshake.GetCredentialsAsync(Cancel);

        Assert.Equal("token-2", next.UserName);
        Assert.Equal("token-2", holder.CurrentLogin!.Username);

        // The recovered connection is already on the new user: no second connection.
        await holder.GetConnectionAsync(Cancel);
        Assert.Single(opened);
    }

    [Fact]
    public void Refusals_and_deleted_users_are_recognised_anywhere_in_the_exception_chain()
    {
        Assert.True(VaultRabbitMQConnection.IsAuthenticationFailure(new AuthenticationFailureException("ACCESS_REFUSED")));
        Assert.True(VaultRabbitMQConnection.IsAuthenticationFailure(new BrokerUnreachableException(new AuthenticationFailureException("ACCESS_REFUSED"))));
        Assert.True(VaultRabbitMQConnection.IsAuthenticationFailure(new BrokerUnreachableException(new AggregateException(new IOException(), new AuthenticationFailureException("ACCESS_REFUSED")))));
        Assert.True(VaultRabbitMQConnection.IsAuthenticationFailure(Deleted("token-1")));
        Assert.True(VaultRabbitMQConnection.IsAuthenticationFailure(new InvalidOperationException("outer", Deleted("token-1"))));
        Assert.False(VaultRabbitMQConnection.IsAuthenticationFailure(new OperationInterruptedException(
            new ShutdownEventArgs(ShutdownInitiator.Peer, 403, "ACCESS_REFUSED - access to queue 'orders' in vhost '/' refused for user 'token-1'"))));
        Assert.False(VaultRabbitMQConnection.IsAuthenticationFailure(new AlreadyClosedException(
            new ShutdownEventArgs(ShutdownInitiator.Peer, 320, "CONNECTION_FORCED - broker forced connection closure with reason 'shutdown'"))));
        Assert.False(VaultRabbitMQConnection.IsAuthenticationFailure(new PossibleAuthenticationFailureException("possibly")));
        Assert.False(VaultRabbitMQConnection.IsAuthenticationFailure(new TimeoutException()));
    }

    [Fact]
    public async Task In_the_background_the_lease_is_renewed_and_a_new_user_gets_its_connection_without_any_read()
    {
        using var h = NewHarness();
        h.Vault.On("GET " + CredsPath, FakeVault.DynamicCreds("token-1", "pw-1", "rabbitmq/creds/app/1", 30));
        h.Vault.On(Renew, FakeVault.Lease("rabbitmq/creds/app/1", 30));
        h.Vault.On(Revoke, _ => new HttpResponseMessage(HttpStatusCode.NoContent));
        var opened = new List<FakeConnection>();
        await using var holder = Holder(h, opened, new VaultRabbitMQConnectionOptions { RetiredConnectionDrainTime = TimeSpan.FromSeconds(5) });
        await holder.GetConnectionAsync(Cancel);

        // At the refresh time (2/3 of 30 s) the keeper reads the login, and the lease is renewed.
        await AdvanceUntilAsync(h, () => h.Vault.Count(Renew) >= 1);
        Assert.Single(opened);

        // The max TTL caps the next renewal: a new user is issued and its connection opened, the old one retired.
        h.Vault.On(Renew, FakeVault.Lease("rabbitmq/creds/app/1", 4));
        h.Vault.On("GET " + CredsPath, FakeVault.DynamicCreds("token-2", "pw-2", "rabbitmq/creds/app/2", 30));
        await AdvanceUntilAsync(h, () => opened.Count == 2);
        Assert.Equal("token-2", opened[1].User);
        await AdvanceUntilAsync(h, () => h.Vault.Count(Revoke) == 1);
        Assert.True(opened[0].Disposed);
    }

    [Fact]
    public async Task Disposing_closes_the_connection_and_revokes_the_lease()
    {
        using var h = NewHarness();
        h.Vault.On("GET " + CredsPath, FakeVault.DynamicCreds("token-1", "pw-1", "rabbitmq/creds/app/1", 300));
        h.Vault.On(Revoke, _ => new HttpResponseMessage(HttpStatusCode.NoContent));
        var opened = new List<FakeConnection>();
        var holder = Holder(h, opened, null);
        await holder.GetConnectionAsync(Cancel);

        await holder.DisposeAsync();

        Assert.True(opened[0].Disposed);
        Assert.Equal(1, h.Vault.Count(Revoke));
        await Assert.ThrowsAsync<ObjectDisposedException>(async () => await holder.GetConnectionAsync(Cancel));
    }

    [Fact]
    public void A_static_role_and_options_out_of_range_are_refused()
    {
        using var h = new Harness();
        using var dynamic = NewHarness();

        var staticRole = Assert.Throws<ArgumentException>(() => VaultRabbitMQConnection.Create(Address, h.Provider, null, null));
        var drain = Assert.Throws<ArgumentException>(() => VaultRabbitMQConnection.Create(
            Address, dynamic.Provider, new VaultRabbitMQConnectionOptions { RetiredConnectionDrainTime = TimeSpan.FromSeconds(-1) }, null));

        Assert.Contains("Dynamic", staticRole.Message, StringComparison.Ordinal);
        Assert.Contains("RetiredConnectionDrainTime", drain.Message, StringComparison.Ordinal);
        Assert.Equal(TimeSpan.FromSeconds(30), new VaultRabbitMQConnectionOptions().RetiredConnectionDrainTime);
    }

    [Fact]
    public async Task The_factory_is_configured_once_and_its_own_login_is_not_used()
    {
        using var h = NewHarness();
        h.Vault.On("GET " + CredsPath, FakeVault.DynamicCreds("token-1", "pw-1", "rabbitmq/creds/app/1", 300));
        var factory = new ConnectionFactory { Uri = new Uri("amqp://someone:secret@localhost:1/orders") };
        var configured = 0;
        await using var holder = VaultRabbitMQConnection.Create(factory, h.Provider, new VaultRabbitMQConnectionOptions
        {
            KeepLoginFresh = false,
            ConfigureFactory = f =>
            {
                configured++;
                f.ClientProvidedName = "orders-app";
            },
        }, null);
        var opened = new List<FakeConnection>();
        holder.Connect = async (f, token) =>
        {
            var fake = await FakeConnection.OpenAsync(f, token);
            opened.Add(fake);
            return fake.Connection;
        };

        await holder.GetConnectionAsync(Cancel);

        Assert.Equal(1, configured);
        Assert.Equal("orders", factory.VirtualHost);
        Assert.Equal("token-1", opened[0].User);
        Assert.Equal("orders-app", factory.CredentialsProvider!.Name);
    }

    internal static AlreadyClosedException Deleted(string user) => new(DeletedReason(user));

    internal static ShutdownEventArgs DeletedReason(string user) =>
        new(ShutdownInitiator.Peer, 320, $"CONNECTION_FORCED - user '{user}' is deleted");

    private static VaultRabbitMQConnection Holder(Harness h, List<FakeConnection> opened, VaultRabbitMQConnectionOptions? options, Func<string, bool>? refuse = null)
    {
        var holder = VaultRabbitMQConnection.Create(Address, h.Provider, options, null);
        holder.Connect = async (factory, token) =>
        {
            var fake = await FakeConnection.OpenAsync(factory, token);
            if (refuse?.Invoke(fake.User) == true)
            {
                throw new BrokerUnreachableException(new AuthenticationFailureException("ACCESS_REFUSED - Login was refused using authentication mechanism PLAIN."));
            }

            lock (opened)
            {
                opened.Add(fake);
            }

            return fake.Connection;
        };
        return holder;
    }

    // The keeper waits on the fake clock: advance it a second at a time and let the loop run between steps.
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
