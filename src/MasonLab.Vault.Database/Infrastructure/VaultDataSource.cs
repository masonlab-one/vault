using System.Data.Common;
using MasonLab.Vault.Database.Domain;

namespace MasonLab.Vault.Database.Infrastructure;

/// <summary>
/// The base of every vault-backed <see cref="DbDataSource"/>: it keeps one driver data source (one pool) per login, builds
/// a new one when the vault serves a new login, retires the replaced one through <see cref="LoginRetirement"/> (drain,
/// dispose, revoke a dynamic lease), and retries an open once with a fresh login when the database rejects the login.
/// Derive from it to plug in a driver; <see cref="VaultDbDataSource"/> does so for any ADO.NET driver.
/// </summary>
public abstract class VaultDataSource : DbDataSource
{
    private readonly string connectionString;
    private readonly VaultDatabaseCredentialProvider provider;
    private readonly LoginRetirement retirement;
    private readonly Lock gate = new();
    private Pool? current;
    private bool disposed;

    /// <summary>Creates the data source. Nothing is read from the vault until the first connection.</summary>
    /// <param name="connectionString">Host, database and other settings, without a user name or password.</param>
    /// <param name="provider">The provider of the login; the data source does not dispose it.</param>
    protected VaultDataSource(string connectionString, VaultDatabaseCredentialProvider provider)
    {
        ArgumentNullException.ThrowIfNull(connectionString);
        ArgumentNullException.ThrowIfNull(provider);
        this.connectionString = connectionString;
        this.provider = provider;
        retirement = new LoginRetirement(provider);
    }

    /// <summary>The connection string without a user name or password; the login comes from the vault.</summary>
    public override string ConnectionString => connectionString;

    /// <summary>The provider of the login.</summary>
    public VaultDatabaseCredentialProvider Provider => provider;

    /// <summary>
    /// True (the default) when the password is part of the driver's connection string, so a new password needs a new
    /// pool. False when the driver asks for the password at each physical open (Npgsql, MySqlConnector), so only a new
    /// user name needs one.
    /// </summary>
    protected virtual bool PasswordInConnectionString => true;

    /// <summary>Builds the driver data source (and pool) of one login.</summary>
    /// <param name="login">The login it connects as.</param>
    /// <returns>The driver data source.</returns>
    protected abstract DbDataSource CreateLoginDataSource(DatabaseCredentials login);

    /// <summary>True when an exception thrown by an open means the database rejected the login.</summary>
    /// <param name="exception">The exception the open threw.</param>
    /// <returns>True for a rejected login.</returns>
    protected abstract bool IsAuthenticationFailure(Exception exception);

    /// <summary>Retires a replaced login's driver data source once its drain time is over. Default: dispose it.</summary>
    /// <param name="dataSource">The replaced driver data source.</param>
    /// <returns>A task that completes when done.</returns>
    protected virtual ValueTask RetireLoginDataSourceAsync(DbDataSource dataSource)
    {
        ArgumentNullException.ThrowIfNull(dataSource);
        return dataSource.DisposeAsync();
    }

    /// <summary>Creates a closed connection from a login's driver data source. Override to set per-connection hooks.</summary>
    /// <param name="dataSource">The login's driver data source.</param>
    /// <param name="login">The login.</param>
    /// <returns>The connection.</returns>
    protected virtual DbConnection CreateLoginConnection(DbDataSource dataSource, DatabaseCredentials login)
    {
        ArgumentNullException.ThrowIfNull(dataSource);
        return dataSource.CreateConnection();
    }

    /// <summary>Opens a connection from a login's driver data source.</summary>
    /// <param name="dataSource">The login's driver data source.</param>
    /// <param name="login">The login.</param>
    /// <returns>The open connection.</returns>
    protected virtual DbConnection OpenLoginConnection(DbDataSource dataSource, DatabaseCredentials login)
    {
        ArgumentNullException.ThrowIfNull(dataSource);
        return dataSource.OpenConnection();
    }

    /// <summary>Opens a connection from a login's driver data source.</summary>
    /// <param name="dataSource">The login's driver data source.</param>
    /// <param name="login">The login.</param>
    /// <param name="cancellationToken">Stops the open.</param>
    /// <returns>The open connection.</returns>
    protected virtual ValueTask<DbConnection> OpenLoginConnectionAsync(DbDataSource dataSource, DatabaseCredentials login, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(dataSource);
        return dataSource.OpenConnectionAsync(cancellationToken);
    }

