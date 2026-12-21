using MasonLab.Vault.Database.Domain;
using MasonLab.Vault.Database.Infrastructure;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using StackExchange.Redis;

namespace MasonLab.Vault.Redis;

/// <summary>
/// Holds the StackExchange.Redis <see cref="IConnectionMultiplexer"/> of a static or dynamic role of the vault's
/// <c>redis-database-plugin</c>. One multiplexer serves the holder's whole life: StackExchange.Redis reads the user name
/// and password from its configuration at every handshake, and can re-authenticate open connections in place, so a new
/// login never needs a new multiplexer. When the vault serves a new login, it is written into the multiplexer's
/// configuration; a dynamic role's new user is also signed in on the open connections (<c>AUTH</c>), and the replaced
/// lease is revoked after <see cref="VaultRedisConnectionOptions.RetiredLoginDrainTime"/>. A rotated static password
/// needs no <c>AUTH</c>: Redis keeps open connections signed in when a password changes, and only a reconnect uses the
/// new one. When the multiplexer stays disconnected (Redis rejects the login on reconnect with <c>WRONGPASS</c>: the
/// password was rotated before the holder read it, or the user was deleted), the holder checks the login and, if Redis
/// rejects it, reads it from the vault again; the multiplexer's own reconnect then signs in with it.
/// <see cref="ExecuteAsync{TResult}"/> also retries an operation once after such a recovery. Thread-safe; register one
/// per role as a singleton.
/// </summary>
public sealed class VaultRedisConnection : IDisposable, IAsyncDisposable
{
    /// <summary>
    /// The name of the <see cref="Database.Application.VaultDatabaseOptions"/> instance <c>AddVaultRedis</c> reads, and
    /// the usual configuration section: <c>VaultRedis</c>. Named, so an application can read a database login and a Redis
    /// user from the vault side by side.
    /// </summary>
    public const string OptionsName = "VaultRedis";

    /// <summary>The longest wait between two checks of the login while the multiplexer stays disconnected.</summary>
    internal static readonly TimeSpan MaxCheckInterval = TimeSpan.FromMinutes(1);

    private readonly ConfigurationOptions configuration;
    private readonly LoginRetirement retirement;
    private readonly VaultLeaseKeeper? keeper;
    private readonly ILogger logger;
    private readonly bool ownsProvider;
    private readonly SemaphoreSlim connecting = new(1, 1);
    private readonly CancellationTokenSource stopping = new();
    private readonly Lock gate = new();
    private IConnectionMultiplexer? multiplexer;
    private DatabaseCredentials? login;
    private Task reauthentication = Task.CompletedTask;
    private Task? checking;
    private bool recheck;
    private bool disposed;

    private VaultRedisConnection(ConfigurationOptions configuration, VaultDatabaseCredentialProvider provider, VaultRedisConnectionOptions options, ILogger logger, bool ownsProvider)
    {
        this.configuration = configuration;
        this.logger = logger;
        this.ownsProvider = ownsProvider;
        Provider = provider;
        Options = options;
        retirement = new LoginRetirement(provider, options.RetiredLoginDrainTime);
        keeper = options.KeepLoginFresh ? new VaultLeaseKeeper(provider, (fresh, _) => Apply(fresh), logger) : null;
    }

    /// <summary>The provider of the login.</summary>
    public VaultDatabaseCredentialProvider Provider { get; }

    /// <summary>The options the holder was created with.</summary>
    public VaultRedisConnectionOptions Options { get; }

    /// <summary>Opens a multiplexer; replaced in unit tests, which run without Redis.</summary>
    internal Func<ConfigurationOptions, CancellationToken, Task<IConnectionMultiplexer>> Connect { get; set; } =
        static async (options, _) => await ConnectionMultiplexer.ConnectAsync(options).ConfigureAwait(false);

    /// <summary>Signs the open connections in again with the configuration's login; replaced in unit tests.</summary>
    internal Func<IConnectionMultiplexer, Task<int>> Reauthenticate { get; set; } =
        static multiplexer => multiplexer.ReauthenticateAsync(ReauthenticateOptions.AllowReconnect);

    /// <summary>The number of replaced logins waiting for their drain time to end.</summary>
    internal int Retiring => retirement.Pending;

    /// <summary>The login written into the multiplexer's configuration; null before the first use.</summary>
    internal DatabaseCredentials? CurrentLogin
    {
        get
        {
            lock (gate)
            {
                return login;
            }
        }
    }

    /// <summary>The configuration the multiplexer was opened with; the holder writes the login into it.</summary>
    internal ConfigurationOptions Configuration => configuration;

