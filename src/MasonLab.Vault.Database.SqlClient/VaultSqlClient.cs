using MasonLab.Vault.Database.Application;
using MasonLab.Vault.Database.Infrastructure;
using Microsoft.Data.SqlClient;

namespace MasonLab.Vault.Database.SqlClient;

/// <summary>
/// Microsoft.Data.SqlClient hooks for the generic path: SqlClient takes the password from the connection string, so each
/// login gets its own connection string and pool; a replaced login's pool is cleared, and a login SQL Server rejects is
/// read again.
/// </summary>
public static class VaultSqlClient
{
    /// <summary>SQL Server's "Login failed for user" error.</summary>
    public const int LoginFailedError = 18456;

    /// <summary>
    /// Driver hooks for SqlClient: keys <c>User ID</c> and <c>Password</c>, a rejected login is a <see cref="SqlException"/>
    /// with error <see cref="LoginFailedError"/>, and a replaced login's pool is cleared with
    /// <see cref="SqlConnection.ClearPool"/>.
    /// </summary>
    public static DbDriverHooks Hooks { get; } = new()
    {
        UsernameKey = "User ID",
        PasswordKey = "Password",
        IsAuthenticationFailure = IsAuthenticationFailure,
        ClearPool = connection => SqlConnection.ClearPool((SqlConnection)connection),
    };

    /// <summary>True when SQL Server rejected the login (error 18456).</summary>
    /// <param name="exception">The exception an open threw.</param>
    /// <returns>True for a rejected login.</returns>
    public static bool IsAuthenticationFailure(Exception exception) =>
        exception is SqlException { Number: LoginFailedError };

    /// <summary>Creates a vault-backed data source over SqlClient. Nothing is read from the vault until the first connection.</summary>
    /// <param name="connectionString">Server, database and other settings; a user name or password in it is removed.</param>
    /// <param name="provider">The provider of the login; the data source does not dispose it.</param>
    /// <returns>The data source; its connections are <see cref="SqlConnection"/>.</returns>
    public static VaultDbDataSource CreateDataSource(string connectionString, VaultDatabaseCredentialProvider provider) =>
        VaultDbDataSource.Create(SqlClientFactory.Instance, connectionString, provider, Hooks);
}