    /// <summary>
    /// The driver data source of a login, built at its first use. A login older than the one in use gets the one in use, so
    /// a caller holding a replaced login does not bring its pool back.
    /// </summary>
    /// <param name="login">The login.</param>
    /// <returns>The driver data source.</returns>
    protected DbDataSource GetLoginDataSource(DatabaseCredentials login)
    {
        ArgumentNullException.ThrowIfNull(login);
        Pool? replaced;
        Pool fresh;
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (current is { } held && (Same(held.Login, login) || login.IssuedAt < held.Login.IssuedAt))
            {
                return held.Source;
            }

            fresh = new Pool(CreateLoginDataSource(login), login);
            replaced = current;
            current = fresh;
        }

        if (replaced is not null)
        {
            retirement.Retire(replaced.Login, login, () => RetireLoginDataSourceAsync(replaced.Source));
        }

        return fresh.Source;
    }

    /// <summary>The current login's driver data source.</summary>
    /// <returns>The driver data source.</returns>
    protected DbDataSource GetLoginDataSource() => GetLoginDataSource(provider.GetCredentials());

    /// <inheritdoc />
    protected override DbConnection CreateDbConnection()
    {
        var login = provider.GetCredentials();
        return CreateLoginConnection(GetLoginDataSource(login), login);
    }

    /// <summary>Opens a connection, retrying once with a fresh login when the database rejects the login.</summary>
    /// <returns>The open connection.</returns>
    protected override DbConnection OpenDbConnection()
    {
        var login = provider.GetCredentials();
        try
        {
            return OpenLoginConnection(GetLoginDataSource(login), login);
        }
        catch (Exception exception) when (IsAuthenticationFailure(exception) && ShouldRetry(login))
        {
            var fresh = provider.GetCredentials();
            return OpenLoginConnection(GetLoginDataSource(fresh), fresh);
        }
    }

    /// <summary>Opens a connection, retrying once with a fresh login when the database rejects the login.</summary>
    /// <param name="cancellationToken">Stops the open.</param>
    /// <returns>The open connection.</returns>
    protected override async ValueTask<DbConnection> OpenDbConnectionAsync(CancellationToken cancellationToken = default)
    {
        var login = await provider.GetCredentialsAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await OpenLoginConnectionAsync(GetLoginDataSource(login), login, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (IsAuthenticationFailure(exception) && ShouldRetry(login))
        {
            var fresh = await provider.GetCredentialsAsync(cancellationToken).ConfigureAwait(false);
            return await OpenLoginConnectionAsync(GetLoginDataSource(fresh), fresh, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Disposes every driver data source; pending retirements run at once, without revoking leases.</summary>
    /// <param name="disposing">True when called from <see cref="IDisposable.Dispose"/>.</param>
    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            TakeCurrent()?.Source.Dispose();
            retirement.Dispose();
        }

        base.Dispose(disposing);
    }

    /// <summary>
    /// Disposes every driver data source and, for a dynamic role with <see cref="Application.VaultDatabaseOptions.RevokeRetiredLeases"/>
    /// on, revokes the leases of the current and the retiring logins.
    /// </summary>
    /// <returns>A task that completes when done.</returns>
    protected override async ValueTask DisposeAsyncCore()
    {
        var held = TakeCurrent();
        if (held is not null)
        {
            await held.Source.DisposeAsync().ConfigureAwait(false);
        }

        await retirement.DisposeAsync().ConfigureAwait(false);
        if (held is not null && provider.Options is { RoleKind: VaultRoleKind.Dynamic, RevokeRetiredLeases: true })
        {
            await provider.RevokeAsync(held.Login).ConfigureAwait(false);
        }

        await base.DisposeAsyncCore().ConfigureAwait(false);
    }

    private bool Same(DatabaseCredentials a, DatabaseCredentials b) =>
        string.Equals(a.Username, b.Username, StringComparison.Ordinal)
        && (!PasswordInConnectionString || string.Equals(a.Password, b.Password, StringComparison.Ordinal));

    private bool ShouldRetry(DatabaseCredentials used)
    {
        // Another caller (or a driver's own failure signal) may have invalidated and refreshed the login already: retry
        // with that one.
        var invalidated = provider.Invalidate();
        return invalidated || provider.Current is not { } now
            || !string.Equals(now.Username, used.Username, StringComparison.Ordinal)
            || !string.Equals(now.Password, used.Password, StringComparison.Ordinal);
    }

    private Pool? TakeCurrent()
    {
        lock (gate)
        {
            disposed = true;
            var held = current;
            current = null;
            return held;
        }
    }

    private sealed record Pool(DbDataSource Source, DatabaseCredentials Login);
}
