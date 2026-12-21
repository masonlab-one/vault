using Microsoft.Extensions.Logging;

namespace MasonLab.Vault.RabbitMQ;

/// <summary>The package's log messages. None holds a password, token or secret ID.</summary>
internal static partial class Log
{
    [LoggerMessage(1, LogLevel.Information, "Opened a RabbitMQ connection as the vault user {Username}")]
    public static partial void Opened(ILogger logger, string username);

    [LoggerMessage(2, LogLevel.Information, "RabbitMQ refused the vault user {Username}; reading the login from the vault again")]
    public static partial void Refused(ILogger logger, string username);

    [LoggerMessage(3, LogLevel.Debug, "Closing the retired RabbitMQ connection of {Username} failed: {Reason}")]
    public static partial void CloseFailed(ILogger logger, string username, string reason);
}
