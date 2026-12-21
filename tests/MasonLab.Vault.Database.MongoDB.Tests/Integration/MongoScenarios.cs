using MasonLab.Vault.Database.Domain;
using MasonLab.Vault.Database.Infrastructure;
using MasonLab.Vault.Database.MongoDB;
using Microsoft.Extensions.DependencyInjection;
using MongoDB.Bson;
using MongoDB.Driver;
using MongoDB.Driver.Core.Events;

namespace MasonLab.Vault.Database.MongoDB.Tests.Integration;

// MongoDB 8 with authentication and HashiCorp Vault's mongodb-database-plugin (OpenBao has no MongoDB plugin).
public sealed class MongoScenarios(MongoVaultFixture fixture) : IClassFixture<MongoVaultFixture>
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_static_role_connects()
    {
        fixture.Require();
        var role = await fixture.CreateStaticRoleAsync("st_connect");
        using var provider = fixture.NewProvider(role);
        await using var holder = VaultMongoClient.Create(fixture.ConnectionString, provider, null);

        Assert.Equal(role, await MongoVaultFixture.CurrentUserAsync(await holder.GetClientAsync(Cancel), Cancel));
        Assert.Equal(role, await MongoVaultFixture.CurrentUserAsync(holder.Current, Cancel));
    }

    [Fact]
    public async Task A_static_rotation_moves_to_a_new_client_and_the_old_one_is_disposed_after_the_drain_time()
    {
        fixture.Require();
        var role = await fixture.CreateStaticRoleAsync("st_recheck");
        using var provider = fixture.NewProvider(role, o => o.StaticRecheckInterval = TimeSpan.FromSeconds(1));
        await using var holder = VaultMongoClient.Create(fixture.ConnectionString, provider, new VaultMongoClientOptions { RetiredClientDrainTime = TimeSpan.FromSeconds(2) });
        var old = holder.Current;
        Assert.Equal(role, await MongoVaultFixture.CurrentUserAsync(old, Cancel));
        var before = provider.Current!.Password;

        await fixture.RotateAsync(role);
        await Task.Delay(1200, Cancel);
        await provider.GetCredentialsAsync(Cancel);
        await Waits.ForAsync(() => provider.Current!.Password != before);
        var fresh = holder.Current;

        Assert.NotSame(old, fresh);
        Assert.Equal(role, await MongoVaultFixture.CurrentUserAsync(fresh, Cancel));

        // The old client's authenticated connections keep working until it is disposed.
        Assert.Equal(role, await MongoVaultFixture.CurrentUserAsync(old, Cancel));
        await Waits.ForAsync(() => holder.Retiring == 0);
        Assert.Throws<ObjectDisposedException>(() => old.GetDatabase("admin"));
    }

    [Fact]
    public async Task A_rejected_static_password_is_read_again_and_the_operation_retried()
    {
        fixture.Require();
        var role = await fixture.CreateStaticRoleAsync("st_reject");
        using var provider = fixture.NewProvider(role);
        await using var holder = VaultMongoClient.Create(fixture.ConnectionString, provider, Unpooled());
        Assert.Equal(role, await MongoVaultFixture.CurrentUserAsync(holder.Current, Cancel));
        var before = provider.Current!.Password;

        // The cache would keep the old password for a minute; MongoDB's rejection makes the operation read the vault at once.
        await fixture.RotateAsync(role);

        Assert.Equal(role, await holder.ExecuteAsync(MongoVaultFixture.CurrentUserAsync, Cancel));
        Assert.NotEqual(before, provider.Current!.Password);
    }

    [Fact]
    public async Task A_rejection_on_a_snapshot_client_marks_the_login_so_the_next_read_gets_a_fresh_client()
    {
        fixture.Require();
        var role = await fixture.CreateStaticRoleAsync("st_snapshot");
        using var provider = fixture.NewProvider(role);
        await using var holder = VaultMongoClient.Create(fixture.ConnectionString, provider, Unpooled());
        var snapshot = holder.Current;
        Assert.Equal(role, await MongoVaultFixture.CurrentUserAsync(snapshot, Cancel));

        await fixture.RotateAsync(role);

        // No retry here: the operation fails, the pool's failure event marks the login, and the next read is fresh.
        var rejected = await Assert.ThrowsAnyAsync<Exception>(() => MongoVaultFixture.CurrentUserAsync(snapshot, Cancel));
        Assert.True(VaultMongoClient.IsAuthenticationFailure(rejected), rejected.ToString());
        var fresh = await holder.GetClientAsync(Cancel);
        Assert.NotSame(snapshot, fresh);
        Assert.Equal(role, await MongoVaultFixture.CurrentUserAsync(fresh, Cancel));
    }

    [Fact]
    public async Task A_dynamic_role_moves_to_new_logins_and_retires_the_old_ones()
    {
        fixture.Require();
        using var provider = fixture.NewProvider(MongoVaultFixture.DynamicRole, o =>
        {
            o.RoleKind = VaultRoleKind.Dynamic;
            o.RefreshRatio = 0.5;
        });
        await using var holder = VaultMongoClient.Create(fixture.ConnectionString, provider, new VaultMongoClientOptions { RetiredClientDrainTime = TimeSpan.FromSeconds(1) });
        var users = new List<string>();

        // The role's lease is 6 s and its max TTL 12 s: within 16 s the lease is renewed, capped, and re-issued.
        var until = DateTime.UtcNow.AddSeconds(16);
        while (DateTime.UtcNow < until)
        {
            users.Add(await holder.ExecuteAsync(MongoVaultFixture.CurrentUserAsync, Cancel));
            await Task.Delay(250, Cancel);
        }

        var distinct = users.Distinct(StringComparer.Ordinal).ToList();
        Assert.True(distinct.Count >= 2, $"Expected a new login, saw {string.Join(", ", distinct)}");
        Assert.All(distinct, u => Assert.StartsWith("v-", u, StringComparison.Ordinal));
        await Waits.ForAsync(async () => !await fixture.LoginExistsAsync(distinct[0]), TimeSpan.FromSeconds(15));
    }

    [Fact]
    public async Task KeepLoginFresh_has_the_next_login_in_place_after_an_idle_spell_past_the_max_TTL()
    {
        fixture.Require();
        using var provider = fixture.NewProvider(MongoVaultFixture.DynamicRole, o =>
        {
            o.RoleKind = VaultRoleKind.Dynamic;
            o.RefreshRatio = 0.5;
        });
        var rejections = 0;
        await using var holder = VaultMongoClient.Create(fixture.ConnectionString, provider, new VaultMongoClientOptions
        {
            KeepLoginFresh = true,
            RetiredClientDrainTime = TimeSpan.FromSeconds(1),
            ConfigureSettings = s => s.ClusterConfigurator = cluster =>
            {
                cluster.Subscribe<CommandFailedEvent>(e => Count(e.Failure));
                cluster.Subscribe<ConnectionOpeningFailedEvent>(e => Count(e.Exception));
            },
        });
        var started = DateTime.UtcNow;
        var first = await MongoVaultFixture.CurrentUserAsync(await holder.GetClientAsync(Cancel), Cancel);

        // The role's max TTL is 12 s. Nothing reads the login while the app is idle; the keeper renews the lease, then has
        // the next login issued before the first one ends, and the old user is dropped once its client was retired.
        await Waits.ForAsync(async () => !await fixture.LoginExistsAsync(first), TimeSpan.FromSeconds(30));
        var idle = TimeSpan.FromSeconds(14) - (DateTime.UtcNow - started);
        if (idle > TimeSpan.Zero)
        {
            await Task.Delay(idle, Cancel);
        }

        // The next login is already in place, before anything asks for it: the first operation waits for no vault read.
        var held = provider.Current!;
        Assert.NotEqual(first, held.Username);
        Assert.True(held.ExpiresAt > DateTimeOffset.UtcNow, held.ToString());

        // No ExecuteAsync and its retry: the first operation after the idle spell must succeed as it is.
        var second = await CountProbesAsUserAsync(await holder.GetClientAsync(Cancel), Cancel);

        Assert.Equal(held.Username, second);
        Assert.StartsWith("v-", second, StringComparison.Ordinal);
        Assert.Equal(0, Volatile.Read(ref rejections));

        void Count(Exception? failure)
        {
            if (failure is not null && VaultMongoClient.IsAuthenticationFailure(failure))
            {
                Interlocked.Increment(ref rejections);
            }
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_revoked_dynamic_login_is_replaced_and_the_operation_retried(bool unpooled)
    {
        fixture.Require();
        using var provider = fixture.NewProvider(MongoVaultFixture.DynamicRole, o => o.RoleKind = VaultRoleKind.Dynamic);

        // Pooled, the connection already signed in loses its user ("requires authentication", code 13); unpooled, the new
        // connection's handshake is refused (code 18).
        await using var holder = VaultMongoClient.Create(fixture.ConnectionString, provider, unpooled ? Unpooled() : null);
        var first = await holder.ExecuteAsync(MongoVaultFixture.CurrentUserAsync, Cancel);

        await fixture.RevokeLeaseAsync(provider.Current!.LeaseId!);
        await Waits.ForAsync(async () => !await fixture.LoginExistsAsync(first), TimeSpan.FromSeconds(10));

        var second = await holder.ExecuteAsync(CountProbesAsUserAsync, Cancel);
        Assert.NotEqual(first, second);
        Assert.StartsWith("v-", second, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_revoked_dynamic_login_on_a_snapshot_client_marks_the_login_so_the_next_read_gets_a_fresh_client()
    {
        fixture.Require();
        using var provider = fixture.NewProvider(MongoVaultFixture.DynamicRole, o => o.RoleKind = VaultRoleKind.Dynamic);
        await using var holder = VaultMongoClient.Create(fixture.ConnectionString, provider, null);
        var snapshot = holder.Current;
        var first = await MongoVaultFixture.CurrentUserAsync(snapshot, Cancel);

        await fixture.RevokeLeaseAsync(provider.Current!.LeaseId!);
        await Waits.ForAsync(async () => !await fixture.LoginExistsAsync(first), TimeSpan.FromSeconds(10));

        var rejected = await Assert.ThrowsAnyAsync<Exception>(() => CountProbesAsUserAsync(snapshot, Cancel));
        Assert.True(VaultMongoClient.IsAuthenticationFailure(rejected), rejected.ToString());
        var second = await MongoVaultFixture.CurrentUserAsync(await holder.GetClientAsync(Cancel), Cancel);
        Assert.NotEqual(first, second);
    }

    [Fact]
    public async Task AppRole_and_the_registered_database_work_end_to_end_on_a_dynamic_role()
    {
        fixture.Require();
        var connectionString = fixture.ConnectionString.Replace("/?", $"/{MongoVaultFixture.AppDatabase}?", StringComparison.Ordinal);
        await using var services = new ServiceCollection()
            .AddVaultMongoClient(connectionString, o =>
            {
                o.Address = fixture.VaultAddress;
                o.Role = MongoVaultFixture.DynamicRole;
                o.RoleKind = VaultRoleKind.Dynamic;
                o.AuthMethod = VaultAuthMethod.AppRole;
                o.RoleId = fixture.AppRoleId;
                o.SecretId = fixture.AppSecretId;
            })
            .BuildServiceProvider();

        await using (var scope = services.CreateAsyncScope())
        {
            var database = scope.ServiceProvider.GetRequiredService<IMongoDatabase>();
            await database.GetCollection<BsonDocument>("probes").InsertOneAsync(new BsonDocument("name", "approle"), cancellationToken: Cancel);
        }

        var holder = services.GetRequiredService<VaultMongoClient>();
        var count = await holder.ExecuteAsync(
            (client, token) => client.GetDatabase(MongoVaultFixture.AppDatabase).GetCollection<BsonDocument>("probes")
                .CountDocumentsAsync(new BsonDocument("name", "approle"), cancellationToken: token),
            Cancel);
        Assert.Equal(1, count);
        Assert.StartsWith("v-", services.GetRequiredService<VaultDatabaseCredentialProvider>().Current!.Username, StringComparison.Ordinal);
    }

    // An operation that needs a privilege (connectionStatus needs none), then the user it ran as.
    private static async Task<string> CountProbesAsUserAsync(IMongoClient client, CancellationToken cancellationToken)
    {
        await client.GetDatabase(MongoVaultFixture.AppDatabase).GetCollection<BsonDocument>("probes")
            .CountDocumentsAsync(FilterDefinition<BsonDocument>.Empty, cancellationToken: cancellationToken);
        return await MongoVaultFixture.CurrentUserAsync(client, cancellationToken);
    }

    // A connection is never reused, so every operation authenticates: the way to see a rejected password at once.
    private static VaultMongoClientOptions Unpooled() => new() { ConfigureSettings = s => s.MaxConnectionLifeTime = TimeSpan.FromMilliseconds(1) };
}
