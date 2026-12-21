using System.Collections.Concurrent;
using MasonLab.Vault.Database.Domain;
using MasonLab.Vault.Redis;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.Caching.StackExchangeRedis;
using Microsoft.Extensions.DependencyInjection;
using StackExchange.Redis;

namespace MasonLab.Vault.Redis.Tests.Integration;

// Redis 8 with ACLs and the vault's redis-database-plugin (OpenBao by default, HashiCorp Vault with VAULT_IMAGE): both
// ship the plugin.
public sealed class RedisScenarios(RedisVaultFixture fixture) : IClassFixture<RedisVaultFixture>
{
    private static readonly VaultRedisConnectionOptions QuickCheck = new()
    {
        RejectedLoginCheckDelay = TimeSpan.FromMilliseconds(300),
        RetiredLoginDrainTime = TimeSpan.FromSeconds(1),
    };

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_static_role_signs_in_and_reads_and_writes()
    {
        fixture.Require();
        var role = await fixture.CreateStaticRoleAsync("app-" + Guid.NewGuid().ToString("N")[..8]);
        using var provider = fixture.NewProvider(role, VaultRoleKind.Static);
        await using var holder = VaultRedisConnection.Create(fixture.ConnectionString, provider, null, null);

        var redis = await holder.GetMultiplexerAsync(Cancel);
        await redis.GetDatabase().StringSetAsync("greeting", "hello");

        Assert.Equal("hello", (string?)await redis.GetDatabase().StringGetAsync("greeting"));
        Assert.Equal(role, await RedisVaultFixture.WhoAmIAsync(redis));
    }

    [Fact]
    public async Task A_rotated_static_password_keeps_open_connections_and_the_next_reconnect_signs_in_with_it()
    {
        fixture.Require();
        var role = await fixture.CreateStaticRoleAsync("app-" + Guid.NewGuid().ToString("N")[..8]);
        using var provider = fixture.NewProvider(role, VaultRoleKind.Static);
        await using var holder = VaultRedisConnection.Create(fixture.ConnectionString, provider, QuickCheck, null);
        var redis = await holder.GetMultiplexerAsync(Cancel);
        var before = provider.Current!.Password;

        // The vault rotates the password; the holder still has the old one cached, and Redis keeps the session signed in.
        await fixture.RotateAsync(role);
        Assert.Equal(role, await RedisVaultFixture.WhoAmIAsync(redis));

        // A reconnect now needs the new password: Redis rejects the old one, and the holder reads it again.
        await fixture.KillConnectionsAsync(role);
        await Waits.ForAsync(async () => redis.IsConnected && await TryWhoAmIAsync(redis) == role, TimeSpan.FromSeconds(30));

        Assert.NotEqual(before, provider.Current!.Password);
        Assert.Same(redis, await holder.GetMultiplexerAsync(Cancel));
    }

    [Fact]
    public async Task A_stale_cached_password_at_the_first_connect_is_read_again_and_the_connect_retried()
    {
        fixture.Require();
        var role = await fixture.CreateStaticRoleAsync("app-" + Guid.NewGuid().ToString("N")[..8]);
        using var provider = fixture.NewProvider(role, VaultRoleKind.Static);
        await provider.GetCredentialsAsync(Cancel);
        await fixture.RotateAsync(role);
        await using var holder = VaultRedisConnection.Create(fixture.ConnectionString, provider, QuickCheck, null);

        var redis = await holder.GetMultiplexerAsync(Cancel);

        Assert.Equal(role, await RedisVaultFixture.WhoAmIAsync(redis));
    }

    [Fact]
    public async Task The_lease_is_renewed_in_the_background_and_the_user_kept()
    {
        fixture.Require();
        using var provider = fixture.NewProvider(RedisVaultFixture.DynamicRole, VaultRoleKind.Dynamic);
        await using var holder = VaultRedisConnection.Create(fixture.ConnectionString, provider, null, null);
        var redis = await holder.GetMultiplexerAsync(Cancel);
        var user = provider.Current!.Username;

        // The lease is 6 s and the app reads nothing more: the keeper renews it at 4 s, so the user outlives its first lease.
        await Task.Delay(TimeSpan.FromSeconds(7), Cancel);

        Assert.True(await fixture.UserExistsAsync(user));
        Assert.Equal(user, await RedisVaultFixture.WhoAmIAsync(redis));
    }

