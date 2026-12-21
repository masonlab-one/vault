using MasonLab.Vault.Database.Domain;
using MasonLab.Vault.Database.Infrastructure;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;
using RabbitMQ.Client.Exceptions;

namespace MasonLab.Vault.RabbitMQ;

/// <summary>
/// Holds the RabbitMQ connection of the vault's current user, from a dynamic role of the RabbitMQ secrets engine. A
/// RabbitMQ connection keeps the user it signed in with, and the engine issues a new user per lease, so each user gets
/// its own connection: when the vault issues a new user (the role's max TTL caps the lease, the lease was lost, or
/// RabbitMQ refused the user with <c>ACCESS_REFUSED</c>), the next read opens a new connection with it, runs
/// <see cref="VaultRabbitMQConnectionOptions.ConnectionOpened"/> on it, and closes the replaced one after
/// <see cref="VaultRabbitMQConnectionOptions.RetiredConnectionDrainTime"/>, revoking its lease. With
/// <see cref="VaultRabbitMQConnectionOptions.KeepLoginFresh"/> on, the lease is renewed and the switch made in the
/// background too. RabbitMQ closes a connection at once when its user is deleted (<c>320 CONNECTION_FORCED</c>, user
/// is deleted): that marks the login rejected, and <see cref="ExecuteAsync{TResult}"/> retries once on a fresh
/// connection. A connection read from <see cref="GetConnectionAsync"/> is a snapshot: read it again for each unit of
/// work, or set up long-lived channels and consumers in <see cref="VaultRabbitMQConnectionOptions.ConnectionOpened"/>.
/// Thread-safe; register one per role as a singleton.
/// </summary>
public sealed class VaultRabbitMQConnection : IDisposable, IAsyncDisposable
{
    /// <summary>
    /// The name of the <see cref="Database.Application.VaultDatabaseOptions"/> instance <c>AddVaultRabbitMQ</c> reads, and
    /// the usual configuration section: <c>VaultRabbitMQ</c>. Named, so an application can read a database login and a
    /// RabbitMQ user from the vault side by side.
    /// </summary>
    public const string OptionsName = "VaultRabbitMQ";

    /// <summary>The usual mount path of the RabbitMQ secrets engine: <c>rabbitmq</c>.</summary>
    public const string DefaultMount = "rabbitmq";

    /// <summary>AMQP's <c>CONNECTION_FORCED</c> reply code, with which RabbitMQ closes the connections of a deleted user.</summary>
    public const int ConnectionForcedCode = 320;

    private const string UserDeleted = " is deleted";

    private readonly ConnectionFactory factory;
    private readonly LoginRetirement retirement;
    private readonly VaultLeaseKeeper? keeper;
    private readonly ILogger logger;
    private readonly bool ownsProvider;
    private readonly SemaphoreSlim opening = new(1, 1);
    private readonly Lock gate = new();
    private Held? current;
    private bool disposed;

    private VaultRabbitMQConnection(ConnectionFactory factory, VaultDatabaseCredentialProvider provider, VaultRabbitMQConnectionOptions options, ILogger logger, bool ownsProvider)
    {
        this.factory = factory;
        this.logger = logger;
        this.ownsProvider = ownsProvider;
        Provider = provider;
        Options = options;
        retirement = new LoginRetirement(provider, options.RetiredConnectionDrainTime);
        keeper = options.KeepLoginFresh ? new VaultLeaseKeeper(provider, async (login, token) => await HeldForAsync(login, token).ConfigureAwait(false), logger) : null;
    }

    /// <summary>The provider of the login.</summary>
    public VaultDatabaseCredentialProvider Provider { get; }

    /// <summary>The options the holder was created with.</summary>
    public VaultRabbitMQConnectionOptions Options { get; }

    /// <summary>Opens a connection with the factory; replaced in unit tests, which run without a broker.</summary>
    internal Func<ConnectionFactory, CancellationToken, Task<IConnection>> Connect { get; set; } =
        static (factory, cancellationToken) => factory.CreateConnectionAsync(cancellationToken);

    /// <summary>The number of replaced connections waiting for their drain time to end.</summary>
    internal int Retiring => retirement.Pending;

    /// <summary>The login the current connection last signed in with; null before the first open.</summary>
    internal DatabaseCredentials? CurrentLogin
    {
        get
        {
            lock (gate)
            {
                return current?.Credentials.Login;
            }
        }
    }

