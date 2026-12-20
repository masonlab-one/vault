using MasonLab.Vault.Database.Application;
using MySqlConnector;

namespace MasonLab.Vault.Database.MySqlConnector;

/// <summary>MySqlConnector presets for the generic path (the EF Core interceptor or <c>VaultDbDataSource</c>).</summary>
public static class VaultMySqlConnector
{
    /// <summary>
    /// Driver hooks for MySqlConnector: keys <c>User ID</c> and <c>Password</c>, a rejected login is a
    /// <see cref="MySqlException"/> with error 1045 (<see cref="MySqlErrorCode.AccessDenied"/>), and a replaced login's pool
    /// is cleared with <see cref="MySqlConnection.ClearPool"/>.
    /// </summary>
    public static DbDriverHooks Hooks { get; } = new()
    {
        UsernameKey = "User ID",
        PasswordKey = "Password",
        IsAuthenticationFailure = IsAuthenticationFailure,
        ClearPool = connection => MySqlConnection.ClearPool((MySqlConnection)connection),
    };

    /// <summary>True when the server rejected the login (error 1045, access denied).</summary>
    /// <param name="exception">The exception an open threw.</param>
    /// <returns>True for a rejected login.</returns>
    public static bool IsAuthenticationFailure(Exception exception) =>
        exception is MySqlException { ErrorCode: MySqlErrorCode.AccessDenied };
}
