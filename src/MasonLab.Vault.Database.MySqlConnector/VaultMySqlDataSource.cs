using System.Data.Common;
using MasonLab.Vault.Database.Domain;
using MasonLab.Vault.Database.Infrastructure;
using Microsoft.Extensions.Logging;
using MySqlConnector;

namespace MasonLab.Vault.Database.MySqlConnector;

/// <summary>
/// A <see cref="DbDataSource"/> that connects with the vault's current login, for static and dynamic roles alike. Each user
/// name gets its own <see cref="MySqlDataSource"/>, and every connection it hands out asks for the password at each
/// physical open (<see cref="MySqlConnection.ProvidePasswordCallback"/>), so a static role's rotated password is used without
/// a new pool. A dynamic role's replaced login is drained, its pool cleared and its lease revoked. Opening through this
/// type retries once, with a fresh login, when the server rejects the login (error 1045).
/// </summary>
public sealed class VaultMySqlDataSource : VaultDataSource
{
    private readonly Action<MySqlDataSourceBuilder>? configure;
    private readonly ILoggerFactory? loggerFactory;

    private VaultMySqlDataSource(
        string connectionString,
        VaultDatabaseCredentialProvider provider,
        Action<MySqlDataSourceBuilder>? configure,
        ILoggerFactory? loggerFactory)
        : base(connectionString, provider)
    {
        this.configure = configure;
        this.loggerFactory = loggerFactory;
    }

    /// <inheritdoc />
    protected override bool PasswordInConnectionString => false;

    /// <summary>Creates the data source. Nothing is read from the vault until the first connection.</summary>
    /// <param name="connectionString">Server, database and other settings; a user name or password in it is removed.</param>
    /// <param name="provider">The provider of the login; the data source does not dispose it.</param>
    /// <param name="configure">Further set-up of each MySqlConnector data source built (logging, tracing, certificates).</param>
    /// <param name="loggerFactory">Passed to each MySqlConnector data source; null keeps MySqlConnector's default.</param>
    /// <returns>The data source.</returns>
    public static VaultMySqlDataSource Create(
        string connectionString,
        VaultDatabaseCredentialProvider provider,
        Action<MySqlDataSourceBuilder>? configure = null,
        ILoggerFactory? loggerFactory = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        ArgumentNullException.ThrowIfNull(provider);
        var settings = new MySqlConnectionStringBuilder(connectionString);
        settings.Remove("User ID");
        settings.Remove("Password");
        return new VaultMySqlDataSource(settings.ConnectionString, provider, configure, loggerFactory);
    }

    /// <summary>Creates a connection, not yet open, for the current login.</summary>
    /// <returns>The connection.</returns>
    public new MySqlConnection CreateConnection() => (MySqlConnection)CreateDbConnection();

    /// <summary>Opens a connection, retrying once with a fresh login when the server rejects the login.</summary>
    /// <returns>The open connection.</returns>
    public new MySqlConnection OpenConnection() => (MySqlConnection)OpenDbConnection();

    /// <summary>Opens a connection, retrying once with a fresh login when the server rejects the login.</summary>
    /// <param name="cancellationToken">Stops the open.</param>
    /// <returns>The open connection.</returns>
    public new async ValueTask<MySqlConnection> OpenConnectionAsync(CancellationToken cancellationToken = default) =>
        (MySqlConnection)await OpenDbConnectionAsync(cancellationToken).ConfigureAwait(false);

    /// <inheritdoc />
    protected override DbDataSource CreateLoginDataSource(DatabaseCredentials login)
    {
        var builder = new MySqlDataSourceBuilder(ConnectionString);
        if (loggerFactory is not null)
        {
            builder.UseLoggerFactory(loggerFactory);
        }

        builder.UseName(Provider.Options.EffectiveDataSourceName);
        configure?.Invoke(builder);
        builder.ConnectionStringBuilder.UserID = login.Username;
        builder.ConnectionStringBuilder.Password = string.Empty;
        return builder.Build();
    }

    /// <inheritdoc />
    protected override DbConnection CreateLoginConnection(DbDataSource dataSource, DatabaseCredentials login)
    {
        ArgumentNullException.ThrowIfNull(dataSource);
        var connection = (MySqlConnection)dataSource.CreateConnection();
        connection.ProvidePasswordCallback = _ => PasswordFor(Provider.GetCredentials(), login);
        return connection;
    }

    /// <inheritdoc />
    protected override DbConnection OpenLoginConnection(DbDataSource dataSource, DatabaseCredentials login)
    {
        var connection = CreateLoginConnection(dataSource, login);
        try
        {
            connection.Open();
            return connection;
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }

    /// <inheritdoc />
    protected override async ValueTask<DbConnection> OpenLoginConnectionAsync(DbDataSource dataSource, DatabaseCredentials login, CancellationToken cancellationToken)
    {
        var connection = CreateLoginConnection(dataSource, login);
        try
        {
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
            return connection;
        }
        catch
        {
            await connection.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <inheritdoc />
    protected override bool IsAuthenticationFailure(Exception exception) => VaultMySqlConnector.IsAuthenticationFailure(exception);

    /// <summary>Clears the replaced login's pool, then disposes its data source.</summary>
    /// <param name="dataSource">The replaced data source.</param>
    /// <returns>A task that completes when done.</returns>
    protected override async ValueTask RetireLoginDataSourceAsync(DbDataSource dataSource)
    {
        ArgumentNullException.ThrowIfNull(dataSource);
        var connection = (MySqlConnection)dataSource.CreateConnection();
        await using (connection.ConfigureAwait(false))
        {
            await MySqlConnection.ClearPoolAsync(connection).ConfigureAwait(false);
        }

        await dataSource.DisposeAsync().ConfigureAwait(false);
    }

    // A pool built for an earlier dynamic login keeps that login's password until it is drained.
    private static string PasswordFor(DatabaseCredentials current, DatabaseCredentials login) =>
        string.Equals(current.Username, login.Username, StringComparison.Ordinal) ? current.Password : login.Password;
}
