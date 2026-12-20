using System.Net;
using MasonLab.Vault.Database.Domain;

namespace MasonLab.Vault.Database.Tests.Unit;

public sealed class StaticRoleTests
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Reads_the_static_role_with_the_token_and_caches_it()
    {
        using var h = new Harness(o => o.StaticRecheckInterval = TimeSpan.FromHours(1));
        h.Vault.On("GET " + Harness.StaticPath, FakeVault.StaticCreds("app_user", "pw-1", 300));

        var first = await h.Provider.GetCredentialsAsync(Cancel);
        var second = await h.Provider.GetCredentialsAsync(Cancel);

        Assert.Same(first, second);
        Assert.Equal("app_user", first.Username);
        Assert.Equal("pw-1", first.Password);
        Assert.Equal(VaultRoleKind.Static, first.Kind);
        Assert.Null(first.LeaseId);
        Assert.Equal(1, h.Vault.Count("GET " + Harness.StaticPath));
        Assert.All(h.Vault.Requests, r => Assert.Equal("root-token", r.Token));
    }

    [Fact]
    public async Task Reads_again_a_little_after_the_scheduled_rotation()
    {
        using var h = new Harness(o => o.StaticRecheckInterval = TimeSpan.FromHours(1));
        h.Vault.On("GET " + Harness.StaticPath, FakeVault.StaticCreds("app_user", "pw-1", 30));
        var first = await h.Provider.GetCredentialsAsync(Cancel);
        Assert.Equal(h.Clock.GetUtcNow() + TimeSpan.FromSeconds(32), first.ExpiresAt);
        Assert.Equal(first.ExpiresAt, first.RefreshAt);

        h.Vault.On("GET " + Harness.StaticPath, FakeVault.StaticCreds("app_user", "pw-2", 3600));
        h.Clock.Advance(TimeSpan.FromSeconds(31));
        Assert.Equal("pw-1", (await h.Provider.GetCredentialsAsync(Cancel)).Password);

        h.Clock.Advance(TimeSpan.FromSeconds(2));
        Assert.Equal("pw-2", (await h.Provider.GetCredentialsAsync(Cancel)).Password);
        Assert.Contains(h.Logs, l => l.Message.Contains("rotated the password of the database login app_user", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Rechecks_in_the_background_so_a_rotation_by_hand_is_seen()
    {
        using var h = new Harness(o => o.StaticRecheckInterval = TimeSpan.FromSeconds(60));
        h.Vault.On("GET " + Harness.StaticPath, FakeVault.StaticCreds("app_user", "pw-1", 3600));
        await h.Provider.GetCredentialsAsync(Cancel);

        h.Vault.On("GET " + Harness.StaticPath, FakeVault.StaticCreds("app_user", "pw-hand", 3600));
        h.Clock.Advance(TimeSpan.FromSeconds(61));

        // Past the recheck, the held password is served at once while the vault is read in the background.
        Assert.Equal("pw-1", (await h.Provider.GetCredentialsAsync(Cancel)).Password);
        var fresh = await h.SettleAsync(c => c?.Password == "pw-hand");
        Assert.Equal("pw-hand", fresh.Password);
    }

    [Fact]
    public async Task Concurrent_callers_share_one_vault_read()
    {
        using var h = new Harness();
        h.Vault.On("GET " + Harness.StaticPath, FakeVault.StaticCreds("app_user", "pw-1", 300));
        h.Vault.Gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var callers = Enumerable.Range(0, 20).Select(_ => h.Provider.GetCredentialsAsync(Cancel).AsTask()).ToList();
        await Task.Delay(50, Cancel);
        h.Vault.Gate.SetResult();
        var logins = await Task.WhenAll(callers);

        Assert.All(logins, l => Assert.Same(logins[0], l));
        Assert.Equal(1, h.Vault.Count("GET " + Harness.StaticPath));
    }

    [Fact]
    public async Task A_failed_background_refresh_keeps_the_login_until_it_expires()
    {
        using var h = new Harness(o =>
        {
            o.StaticRecheckInterval = TimeSpan.FromSeconds(10);
            o.FailureRetryDelay = TimeSpan.FromSeconds(15);
        });
        h.Vault.On("GET " + Harness.StaticPath, FakeVault.StaticCreds("app_user", "pw-1", 60));
        await h.Provider.GetCredentialsAsync(Cancel);
        h.Vault.On("GET " + Harness.StaticPath, """{"errors":["Vault is sealed"]}""", HttpStatusCode.ServiceUnavailable);

        h.Clock.Advance(TimeSpan.FromSeconds(11));
        Assert.Equal("pw-1", (await h.Provider.GetCredentialsAsync(Cancel)).Password);
        await WaitForAsync(() => h.Logs.Exists(l => l.Message.Contains("keeping it until", StringComparison.Ordinal)));

        // Within the retry delay no new read is made.
        var reads = h.Vault.Count("GET " + Harness.StaticPath);
        h.Clock.Advance(TimeSpan.FromSeconds(5));
        Assert.Equal("pw-1", (await h.Provider.GetCredentialsAsync(Cancel)).Password);
        Assert.Equal(reads, h.Vault.Count("GET " + Harness.StaticPath));

        // Expired with the vault still down: the caller gets the failure.
        h.Clock.Advance(TimeSpan.FromSeconds(60));
        var failure = await Assert.ThrowsAsync<VaultCredentialException>(() => h.Provider.GetCredentialsAsync(Cancel).AsTask());
        Assert.Equal(503, failure.StatusCode);
        Assert.Contains("sealed", failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Invalidate_forces_a_read_and_the_gap_stops_a_storm()
    {
        using var h = new Harness(o => o.InvalidationGap = TimeSpan.FromSeconds(5));
        h.Vault.On("GET " + Harness.StaticPath, FakeVault.StaticCreds("app_user", "pw-1", 3600));
        Assert.False(h.Provider.Invalidate());
        await h.Provider.GetCredentialsAsync(Cancel);

        Assert.True(h.Provider.Invalidate());
        Assert.True(h.Provider.Invalidate());
        await h.Provider.GetCredentialsAsync(Cancel);
        Assert.Equal(2, h.Vault.Count("GET " + Harness.StaticPath));

        // The login read after a rejection is kept for the gap, even if rejected again.
        Assert.False(h.Provider.Invalidate());
        h.Clock.Advance(TimeSpan.FromSeconds(6));
        Assert.True(h.Provider.Invalidate());
        await h.Provider.GetCredentialsAsync(Cancel);
        Assert.Equal(3, h.Vault.Count("GET " + Harness.StaticPath));
        Assert.Contains(h.Logs, l => l.Message.Contains("The database rejected the password of the database login app_user", StringComparison.Ordinal));
    }

    [Fact]
    public void The_synchronous_read_works_for_synchronous_opens()
    {
        using var h = new Harness();
        h.Vault.On("GET " + Harness.StaticPath, FakeVault.StaticCreds("app_user", "pw-1", 300));

        Assert.Equal("pw-1", h.Provider.GetCredentials().Password);
    }

    [Fact]
    public async Task A_body_without_a_login_is_refused_without_echoing_it()
    {
        using var h = new Harness();
        h.Vault.On("GET " + Harness.StaticPath, """{"data":{"username":"app_user"}}""");

        var failure = await Assert.ThrowsAsync<VaultCredentialException>(() => h.Provider.GetCredentialsAsync(Cancel).AsTask());

        Assert.Contains("holds no database login", failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_body_that_is_not_json_is_refused_without_echoing_it()
    {
        using var h = new Harness();
        h.Vault.On("GET " + Harness.StaticPath, "<html>password=leaked</html>");

        var failure = await Assert.ThrowsAsync<VaultCredentialException>(() => h.Provider.GetCredentialsAsync(Cancel).AsTask());

        Assert.DoesNotContain("leaked", failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_namespace_header_and_nested_mount_are_sent()
    {
        using var h = new Harness(o =>
        {
            o.Namespace = "team-a";
            o.Mount = "/platform/postgres/";
        });
        h.Vault.On("GET /v1/platform/postgres/static-creds/app", FakeVault.StaticCreds("app_user", "pw-1", 300));

        await h.Provider.GetCredentialsAsync(Cancel);

        Assert.All(h.Vault.Requests, r => Assert.Equal("team-a", r.Namespace));
    }

    [Fact]
    public async Task ToString_never_shows_the_password()
    {
        using var h = new Harness();
        h.Vault.On("GET " + Harness.StaticPath, FakeVault.StaticCreds("app_user", "s3cret-pw", 300));

        var login = await h.Provider.GetCredentialsAsync(Cancel);

        Assert.DoesNotContain("s3cret-pw", login.ToString(), StringComparison.Ordinal);
        Assert.Contains("app_user", login.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(h.Logs, l => l.Message.Contains("s3cret-pw", StringComparison.Ordinal));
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