    [Fact]
    public async Task At_the_max_TTL_the_open_connections_move_to_the_new_user_and_the_old_one_is_revoked()
    {
        fixture.Require();
        using var provider = fixture.NewProvider(RedisVaultFixture.DynamicRole, VaultRoleKind.Dynamic, o => o.RefreshRatio = 0.5);
        await using var holder = VaultRedisConnection.Create(fixture.ConnectionString, provider, QuickCheck, null);
        var redis = await holder.GetMultiplexerAsync(Cancel);
        var received = new ConcurrentQueue<string>();
        var channel = RedisChannel.Literal("orders-" + Guid.NewGuid().ToString("N")[..8]);
        await redis.GetSubscriber().SubscribeAsync(channel, (_, message) => received.Enqueue(message!));
        var first = await RedisVaultFixture.WhoAmIAsync(redis);
        var failures = 0;
        redis.ConnectionFailed += (_, args) =>
        {
            if (args.ConnectionType == ConnectionType.Interactive)
            {
                Interlocked.Increment(ref failures);
            }
        };

        // The lease is 6 s and its max TTL 12 s: within 16 s it is renewed, capped, and a new user issued.
        string? second = null;
        await Waits.ForAsync(async () => (second = await RedisVaultFixture.WhoAmIAsync(redis)) != first, TimeSpan.FromSeconds(20));

        // The interactive connection was signed in again in place, not reconnected.
        Assert.Equal(0, failures);
        Assert.Same(redis, await holder.GetMultiplexerAsync(Cancel));
        await Waits.ForAsync(async () => !await fixture.UserExistsAsync(first), TimeSpan.FromSeconds(10));
        Assert.DoesNotContain(first, await fixture.ConnectedUsersAsync());

        // The subscription connection (RESP2 with a subscription cannot AUTH) was recycled as the new user and resubscribed.
        await Waits.ForAsync(
            async () =>
            {
                await redis.GetDatabase().PublishAsync(channel, "ping");
                await Task.Delay(100, Cancel);
                return received.Contains("ping");
            },
            TimeSpan.FromSeconds(10));
        Assert.Equal(second, await RedisVaultFixture.WhoAmIAsync(redis));
    }

    [Fact]
    public async Task A_revoked_user_is_replaced_after_Redis_closes_its_connections()
    {
        fixture.Require();
        using var provider = fixture.NewProvider(RedisVaultFixture.LongDynamicRole, VaultRoleKind.Dynamic);
        await using var holder = VaultRedisConnection.Create(fixture.ConnectionString, provider, QuickCheck, null);
        var redis = await holder.GetMultiplexerAsync(Cancel);
        var revoked = provider.Current!;

        // Revoking the lease deletes the user, and Redis closes its connections at once.
        await fixture.RevokeLeaseAsync(revoked.LeaseId!);

        var user = await holder.ExecuteAsync((connection, _) => RedisVaultFixture.WhoAmIAsync(connection), Cancel);

        Assert.NotEqual(revoked.Username, user);
        Assert.Equal(provider.Current!.Username, user);
        Assert.Same(redis, await holder.GetMultiplexerAsync(Cancel));
    }

    [Fact]
    public async Task AddVaultRedis_with_AppRole_serves_IConnectionMultiplexer_and_IDistributedCache_and_revokes_on_disposal()
    {
        fixture.Require();
        var services = new ServiceCollection();
        services.AddVaultRedis(fixture.ConnectionString, o =>
        {
            o.Address = fixture.VaultAddress;
            o.AuthMethod = VaultAuthMethod.AppRole;
            o.RoleId = fixture.AppRoleId;
            o.SecretId = fixture.AppSecretId;
            o.Role = RedisVaultFixture.LongDynamicRole;
            o.RoleKind = VaultRoleKind.Dynamic;
        });
        services.AddStackExchangeRedisCache(_ => { });
        services.AddOptions<RedisCacheOptions>().Configure<VaultRedisConnection>((options, redis) =>
            options.ConnectionMultiplexerFactory = async () => await redis.GetMultiplexerAsync());
        string user;
        var container = services.BuildServiceProvider();
        await using (container)
        {
            var cache = container.GetRequiredService<IDistributedCache>();
            await cache.SetStringAsync("order:1", "paid", Cancel);
            Assert.Equal("paid", await cache.GetStringAsync("order:1", Cancel));

            var holder = container.GetRequiredService<VaultRedisConnection>();
            var redis = container.GetRequiredService<IConnectionMultiplexer>();
            Assert.Same(await holder.GetMultiplexerAsync(Cancel), redis);
            user = holder.Provider.Current!.Username;
            Assert.Equal(user, await RedisVaultFixture.WhoAmIAsync(redis));
        }

        Assert.False(await fixture.UserExistsAsync(user));
    }

    private static async Task<string?> TryWhoAmIAsync(IConnectionMultiplexer redis)
    {
        try
        {
            return await RedisVaultFixture.WhoAmIAsync(redis);
        }
        catch (Exception exception) when (exception is RedisException or TimeoutException)
        {
            return null;
        }
    }
}
