using MasonLab.Vault.Database.Application;
using MasonLab.Vault.Database.Domain;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace MasonLab.Vault.Database.Infrastructure;

/// <summary>
/// Keeps a login fresh in the background: reads it from <see cref="VaultDatabaseCredentialProvider"/> again at each
/// <see cref="DatabaseCredentials.RefreshAt"/>, so a dynamic lease is renewed (or the next login issued) and a static
/// password re-read on time even when nothing else reads it.
/// </summary>
/// <remarks>
/// <para>
/// The provider refreshes a login only when it is read. A client that reads the login only when it connects (a message
/// broker or cache connection that stays open for hours) would otherwise let a dynamic lease run out under an open
/// connection. Start one keeper per provider for such a client; the data sources and interceptors of this package read the
/// login at every pool connection and need none.
/// </para>
/// <para>
/// The optional <c>onLogin</c> callback sees every login read, before the next wait, so its holder can move to a new login
/// before the old lease ends (open a new connection, re-authenticate). A failed read or callback is logged with
/// <see cref="DescribeFailure"/> and tried again after <see cref="VaultDatabaseOptions.FailureRetryDelay"/>; the loop never
/// throws. Thread-safe.
/// </para>
/// </remarks>
public sealed class VaultLeaseKeeper : IAsyncDisposable
{
    /// <summary>How often a login past its refresh time is read again while the loop runs.</summary>
    internal static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(1);

    private readonly VaultDatabaseCredentialProvider provider;
    private readonly Func<DatabaseCredentials, CancellationToken, Task>? onLogin;
    private readonly ILogger logger;
    private readonly CancellationTokenSource stopping = new();
    private readonly Lock gate = new();
    private Task? loop;
    private bool disposed;

    /// <summary>Creates a keeper; it reads nothing until <see cref="Start"/>.</summary>
    /// <param name="provider">The provider whose login is kept fresh; its clock times the reads and its options the retry.</param>
    /// <param name="onLogin">
    /// Runs with every login read and the keeper's stopping token; null reads only. An exception it throws is logged and the
    /// read tried again later.
    /// </param>
    /// <param name="logger">The logger for failed reads; null logs nothing.</param>
    public VaultLeaseKeeper(
        VaultDatabaseCredentialProvider provider,
        Func<DatabaseCredentials, CancellationToken, Task>? onLogin = null,
        ILogger? logger = null)
    {
        ArgumentNullException.ThrowIfNull(provider);
        this.provider = provider;
        this.onLogin = onLogin;
        this.logger = logger ?? NullLogger.Instance;
    }

    /// <summary>
    /// Starts the background loop: the first read runs at once, the next at each login's refresh time. Later calls, and
    /// calls after <see cref="DisposeAsync"/>, do nothing.
    /// </summary>
    public void Start()
    {
        lock (gate)
        {
            if (loop is null && !disposed)
            {
                loop = Task.Run(() => RunAsync(stopping.Token), CancellationToken.None);
            }
        }
    }

    /// <summary>Stops the loop, cancelling a read or callback in progress, and waits for it. Revokes nothing.</summary>
    /// <returns>A task that completes when the loop has stopped.</returns>
    public async ValueTask DisposeAsync()
    {
        Task? running;
        lock (gate)
        {
            if (disposed)
            {
                return;
            }

            disposed = true;
            running = loop;
        }

        await stopping.CancelAsync().ConfigureAwait(false);
        if (running is not null)
        {
            await running.ConfigureAwait(false);
        }

        stopping.Dispose();
    }

    /// <summary>
    /// Describes a failure for a log message by its kind: a vault error's own message (which never holds a secret), the kind
    /// of a failed connection, or the exception's type name. Never the message of another exception, which could carry a URL
    /// with a query.
    /// </summary>
    /// <param name="exception">The failure.</param>
    /// <returns>Text that is safe to log.</returns>
    public static string DescribeFailure(Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);
        return CredentialLifecycle.Describe(exception);
    }

    private async Task RunAsync(CancellationToken cancellationToken)
    {
        var time = provider.TimeProvider;
        while (!cancellationToken.IsCancellationRequested)
        {
            TimeSpan wait;
            try
            {
                var login = await provider.GetCredentialsAsync(cancellationToken).ConfigureAwait(false);
                if (onLogin is not null)
                {
                    await onLogin(login, cancellationToken).ConfigureAwait(false);
                }

                var now = time.GetUtcNow();
                wait = login.RefreshAt > now ? login.RefreshAt - now : PollInterval;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                // A background loop must never end the process: log and try again.
                wait = provider.Options.FailureRetryDelay > PollInterval ? provider.Options.FailureRetryDelay : PollInterval;
                Log.KeepFreshFailed(logger, wait, DescribeFailure(exception));
            }

            try
            {
                await Task.Delay(wait, time, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }
}
