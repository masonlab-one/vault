using MasonLab.Vault.Database.Application;
using MasonLab.Vault.Database.Domain;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace MasonLab.Vault.Database.Infrastructure;

/// <summary>
/// Reads a database login from the vault's database secrets engine and keeps it fresh: a static role's password is read
/// again after each rotation, a dynamic role's lease is renewed and, near its maximum TTL, replaced by a new login, and
/// a login kept in a KV version 2 secret is read again every recheck interval.
/// Concurrent callers share one vault call. Thread-safe; register one per role as a singleton.
/// </summary>
public sealed class VaultDatabaseCredentialProvider : IDisposable
{
    private readonly CredentialLifecycle lifecycle;
    private readonly HttpClient? ownedClient;

    /// <summary>Creates a provider.</summary>
    /// <param name="options">Where the login comes from; checked with <see cref="VaultDatabaseOptions.Validate"/>.</param>
    /// <param name="httpClient">
    /// The client for vault calls, for a custom handler or CA; null creates one with <see cref="VaultDatabaseOptions.RequestTimeout"/>.
    /// The client's own timeout applies when one is given.
    /// </param>
    /// <param name="timeProvider">The clock; null uses the system clock.</param>
    /// <param name="logger">The logger; null logs nothing.</param>
    /// <exception cref="ArgumentException">The options are incomplete or out of range.</exception>
    public VaultDatabaseCredentialProvider(
        VaultDatabaseOptions options,
        HttpClient? httpClient = null,
        TimeProvider? timeProvider = null,
        ILogger<VaultDatabaseCredentialProvider>? logger = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        var problems = options.Validate();
        if (problems.Count > 0)
        {
            throw new ArgumentException("The vault database options are not usable: " + string.Join(" ", problems), nameof(options));
        }

        Options = options;
        TimeProvider = timeProvider ?? TimeProvider.System;
        Logger = (ILogger?)logger ?? NullLogger.Instance;
        if (httpClient is null)
        {
            ownedClient = new HttpClient(new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(5) })
            {
                Timeout = options.RequestTimeout,
            };
        }

        lifecycle = new CredentialLifecycle(new VaultHttpApi(httpClient ?? ownedClient!, options), options, TimeProvider, Logger);
    }

    internal VaultDatabaseCredentialProvider(IVaultApi api, VaultDatabaseOptions options, TimeProvider timeProvider, ILogger? logger = null)
    {
        Options = options;
        TimeProvider = timeProvider;
        Logger = logger ?? NullLogger.Instance;
        lifecycle = new CredentialLifecycle(api, options, timeProvider, Logger);
    }

    /// <summary>The options the provider was created with. Change them before the first read only.</summary>
    public VaultDatabaseOptions Options { get; }

    /// <summary>The login last read, or null before the first read.</summary>
    public DatabaseCredentials? Current => lifecycle.Current;

    /// <summary>
    /// When the provider started serving the held login past its planned end because the vault could not be reached
    /// (<see cref="VaultDatabaseOptions.ServeHeldLoginWhileVaultUnavailable"/>); null while the vault serves logins. A
    /// health check can report Degraded while it is set.
    /// </summary>
    public DateTimeOffset? VaultUnavailableSince => lifecycle.UnavailableSince;

    /// <summary>The clock the provider times logins with; data sources time pool draining with it too.</summary>
    public TimeProvider TimeProvider { get; }

    internal ILogger Logger { get; }

    /// <summary>
    /// The login to use now. Waits for the vault only when there is no login yet or the held one has expired; past its
    /// refresh time the held login is returned while a background refresh runs. With
    /// <see cref="VaultDatabaseOptions.ServeHeldLoginWhileVaultUnavailable"/>, an expired login is returned too while the
    /// vault cannot be reached.
    /// </summary>
    /// <param name="cancellationToken">Stops the wait (not the shared vault call).</param>
    /// <returns>The current login.</returns>
    /// <exception cref="VaultCredentialException">The vault did not serve a login and none can be used.</exception>
    public ValueTask<DatabaseCredentials> GetCredentialsAsync(CancellationToken cancellationToken = default) => lifecycle.GetAsync(cancellationToken);

    /// <summary>The login to use now, blocking only when <see cref="GetCredentialsAsync"/> would wait.</summary>
    /// <returns>The current login.</returns>
    /// <exception cref="VaultCredentialException">The vault did not serve a login and none is held.</exception>
    public DatabaseCredentials GetCredentials() => lifecycle.Get();

    /// <summary>
    /// Marks the held login as rejected (the database refused the password, for example PostgreSQL's 28P01 or SQL Server's
    /// 18456), so the next read goes to the vault; for a dynamic role it issues a new login. A login itself read after a rejection is kept for <see cref="VaultDatabaseOptions.InvalidationGap"/>.
    /// </summary>
    /// <returns>True when the next read goes to the vault.</returns>
    public bool Invalidate() => lifecycle.Invalidate();

    /// <summary>Revokes a dynamic login's lease. Best effort: a failure is logged, never thrown.</summary>
    /// <param name="credentials">The login whose lease to revoke; a static login is ignored.</param>
    /// <param name="cancellationToken">Stops the call.</param>
    /// <returns>A task that completes when the vault answered.</returns>
    public Task RevokeAsync(DatabaseCredentials credentials, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(credentials);
        return lifecycle.RevokeAsync(credentials, cancellationToken);
    }

    /// <summary>Disposes the HTTP client the provider created.</summary>
    public void Dispose() => ownedClient?.Dispose();
}
