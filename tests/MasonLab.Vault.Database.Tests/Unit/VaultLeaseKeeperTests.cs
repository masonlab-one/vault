using System.Collections.Concurrent;
using System.Net;
using MasonLab.Vault.Database.Domain;
using MasonLab.Vault.Database.Infrastructure;
using Microsoft.Extensions.Logging;

namespace MasonLab.Vault.Database.Tests.Unit;

public sealed class VaultLeaseKeeperTests
{
    private const string Renew = "PUT /v1/sys/leases/renew";
    private const string Creds = "GET " + Harness.DynamicPath;

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Renews_the_lease_at_its_refresh_time_without_a_read_by_the_app()
    {
        using var h = DynamicHarness();
        h.Vault.On(Creds, FakeVault.DynamicCreds("v-app-1", "pw-1", "database/creds/app/1", 300));
        h.Vault.On(Renew, FakeVault.Lease("database/creds/app/1", 300));
        var started = h.Clock.GetUtcNow();
        var seen = new ConcurrentQueue<DatabaseCredentials>();
        await using var keeper = new VaultLeaseKeeper(h.Provider, Record(seen));

        keeper.Start();
        await Waits.ForAsync(() => !seen.IsEmpty);
        var renewedAfter = await AdvanceUntilAsync(h, TimeSpan.FromSeconds(10), () => h.Vault.Count(Renew) == 1);

        Assert.InRange(renewedAfter, TimeSpan.FromSeconds(200), TimeSpan.FromSeconds(260));
        Assert.Equal(1, h.Vault.Count(Creds));
        var renewed = await h.SettleAsync(c => c!.IssuedAt > started);
        Assert.Equal("v-app-1", renewed.Username);
    }

    [Fact]
    public async Task OnLogin_sees_every_login_read_including_the_next_one()
    {
        using var h = DynamicHarness();
        h.Vault.On(Creds, FakeVault.DynamicCreds("v-app-1", "pw-1", "database/creds/app/1", 300));
        h.Vault.On(Renew, """{"errors":["lease not found"]}""", HttpStatusCode.BadRequest);
        var seen = new ConcurrentQueue<DatabaseCredentials>();
        await using var keeper = new VaultLeaseKeeper(h.Provider, Record(seen));

        keeper.Start();
        await Waits.ForAsync(() => !seen.IsEmpty);
        h.Vault.On(Creds, FakeVault.DynamicCreds("v-app-2", "pw-2", "database/creds/app/2", 300));
        await AdvanceUntilAsync(h, TimeSpan.FromSeconds(10), () => seen.Any(c => c.Username == "v-app-2"));

        Assert.Equal("v-app-1", seen.First().Username);
        Assert.Equal(["v-app-1", "v-app-2"], seen.Select(c => c.Username).Distinct());
    }

    [Fact]
    public async Task A_failed_read_is_logged_without_its_message_and_tried_again_after_the_retry_delay()
    {
        using var h = DynamicHarness();
        h.Vault.On(Creds, _ => throw new HttpRequestException("GET https://vault.test/v1/x?secret=s3cr3t failed", null, HttpStatusCode.BadGateway));
        var logger = new ListLogger();
        var seen = new ConcurrentQueue<DatabaseCredentials>();
        await using var keeper = new VaultLeaseKeeper(h.Provider, Record(seen), logger);

        keeper.Start();
        await Waits.ForAsync(() => logger.Entries.Any(e => e.Id == 18));
        var failure = logger.Entries.First(e => e.Id == 18);
        Assert.Equal(LogLevel.Warning, failure.Level);
        Assert.StartsWith("Keeping the database login fresh failed, trying again in 00:00:15", failure.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("s3cr3t", failure.Message, StringComparison.Ordinal);

        h.Vault.On(Creds, FakeVault.DynamicCreds("v-app-1", "pw-1", "database/creds/app/1", 300));
        h.Clock.Advance(TimeSpan.FromSeconds(14));
        await Task.Delay(100, Cancel);
        Assert.Empty(seen);
        await AdvanceUntilAsync(h, TimeSpan.FromSeconds(1), () => !seen.IsEmpty);
        Assert.Equal("v-app-1", Assert.Single(seen).Username);
    }

    [Fact]
    public async Task A_failing_onLogin_is_logged_and_retried()
    {
        using var h = DynamicHarness();
        h.Vault.On(Creds, FakeVault.DynamicCreds("v-app-1", "pw-1", "database/creds/app/1", 300));
        var logger = new ListLogger();
        var calls = 0;
        await using var keeper = new VaultLeaseKeeper(
            h.Provider,
            (_, _) => Interlocked.Increment(ref calls) == 1 ? throw new InvalidOperationException("https://example.test/?q=1") : Task.CompletedTask,
            logger);

        keeper.Start();
        await Waits.ForAsync(() => logger.Entries.Any(e => e.Id == 18));
        await AdvanceUntilAsync(h, TimeSpan.FromSeconds(5), () => Volatile.Read(ref calls) == 2);

        Assert.EndsWith(": InvalidOperationException", logger.Entries.First(e => e.Id == 18).Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Disposing_stops_the_loop_and_cancels_a_callback_in_progress()
    {
        using var h = DynamicHarness();
        h.Vault.On(Creds, FakeVault.DynamicCreds("v-app-1", "pw-1", "database/creds/app/1", 300));
        h.Vault.On(Renew, FakeVault.Lease("database/creds/app/1", 300));
        var entered = new TaskCompletionSource();
        var cancelled = false;
        var keeper = new VaultLeaseKeeper(h.Provider, async (_, token) =>
        {
            entered.TrySetResult();
            try
            {
                await Task.Delay(Timeout.Infinite, token);
            }
            catch (OperationCanceledException)
            {
                cancelled = true;
                throw;
            }
        });

        keeper.Start();
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5), Cancel);
        await keeper.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), Cancel);
        await keeper.DisposeAsync();
        h.Clock.Advance(TimeSpan.FromMinutes(10));
        await Task.Delay(200, Cancel);

