using System.Net;
using MasonLab.Vault.Database.Domain;

namespace MasonLab.Vault.Database.Tests.Unit;

public sealed class KeyValueRoleTests
{
    private const string Path = "/v1/secret/data/orders/db";

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    private static Harness KeyValueHarness(Action<Application.VaultDatabaseOptions>? configure = null) => new(o =>
    {
        o.RoleKind = VaultRoleKind.KeyValue;
        o.Mount = "secret";
        o.Role = "orders/db";
        configure?.Invoke(o);
    });

    [Fact]
    public async Task Reads_the_user_name_and_password_from_the_secret()
    {
        using var h = KeyValueHarness();
        h.Vault.On("GET " + Path, FakeVault.KeyValue("""{"username":"orders_app","password":"pw-1","note":"x"}"""));

        var login = await h.Provider.GetCredentialsAsync(Cancel);

        Assert.Equal(VaultRoleKind.KeyValue, login.Kind);
        Assert.Equal("orders_app", login.Username);
        Assert.Equal("pw-1", login.Password);
        Assert.Null(login.LeaseId);
        Assert.Equal(DateTimeOffset.MaxValue, login.ExpiresAt);
        Assert.Equal(h.Clock.GetUtcNow() + TimeSpan.FromMinutes(1), login.RefreshAt);
        Assert.DoesNotContain("pw-1", login.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Uses_a_fixed_user_name_and_custom_password_key()
    {
        using var h = KeyValueHarness(o =>
        {
            o.KeyValueUsername = "orders_app";
            o.KeyValuePasswordKey = "db-password";
        });
        h.Vault.On("GET " + Path, FakeVault.KeyValue("""{"db-password":"pw-1"}"""));

        var login = await h.Provider.GetCredentialsAsync(Cancel);

        Assert.Equal("orders_app", login.Username);
        Assert.Equal("pw-1", login.Password);
    }

    [Fact]
    public async Task Escapes_each_segment_of_the_secret_path()
    {
        using var h = KeyValueHarness(o =>
        {
            o.Mount = "/kv apps/";
            o.Role = "/orders/db #1/";
        });
        h.Vault.On("GET /v1/kv%20apps/data/orders/db%20%231", FakeVault.KeyValue("""{"username":"u","password":"p"}"""));

        Assert.Equal("p", (await h.Provider.GetCredentialsAsync(Cancel)).Password);
    }

    [Fact]
    public async Task Rechecks_in_the_background_and_sees_a_new_version()
    {
        using var h = KeyValueHarness(o => o.StaticRecheckInterval = TimeSpan.FromSeconds(60));
        h.Vault.On("GET " + Path, FakeVault.KeyValue("""{"username":"orders_app","password":"pw-1"}"""));
        await h.Provider.GetCredentialsAsync(Cancel);

        h.Vault.On("GET " + Path, FakeVault.KeyValue("""{"username":"orders_app","password":"pw-2"}""", version: 2));
        h.Clock.Advance(TimeSpan.FromSeconds(30));
        Assert.Equal("pw-1", (await h.Provider.GetCredentialsAsync(Cancel)).Password);
        Assert.Equal(1, h.Vault.Count("GET " + Path));

        h.Clock.Advance(TimeSpan.FromSeconds(31));
        Assert.Equal("pw-1", (await h.Provider.GetCredentialsAsync(Cancel)).Password);
        var fresh = await h.SettleAsync(c => c?.Password == "pw-2");
        Assert.Equal("pw-2", fresh.Password);
        Assert.Contains(h.Logs, l => l.Message.Contains("rotated the password of the database login orders_app", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Keeps_the_password_while_the_vault_is_down_however_long()
    {
        using var h = KeyValueHarness(o => o.StaticRecheckInterval = TimeSpan.FromSeconds(10));
        h.Vault.On("GET " + Path, FakeVault.KeyValue("""{"username":"orders_app","password":"pw-1"}"""));
        await h.Provider.GetCredentialsAsync(Cancel);
        h.Vault.On("GET " + Path, """{"errors":["Vault is sealed"]}""", HttpStatusCode.ServiceUnavailable);

        h.Clock.Advance(TimeSpan.FromSeconds(11));
        Assert.Equal("pw-1", (await h.Provider.GetCredentialsAsync(Cancel)).Password);
        await WaitForAsync(() => h.Logs.Exists(l => l.Message.Contains("keeping it until", StringComparison.Ordinal)));

        h.Clock.Advance(TimeSpan.FromDays(30));
        Assert.Equal("pw-1", (await h.Provider.GetCredentialsAsync(Cancel)).Password);
    }

    [Fact]
    public async Task Invalidate_reads_the_secret_again_at_once()
    {
        using var h = KeyValueHarness(o => o.StaticRecheckInterval = TimeSpan.FromHours(1));
        h.Vault.On("GET " + Path, FakeVault.KeyValue("""{"username":"orders_app","password":"pw-1"}"""));
        await h.Provider.GetCredentialsAsync(Cancel);
        h.Vault.On("GET " + Path, FakeVault.KeyValue("""{"username":"orders_app","password":"pw-2"}""", version: 2));

        Assert.True(h.Provider.Invalidate());

        Assert.Equal("pw-2", (await h.Provider.GetCredentialsAsync(Cancel)).Password);
        Assert.Equal(2, h.Vault.Count("GET " + Path));
    }

    [Theory]
    [InlineData("""{"username":"orders_app"}""", "password key 'password'")]
    [InlineData("""{"password":"pw-1"}""", "user name key 'username'")]
    [InlineData("""{"username":"orders_app","password":""}""", "password key 'password'")]
    [InlineData("""{"username":"orders_app","password":42}""", "password key 'password'")]
    public async Task A_secret_without_the_keys_fails_without_showing_values(string fields, string expected)
    {
        using var h = KeyValueHarness();
        h.Vault.On("GET " + Path, FakeVault.KeyValue(fields));

        var failure = await Assert.ThrowsAsync<VaultCredentialException>(() => h.Provider.GetCredentialsAsync(Cancel).AsTask());

        Assert.Contains(expected, failure.Message, StringComparison.Ordinal);
        Assert.Contains("secret/data/orders/db", failure.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("orders_app", failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_deleted_version_or_a_v1_mount_is_named()
    {
        using var h = KeyValueHarness();
        h.Vault.On("GET " + Path, """{"data":{"data":null,"metadata":{"version":3,"deletion_time":"2026-12-20T00:00:00Z"}}}""");

        var failure = await Assert.ThrowsAsync<VaultCredentialException>(() => h.Provider.GetCredentialsAsync(Cancel).AsTask());

        Assert.Contains("no KV v2 secret", failure.Message, StringComparison.Ordinal);
    }

    private static async Task WaitForAsync(Func<bool> condition)
    {
        for (var i = 0; i < 200 && !condition(); i++)
        {
            await Task.Delay(10, Cancel);
        }

        Assert.True(condition());
    }
}
