using System.Net;
using MasonLab.Vault.Database.Domain;
using MasonLab.Vault.Database.Infrastructure;

namespace MasonLab.Vault.Database.Tests.Unit;

public sealed class LoginRetirementTests
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_failing_cleanup_is_logged_and_the_lease_still_revoked()
    {
        using var h = new Harness(o =>
        {
            o.RoleKind = VaultRoleKind.Dynamic;
            o.RetiredPoolDrainTime = TimeSpan.FromSeconds(5);
        });
        h.Vault.On("GET " + Harness.DynamicPath, FakeVault.DynamicCreds("v-app-1", "pw-1", "database/creds/app/1", 300));
        h.Vault.On("PUT /v1/sys/leases/revoke", _ => new HttpResponseMessage(HttpStatusCode.NoContent));
        var old = await h.Provider.GetCredentialsAsync(Cancel);
        h.Vault.On("GET " + Harness.DynamicPath, FakeVault.DynamicCreds("v-app-2", "pw-2", "database/creds/app/2", 300));
        h.Provider.Invalidate();
        var fresh = await h.Provider.GetCredentialsAsync(Cancel);
        await using var retirement = new LoginRetirement(h.Provider);

        retirement.Retire(old, fresh, () => throw new InvalidOperationException("boom"));
        Assert.Equal(1, retirement.Pending);
        h.Clock.Advance(TimeSpan.FromSeconds(6));

        await Waits.ForAsync(() => h.Vault.Count("PUT /v1/sys/leases/revoke") == 1);
        Assert.Equal(0, retirement.Pending);
        Assert.Contains(h.Logs, l => l.Message.Contains("Cleaning up the retired database login v-app-1 failed: InvalidOperationException", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Disposing_runs_pending_cleanups_at_once_and_later_retirements_immediately()
    {
        using var h = new Harness(o => o.RetiredPoolDrainTime = TimeSpan.FromMinutes(5));
        h.Vault.On("GET " + Harness.StaticPath, FakeVault.StaticCreds("app_user", "pw-1", 300));
        var login = await h.Provider.GetCredentialsAsync(Cancel);
        var retirement = new LoginRetirement(h.Provider);
        var cleaned = 0;

        retirement.Retire(login, login, () => { cleaned++; return ValueTask.CompletedTask; });
        await retirement.DisposeAsync();
        retirement.Retire(login, login, () => { cleaned++; return ValueTask.CompletedTask; });

        Assert.Equal(2, cleaned);
        Assert.Equal(0, h.Vault.Count("PUT /v1/sys/leases/revoke"));
    }

    [Fact]
    public async Task A_drain_time_of_its_own_replaces_the_options_one()
    {
        using var h = new Harness(o => o.RetiredPoolDrainTime = TimeSpan.FromSeconds(5));
        h.Vault.On("GET " + Harness.StaticPath, FakeVault.StaticCreds("app_user", "pw-1", 300));
        var login = await h.Provider.GetCredentialsAsync(Cancel);
        await using var retirement = new LoginRetirement(h.Provider, TimeSpan.FromMinutes(2));
        var cleaned = 0;

        retirement.Retire(login, login, () => { cleaned++; return ValueTask.CompletedTask; });
        h.Clock.Advance(TimeSpan.FromSeconds(6));
        Assert.Equal(0, cleaned);
        h.Clock.Advance(TimeSpan.FromMinutes(2));

        await Waits.ForAsync(() => cleaned == 1);
        Assert.Throws<ArgumentOutOfRangeException>(() => new LoginRetirement(h.Provider, TimeSpan.FromSeconds(-1)));
    }

    [Fact]
    public async Task A_drain_timer_that_fires_after_the_provider_was_disposed_logs_instead_of_throwing()
    {
        var h = new Harness(o =>
        {
            o.RoleKind = VaultRoleKind.Dynamic;
            o.RetiredPoolDrainTime = TimeSpan.FromSeconds(5);
        });
        h.Vault.On("GET " + Harness.DynamicPath, FakeVault.DynamicCreds("v-app-1", "pw-1", "database/creds/app/1", 300));
        var old = await h.Provider.GetCredentialsAsync(Cancel);
        h.Vault.On("GET " + Harness.DynamicPath, FakeVault.DynamicCreds("v-app-2", "pw-2", "database/creds/app/2", 300));
        h.Provider.Invalidate();
        var fresh = await h.Provider.GetCredentialsAsync(Cancel);
        var retirement = new LoginRetirement(h.Provider);
        var cleaned = 0;
        retirement.Retire(old, fresh, () => { cleaned++; return ValueTask.CompletedTask; });

        // The app disposed the provider (and its HTTP client) but not the retirement: the timer still fires.
        h.Dispose();
        h.Clock.Advance(TimeSpan.FromSeconds(6));

        await Waits.ForAsync(() => retirement.Pending == 0);
        Assert.Equal(1, cleaned);
        await Waits.ForAsync(() =>
        {
            lock (h.Logs)
            {
                return h.Logs.Any(l => l.Message.Contains("v-app-1", StringComparison.Ordinal) && l.Message.Contains("ObjectDisposedException", StringComparison.Ordinal));
            }
        });
    }
}