        Assert.True(cancelled);
        Assert.Equal(1, h.Vault.Count(Creds));
        Assert.Equal(0, h.Vault.Count(Renew));
    }

    [Fact]
    public async Task Start_runs_one_loop_however_often_it_is_called_and_nothing_after_disposal()
    {
        using var h = DynamicHarness();
        h.Vault.On(Creds, FakeVault.DynamicCreds("v-app-1", "pw-1", "database/creds/app/1", 300));
        var seen = new ConcurrentQueue<DatabaseCredentials>();
        await using (var keeper = new VaultLeaseKeeper(h.Provider, Record(seen)))
        {
            keeper.Start();
            keeper.Start();
            keeper.Start();
            await Waits.ForAsync(() => !seen.IsEmpty);
            await Task.Delay(200, Cancel);

            Assert.Single(seen);
        }

        var disposed = new VaultLeaseKeeper(h.Provider, Record(seen));
        await disposed.DisposeAsync();
        disposed.Start();
        await Task.Delay(200, Cancel);

        Assert.Single(seen);
        Assert.Equal(1, h.Vault.Count(Creds));
    }

    [Fact]
    public void DescribeFailure_names_the_kind_and_never_echoes_another_exception_message()
    {
        Assert.Equal("the vault said no", VaultLeaseKeeper.DescribeFailure(new VaultCredentialException("the vault said no")));
        Assert.Equal(
            "connection failed (ConnectionError)",
            VaultLeaseKeeper.DescribeFailure(new HttpRequestException(HttpRequestError.ConnectionError, "https://vault.test/?token=x")));
        Assert.Equal("InvalidOperationException", VaultLeaseKeeper.DescribeFailure(new InvalidOperationException("https://vault.test/?token=x")));
        Assert.Throws<ArgumentNullException>(() => VaultLeaseKeeper.DescribeFailure(null!));
        Assert.Throws<ArgumentNullException>(() => new VaultLeaseKeeper(null!));
    }

    private static Harness DynamicHarness() => new(o => o.RoleKind = VaultRoleKind.Dynamic);

    private static Func<DatabaseCredentials, CancellationToken, Task> Record(ConcurrentQueue<DatabaseCredentials> seen) => (login, _) =>
    {
        seen.Enqueue(login);
        return Task.CompletedTask;
    };

    // The keeper's wait may start a moment after a read lands, so the clock moves in steps until the condition holds; returns
    // how far it moved.
    private static async Task<TimeSpan> AdvanceUntilAsync(Harness h, TimeSpan step, Func<bool> condition)
    {
        var moved = TimeSpan.Zero;
        for (var i = 0; i < 500; i++)
        {
            for (var poll = 0; poll < 5; poll++)
            {
                if (condition())
                {
                    return moved;
                }

                await Task.Delay(10, Cancel);
            }

            h.Clock.Advance(step);
            moved += step;
        }

        throw new TimeoutException("The condition did not hold in time.");
    }

    private sealed class ListLogger : ILogger
    {
        private readonly ConcurrentQueue<(int Id, LogLevel Level, string Message)> entries = new();

        public IReadOnlyCollection<(int Id, LogLevel Level, string Message)> Entries => entries;

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            entries.Enqueue((eventId.Id, logLevel, formatter(state, exception)));
    }
}
