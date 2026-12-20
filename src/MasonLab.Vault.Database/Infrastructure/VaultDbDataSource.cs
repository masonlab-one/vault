using System.Data.Common;
using MasonLab.Vault.Database.Application;
using MasonLab.Vault.Database.Domain;

namespace MasonLab.Vault.Database.Infrastructure;

/// <summary>
/// The generic vault-backed <see cref="DbDataSource"/> for any ADO.NET driver: it writes the vault's current login into
/// the connection string (keys from <see cref="DbDriverHooks"/>), opens through the driver's own
/// <see cref="DbProviderFactory.CreateDataSource(string)"/>, so each login (user name and password) gets its own pool,
/// clears the pool of a replaced login with <see cref="DbDriverHooks.ClearPool"/>, and retries an open once when
/// <see cref="DbDriverHooks.IsAuthenticationFailure"/> says the database rejected the login.
/// </summary>
public sealed class VaultDbDataSource : VaultDataSource
{
    private VaultDbDataSource(DbProviderFactory factory, string connectionString, VaultDatabaseCredentialProvider provider, DbDriverHooks hooks)
        : base(connectionString, provider)
    {
        Factory = factory;
        Hooks = hooks;
    }

    /// <summary>The driver's factory.</summary>
    public DbProviderFactory Factory { get; }

    /// <summary>The driver hooks in use.</summary>
    public DbDriverHooks Hooks { get; }

    /// <summary>Creates the data source. Nothing is read from the vault until the first connection.</summary>
    /// <param name="factory">The driver's factory, for example <c>SqlClientFactory.Instance</c>.</param>
    /// <param name="connectionString">Host, database and other settings; a user name or password in it is removed.</param>
    /// <param name="provider">The provider of the login; the data source does not dispose it.</param>
    /// <param name="hooks">The driver hooks; null uses <see cref="DbDriverHooks.Default"/>.</param>
    /// <returns>The data source.</returns>
    public static VaultDbDataSource Create(
        DbProviderFactory factory,
        string connectionString,
        VaultDatabaseCredentialProvider provider,
        DbDriverHooks? hooks = null)
    {
        ArgumentNullException.ThrowIfNull(factory);
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        ArgumentNullException.ThrowIfNull(provider);
        hooks ??= DbDriverHooks.Default;
        return new VaultDbDataSource(factory, hooks.WithCredentials(connectionString, null, factory), provider, hooks);
    }

    /// <summary>The connection string of the current login, user name and password included. Never log it.</summary>
    /// <returns>The connection string.</returns>
    public string GetConnectionString() => Hooks.WithCredentials(ConnectionString, Provider.GetCredentials(), Factory);

    /// <inheritdoc />
    protected override DbDataSource CreateLoginDataSource(DatabaseCredentials login) =>
        Factory.CreateDataSource(Hooks.WithCredentials(ConnectionString, login, Factory));

    /// <inheritdoc />
    protected override bool IsAuthenticationFailure(Exception exception) => Hooks.IsAuthenticationFailure(exception);

    /// <summary>Clears the driver's pool of the replaced login (when the hooks can), then disposes its data source.</summary>
    /// <param name="dataSource">The replaced driver data source.</param>
    /// <returns>A task that completes when done.</returns>
    protected override async ValueTask RetireLoginDataSourceAsync(DbDataSource dataSource)
    {
        ArgumentNullException.ThrowIfNull(dataSource);
        if (Hooks.ClearPool is { } clear)
        {
            var connection = dataSource.CreateConnection();
            await using (connection.ConfigureAwait(false))
            {
                clear(connection);
            }
        }

        await dataSource.DisposeAsync().ConfigureAwait(false);
    }
}
