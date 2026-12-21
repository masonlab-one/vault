using MasonLab.Vault.Database.Domain;
using MasonLab.Vault.Database.Infrastructure;
using Microsoft.Extensions.Logging;
using MongoDB.Driver;
using MongoDB.Driver.Core.Events;

namespace MasonLab.Vault.Database.MongoDB;

/// <summary>
/// Holds the <see cref="MongoClient"/> of the vault's current login, for static and dynamic roles alike. The MongoDB
/// driver fixes a client's credential when the client is built and has no password callback, so each login gets its own
/// client: when the vault serves a new login (a static role's rotated password, a dynamic role's new user) the next read
/// of <see cref="Current"/> builds a new client, and the replaced one is disposed after
/// <see cref="VaultMongoClientOptions.RetiredClientDrainTime"/> (a dynamic login's lease is then revoked). When MongoDB
/// rejects a login (on a new connection, or because the connection's user was dropped), the held login is marked rejected so the next read asks the vault again;
/// <see cref="ExecuteAsync{TResult}"/> also retries the operation once on a fresh client. A client read from
/// <see cref="Current"/> is a snapshot: read it again for each operation or unit of work, never keep it. With
/// <see cref="VaultMongoClientOptions.KeepLoginFresh"/> on, a <see cref="VaultLeaseKeeper"/> started at the first use
/// reads the login again at each refresh time, so an idle holder renews its lease and moves to the next login before the
/// old one ends. Thread-safe; register one per role as a singleton.
/// </summary>
public sealed class VaultMongoClient : IDisposable, IAsyncDisposable
{
    /// <summary>MongoDB's <c>AuthenticationFailed</c> server error code.</summary>
    public const int AuthenticationFailedCode = 18;

    /// <summary>
    /// MongoDB's <c>Unauthorized</c> server error code. It counts as a rejected login only with the message
    /// <c>requires authentication</c>: what a connection gets once its user was dropped (a revoked dynamic login), as
    /// opposed to a missing privilege (<c>not authorized on ...</c>).
    /// </summary>
    public const int UnauthorizedCode = 13;

    private const string RequiresAuthentication = "requires authentication";

    private readonly MongoClientSettings settings;
    private readonly string authSource;
    private readonly LoginRetirement retirement;
    private readonly VaultLeaseKeeper? keeper;
    private readonly Lock gate = new();
    private Held? current;
    private bool disposed;

    private VaultMongoClient(MongoClientSettings settings, string authSource, VaultDatabaseCredentialProvider provider, VaultMongoClientOptions options, ILogger? logger)
    {
        this.settings = settings;
        this.authSource = authSource;
        Provider = provider;
        Options = options;
        retirement = new LoginRetirement(provider, options.RetiredClientDrainTime);
        keeper = options.KeepLoginFresh ? new VaultLeaseKeeper(provider, OnKeptLogin, logger) : null;
    }

    /// <summary>The provider of the login.</summary>
    public VaultDatabaseCredentialProvider Provider { get; }

    /// <summary>The options the holder was created with.</summary>
    public VaultMongoClientOptions Options { get; }

    /// <summary>
    /// The client of the current login, built at its first use. Blocks only when the vault must be asked (no login yet, or
    /// the held one expired); prefer <see cref="GetClientAsync"/> on async paths. The instance changes when the login
    /// does, and a replaced instance is disposed after the drain time: use it for one operation or unit of work.
    /// </summary>
    public IMongoClient Current => GetClient(Provider.GetCredentials());

    /// <summary>The number of replaced clients waiting for their drain time to end.</summary>
    internal int Retiring => retirement.Pending;

    /// <summary>Creates the holder. Nothing is read from the vault until the first use.</summary>
    /// <param name="connectionString">
    /// A <c>mongodb://</c> or <c>mongodb+srv://</c> connection string; a user name or password in it is replaced by the
    /// vault's login, and its <c>authSource</c> is used unless <see cref="VaultMongoClientOptions.AuthSource"/> is set.
    /// </param>
    /// <param name="provider">The provider of the login; the holder does not dispose it.</param>
    /// <param name="options">How clients are built and retired; null uses the defaults.</param>
    /// <returns>The holder.</returns>
    /// <exception cref="ArgumentException">The options are out of range.</exception>
    public static VaultMongoClient Create(string connectionString, VaultDatabaseCredentialProvider provider, VaultMongoClientOptions? options) =>
        Create(connectionString, provider, options, null);

