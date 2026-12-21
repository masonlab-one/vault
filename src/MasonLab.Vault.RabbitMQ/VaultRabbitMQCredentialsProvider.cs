using MasonLab.Vault.Database.Domain;
using MasonLab.Vault.Database.Infrastructure;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;

namespace MasonLab.Vault.RabbitMQ;

/// <summary>
/// RabbitMQ.Client's <see cref="ICredentialsProvider"/> over the vault's RabbitMQ secrets engine: set it as
/// <see cref="ConnectionFactory.CredentialsProvider"/> (for example in a factory another library builds) and every
/// handshake, the first open and each automatic recovery, signs in with the vault's current user. RabbitMQ.Client asks
/// for credentials only at a handshake: an open connection keeps its user until the connection ends. When the vault
/// deletes that user (its lease ended or was revoked), RabbitMQ closes the connection (<c>320 CONNECTION_FORCED</c>) and
/// automatic recovery signs in again with the next user; <see cref="Watch"/> makes sure that recovery does not reuse a
/// user RabbitMQ refuses. For a new connection per user without that gap, use <see cref="VaultRabbitMQConnection"/>.
/// Thread-safe.
/// </summary>
public sealed class VaultRabbitMQCredentialsProvider : ICredentialsProvider, IDisposable, IAsyncDisposable
{
    private readonly VaultLeaseKeeper? keeper;
    private readonly ILogger logger;
    private readonly Lock gate = new();
    private DatabaseCredentials? last;

    /// <summary>Creates the credentials provider.</summary>
    /// <param name="provider">
    /// The provider of the login, for a dynamic role of the RabbitMQ secrets engine (<c>Mount</c> <c>rabbitmq</c>,
    /// <c>RoleKind</c> <see cref="VaultRoleKind.Dynamic"/>); not disposed by this instance.
    /// </param>
    /// <param name="keepLoginFresh">
    /// After the first handshake, read the login again at each refresh time in the background, so the lease is renewed
    /// and the next user is ready before it ends; without it the lease is renewed only at handshakes.
    /// </param>
    /// <param name="logger">The logger; null logs nothing.</param>
    /// <exception cref="ArgumentException">The provider's role is not dynamic.</exception>
    public VaultRabbitMQCredentialsProvider(
        VaultDatabaseCredentialProvider provider,
        bool keepLoginFresh = true,
        ILogger<VaultRabbitMQCredentialsProvider>? logger = null)
    {
        ArgumentNullException.ThrowIfNull(provider);
        RequireDynamic(provider, nameof(provider));
        Provider = provider;
        this.logger = (ILogger?)logger ?? NullLogger.Instance;
        keeper = keepLoginFresh ? new VaultLeaseKeeper(provider, null, this.logger) : null;
    }

    /// <summary>The provider of the login.</summary>
    public VaultDatabaseCredentialProvider Provider { get; }

    /// <summary>The name RabbitMQ.Client shows for these credentials: the role's data source name, <c>vault:{Mount}/{Role}</c> by default.</summary>
    public string Name => Provider.Options.EffectiveDataSourceName;

    /// <summary>
    /// The vault's current user, with <see cref="Credentials.ValidUntil"/> set to the time left on its lease.
    /// RabbitMQ.Client 7 does not act on <see cref="Credentials.ValidUntil"/>; the lease is kept by this provider.
    /// </summary>
    /// <param name="cancellationToken">Stops the wait for the vault.</param>
    /// <returns>The credentials for the handshake.</returns>
    public async Task<Credentials> GetCredentialsAsync(CancellationToken cancellationToken = default)
    {
        var login = await Provider.GetCredentialsAsync(cancellationToken).ConfigureAwait(false);
        lock (gate)
        {
            last = login;
        }

        keeper?.Start();
        return ToCredentials(Name, login, Provider.TimeProvider);
    }

    /// <summary>
    /// Follows a connection built with this provider: when RabbitMQ closes it because its user was deleted, or refuses
    /// the user at a recovery handshake (<c>ACCESS_REFUSED</c>), the login is marked rejected, so the next handshake
    /// reads a new user from the vault instead of retrying a dead one.
    /// </summary>
    /// <param name="connection">A connection whose factory uses this provider.</param>
    public void Watch(IConnection connection)
    {
        ArgumentNullException.ThrowIfNull(connection);
        connection.ConnectionShutdownAsync += OnShutdownAsync;
        connection.ConnectionRecoveryErrorAsync += OnRecoveryErrorAsync;
    }

    /// <summary>Stops the background refresh. The vault provider is not disposed.</summary>
    public void Dispose() => DisposeAsync().AsTask().GetAwaiter().GetResult();

    /// <summary>Stops the background refresh. The vault provider is not disposed.</summary>
    /// <returns>A task that completes when the refresh has stopped.</returns>
    public ValueTask DisposeAsync() => keeper?.DisposeAsync() ?? ValueTask.CompletedTask;

    internal static Credentials ToCredentials(string name, DatabaseCredentials login, TimeProvider timeProvider)
    {
        var left = login.ExpiresAt - timeProvider.GetUtcNow();
        return new Credentials(name, login.Username, login.Password, left > TimeSpan.Zero ? left : TimeSpan.Zero);
    }

    internal static void RequireDynamic(VaultDatabaseCredentialProvider provider, string parameter)
    {
        if (provider.Options.RoleKind != VaultRoleKind.Dynamic)
        {
            throw new ArgumentException("The RabbitMQ secrets engine issues dynamic users only: set RoleKind to Dynamic.", parameter);
        }
    }

    /// <summary>Marks <paramref name="login"/> rejected when it is still the provider's login; a newer one is kept.</summary>
    internal static void MarkRejected(VaultDatabaseCredentialProvider provider, DatabaseCredentials? login, ILogger logger)
    {
        if (login is not null && provider.Current is { } now && Same(now, login) && provider.Invalidate())
        {
            Log.Refused(logger, login.Username);
        }
    }

    internal static bool Same(DatabaseCredentials a, DatabaseCredentials b) =>
        string.Equals(a.Username, b.Username, StringComparison.Ordinal)
        && string.Equals(a.Password, b.Password, StringComparison.Ordinal);

    private Task OnShutdownAsync(object sender, ShutdownEventArgs args)
    {
        if (VaultRabbitMQConnection.IsUserDeleted(args))
        {
            MarkRejected(Provider, Last(), logger);
        }

        return Task.CompletedTask;
    }

    private Task OnRecoveryErrorAsync(object sender, ConnectionRecoveryErrorEventArgs args)
    {
        if (VaultRabbitMQConnection.IsAuthenticationFailure(args.Exception))
        {
            MarkRejected(Provider, Last(), logger);
        }

        return Task.CompletedTask;
    }

    private DatabaseCredentials? Last()
    {
        lock (gate)
        {
            return last;
        }
    }
}
