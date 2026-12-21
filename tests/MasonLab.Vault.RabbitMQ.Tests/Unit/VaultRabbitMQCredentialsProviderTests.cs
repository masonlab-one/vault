using MasonLab.Vault.RabbitMQ;
using RabbitMQ.Client;
using RabbitMQ.Client.Exceptions;

namespace MasonLab.Vault.RabbitMQ.Tests.Unit;

public sealed class VaultRabbitMQCredentialsProviderTests
{
    private const string CredsPath = VaultRabbitMQConnectionTests.CredsPath;

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_handshake_gets_the_vault_user_named_after_the_role_with_the_time_left_on_its_lease()
    {
        using var h = VaultRabbitMQConnectionTests.NewHarness();
        h.Vault.On("GET " + CredsPath, FakeVault.DynamicCreds("token-1", "pw-1", "rabbitmq/creds/app/1", 300));
        await using var credentials = new VaultRabbitMQCredentialsProvider(h.Provider, keepLoginFresh: false);

        var handshake = await credentials.GetCredentialsAsync(Cancel);
        h.Clock.Advance(TimeSpan.FromSeconds(100));
        var later = await credentials.GetCredentialsAsync(Cancel);

        Assert.Equal("vault:rabbitmq/app", handshake.Name);
        Assert.Equal("token-1", handshake.UserName);
        Assert.Equal("pw-1", handshake.Password);
        Assert.Equal(TimeSpan.FromSeconds(300), handshake.ValidUntil);
        Assert.Equal(TimeSpan.FromSeconds(200), later.ValidUntil);
        Assert.Equal(1, h.Vault.Count("GET " + CredsPath));
    }

    [Fact]
    public async Task A_watched_connection_whose_user_was_deleted_or_refused_makes_the_next_handshake_read_a_new_user()
    {
        using var h = VaultRabbitMQConnectionTests.NewHarness();
        h.Vault.On("GET " + CredsPath, FakeVault.DynamicCreds("token-1", "pw-1", "rabbitmq/creds/app/1", 300));
        await using var credentials = new VaultRabbitMQCredentialsProvider(h.Provider, keepLoginFresh: false);
        var factory = new ConnectionFactory { CredentialsProvider = credentials };
        var connection = await FakeConnection.OpenAsync(factory, Cancel);
        credentials.Watch(connection.Connection);

        h.Vault.On("GET " + CredsPath, FakeVault.DynamicCreds("token-2", "pw-2", "rabbitmq/creds/app/2", 300));
        await connection.RaiseShutdownAsync(VaultRabbitMQConnectionTests.DeletedReason("token-1"));
        Assert.Equal("token-2", (await credentials.GetCredentialsAsync(Cancel)).UserName);

        // A refused recovery right after a rejection keeps the new user for the invalidation gap, then reads again.
        h.Clock.Advance(TimeSpan.FromSeconds(6));
        h.Vault.On("GET " + CredsPath, FakeVault.DynamicCreds("token-3", "pw-3", "rabbitmq/creds/app/3", 300));
        await connection.RaiseRecoveryErrorAsync(new AuthenticationFailureException("ACCESS_REFUSED"));
        Assert.Equal("token-3", (await credentials.GetCredentialsAsync(Cancel)).UserName);
    }

    [Fact]
    public async Task In_the_background_the_lease_is_renewed_between_handshakes()
    {
        using var h = VaultRabbitMQConnectionTests.NewHarness();
        h.Vault.On("GET " + CredsPath, FakeVault.DynamicCreds("token-1", "pw-1", "rabbitmq/creds/app/1", 30));
        h.Vault.On("PUT /v1/sys/leases/renew", FakeVault.Lease("rabbitmq/creds/app/1", 30));
        await using var credentials = new VaultRabbitMQCredentialsProvider(h.Provider);
        await credentials.GetCredentialsAsync(Cancel);

        for (var i = 0; i < 60 && h.Vault.Count("PUT /v1/sys/leases/renew") < 2; i++)
        {
            h.Clock.Advance(TimeSpan.FromSeconds(1));
            await Task.Delay(20, Cancel);
        }

        Assert.True(h.Vault.Count("PUT /v1/sys/leases/renew") >= 2);
        Assert.Equal(1, h.Vault.Count("GET " + CredsPath));
    }

    [Fact]
    public void A_static_role_is_refused()
    {
        using var h = new Harness();

        Assert.Throws<ArgumentException>(() => new VaultRabbitMQCredentialsProvider(h.Provider));
    }
}
