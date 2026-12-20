using System.Collections.Concurrent;
using System.Data;
using System.Data.Common;
using System.Runtime.CompilerServices;
using MasonLab.Vault.Database.Application;
using MasonLab.Vault.Database.Domain;
using MasonLab.Vault.Database.Infrastructure;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace MasonLab.Vault.Database.EntityFrameworkCore;

/// <summary>
/// An EF Core connection interceptor that connects with the vault's current login. Before EF Core opens a connection, it
/// writes the login into the connection string (keys from <see cref="DbDriverHooks"/>, through the driver's own
/// connection string builder) and opens the connection itself, so it can retry once with a fresh login when the database
/// rejects the login (<see cref="DbDriverHooks.IsAuthenticationFailure"/>). When the login changes, the old one is retired:
/// after the drain time its pool is cleared (<see cref="DbDriverHooks.ClearPool"/>) and a dynamic role's lease revoked.
/// Works with any EF Core relational provider configured with a connection string. Register one per provider and hooks:
/// <see cref="For"/> and <c>UseVaultCredentials</c> share one.
/// </summary>
public sealed class VaultCredentialsInterceptor : DbConnectionInterceptor, IDisposable, IAsyncDisposable
{
    private static readonly ConditionalWeakTable<VaultDatabaseCredentialProvider, ConcurrentDictionary<DbDriverHooks, VaultCredentialsInterceptor>> Shared = [];

    private readonly LoginRetirement retirement;
    private readonly Lock gate = new();
    private Applied? last;

    /// <summary>Creates an interceptor.</summary>
    /// <param name="provider">The provider of the login; the interceptor does not dispose it.</param>
    /// <param name="hooks">The driver hooks; null uses <see cref="DbDriverHooks.Default"/>.</param>
    public VaultCredentialsInterceptor(VaultDatabaseCredentialProvider provider, DbDriverHooks? hooks = null)
    {
        ArgumentNullException.ThrowIfNull(provider);
        Provider = provider;
        Hooks = hooks ?? DbDriverHooks.Default;
        retirement = new LoginRetirement(provider);
    }

    /// <summary>The provider of the login.</summary>
    public VaultDatabaseCredentialProvider Provider { get; }

    /// <summary>The driver hooks in use.</summary>
    public DbDriverHooks Hooks { get; }

    /// <summary>The interceptor shared by every context using <paramref name="provider"/> with these hooks.</summary>
    /// <param name="provider">The provider of the login.</param>
    /// <param name="hooks">The driver hooks; null uses <see cref="DbDriverHooks.Default"/>.</param>
    /// <returns>The shared interceptor.</returns>
    public static VaultCredentialsInterceptor For(VaultDatabaseCredentialProvider provider, DbDriverHooks? hooks = null)
    {
        ArgumentNullException.ThrowIfNull(provider);
        var byHooks = Shared.GetValue(provider, _ => new ConcurrentDictionary<DbDriverHooks, VaultCredentialsInterceptor>());
        return byHooks.GetOrAdd(hooks ?? DbDriverHooks.Default, h => new VaultCredentialsInterceptor(provider, h));
    }

    /// <summary>Writes the current login into the connection and opens it, retrying once on a rejected login.</summary>
    /// <param name="connection">The connection EF Core is about to open.</param>
    /// <param name="eventData">The event data.</param>
    /// <param name="result">The result so far.</param>
    /// <returns>A suppressed result: the connection is open.</returns>
    public override InterceptionResult ConnectionOpening(DbConnection connection, ConnectionEventData eventData, InterceptionResult result)
    {
        ArgumentNullException.ThrowIfNull(connection);
        if (result.IsSuppressed || connection.State != ConnectionState.Closed)
        {
            return result;
        }

        var login = Provider.GetCredentials();
        Apply(connection, login);
        try
        {
            connection.Open();
        }
        catch (Exception exception) when (Hooks.IsAuthenticationFailure(exception) && ShouldRetry(login))
        {
            Apply(connection, Provider.GetCredentials());
            connection.Open();
        }

        return InterceptionResult.Suppress();
    }

    /// <summary>Writes the current login into the connection and opens it, retrying once on a rejected login.</summary>
    /// <param name="connection">The connection EF Core is about to open.</param>
    /// <param name="eventData">The event data.</param>
    /// <param name="result">The result so far.</param>
    /// <param name="cancellationToken">Stops the open.</param>
    /// <returns>A suppressed result: the connection is open.</returns>
    public override async ValueTask<InterceptionResult> ConnectionOpeningAsync(
        DbConnection connection,
        ConnectionEventData eventData,
        InterceptionResult result,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(connection);
        if (result.IsSuppressed || connection.State != ConnectionState.Closed)
        {
            return result;
        }

        var login = await Provider.GetCredentialsAsync(cancellationToken).ConfigureAwait(false);
        Apply(connection, login);
        try
        {
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (Hooks.IsAuthenticationFailure(exception) && ShouldRetry(login))
        {
            Apply(connection, await Provider.GetCredentialsAsync(cancellationToken).ConfigureAwait(false));
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        }

        return InterceptionResult.Suppress();
    }

    /// <summary>Runs pending retirements now (clearing pools), without revoking leases.</summary>
    public void Dispose() => retirement.Dispose();

    /// <summary>Runs pending retirements now, clearing pools and revoking the leases that were due.</summary>
    /// <returns>A task that completes when done.</returns>
    public ValueTask DisposeAsync() => retirement.DisposeAsync();

    private void Apply(DbConnection connection, DatabaseCredentials login)
    {
        var factory = DbProviderFactories.GetFactory(connection);
        var connectionString = Hooks.WithCredentials(connection.ConnectionString, login, factory);
        connection.ConnectionString = connectionString;

        Applied? replaced;
        lock (gate)
        {
            if (last is { } held && (Same(held.Login, login) || login.IssuedAt < held.Login.IssuedAt))
            {
                return;
            }

            replaced = last;
            last = new Applied(login, connectionString, factory);
        }

        if (replaced is not null)
        {
            retirement.Retire(replaced.Login, login, Hooks.ClearPool is null || replaced.Factory is null ? null : () => ClearAsync(replaced));
        }
    }

    private ValueTask ClearAsync(Applied replaced)
    {
        using var connection = replaced.Factory!.CreateConnection();
        if (connection is not null)
        {
            connection.ConnectionString = replaced.ConnectionString;
            Hooks.ClearPool!(connection);
        }

        return ValueTask.CompletedTask;
    }

    private static bool Same(DatabaseCredentials a, DatabaseCredentials b) =>
        string.Equals(a.Username, b.Username, StringComparison.Ordinal) && string.Equals(a.Password, b.Password, StringComparison.Ordinal);

    private bool ShouldRetry(DatabaseCredentials used)
    {
        // Another context may have invalidated and refreshed the login already: retry with that one.
        var invalidated = Provider.Invalidate();
        return invalidated || Provider.Current is not { } now || !Same(now, used);
    }

    private sealed record Applied(DatabaseCredentials Login, string ConnectionString, DbProviderFactory? Factory);
}
