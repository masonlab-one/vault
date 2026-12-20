using MasonLab.Vault.Database.Application;
using Npgsql;

namespace MasonLab.Vault.Database.Npgsql;

/// <summary>Npgsql presets for the generic path (the EF Core interceptor or <c>VaultDbDataSource</c>).</summary>
public static class VaultNpgsql
{
    /// <summary>
    /// Driver hooks for Npgsql: keys <c>Username</c> and <c>Password</c>, a rejected login is <see cref="PostgresException"/>
    /// with SQLSTATE <c>28P01</c> or <c>28000</c>, and a replaced login's pool is cleared with
    /// <see cref="NpgsqlConnection.ClearPool"/>.
    /// </summary>
    public static DbDriverHooks Hooks { get; } = new()
    {
        UsernameKey = "Username",
        PasswordKey = "Password",
        IsAuthenticationFailure = IsAuthenticationFailure,
        ClearPool = connection => NpgsqlConnection.ClearPool((NpgsqlConnection)connection),
    };

    /// <summary>True when PostgreSQL rejected the login: SQLSTATE 28P01 (invalid password) or 28000 (invalid authorization).</summary>
    /// <param name="exception">The exception an open threw.</param>
    /// <returns>True for a rejected login.</returns>
    public static bool IsAuthenticationFailure(Exception exception) =>
        exception is PostgresException { SqlState: PostgresErrorCodes.InvalidPassword or PostgresErrorCodes.InvalidAuthorizationSpecification };
}
