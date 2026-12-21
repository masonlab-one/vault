using System.Collections.Concurrent;
using MasonLab.Vault.Database.Domain;
using MasonLab.Vault.RabbitMQ;
using Microsoft.Extensions.DependencyInjection;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;

namespace MasonLab.Vault.RabbitMQ.Tests.Integration;

// RabbitMQ 4 with the management plugin and the vault's RabbitMQ secrets engine (OpenBao by default, HashiCorp Vault
// with VAULT_IMAGE): both ship the engine.
public sealed class RabbitMQScenarios(RabbitMQVaultFixture fixture) : IClassFixture<RabbitMQVaultFixture>
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_vault_user_opens_a_connection_that_publishes_and_consumes()
    {
        fixture.Require();
        using var provider = fixture.NewProvider(RabbitMQVaultFixture.LongMount);
        await using var holder = VaultRabbitMQConnection.Create(fixture.ConnectionString, provider, null, null);

        var body = await holder.ExecuteAsync(RoundTripAsync, Cancel);

        Assert.Equal("ping", body);
        var user = provider.Current!.Username;
        Assert.True(await fixture.UserExistsAsync(user));
        await Waits.ForAsync(async () => (await fixture.ConnectionUsersAsync()).Contains(user), TimeSpan.FromSeconds(15));
    }

    [Fact]
    public async Task The_lease_is_renewed_in_the_background_and_the_connection_kept()
    {
        fixture.Require();
        using var provider = fixture.NewProvider(RabbitMQVaultFixture.ShortMount);
        await using var holder = VaultRabbitMQConnection.Create(fixture.ConnectionString, provider, null, null);
        var connection = await holder.GetConnectionAsync(Cancel);
        var user = provider.Current!.Username;

        // The lease is 6 s and the app reads nothing more: the keeper renews it at 4 s, so the user outlives its first lease.
        await Task.Delay(TimeSpan.FromSeconds(7), Cancel);

        Assert.True(await fixture.UserExistsAsync(user));
        Assert.True(connection.IsOpen);
        Assert.Same(connection, await holder.GetConnectionAsync(Cancel));
        Assert.Equal(user, provider.Current!.Username);
    }

    [Fact]
    public async Task At_the_max_TTL_a_new_user_gets_a_new_connection_and_the_old_one_is_closed_and_revoked()
    {
        fixture.Require();
        var queue = "orders-" + Guid.NewGuid().ToString("N")[..8];
        var received = new ConcurrentDictionary<string, bool>(StringComparer.Ordinal);
        var opened = new ConcurrentQueue<IConnection>();
        using var provider = fixture.NewProvider(RabbitMQVaultFixture.ShortMount, o => o.RefreshRatio = 0.5);
        await using var holder = VaultRabbitMQConnection.Create(fixture.ConnectionString, provider, new VaultRabbitMQConnectionOptions
        {
            RetiredConnectionDrainTime = TimeSpan.FromSeconds(1),
            ConnectionOpened = async (connection, token) =>
            {
                // Each user's connection gets its own consumer on the shared queue.
                var channel = await connection.CreateChannelAsync(cancellationToken: token);
                await channel.QueueDeclareAsync(queue, durable: true, exclusive: false, autoDelete: false, cancellationToken: token);
                var consumer = new AsyncEventingBasicConsumer(channel);
                // Manual acks, as an application would use: a message delivered to a connection that is closed before
                // the ack is delivered again to the next user's consumer, so none is lost (a redelivery counts once).
                consumer.ReceivedAsync += async (_, delivery) =>
                {
                    received.TryAdd(System.Text.Encoding.UTF8.GetString(delivery.Body.Span), true);
                    await channel.BasicAckAsync(delivery.DeliveryTag, multiple: false);
                };
                await channel.BasicConsumeAsync(queue, autoAck: false, consumer, token);
                opened.Enqueue(connection);
            },
        }, null);
        var users = new List<string>();
        var sent = 0;

        // The lease is 6 s and its max TTL 12 s: within 16 s it is renewed, capped, and a new user issued.
        var until = DateTime.UtcNow.AddSeconds(16);
        while (DateTime.UtcNow < until)
        {
            await holder.ExecuteAsync(
                async (connection, token) =>
                {
                    await using var channel = await connection.CreateChannelAsync(cancellationToken: token);
                    await channel.BasicPublishAsync(string.Empty, queue, System.Text.Encoding.UTF8.GetBytes($"m{sent}"), token);
                },
                Cancel);
            sent++;
            users.Add(holder.CurrentLogin!.Username);
            await Task.Delay(250, Cancel);
        }

        var distinct = users.Distinct(StringComparer.Ordinal).ToList();
        Assert.True(distinct.Count >= 2, $"Expected a new user, saw {string.Join(", ", distinct)}");
        Assert.True(opened.Count >= 2);
        await Waits.ForAsync(async () => !await fixture.UserExistsAsync(distinct[0]), TimeSpan.FromSeconds(10));
        Assert.False(opened.First().IsOpen);
        await Waits.ForAsync(() => Task.FromResult(received.Count == sent), TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task A_revoked_user_loses_its_connection_at_once_and_the_operation_is_retried_with_a_new_user()
    {
        fixture.Require();
        using var provider = fixture.NewProvider(RabbitMQVaultFixture.LongMount);
        await using var holder = VaultRabbitMQConnection.Create(fixture.ConnectionString, provider, null, null);
        var connection = await holder.GetConnectionAsync(Cancel);
        var first = provider.Current!;

        await fixture.RevokeLeaseAsync(first.LeaseId!);

        // RabbitMQ closes a deleted user's connections at once: 320 CONNECTION_FORCED, "user '...' is deleted".
        await Waits.ForAsync(() => Task.FromResult(connection.CloseReason is not null), TimeSpan.FromSeconds(10));
        Assert.Equal(VaultRabbitMQConnection.ConnectionForcedCode, connection.CloseReason!.ReplyCode);
        Assert.Contains("is deleted", connection.CloseReason.ReplyText, StringComparison.Ordinal);

        Assert.Equal("ping", await holder.ExecuteAsync(RoundTripAsync, Cancel));
        Assert.NotEqual(first.Username, provider.Current!.Username);
    }

    [Fact]
    public async Task A_refused_user_on_connect_is_read_again_and_the_open_retried()
    {
        fixture.Require();
        using var provider = fixture.NewProvider(RabbitMQVaultFixture.LongMount);
        var stale = await provider.GetCredentialsAsync(Cancel);
        await fixture.RevokeLeaseAsync(stale.LeaseId!);
        await using var holder = VaultRabbitMQConnection.Create(fixture.ConnectionString, provider, null, null);

        Assert.Equal("ping", await holder.ExecuteAsync(RoundTripAsync, Cancel));
        Assert.NotEqual(stale.Username, holder.CurrentLogin!.Username);
    }

    [Fact]
    public async Task With_the_credentials_provider_automatic_recovery_signs_in_with_a_new_user_after_a_revocation()
    {
        fixture.Require();
        using var provider = fixture.NewProvider(RabbitMQVaultFixture.LongMount);
        await using var credentials = new VaultRabbitMQCredentialsProvider(provider);
        var factory = new ConnectionFactory
        {
            Uri = new Uri(fixture.ConnectionString),
            CredentialsProvider = credentials,
            NetworkRecoveryInterval = TimeSpan.FromMilliseconds(500),
        };
        await using var connection = await factory.CreateConnectionAsync(Cancel);
        credentials.Watch(connection);
        var recovered = new TaskCompletionSource();
        connection.RecoverySucceededAsync += (_, _) =>
        {
            recovered.TrySetResult();
            return Task.CompletedTask;
        };
        var first = provider.Current!;

        await fixture.RevokeLeaseAsync(first.LeaseId!);
        await recovered.Task.WaitAsync(TimeSpan.FromSeconds(20), Cancel);

        Assert.True(connection.IsOpen);
        Assert.NotEqual(first.Username, provider.Current!.Username);
        Assert.Equal("ping", await RoundTripAsync(connection, Cancel));
    }

    [Fact]
    public async Task Disposing_closes_the_connection_and_revokes_the_user()
    {
        fixture.Require();
        using var provider = fixture.NewProvider(RabbitMQVaultFixture.LongMount);
        var holder = VaultRabbitMQConnection.Create(fixture.ConnectionString, provider, null, null);
        var connection = await holder.GetConnectionAsync(Cancel);
        var user = provider.Current!.Username;
        Assert.True(await fixture.UserExistsAsync(user));

        await holder.DisposeAsync();

        Assert.False(connection.IsOpen);
        Assert.False(await fixture.UserExistsAsync(user));
    }

    [Fact]
    public async Task AppRole_and_the_registered_holder_work_end_to_end()
    {
        fixture.Require();
        var queue = "approle-" + Guid.NewGuid().ToString("N")[..8];
        string user;
        var services = new ServiceCollection()
            .AddVaultRabbitMQ(
                fixture.ConnectionString,
                o =>
                {
                    o.Address = fixture.VaultAddress;
                    o.Role = RabbitMQVaultFixture.Role;
                    o.AuthMethod = VaultAuthMethod.AppRole;
                    o.RoleId = fixture.AppRoleId;
                    o.SecretId = fixture.AppSecretId;
                },
                o => o.ConnectionOpened = async (connection, token) =>
                {
                    await using var channel = await connection.CreateChannelAsync(cancellationToken: token);
                    await channel.QueueDeclareAsync(queue, durable: true, exclusive: false, autoDelete: false, cancellationToken: token);
                })
            .BuildServiceProvider();
        await using (services)
        {
            var holder = services.GetRequiredService<VaultRabbitMQConnection>();
            await holder.ExecuteAsync(
                async (connection, token) =>
                {
                    await using var channel = await connection.CreateChannelAsync(cancellationToken: token);
                    await channel.BasicPublishAsync(string.Empty, queue, "approle"u8.ToArray(), token);
                },
                Cancel);
            var count = await holder.ExecuteAsync(
                async (connection, token) =>
                {
                    await using var channel = await connection.CreateChannelAsync(cancellationToken: token);
                    return await channel.MessageCountAsync(queue, token);
                },
                Cancel);

            Assert.Equal(1u, count);
            user = holder.Provider.Current!.Username;
            Assert.StartsWith("approle-", user, StringComparison.Ordinal);
        }

        // The container's disposal revoked the lease.
        Assert.False(await fixture.UserExistsAsync(user));
    }

    // Publishes to a fresh queue and reads the message back.
    private static async Task<string> RoundTripAsync(IConnection connection, CancellationToken cancellationToken)
    {
        await using var channel = await connection.CreateChannelAsync(cancellationToken: cancellationToken);
        var queue = await channel.QueueDeclareAsync(string.Empty, durable: false, exclusive: true, autoDelete: true, cancellationToken: cancellationToken);
        await channel.BasicPublishAsync(string.Empty, queue.QueueName, "ping"u8.ToArray(), cancellationToken);
        for (var i = 0; i < 50; i++)
        {
            if (await channel.BasicGetAsync(queue.QueueName, autoAck: true, cancellationToken) is { } message)
            {
                return System.Text.Encoding.UTF8.GetString(message.Body.Span);
            }

            await Task.Delay(50, cancellationToken);
        }

        throw new TimeoutException("The message did not come back.");
    }
}
