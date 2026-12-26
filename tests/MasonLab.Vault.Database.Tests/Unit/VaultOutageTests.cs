using System.Net;
using MasonLab.Vault.Database.Domain;
using Microsoft.Extensions.Logging;

namespace MasonLab.Vault.Database.Tests.Unit;

public sealed class VaultOutageTests
{
    private const string Creds = "GET " + Harness.DynamicPath;
    private const string Renew = "PUT /v1/sys/leases/renew";
    private const string Sealed = """{"errors":["Vault is sealed"]}""";

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Serves_the_held_dynamic_login_past_its_end_while_the_vault_is_sealed()
    {
        using var h = await ExpiredDynamicAsync(serveHeld: true, Sealed, HttpStatusCode.ServiceUnavailable);

        var login = await h.Provider.GetCredentialsAsync(Cancel);

        Assert.Equal("v-app-1", login.Username);
        Assert.Equal(h.Clock.GetUtcNow(), h.Provider.VaultUnavailableSince);
        Assert.Single(h.Logs, l => l.Level == LogLevel.Warning && l.Message.Contains("serving the database login v-app-1 past its planned end", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Serves_the_held_login_when_the_vault_cannot_be_reached()
    {
        using var h = await ExpiredDynamicAsync(serveHeld: true);
        h.Vault.On(Creds, _ => throw new HttpRequestException(HttpRequestError.ConnectionError, "refused"));

        Assert.Equal("v-app-1", (await h.Provider.GetCredentialsAsync(Cancel)).Username);
        Assert.NotNull(h.Provider.VaultUnavailableSince);
    }

    [Fact]
    public async Task Without_the_option_an_expired_login_is_not_served()
    {
        using var h = await ExpiredDynamicAsync(serveHeld: false, Sealed, HttpStatusCode.ServiceUnavailable);

        var failure = await Assert.ThrowsAsync<VaultCredentialException>(() => h.Provider.GetCredentialsAsync(Cancel).AsTask());

        Assert.Equal(503, failure.StatusCode);
        Assert.Null(h.Provider.VaultUnavailableSince);
    }

    [Fact]
    public async Task A_vault_refusal_still_fails()
    {
        using var h = await ExpiredDynamicAsync(serveHeld: true, """{"errors":["permission denied"]}""", HttpStatusCode.Forbidden);

        var failure = await Assert.ThrowsAsync<VaultCredentialException>(() => h.Provider.GetCredentialsAsync(Cancel).AsTask());

        Assert.Equal(403, failure.StatusCode);
        Assert.Null(h.Provider.VaultUnavailableSince);
    }

    [Fact]
    public async Task Reads_do_not_wait_and_the_vault_is_tried_again_after_the_retry_delay()
    {
        using var h = await ExpiredDynamicAsync(serveHeld: true, Sealed, HttpStatusCode.ServiceUnavailable);
        await h.Provider.GetCredentialsAsync(Cancel);
        var tries = h.Vault.Count(Creds);

        for (var i = 0; i < 5; i++)
        {
            Assert.Equal("v-app-1", (await h.Provider.GetCredentialsAsync(Cancel)).Username);
        }

        Assert.Equal(tries, h.Vault.Count(Creds));

        h.Clock.Advance(h.Options.FailureRetryDelay);
        await h.Provider.GetCredentialsAsync(Cancel);
        await Waits.ForAsync(() => h.Vault.Count(Creds) == tries + 1);
        await Waits.ForAsync(() => HasLog(h, LogLevel.Debug, "still cannot be reached"));

        Assert.Single(h.Logs, l => l.Level == LogLevel.Warning && l.Message.Contains("past its planned end", StringComparison.Ordinal));
    }

    [Fact]
    public async Task The_first_login_the_vault_serves_again_replaces_the_held_one()
    {
        using var h = await ExpiredDynamicAsync(serveHeld: true, Sealed, HttpStatusCode.ServiceUnavailable);
        await h.Provider.GetCredentialsAsync(Cancel);
        h.Vault.On(Creds, FakeVault.DynamicCreds("v-app-2", "pw-2", "database/creds/app/2", 300));

        h.Clock.Advance(h.Options.FailureRetryDelay);
        Assert.Equal("v-app-1", (await h.Provider.GetCredentialsAsync(Cancel)).Username);
        var next = await h.SettleAsync(c => c!.Username == "v-app-2");

        Assert.Equal(h.Clock.GetUtcNow() + TimeSpan.FromSeconds(300), next.ExpiresAt);
        Assert.Null(h.Provider.VaultUnavailableSince);
        // The log line follows the swap of the login, outside the lock, so it can land a moment later.
        await Waits.ForAsync(() => HasLog(h, LogLevel.Information, "The vault answered again"));
    }

    [Fact]
    public async Task A_login_the_database_rejects_is_dropped_even_during_an_outage()
    {
        using var h = await ExpiredDynamicAsync(serveHeld: true, Sealed, HttpStatusCode.ServiceUnavailable);
        await h.Provider.GetCredentialsAsync(Cancel);

        Assert.True(h.Provider.Invalidate());
        await Assert.ThrowsAsync<VaultCredentialException>(() => h.Provider.GetCredentialsAsync(Cancel).AsTask());

        Assert.Null(h.Provider.VaultUnavailableSince);
        Assert.Contains(h.Logs, l => l.Message.Contains("Stopped serving the held database login", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Serves_a_static_password_across_its_rotation_time_while_the_vault_is_sealed()
    {
        using var h = new Harness(o =>
        {
            o.StaticRecheckInterval = TimeSpan.FromHours(1);
            o.ServeHeldLoginWhileVaultUnavailable = true;
        });
        h.Vault.On("GET " + Harness.StaticPath, FakeVault.StaticCreds("app_user", "pw-1", 30));
        await h.Provider.GetCredentialsAsync(Cancel);
        h.Vault.On("GET " + Harness.StaticPath, Sealed, HttpStatusCode.ServiceUnavailable);

        h.Clock.Advance(TimeSpan.FromSeconds(33));
        var login = await h.Provider.GetCredentialsAsync(Cancel);

        Assert.Equal("pw-1", login.Password);
        Assert.NotNull(h.Provider.VaultUnavailableSince);

        h.Vault.On("GET " + Harness.StaticPath, FakeVault.StaticCreds("app_user", "pw-2", 3600));
        h.Clock.Advance(h.Options.FailureRetryDelay);
        await h.Provider.GetCredentialsAsync(Cancel);
        Assert.Equal("pw-2", (await h.SettleAsync(c => c!.Password == "pw-2")).Password);
    }

    [Fact]
    public void Only_a_missing_answer_or_a_server_error_counts_as_an_outage()
    {
        Assert.True(Application.CredentialLifecycle.IsUnavailable(new VaultCredentialException("sealed", 503)));
        Assert.True(Application.CredentialLifecycle.IsUnavailable(new VaultCredentialException("bad gateway", 502)));
        Assert.True(Application.CredentialLifecycle.IsUnavailable(new VaultCredentialException("down", new HttpRequestException("refused"))));
        Assert.True(Application.CredentialLifecycle.IsUnavailable(new VaultCredentialException("slow", new TaskCanceledException())));
        Assert.True(Application.CredentialLifecycle.IsUnavailable(new HttpRequestException("refused")));
        Assert.False(Application.CredentialLifecycle.IsUnavailable(new VaultCredentialException("denied", 403)));
        Assert.False(Application.CredentialLifecycle.IsUnavailable(new VaultCredentialException("rate limited", 429)));
        Assert.False(Application.CredentialLifecycle.IsUnavailable(new VaultCredentialException("no login here")));
        Assert.False(Application.CredentialLifecycle.IsUnavailable(new VaultCredentialException("token file", new IOException("gone"))));
    }

    private static bool HasLog(Harness h, LogLevel level, string text)
    {
        lock (h.Logs)
        {
            return h.Logs.Exists(l => l.Level == level && l.Message.Contains(text, StringComparison.Ordinal));
        }
    }

    private static async Task<Harness> ExpiredDynamicAsync(bool serveHeld, string? json = null, HttpStatusCode status = HttpStatusCode.OK)
    {
        var h = new Harness(o =>
        {
            o.RoleKind = VaultRoleKind.Dynamic;
            o.ServeHeldLoginWhileVaultUnavailable = serveHeld;
        });
        h.Vault.On(Creds, FakeVault.DynamicCreds("v-app-1", "pw-1", "database/creds/app/1", 300));
        await h.Provider.GetCredentialsAsync(Cancel);
        if (json is not null)
        {
            h.Vault.On(Creds, json, status);
            h.Vault.On(Renew, json, status);
        }

        h.Clock.Advance(TimeSpan.FromSeconds(301));
        return h;
    }
}