    /// <summary>Creates the holder. Nothing is read from the vault until the first use.</summary>
    /// <param name="connectionString">
    /// A <c>mongodb://</c> or <c>mongodb+srv://</c> connection string; a user name or password in it is replaced by the
    /// vault's login, and its <c>authSource</c> is used unless <see cref="VaultMongoClientOptions.AuthSource"/> is set.
    /// </param>
    /// <param name="provider">The provider of the login; the holder does not dispose it.</param>
    /// <param name="options">How clients are built and retired; null uses the defaults.</param>
    /// <param name="logger">
    /// The logger for failed background reads (<see cref="VaultMongoClientOptions.KeepLoginFresh"/>); null logs nothing.
    /// </param>
    /// <returns>The holder.</returns>
    /// <exception cref="ArgumentException">The options are out of range.</exception>
    public static VaultMongoClient Create(
        string connectionString,
        VaultDatabaseCredentialProvider provider,
        VaultMongoClientOptions? options,
        ILogger<VaultMongoClient>? logger)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        var url = new MongoUrl(connectionString);
        return Create(MongoClientSettings.FromUrl(url), provider, options, url.AuthenticationSource, logger);
    }

    /// <summary>Creates the holder from settings built in code. Nothing is read from the vault until the first use.</summary>
    /// <param name="settings">The client settings; copied, and their credential replaced by the vault's login.</param>
    /// <param name="provider">The provider of the login; the holder does not dispose it.</param>
    /// <param name="options">How clients are built and retired; null uses the defaults.</param>
    /// <returns>The holder.</returns>
    /// <exception cref="ArgumentException">The options are out of range.</exception>
    public static VaultMongoClient Create(MongoClientSettings settings, VaultDatabaseCredentialProvider provider, VaultMongoClientOptions? options) =>
        Create(settings, provider, options, null);

    /// <summary>Creates the holder from settings built in code. Nothing is read from the vault until the first use.</summary>
    /// <param name="settings">The client settings; copied, and their credential replaced by the vault's login.</param>
    /// <param name="provider">The provider of the login; the holder does not dispose it.</param>
    /// <param name="options">How clients are built and retired; null uses the defaults.</param>
    /// <param name="logger">
    /// The logger for failed background reads (<see cref="VaultMongoClientOptions.KeepLoginFresh"/>); null logs nothing.
    /// </param>
    /// <returns>The holder.</returns>
    /// <exception cref="ArgumentException">The options are out of range.</exception>
    public static VaultMongoClient Create(
        MongoClientSettings settings,
        VaultDatabaseCredentialProvider provider,
        VaultMongoClientOptions? options,
        ILogger<VaultMongoClient>? logger)
    {
        ArgumentNullException.ThrowIfNull(settings);
        return Create(settings, provider, options, settings.Credential?.Source, logger);
    }

    /// <summary>
    /// True when MongoDB rejected the login, anywhere in the exception chain: a <see cref="MongoAuthenticationException"/>
    /// (the driver could not authenticate a new connection), a server error with code
    /// <see cref="AuthenticationFailedCode"/>, or one with code <see cref="UnauthorizedCode"/> saying the command
    /// <c>requires authentication</c> (the connection's user was dropped).
    /// </summary>
    /// <param name="exception">The exception an operation threw.</param>
    /// <returns>True for a rejected login.</returns>
    public static bool IsAuthenticationFailure(Exception exception)
    {
        for (var inner = exception; inner is not null; inner = inner.InnerException)
        {
            switch (inner)
            {
                case MongoAuthenticationException:
                case MongoCommandException { Code: AuthenticationFailedCode }:
                case MongoCommandException { Code: UnauthorizedCode, ErrorMessage: { } message }
                    when message.Contains(RequiresAuthentication, StringComparison.OrdinalIgnoreCase):
                    return true;
                default:
                    break;
            }
        }

        return false;
    }

    /// <summary>The client of the current login, waiting for the vault only when <see cref="Current"/> would block.</summary>
    /// <param name="cancellationToken">Stops the wait.</param>
    /// <returns>The client; a snapshot, as for <see cref="Current"/>.</returns>
    public async ValueTask<IMongoClient> GetClientAsync(CancellationToken cancellationToken = default) =>
        GetClient(await Provider.GetCredentialsAsync(cancellationToken).ConfigureAwait(false));

    /// <summary>A database on the current login's client; a snapshot, as for <see cref="Current"/>.</summary>
    /// <param name="name">The database name.</param>
    /// <param name="databaseSettings">The database settings; null uses the client's.</param>
    /// <returns>The database.</returns>
    public IMongoDatabase GetDatabase(string name, MongoDatabaseSettings? databaseSettings = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        return Current.GetDatabase(name, databaseSettings);
    }

    /// <summary>
    /// Runs <paramref name="operation"/> on the current login's client and, when MongoDB rejects the login, runs it once
    /// more on the client of a fresh login. The operation may run twice: keep it to steps that are safe to repeat (a
    /// rejected login means the step that failed did not reach the database, but earlier steps in the same delegate did).
    /// </summary>
    /// <param name="operation">The operation, given the client to use and the cancellation token.</param>
    /// <param name="cancellationToken">Stops the operation.</param>
    /// <returns>A task that completes when the operation has.</returns>
    public Task ExecuteAsync(Func<IMongoClient, CancellationToken, Task> operation, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(operation);
        return ExecuteAsync<object?>(
            async (client, token) =>
            {
                await operation(client, token).ConfigureAwait(false);
                return null;
            },
            cancellationToken);
    }

    /// <summary>
    /// Runs <paramref name="operation"/> on the current login's client and, when MongoDB rejects the login, runs it once
    /// more on the client of a fresh login. The operation may run twice: keep it to steps that are safe to repeat.
    /// </summary>
    /// <typeparam name="TResult">The operation's result.</typeparam>
    /// <param name="operation">The operation, given the client to use and the cancellation token.</param>
    /// <param name="cancellationToken">Stops the operation.</param>
    /// <returns>The operation's result.</returns>
    public async Task<TResult> ExecuteAsync<TResult>(Func<IMongoClient, CancellationToken, Task<TResult>> operation, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(operation);
        var login = await Provider.GetCredentialsAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await operation(GetClient(login), cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (IsAuthenticationFailure(exception) && ShouldRetry(login))
        {
            var fresh = await Provider.GetCredentialsAsync(cancellationToken).ConfigureAwait(false);
            return await operation(GetClient(fresh), cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Stops the background reads (<see cref="VaultMongoClientOptions.KeepLoginFresh"/>), then disposes every client now,
    /// the retiring ones included, without revoking leases.
    /// </summary>
    public void Dispose()
    {
        // The keeper's loop runs on the thread pool and never needs this thread, so waiting for it here cannot deadlock.
        keeper?.DisposeAsync().AsTask().GetAwaiter().GetResult();
        TakeCurrent()?.Client.Dispose();
        retirement.Dispose();
    }

    /// <summary>
    /// Stops the background reads (<see cref="VaultMongoClientOptions.KeepLoginFresh"/>), then disposes every client and,
    /// for a dynamic role with <see cref="Application.VaultDatabaseOptions.RevokeRetiredLeases"/> on, revokes the leases of
    /// the current and the retiring logins.
    /// </summary>
    /// <returns>A task that completes when done.</returns>
    public async ValueTask DisposeAsync()
    {
        if (keeper is not null)
        {
            await keeper.DisposeAsync().ConfigureAwait(false);
        }

        var held = TakeCurrent();
        held?.Client.Dispose();
        await retirement.DisposeAsync().ConfigureAwait(false);
        if (held is not null && Provider.Options is { RoleKind: VaultRoleKind.Dynamic, RevokeRetiredLeases: true })
        {
            await Provider.RevokeAsync(held.Login).ConfigureAwait(false);
        }
    }

    private static VaultMongoClient Create(
        MongoClientSettings settings,
        VaultDatabaseCredentialProvider provider,
        VaultMongoClientOptions? options,
        string? settingsAuthSource,
        ILogger? logger)
    {
        ArgumentNullException.ThrowIfNull(provider);
        options ??= new VaultMongoClientOptions();
        var problems = options.Validate();
        if (problems.Count > 0)
        {
            throw new ArgumentException("The vault MongoDB options are not usable: " + string.Join(" ", problems), nameof(options));
        }

        var baseSettings = settings.Clone();
        options.ConfigureSettings?.Invoke(baseSettings);
        baseSettings.Credential = null;
        var source = options.AuthSource ?? settingsAuthSource ?? VaultMongoClientOptions.DefaultAuthSource;
        return new VaultMongoClient(baseSettings, source, provider, options, logger);
    }

    private MongoClient GetClient(DatabaseCredentials login)
    {
        // Started at the first use rather than at creation, so creating the holder still reads nothing from the vault.
        keeper?.Start();
        return Switch(login, throwIfDisposed: true)!;
    }

    private Task OnKeptLogin(DatabaseCredentials login, CancellationToken cancellationToken)
    {
        // The same move as a read of Current that sees a new login: build its client, retire the old one.
        Switch(login, throwIfDisposed: false);
        return Task.CompletedTask;
    }

    private MongoClient? Switch(DatabaseCredentials login, bool throwIfDisposed)
    {
        Held? replaced;
        Held fresh;
        lock (gate)
        {
            if (disposed)
            {
                ObjectDisposedException.ThrowIf(throwIfDisposed, this);
                return null;
            }

            if (current is { } held && (Same(held.Login, login) || login.IssuedAt < held.Login.IssuedAt))
            {
                return held.Client;
            }

            fresh = new Held(Build(login), login);
            replaced = current;
            current = fresh;
        }

        if (replaced is not null)
        {
            retirement.Retire(replaced.Login, login, () =>
            {
                replaced.Client.Dispose();
                return ValueTask.CompletedTask;
            });
        }

        return fresh.Client;
    }

    private MongoClient Build(DatabaseCredentials login)
    {
        var loginSettings = settings.Clone();
        loginSettings.Credential = MongoCredential.CreateCredential(authSource, login.Username, login.Password);
        var configureCluster = loginSettings.ClusterConfigurator;
        loginSettings.ClusterConfigurator = cluster =>
        {
            configureCluster?.Invoke(cluster);

            // Every consumer of this client, a context built over it included, goes through these events: a rejected
            // handshake on a new connection, or a command refused because the connection's user was dropped, marks the
            // login rejected, so the next read of Current asks the vault.
            cluster.Subscribe<ConnectionOpeningFailedEvent>(failed => OnRejected(failed.Exception, login));
            cluster.Subscribe<CommandFailedEvent>(failed => OnRejected(failed.Failure, login));
        };
        return new MongoClient(loginSettings);
    }

    private void OnRejected(Exception? exception, DatabaseCredentials login)
    {
        // A retiring client's failures say nothing about the login in use now.
        if (exception is not null && IsAuthenticationFailure(exception) && Provider.Current is { } now && Same(now, login))
        {
            Provider.Invalidate();
        }
    }

    private bool ShouldRetry(DatabaseCredentials used)
    {
        // The pool's failure signal or another caller may have invalidated and refreshed the login already: retry with that
        // one.
        var invalidated = Provider.Invalidate();
        return invalidated || Provider.Current is not { } now || !Same(now, used);
    }

    private static bool Same(DatabaseCredentials a, DatabaseCredentials b) =>
        string.Equals(a.Username, b.Username, StringComparison.Ordinal)
        && string.Equals(a.Password, b.Password, StringComparison.Ordinal);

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

    private sealed record Held(MongoClient Client, DatabaseCredentials Login);
}
