using Microsoft.Extensions.Logging;

namespace MasonLab.Vault.Redis;

/// <summary>The package's log messages. None holds a password, token or secret ID.</summary>
internal static partial class Log
{
    [LoggerMessage(1, LogLevel.Information, "Connected to Redis as the vault user {Username}")]
    public static partial void Connected(ILogger logger, string username);

    [LoggerMessage(2, LogLevel.Information, "Redis rejected the vault user {Username}; reading the login from the vault again")]
    public static partial void Rejected(ILogger logger, string username);

    [LoggerMessage(3, LogLevel.Information, "Re-authenticated {Count} Redis connections as the vault user {Username}")]
    public static partial void Reauthenticated(ILogger logger, int count, string username);

    [LoggerMessage(4, LogLevel.Warning, "Re-authenticating the Redis connections as the vault user {Username} failed: {Reason}; they sign in with it when they reconnect")]
    public static partial void ReauthenticateFailed(ILogger logger, string username, string reason);

    [LoggerMessage(5, LogLevel.Information, "The vault rotated the Redis password of {Username}; new connections use the new one")]
    public static partial void PasswordRotated(ILogger logger, string username);

    [LoggerMessage(6, LogLevel.Debug, "Checking the Redis login of {Username} failed: {Reason}")]
    public static partial void CheckFailed(ILogger logger, string username, string reason);

    [LoggerMessage(7, LogLevel.Debug, "Closing a Redis multiplexer failed: {Reason}")]
    public static partial void CloseFailed(ILogger logger, string reason);
}