    /// <summary>Creates the holder. Nothing is read from the vault until the first use.</summary>
    /// <param name="configuration">
    /// A StackExchange.Redis configuration string (<c>host:port,ssl=true,...</c>); a user name or password in it is
    /// replaced by the vault's login.
    /// </param>
    /// <param name="provider">The provider of the login; the holder does not dispose it.</param>
    /// <param name="options">How the login is followed and retired; null uses the defaults.</param>
    /// <param name="logger">The logger; null logs nothing.</param>
    /// <returns>The holder.</returns>
    /// <exception cref="ArgumentException">The options are out of range, or the configuration names a Sentinel service.</exception>
    public static VaultRedisConnection Create(
        string configuration,
        VaultDatabaseCredentialProvider provider,
        VaultRedisConnectionOptions? options,
        ILogger<VaultRedisConnection>? logger)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(configuration);
        return Create(ConfigurationOptions.Parse(configuration), provider, options, logger);
    }

    /// <summary>Creates the holder over a configuration built in code. Nothing is read from the vault until the first use.</summary>
    /// <param name="configuration">
    /// The StackExchange.Redis configuration (endpoints, TLS, timeouts); copied, so the caller's instance is never changed.
    /// Its user name and password are replaced by the vault's login.
    /// </param>
    /// <param name="provider">The provider of the login; the holder does not dispose it.</param>
    /// <param name="options">How the login is followed and retired; null uses the defaults.</param>
    /// <param name="logger">The logger; null logs nothing.</param>
    /// <returns>The holder.</returns>
    /// <exception cref="ArgumentException">The options are out of range, or the configuration names a Sentinel service.</exception>
    public static VaultRedisConnection Create(
        ConfigurationOptions configuration,
        VaultDatabaseCredentialProvider provider,
        VaultRedisConnectionOptions? options,
        ILogger<VaultRedisConnection>? logger) =>
        Create(configuration, provider, options, logger, ownsProvider: false);

    /// <summary>
    /// True when Redis rejected the login, anywhere in the exception chain: a <see cref="RedisConnectionException"/> with
    /// <see cref="ConnectionFailureType.AuthenticationFailure"/>, or a <see cref="RedisServerException"/> of kind
    /// <see cref="RedisErrorKind.NoAuth"/> or <see cref="RedisErrorKind.WrongPass"/>. A missing permission
    /// (<c>NOPERM</c>) is not a rejected login. StackExchange.Redis keeps reporting a multiplexer's first authentication
    /// failure in later connection errors, so the holder confirms a rejection with a fresh sign-in before it reads the
    /// vault again.
    /// </summary>
    /// <param name="exception">The exception an operation threw.</param>
    /// <returns>True for a rejected login.</returns>
    public static bool IsAuthenticationFailure(Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);
        return Matches(exception, depth: 0);
    }

    /// <summary>
    /// The multiplexer, connected at the first call. Later calls return the same instance, and also hand the vault's
    /// current login to it (renewing the lease when due). Blocks only when the vault must be asked or the first connect
    /// is running; prefer <see cref="GetMultiplexerAsync"/> on async paths.
    /// </summary>
    /// <returns>The multiplexer; it stays the same for the holder's life, so it can be kept.</returns>
    /// <exception cref="VaultCredentialException">The vault did not serve a login.</exception>
    /// <exception cref="RedisConnectionException">Redis could not be reached, or rejected a fresh login too.</exception>
    public IConnectionMultiplexer GetMultiplexer()
    {
        var fresh = Provider.GetCredentials();
        return Existing(fresh) ?? ConnectAsync(fresh, CancellationToken.None).GetAwaiter().GetResult();
    }

    /// <summary>
    /// The multiplexer, connected at the first call. Later calls return the same instance, and also hand the vault's
    /// current login to it (renewing the lease when due).
    /// </summary>
    /// <param name="cancellationToken">Stops the wait for the vault and for the first connect.</param>
    /// <returns>The multiplexer; it stays the same for the holder's life, so it can be kept.</returns>
    /// <exception cref="VaultCredentialException">The vault did not serve a login.</exception>
    /// <exception cref="RedisConnectionException">Redis could not be reached, or rejected a fresh login too.</exception>
    public async ValueTask<IConnectionMultiplexer> GetMultiplexerAsync(CancellationToken cancellationToken = default)
    {
        var fresh = await Provider.GetCredentialsAsync(cancellationToken).ConfigureAwait(false);
        return Existing(fresh) ?? await ConnectAsync(fresh, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Runs <paramref name="operation"/> on the multiplexer and, when it fails because Redis rejected the login, or
    /// with a connection failure (Redis closes a deleted user's connections), and a check confirms the login was rejected
    /// and a fresh one was read from the vault, runs it once more. The operation may run twice: keep it to steps that are
    /// safe to repeat.
    /// </summary>
    /// <param name="operation">The operation, given the multiplexer and the cancellation token.</param>
    /// <param name="cancellationToken">Stops the operation.</param>
    /// <returns>A task that completes when the operation has.</returns>
    public Task ExecuteAsync(Func<IConnectionMultiplexer, CancellationToken, Task> operation, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(operation);
        return ExecuteAsync<object?>(
            async (connection, token) =>
            {
                await operation(connection, token).ConfigureAwait(false);
                return null;
            },
            cancellationToken);
    }

    /// <summary>
    /// Runs <paramref name="operation"/> on the multiplexer and, when it fails because Redis rejected the login, or
    /// with a connection failure (Redis closes a deleted user's connections), and a check confirms the login was rejected
    /// and a fresh one was read from the vault, runs it once more. The operation may run twice: keep it to steps that are
    /// safe to repeat.
    /// </summary>
    /// <typeparam name="TResult">The operation's result.</typeparam>
    /// <param name="operation">The operation, given the multiplexer and the cancellation token.</param>
    /// <param name="cancellationToken">Stops the operation.</param>
    /// <returns>The operation's result.</returns>
    public async Task<TResult> ExecuteAsync<TResult>(Func<IConnectionMultiplexer, CancellationToken, Task<TResult>> operation, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(operation);
        var connection = await GetMultiplexerAsync(cancellationToken).ConfigureAwait(false);
        var used = CurrentLogin;
        try
        {
            return await operation(connection, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (used is not null && (IsAuthenticationFailure(exception) || exception is RedisConnectionException))
        {
            // A revoked user's connections are closed by Redis, so a command already on its way fails with a closed
            // socket, not with an authentication error. Either way the probe decides whether the login was rejected.
            if (!await RecoveredAsync(used, cancellationToken).ConfigureAwait(false))
            {
                throw;
            }

            return await operation(connection, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Closes the multiplexer and ends the background work, without revoking leases.</summary>
    public void Dispose()
    {
        if (StopAsync().GetAwaiter().GetResult() is null)
        {
            return;
        }

        retirement.Dispose();
        Release();
    }

    /// <summary>
    /// Closes the multiplexer and, for a dynamic role with
    /// <see cref="Database.Application.VaultDatabaseOptions.RevokeRetiredLeases"/> on, revokes the leases of the current
    /// and the retiring users, so the vault deletes them from Redis.
    /// </summary>
    /// <returns>A task that completes when done.</returns>
    public async ValueTask DisposeAsync()
    {
        if (await StopAsync().ConfigureAwait(false) is not { } stopped)
        {
            return;
        }

        await retirement.DisposeAsync().ConfigureAwait(false);
        if (stopped.Held is { LeaseId: not null } held && Provider.Options.RevokeRetiredLeases)
        {
            await Provider.RevokeAsync(held, CancellationToken.None).ConfigureAwait(false);
        }

        Release();
    }

    internal static VaultRedisConnection Create(
        ConfigurationOptions configuration,
        VaultDatabaseCredentialProvider provider,
        VaultRedisConnectionOptions? options,
        ILogger? logger,
        bool ownsProvider)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentNullException.ThrowIfNull(provider);
        options ??= new VaultRedisConnectionOptions();
        var problems = options.Validate();
        if (problems.Count > 0)
        {
            throw new ArgumentException("The vault Redis options are not usable: " + string.Join(" ", problems), nameof(options));
        }

        var own = configuration.Clone();
        options.ConfigureOptions?.Invoke(own);
        if (!string.IsNullOrEmpty(own.ServiceName))
        {
            // StackExchange.Redis connects to Sentinel through a copy of the configuration, which the holder could not
            // write the login into.
            throw new ArgumentException("Redis Sentinel configurations (serviceName) are not supported; connect to the primary's endpoints.", nameof(configuration));
        }

        own.User = null;
        own.Password = null;
        return new VaultRedisConnection(own, provider, options, logger ?? NullLogger.Instance, ownsProvider);
    }

    private static bool Matches(Exception exception, int depth)
    {
        // A depth cap: an exception graph is a tree in practice, but nothing guarantees it.
        if (depth > 16)
        {
            return false;
        }

        switch (exception)
        {
            case RedisConnectionException { FailureType: ConnectionFailureType.AuthenticationFailure }:
            case RedisServerException { Kind: RedisErrorKind.NoAuth or RedisErrorKind.WrongPass }:
                return true;
            case AggregateException aggregate:
                return aggregate.InnerExceptions.Any(inner => Matches(inner, depth + 1));
            default:
                return exception.InnerException is { } next && Matches(next, depth + 1);
        }
    }

    private static bool Same(DatabaseCredentials a, DatabaseCredentials b) =>
        string.Equals(a.Username, b.Username, StringComparison.Ordinal)
        && string.Equals(a.Password, b.Password, StringComparison.Ordinal);

    private IConnectionMultiplexer? Existing(DatabaseCredentials fresh)
    {
        IConnectionMultiplexer? held;
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            held = multiplexer;
        }

        if (held is not null)
        {
            _ = Apply(fresh);
        }

        return held;
    }

    private async Task<IConnectionMultiplexer> ConnectAsync(DatabaseCredentials fresh, CancellationToken cancellationToken)
    {
        await connecting.WaitAsync(cancellationToken).ConfigureAwait(false);
        IConnectionMultiplexer opened;
        try
        {
            if (Existing(fresh) is { } connected)
            {
                return connected;
            }

            _ = Apply(fresh);
            try
            {
                opened = await Connect(configuration, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (IsAuthenticationFailure(exception) && ShouldRetry(fresh))
            {
                // Redis rejected the login (rotated or deleted by hand): read a fresh one and connect once more.
                fresh = await Provider.GetCredentialsAsync(cancellationToken).ConfigureAwait(false);
                _ = Apply(fresh);
                opened = await Connect(configuration, cancellationToken).ConfigureAwait(false);
            }

            bool late;
            lock (gate)
            {
                late = disposed;
                if (!late)
                {
                    multiplexer = opened;
                }
            }

            if (late)
            {
                await CloseAsync(opened).ConfigureAwait(false);
                throw new ObjectDisposedException(nameof(VaultRedisConnection));
            }
        }
        finally
        {
            connecting.Release();
        }

        opened.ConnectionFailed += OnConnectionFailed;
        Log.Connected(logger, fresh.Username);
        keeper?.Start();
        if (!opened.IsConnected)
        {
            // AbortOnConnectFail off: the multiplexer keeps trying in the background, maybe with a rejected login.
            ScheduleCheck();
        }

        return opened;
    }

    /// <summary>Writes a login into the configuration and, for a new dynamic user, signs the open connections in with it.</summary>
    private Task Apply(DatabaseCredentials fresh)
    {
        DatabaseCredentials? held;
        lock (gate)
        {
            held = login;
            if (disposed || (held is not null && (Same(held, fresh) || fresh.IssuedAt < held.IssuedAt)))
            {
                return Task.CompletedTask;
            }

            // The password first: a handshake that reads the pair between the two writes signs in with a mismatched
            // pair once (WRONGPASS), and the multiplexer's next reconnect reads the matching one.
            configuration.Password = fresh.Password;
            configuration.User = fresh.Username;
            login = fresh;
            if (held is not null && !string.Equals(held.Username, fresh.Username, StringComparison.Ordinal))
            {
                var previous = reauthentication;
                var connection = multiplexer;
                var replaced = held;
                reauthentication = Task.Run(() => SwitchUserAsync(previous, connection, replaced, fresh), CancellationToken.None);
                return reauthentication;
            }
        }

        if (held is not null)
        {
            Log.PasswordRotated(logger, fresh.Username);
        }

        return Task.CompletedTask;
    }

    private async Task SwitchUserAsync(Task previous, IConnectionMultiplexer? connection, DatabaseCredentials replaced, DatabaseCredentials fresh)
    {
        // One switch at a time, in order: each AUTH reads the configuration's login of the moment anyway.
        await previous.ConfigureAwait(false);
        if (connection is not null)
        {
            try
            {
                var count = await Reauthenticate(connection).ConfigureAwait(false);
                Log.Reauthenticated(logger, count, fresh.Username);
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                // A connection that kept the old user is closed by Redis when that user's lease is revoked, and
                // reconnects with the new one.
                Log.ReauthenticateFailed(logger, fresh.Username, VaultLeaseKeeper.DescribeFailure(exception));
            }
        }

        retirement.Retire(replaced, fresh, cleanup: null);
    }

    private void OnConnectionFailed(object? sender, ConnectionFailedEventArgs args) => ScheduleCheck();

    /// <summary>Starts the check of a disconnected multiplexer's login, or asks a running one to keep going.</summary>
    internal void ScheduleCheck()
    {
        lock (gate)
        {
            if (disposed)
            {
                return;
            }

            if (checking is { IsCompleted: false })
            {
                recheck = true;
                return;
            }

            recheck = false;
            checking = Task.Run(() => CheckWhileDisconnectedAsync(stopping.Token), CancellationToken.None);
        }
    }

    private async Task CheckWhileDisconnectedAsync(CancellationToken cancellationToken)
    {
        var delay = Options.RejectedLoginCheckDelay;
        try
        {
            while (true)
            {
                await Task.Delay(delay, Provider.TimeProvider, cancellationToken).ConfigureAwait(false);
                IConnectionMultiplexer? connection;
                lock (gate)
                {
                    connection = multiplexer;
                    if (connection is null || connection.IsConnected)
                    {
                        if (!recheck)
                        {
                            return;
                        }

                        // A failure reported while this check ran: look again after the first delay.
                        recheck = false;
                        delay = Options.RejectedLoginCheckDelay;
                        continue;
                    }
                }

                await CheckLoginAsync(cancellationToken).ConfigureAwait(false);
                delay = delay * 2 < MaxCheckInterval ? delay * 2 : MaxCheckInterval;
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Disposed.
        }
    }

    private async Task<bool> RecoveredAsync(DatabaseCredentials used, CancellationToken cancellationToken)
    {
        // A check or another caller may have replaced the login already: retry with that one.
        if (CurrentLogin is { } now && !Same(now, used))
        {
            return true;
        }

        return await CheckLoginAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Signs in with the current login on a second, short-lived multiplexer; when Redis rejects it, reads the login from
    /// the vault again and writes it into the holder's configuration. A fresh multiplexer reports exactly why it could not
    /// connect, where the held one keeps reporting its first authentication failure.
    /// </summary>
    /// <returns>True when the login was rejected and a different one is now in place.</returns>
    internal async Task<bool> CheckLoginAsync(CancellationToken cancellationToken)
    {
        DatabaseCredentials? probed;
        ConfigurationOptions probe;
        lock (gate)
        {
            probed = login;
            probe = configuration.Clone();
        }

        if (probed is null)
        {
            return false;
        }

        probe.AbortOnConnectFail = true;
        probe.ConnectRetry = 1;
        try
        {
            var connection = await Connect(probe, cancellationToken).ConfigureAwait(false);
            await CloseAsync(connection).ConfigureAwait(false);
            return false;
        }
        catch (Exception exception) when (IsAuthenticationFailure(exception))
        {
            if (!ShouldRetry(probed))
            {
                return false;
            }

            var fresh = await Provider.GetCredentialsAsync(cancellationToken).ConfigureAwait(false);
            await Apply(fresh).ConfigureAwait(false);
            return CurrentLogin is { } now && !Same(now, probed);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // Redis unreachable, or anything else that is not a rejected login: the multiplexer keeps retrying.
            Log.CheckFailed(logger, probed.Username, VaultLeaseKeeper.DescribeFailure(exception));
            return false;
        }
    }

    private bool ShouldRetry(DatabaseCredentials used)
    {
        // A check or another caller may have invalidated and refreshed the login already: use that one.
        var invalidated = Provider.Invalidate();
        if (invalidated)
        {
            Log.Rejected(logger, used.Username);
        }

        return invalidated || Provider.Current is not { } now || !Same(now, used);
    }

    private async ValueTask CloseAsync(IConnectionMultiplexer connection)
    {
        try
        {
            await connection.CloseAsync(allowCommandsToComplete: true).ConfigureAwait(false);
            await connection.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // Closing must not throw: a disposed or broken multiplexer is closed already.
            Log.CloseFailed(logger, exception.GetType().Name);
        }
    }

    /// <summary>Stops the background work and closes the multiplexer; null when the holder was disposed already.</summary>
    private async Task<Stopped?> StopAsync()
    {
        IConnectionMultiplexer? connection;
        DatabaseCredentials? held;
        Task? check;
        Task switching;
        lock (gate)
        {
            if (disposed)
            {
                return null;
            }

            disposed = true;
            connection = multiplexer;
            multiplexer = null;
            held = login;
            check = checking;
            switching = reauthentication;
        }

        await stopping.CancelAsync().ConfigureAwait(false);
        if (keeper is not null)
        {
            await keeper.DisposeAsync().ConfigureAwait(false);
        }

        if (check is not null)
        {
            await check.ConfigureAwait(false);
        }

        await switching.ConfigureAwait(false);
        if (connection is not null)
        {
            connection.ConnectionFailed -= OnConnectionFailed;
            await CloseAsync(connection).ConfigureAwait(false);
        }

        return new Stopped(held);
    }

    private void Release()
    {
        stopping.Dispose();
        if (ownsProvider)
        {
            Provider.Dispose();
        }
    }

    private sealed record Stopped(DatabaseCredentials? Held);
}
