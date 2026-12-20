using System.Data.Common;
using MasonLab.Vault.Database.Domain;
using MasonLab.Vault.Database.Infrastructure;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace MasonLab.Vault.Database.Npgsql;

/// <summary>
/// A <see cref="DbDataSource"/> that connects with the vault's current login, for static and dynamic roles alike. Npgsql
/// fixes a data source's user name when it is built, so each login gets its own <see cref="NpgsqlDataSource"/>: a static
/// role keeps one for life (the password is asked for at each physical open); a dynamic role gets a new one when the
/// vault issues a new login, and the replaced one is drained, disposed and its lease revoked. Opening through this type
/// retries once, with a fresh login, when PostgreSQL rejects the password (SQLSTATE 28P01).
/// </summary>
public sealed class VaultNpgsqlDataSource : VaultDataSource
{
    private readonly Action<NpgsqlDataSourceBuilder>? configure;
    private readonly ILoggerFactory? loggerFactory;

    private VaultNpgsqlDataSource(
        string connectionString,
        VaultDatabaseCredentialProvider provider,
        Action<NpgsqlDataSourceBuilder>? configure,
        ILoggerFactory? loggerFactory)
        : base(connectionString, provider)
    {
        this.configure = configure;
        this.loggerFactory = loggerFactory;
    }

    /// <summary>
    /// The Npgsql data source of the current login (built at the first use). For a static role it is the same instance
    /// for life, so it can be handed to code that needs an <see cref="NpgsqlDataSource"/>; for a dynamic role it changes
    /// with each new login.
    /// </summary>
    public NpgsqlDataSource Current => (NpgsqlDataSource)GetLoginDataSource();

    /// <inheritdoc />
    protected override bool PasswordInConnectionString => false;

    /// <summary>Creates the data source. Nothing is read from the vault until the first connection.</summary>
    /// <param name="connectionString">Host, database and other settings; a user name or password in it is replaced.</param>
    /// <param name="provider">The provider of the login; the data source does not dispose it.</param>
    /// <param name="configure">Further set-up of each Npgsql data source built (type mappings, plugins, logging).</param>
    /// <param name="loggerFactory">Passed to each Npgsql data source; null keeps Npgsql's default.</param>
    /// <returns>The data source.</returns>
    public static VaultNpgsqlDataSource Create(
        string connectionString,
        VaultDatabaseCredentialProvider provider,
        Action<NpgsqlDataSourceBuilder>? configure = null,
        ILoggerFactory? loggerFactory = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        ArgumentNullException.ThrowIfNull(provider);
        var settings = new NpgsqlConnectionStringBuilder(connectionString) { Username = null, Password = null };
        return new VaultNpgsqlDataSource(settings.ConnectionString, provider, configure, loggerFactory);
    }

    /// <summary>Creates a connection, not yet open, for the current login.</summary>
    /// <returns>The connection.</returns>
    public new NpgsqlConnection CreateConnection() => (NpgsqlConnection)CreateDbConnection();

    /// <summary>Opens a connection, retrying once with a fresh login when PostgreSQL rejects the password.</summary>
    /// <returns>The open connection.</returns>
    public new NpgsqlConnection OpenConnection() => (NpgsqlConnection)OpenDbConnection();

    /// <summary>Opens a connection, retrying once with a fresh login when PostgreSQL rejects the password.</summary>
    /// <param name="cancellationToken">Stops the open.</param>
    /// <returns>The open connection.</returns>
    public new async ValueTask<NpgsqlConnection> OpenConnectionAsync(CancellationToken cancellationToken = default) =>
        (NpgsqlConnection)await OpenDbConnectionAsync(cancellationToken).ConfigureAwait(false);

    /// <inheritdoc />
    protected override DbDataSource CreateLoginDataSource(DatabaseCredentials login)
    {
        var builder = new NpgsqlDataSourceBuilder(ConnectionString);
        if (loggerFactory is not null)
        {
            builder.UseLoggerFactory(loggerFactory);
        }

        configure?.Invoke(builder);
        VaultNpgsqlDataSourceBuilderExtensions.Configure(builder, Provider, login);
        return builder.Build();
    }

    /// <inheritdoc />
    protected override bool IsAuthenticationFailure(Exception exception) => VaultNpgsql.IsAuthenticationFailure(exception);
}
