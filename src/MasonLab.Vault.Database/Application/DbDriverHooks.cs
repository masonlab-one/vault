using System.Data.Common;
using MasonLab.Vault.Database.Domain;

namespace MasonLab.Vault.Database.Application;

/// <summary>
/// What the generic path needs to know about an ADO.NET driver: the connection string keys of the user name and password,
/// how to tell a rejected login from other failures, and how to empty the pool of a login that was replaced. The defaults
/// work for most drivers; the provider packages ship presets with the driver's own error codes and pool clearing. It is
/// a record, so a preset can be adjusted with <c>with { ... }</c>.
/// </summary>
public sealed record DbDriverHooks
{
    /// <summary>The defaults: keys <c>User ID</c> and <c>Password</c>, a rejected login by SQLSTATE, no pool clearing.</summary>
    public static DbDriverHooks Default { get; } = new();

    /// <summary>
    /// The connection string key of the user name. Default <c>User ID</c>, which the common drivers accept (SqlClient,
    /// Npgsql, MySqlConnector, MySql.Data and Oracle understand it as a synonym of their own key).
    /// </summary>
    public string UsernameKey { get; init; } = "User ID";

    /// <summary>The connection string key of the password. Default <c>Password</c>.</summary>
    public string PasswordKey { get; init; } = "Password";

    /// <summary>
    /// True when an exception thrown by opening a connection means the database rejected the login, so the login is read
    /// from the vault again and the open retried once. Default <see cref="IsSqlStateAuthenticationFailure"/>.
    /// </summary>
    public Func<Exception, bool> IsAuthenticationFailure { get; init; } = IsSqlStateAuthenticationFailure;

    /// <summary>
    /// Empties the driver's pool for a connection's connection string, called with a closed connection of a replaced
    /// login once its drain time is over (for example <c>SqlConnection.ClearPool</c>); null leaves idle connections to the
    /// driver's own pruning.
    /// </summary>
    public Action<DbConnection>? ClearPool { get; init; }

    /// <summary>
    /// The generic test for a rejected login: the exception, or one of its inner exceptions, is a <see cref="DbException"/>
    /// whose <see cref="DbException.SqlState"/> is <c>28000</c> (invalid authorization) or <c>28P01</c> (invalid password).
    /// Drivers that set no SQLSTATE need their own test.
    /// </summary>
    /// <param name="exception">The exception opening a connection threw.</param>
    /// <returns>True for a rejected login.</returns>
    public static bool IsSqlStateAuthenticationFailure(Exception exception)
    {
        for (var current = exception; current is not null; current = current.InnerException)
        {
            if (current is DbException { SqlState: "28000" or "28P01" })
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Writes a login into a connection string with the driver's own builder (so its synonyms are understood), or removes
    /// the user name and password when <paramref name="credentials"/> is null.
    /// </summary>
    /// <param name="connectionString">The connection string to change.</param>
    /// <param name="credentials">The login to write; null removes any login.</param>
    /// <param name="factory">The driver's factory; null uses a plain <see cref="DbConnectionStringBuilder"/>.</param>
    /// <returns>The changed connection string.</returns>
    public string WithCredentials(string connectionString, DatabaseCredentials? credentials, DbProviderFactory? factory = null)
    {
        ArgumentNullException.ThrowIfNull(connectionString);
        var builder = factory?.CreateConnectionStringBuilder() ?? new DbConnectionStringBuilder();
        builder.ConnectionString = connectionString;
        if (credentials is null)
        {
            builder.Remove(UsernameKey);
            builder.Remove(PasswordKey);
        }
        else
        {
            builder[UsernameKey] = credentials.Username;
            builder[PasswordKey] = credentials.Password;
        }

        return builder.ConnectionString;
    }
}
