using MasonLab.Vault.Database.Application;
using MasonLab.Vault.Database.Infrastructure;
using Oracle.ManagedDataAccess.Client;

namespace MasonLab.Vault.Database.Oracle;

/// <summary>
/// Oracle.ManagedDataAccess hooks for the generic path: ODP.NET takes the password from the connection string, so each
/// login gets its own connection string and pool; a replaced login's pool is cleared, and a login Oracle rejects is read
/// again.
/// </summary>
public static class VaultOracle
{
    /// <summary>Oracle's "invalid username/password; logon denied" error, ORA-01017.</summary>
    public const int InvalidLogonError = 1017;

    /// <summary>
    /// Driver hooks for ODP.NET: keys <c>User Id</c> and <c>Password</c>, a rejected login is an <see cref="OracleException"/>
    /// with error <see cref="InvalidLogonError"/>, and a replaced login's pool is cleared with
    /// <see cref="OracleConnection.ClearPool"/>.
    /// </summary>
    public static DbDriverHooks Hooks { get; } = new()
    {
        UsernameKey = "User Id",
        PasswordKey = "Password",
        IsAuthenticationFailure = IsAuthenticationFailure,
        ClearPool = connection => OracleConnection.ClearPool((OracleConnection)connection),
    };

    /// <summary>True when Oracle rejected the login (ORA-01017).</summary>
    /// <param name="exception">The exception an open threw.</param>
    /// <returns>True for a rejected login.</returns>
    public static bool IsAuthenticationFailure(Exception exception) =>
        exception is OracleException { Number: InvalidLogonError };

    /// <summary>Creates a vault-backed data source over ODP.NET. Nothing is read from the vault until the first connection.</summary>
    /// <param name="connectionString">Data source and other settings; a user name or password in it is removed.</param>
    /// <param name="provider">The provider of the login; the data source does not dispose it.</param>
    /// <returns>The data source; its connections are <see cref="OracleConnection"/>.</returns>
    public static VaultDbDataSource CreateDataSource(string connectionString, VaultDatabaseCredentialProvider provider) =>
        VaultDbDataSource.Create(OracleClientFactory.Instance, connectionString, provider, Hooks);
}
