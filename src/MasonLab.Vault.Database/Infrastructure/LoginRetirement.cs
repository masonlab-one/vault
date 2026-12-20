using MasonLab.Vault.Database.Application;
using MasonLab.Vault.Database.Domain;

namespace MasonLab.Vault.Database.Infrastructure;

/// <summary>
/// Retires the logins a data source or interceptor stopped using: after <see cref="VaultDatabaseOptions.RetiredPoolDrainTime"/>,
/// so connections already handed out can finish, it runs the caller's clean-up (dispose a pool, clear the driver's pool)
/// and, when a dynamic role's login was replaced by a different login, revokes its lease (unless
/// <see cref="VaultDatabaseOptions.RevokeRetiredLeases"/> is off). Thread-safe.
/// </summary>
public sealed class LoginRetirement : IDisposable, IAsyncDisposable
{
    private readonly VaultDatabaseCredentialProvider provider;
    private readonly TimeSpan? drainTime;
    private readonly Lock gate = new();
    // A drain timer is held here: an unreferenced timer can be collected before it fires.
    private readonly Dictionary<Retiring, ITimer?> pending = [];
    private bool disposed;

    /// <summary>Creates the retirement for logins read by <paramref name="provider"/>.</summary>
    /// <param name="provider">The provider of the logins; its clock and options time the drain.</param>
    public LoginRetirement(VaultDatabaseCredentialProvider provider)
    {
        ArgumentNullException.ThrowIfNull(provider);
        this.provider = provider;
    }

    /// <summary>
    /// Creates the retirement for logins read by <paramref name="provider"/>, with a drain time of its own instead of
    /// <see cref="VaultDatabaseOptions.RetiredPoolDrainTime"/>: for clients whose operations can outlast a pool's drain,
    /// such as a MongoDB client's cursors.
    /// </summary>
    /// <param name="provider">The provider of the logins; its clock times the drain.</param>
    /// <param name="drainTime">How long a retired login's clean-up waits; zero or more.</param>
    public LoginRetirement(VaultDatabaseCredentialProvider provider, TimeSpan drainTime)
        : this(provider)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(drainTime, TimeSpan.Zero);
        this.drainTime = drainTime;
    }

    /// <summary>The number of logins waiting for their drain time to end.</summary>
    public int Pending
    {
        get
        {
            lock (gate)
            {
                return pending.Count;
            }
        }
    }

    /// <summary>
    /// Schedules <paramref name="login"/>'s retirement. Its lease is revoked only when <paramref name="replacement"/> is a
    /// different login (a dynamic role's new user name); a static role's old password has no lease. After disposal the
    /// clean-up runs at once.
    /// </summary>
    /// <param name="login">The login no longer used for new connections.</param>
    /// <param name="replacement">The login used instead.</param>
    /// <param name="cleanup">Run once the drain time is over, before the lease is revoked; null for none.</param>
    public void Retire(DatabaseCredentials login, DatabaseCredentials replacement, Func<ValueTask>? cleanup)
    {
        ArgumentNullException.ThrowIfNull(login);
        ArgumentNullException.ThrowIfNull(replacement);
        var revoke = login.LeaseId is not null && provider.Options.RevokeRetiredLeases
            && !string.Equals(login.Username, replacement.Username, StringComparison.Ordinal);
        var retiring = new Retiring(login, cleanup, revoke);
        var drain = drainTime ?? provider.Options.RetiredPoolDrainTime;
        if (string.Equals(login.Username, replacement.Username, StringComparison.Ordinal))
        {
            Log.PasswordReplaced(provider.Logger, login.Username, drain);
        }
        else
        {
            Log.Switched(provider.Logger, replacement.Username, login.Username, drain);
        }

        lock (gate)
        {
            if (!disposed)
            {
                pending[retiring] = null;
            }
        }

        if (!IsPending(retiring))
        {
            RunAsync(retiring, revoke: false).AsTask().GetAwaiter().GetResult();
            return;
        }

        var timer = provider.TimeProvider.CreateTimer(_ => FireAsync(retiring).AsTask().GetAwaiter().GetResult(), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        lock (gate)
        {
            if (!pending.ContainsKey(retiring))
            {
                // Retired meanwhile by a disposal.
                timer.Dispose();
                return;
            }

            pending[retiring] = timer;
        }

        timer.Change(drain, Timeout.InfiniteTimeSpan);
    }

    /// <summary>Runs every pending clean-up now, without revoking leases.</summary>
    public void Dispose()
    {
        foreach (var retiring in TakeAll())
        {
            RunAsync(retiring, revoke: false).AsTask().GetAwaiter().GetResult();
        }
    }

    /// <summary>Runs every pending clean-up now and revokes the leases that were due to be revoked.</summary>
    /// <returns>A task that completes when done.</returns>
    public async ValueTask DisposeAsync()
    {
        foreach (var retiring in TakeAll())
        {
            await RunAsync(retiring, retiring.Revoke).ConfigureAwait(false);
        }
    }

    private bool IsPending(Retiring retiring)
    {
        lock (gate)
        {
            return pending.ContainsKey(retiring);
        }
    }

    private async ValueTask FireAsync(Retiring retiring)
    {
        lock (gate)
        {
            if (!pending.Remove(retiring, out var timer))
            {
                return;
            }

            timer?.Dispose();
        }

        await RunAsync(retiring, retiring.Revoke).ConfigureAwait(false);
    }

    private async ValueTask RunAsync(Retiring retiring, bool revoke)
    {
        if (retiring.Cleanup is { } cleanup)
        {
            try
            {
                await cleanup().ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                // A drain timer must never throw: that would end the process.
                Log.CleanupFailed(provider.Logger, retiring.Login.Username, exception.GetType().Name);
            }
        }

        if (revoke)
        {
            try
            {
                await provider.RevokeAsync(retiring.Login).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                // Same rule as above: a drain timer that fires after the provider was disposed must not end the process.
                Log.RevokeFailed(provider.Logger, retiring.Login.Username, exception.GetType().Name);
            }
        }
    }

    private List<Retiring> TakeAll()
    {
        lock (gate)
        {
            disposed = true;
            var all = new List<Retiring>(pending.Keys);
            foreach (var timer in pending.Values)
            {
                timer?.Dispose();
            }

            pending.Clear();
            return all;
        }
    }

    private sealed class Retiring(DatabaseCredentials login, Func<ValueTask>? cleanup, bool revoke)
    {
        public DatabaseCredentials Login { get; } = login;

        public Func<ValueTask>? Cleanup { get; } = cleanup;

        public bool Revoke { get; } = revoke;
    }
}