    /// <summary>Creates the holder. Nothing is read from the vault until the first use.</summary>
    /// <param name="connectionString">
    /// An <c>amqp://</c> or <c>amqps://</c> URI (host, port, virtual host); a user name or password in it is replaced by
    /// the vault's user.
    /// </param>
    /// <param name="provider">The provider of the login, for a dynamic role; the holder does not dispose it.</param>
    /// <param name="options">How connections are opened and retired; null uses the defaults.</param>
    /// <param name="logger">The logger; null logs nothing.</param>
    /// <returns>The holder.</returns>
    /// <exception cref="ArgumentException">The options are out of range, or the role is not dynamic.</exception>
    public static VaultRabbitMQConnection Create(
        string connectionString,
        VaultDatabaseCredentialProvider provider,
        VaultRabbitMQConnectionOptions? options,
        ILogger<VaultRabbitMQConnection>? logger)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        return Create(new ConnectionFactory { Uri = new Uri(connectionString) }, provider, options, logger);
    }

    /// <summary>
    /// Creates the holder over a factory built in code. The holder takes the factory over: it sets the factory's
    /// <see cref="ConnectionFactory.CredentialsProvider"/> for each connection it opens, so do not share the factory.
    /// Nothing is read from the vault until the first use.
    /// </summary>
    /// <param name="factory">The connection factory (host, virtual host, TLS, recovery); its user name and password are not used.</param>
    /// <param name="provider">The provider of the login, for a dynamic role; the holder does not dispose it.</param>
    /// <param name="options">How connections are opened and retired; null uses the defaults.</param>
    /// <param name="logger">The logger; null logs nothing.</param>
    /// <returns>The holder.</returns>
    /// <exception cref="ArgumentException">The options are out of range, or the role is not dynamic.</exception>
    public static VaultRabbitMQConnection Create(
        ConnectionFactory factory,
        VaultDatabaseCredentialProvider provider,
        VaultRabbitMQConnectionOptions? options,
        ILogger<VaultRabbitMQConnection>? logger) =>
        Create(factory, provider, options, logger, ownsProvider: false);

    /// <summary>
    /// True when RabbitMQ refused or dropped the vault's user, anywhere in the exception chain: an
    /// <see cref="AuthenticationFailureException"/> (<c>ACCESS_REFUSED</c> at the handshake, wrapped in a
    /// <see cref="BrokerUnreachableException"/> by the factory), or an <see cref="OperationInterruptedException"/> (or
    /// <see cref="AlreadyClosedException"/>) whose connection was closed with <see cref="ConnectionForcedCode"/> because
    /// its user was deleted. A refused permission on a channel (<c>403</c> on a queue or exchange) is not a refused user.
    /// </summary>
    /// <param name="exception">The exception an operation threw.</param>
    /// <returns>True for a refused or deleted user.</returns>
    public static bool IsAuthenticationFailure(Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);
        return Matches(exception, depth: 0);
    }

    /// <summary>The connection of the current user, opened at its first use or when the vault issued a new user.</summary>
    /// <param name="cancellationToken">Stops the wait for the vault and the open.</param>
    /// <returns>The connection; a snapshot, closed after the drain time once the user changes.</returns>
    /// <exception cref="VaultCredentialException">The vault did not serve a login.</exception>
    /// <exception cref="BrokerUnreachableException">RabbitMQ could not be reached, or refused a fresh user too.</exception>
    public async ValueTask<IConnection> GetConnectionAsync(CancellationToken cancellationToken = default) =>
        (await HeldAsync(cancellationToken).ConfigureAwait(false)).Connection;

    /// <summary>
    /// Runs <paramref name="operation"/> on the current user's connection and, when RabbitMQ refused or dropped the user,
    /// runs it once more on the connection of a fresh user. The operation may run twice: keep it to steps that are safe
    /// to repeat (a publish that failed because the connection was closed may still have reached the broker).
    /// </summary>
    /// <param name="operation">The operation, given the connection to use and the cancellation token.</param>
    /// <param name="cancellationToken">Stops the operation.</param>
    /// <returns>A task that completes when the operation has.</returns>
    public Task ExecuteAsync(Func<IConnection, CancellationToken, Task> operation, CancellationToken cancellationToken)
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
    /// Runs <paramref name="operation"/> on the current user's connection and, when RabbitMQ refused or dropped the user,
    /// runs it once more on the connection of a fresh user. The operation may run twice: keep it to steps that are safe
    /// to repeat.
    /// </summary>
    /// <typeparam name="TResult">The operation's result.</typeparam>
    /// <param name="operation">The operation, given the connection to use and the cancellation token.</param>
    /// <param name="cancellationToken">Stops the operation.</param>
    /// <returns>The operation's result.</returns>
    public async Task<TResult> ExecuteAsync<TResult>(Func<IConnection, CancellationToken, Task<TResult>> operation, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(operation);
        var held = await HeldAsync(cancellationToken).ConfigureAwait(false);
        var used = held.Credentials.Login;
        try
        {
            return await operation(held.Connection, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (IsAuthenticationFailure(exception) && ShouldRetry(used))
        {
            var fresh = await HeldAsync(cancellationToken).ConfigureAwait(false);
            return await operation(fresh.Connection, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Closes every connection now, the retiring ones included, without revoking leases.</summary>
    public void Dispose()
    {
        keeper?.DisposeAsync().AsTask().GetAwaiter().GetResult();
        if (TakeCurrent() is { } held)
        {
            CloseAsync(held).AsTask().GetAwaiter().GetResult();
        }

        retirement.Dispose();
        if (ownsProvider)
        {
            Provider.Dispose();
        }
    }

    /// <summary>
    /// Closes every connection and, with <see cref="Database.Application.VaultDatabaseOptions.RevokeRetiredLeases"/> on,
    /// revokes the leases of the current and the retiring users, so RabbitMQ deletes them.
    /// </summary>
    /// <returns>A task that completes when done.</returns>
    public async ValueTask DisposeAsync()
    {
        if (keeper is not null)
        {
            await keeper.DisposeAsync().ConfigureAwait(false);
        }

        var held = TakeCurrent();
        if (held is not null)
        {
            await CloseAsync(held).ConfigureAwait(false);
        }

        await retirement.DisposeAsync().ConfigureAwait(false);
        if (held is not null && Provider.Options.RevokeRetiredLeases)
        {
            await Provider.RevokeAsync(held.Credentials.Login).ConfigureAwait(false);
        }

        if (ownsProvider)
        {
            Provider.Dispose();
        }
    }

    internal static VaultRabbitMQConnection Create(
        ConnectionFactory factory,
        VaultDatabaseCredentialProvider provider,
        VaultRabbitMQConnectionOptions? options,
        ILogger? logger,
        bool ownsProvider)
    {
        ArgumentNullException.ThrowIfNull(factory);
        ArgumentNullException.ThrowIfNull(provider);
        VaultRabbitMQCredentialsProvider.RequireDynamic(provider, nameof(provider));
        options ??= new VaultRabbitMQConnectionOptions();
        var problems = options.Validate();
        if (problems.Count > 0)
        {
            throw new ArgumentException("The vault RabbitMQ options are not usable: " + string.Join(" ", problems), nameof(options));
        }

        options.ConfigureFactory?.Invoke(factory);
        return new VaultRabbitMQConnection(factory, provider, options, logger ?? NullLogger.Instance, ownsProvider);
    }

    /// <summary>True when RabbitMQ closed a connection because its user was deleted.</summary>
    internal static bool IsUserDeleted(ShutdownEventArgs? reason) =>
        reason is { Initiator: ShutdownInitiator.Peer, ReplyCode: ConnectionForcedCode, ReplyText: { } text }
        && text.Contains(UserDeleted, StringComparison.Ordinal);

    private static bool Matches(Exception exception, int depth)
    {
        // A depth cap: an exception graph is a tree in practice, but nothing guarantees it.
        if (depth > 16)
        {
            return false;
        }

        switch (exception)
        {
            case AuthenticationFailureException:
                return true;
            case OperationInterruptedException { ShutdownReason: var reason } when IsUserDeleted(reason):
                return true;
            case AggregateException aggregate:
                return aggregate.InnerExceptions.Any(inner => Matches(inner, depth + 1));
            default:
                return exception.InnerException is { } next && Matches(next, depth + 1);
        }
    }

    private async ValueTask<Held> HeldAsync(CancellationToken cancellationToken)
    {
        var login = await Provider.GetCredentialsAsync(cancellationToken).ConfigureAwait(false);
        return await HeldForAsync(login, cancellationToken).ConfigureAwait(false);
    }

    private async ValueTask<Held> HeldForAsync(DatabaseCredentials login, CancellationToken cancellationToken)
    {
        if (Reusable(login) is { } reused)
        {
            return reused;
        }

        await opening.WaitAsync(cancellationToken).ConfigureAwait(false);
        Held fresh;
        Held? replaced;
        bool late;
        try
        {
            if (Reusable(login) is { } opened)
            {
                return opened;
            }

            try
            {
                fresh = await OpenAsync(login, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (IsAuthenticationFailure(exception) && ShouldRetry(login))
            {
                // RabbitMQ refused the user (revoked, or deleted by hand): read a fresh one and open once more.
                login = await Provider.GetCredentialsAsync(cancellationToken).ConfigureAwait(false);
                if (Reusable(login) is { } recovered)
                {
                    return recovered;
                }

                fresh = await OpenAsync(login, cancellationToken).ConfigureAwait(false);
            }

            lock (gate)
            {
                late = disposed;
                replaced = late ? null : current;
                if (!late)
                {
                    current = fresh;
                }
            }
        }
        finally
        {
            opening.Release();
        }

        if (late)
        {
            // Disposed while the connection was opening.
            await CloseAsync(fresh).ConfigureAwait(false);
            throw new ObjectDisposedException(nameof(VaultRabbitMQConnection));
        }

        keeper?.Start();
        if (replaced is not null)
        {
            var old = replaced;
            if (VaultRabbitMQCredentialsProvider.Same(old.Credentials.Login, fresh.Credentials.Login))
            {
                // The same user on a connection that is closed for good: nothing to drain or revoke.
                await CloseAsync(old).ConfigureAwait(false);
            }
            else
            {
                retirement.Retire(old.Credentials.Login, fresh.Credentials.Login, () => CloseAsync(old));
            }
        }

        return fresh;
    }

    private Held? Reusable(DatabaseCredentials login)
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (current is not { } held)
            {
                return null;
            }

            // A connection closed for good (no automatic recovery) is replaced even when the user is the same.
            var alive = held.Connection.IsOpen || factory.AutomaticRecoveryEnabled;
            var inUse = held.Credentials.Login;
            return alive && (VaultRabbitMQCredentialsProvider.Same(inUse, login) || login.IssuedAt < inUse.IssuedAt) ? held : null;
        }
    }

    private async Task<Held> OpenAsync(DatabaseCredentials login, CancellationToken cancellationToken)
    {
        var credentials = new PinnedCredentials(Provider, login, factory.ClientProvidedName ?? Provider.Options.EffectiveDataSourceName);
        factory.CredentialsProvider = credentials;
        var connection = await Connect(factory, cancellationToken).ConfigureAwait(false);
        var held = new Held(connection, credentials);
        connection.ConnectionShutdownAsync += (_, args) =>
        {
            if (IsUserDeleted(args))
            {
                VaultRabbitMQCredentialsProvider.MarkRejected(Provider, credentials.Login, logger);
            }

            return Task.CompletedTask;
        };
        connection.ConnectionRecoveryErrorAsync += (_, args) =>
        {
            if (IsAuthenticationFailure(args.Exception))
            {
                VaultRabbitMQCredentialsProvider.MarkRejected(Provider, credentials.Login, logger);
            }

            return Task.CompletedTask;
        };

        if (Options.ConnectionOpened is { } opened)
        {
            try
            {
                await opened(connection, cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                await CloseAsync(held).ConfigureAwait(false);
                throw;
            }
        }

        Log.Opened(logger, login.Username);
        return held;
    }

    private bool ShouldRetry(DatabaseCredentials used)
    {
        // A shutdown event or another caller may have invalidated and refreshed the login already: retry with that one.
        var invalidated = Provider.Invalidate();
        if (invalidated)
        {
            Log.Refused(logger, used.Username);
        }

        return invalidated || Provider.Current is not { } now || !VaultRabbitMQCredentialsProvider.Same(now, used);
    }

    private async ValueTask CloseAsync(Held held)
    {
        try
        {
            // Abort: a connection whose user is gone is closed already, and a close must not throw.
            await held.Connection.CloseAsync(200, "Vault user retired", TimeSpan.FromSeconds(10), abort: true).ConfigureAwait(false);
            await held.Connection.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            Log.CloseFailed(logger, held.Credentials.Login.Username, exception.GetType().Name);
        }
    }

    private Held? TakeCurrent()
    {
        lock (gate)
        {
            disposed = true;
            var held = current;
            current = null;
            return held;
        }
    }

    private sealed record Held(IConnection Connection, PinnedCredentials Credentials);
}
