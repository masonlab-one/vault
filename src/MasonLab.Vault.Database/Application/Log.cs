using MasonLab.Vault.Database.Domain;
using Microsoft.Extensions.Logging;

namespace MasonLab.Vault.Database.Application;

/// <summary>The package's log messages. None holds a password, token or secret ID.</summary>
internal static partial class Log
{
    [LoggerMessage(1, LogLevel.Information, "The vault issued the database login {Username} (lease {LeaseDuration}, refresh at {RefreshAt:O})")]
    public static partial void Issued(ILogger logger, string username, TimeSpan leaseDuration, DateTimeOffset refreshAt);

    [LoggerMessage(2, LogLevel.Information, "The vault rotated the password of the database login {Username}")]
    public static partial void Rotated(ILogger logger, string username);

    [LoggerMessage(3, LogLevel.Debug, "Read the {Kind} database login {Username} (refresh at {RefreshAt:O}, expires at {ExpiresAt:O})")]
    public static partial void Read(ILogger logger, VaultRoleKind kind, string username, DateTimeOffset refreshAt, DateTimeOffset expiresAt);

    [LoggerMessage(4, LogLevel.Debug, "Renewed the lease of the database login {Username} for {Granted}")]
    public static partial void LeaseRenewed(ILogger logger, string username, TimeSpan granted);

    [LoggerMessage(5, LogLevel.Information, "The lease of the database login {Username} reached its maximum TTL ({Granted} granted); issuing a new login")]
    public static partial void LeaseCapped(ILogger logger, string username, TimeSpan granted);

    [LoggerMessage(6, LogLevel.Warning, "Refreshing the database login {Username} failed, keeping it until {ExpiresAt:O}: {Reason}")]
    public static partial void RefreshFailedKeeping(ILogger logger, string username, DateTimeOffset expiresAt, string reason);

    [LoggerMessage(7, LogLevel.Error, "Reading the database login from the vault failed: {Reason}")]
    public static partial void RefreshFailed(ILogger logger, string reason);

    [LoggerMessage(8, LogLevel.Information, "The database rejected the password of the database login {Username}; reading the login from the vault again")]
    public static partial void Rejected(ILogger logger, string username);

    [LoggerMessage(9, LogLevel.Debug, "Signed in to the vault (token TTL {Ttl})")]
    public static partial void SignedIn(ILogger logger, TimeSpan? ttl);

    [LoggerMessage(10, LogLevel.Debug, "Renewed the vault token (TTL {Ttl})")]
    public static partial void TokenRenewed(ILogger logger, TimeSpan? ttl);

    [LoggerMessage(11, LogLevel.Warning, "Revoking the lease of the retired database login {Username} failed: {Reason}")]
    public static partial void RevokeFailed(ILogger logger, string username, string reason);

    [LoggerMessage(12, LogLevel.Information, "Switched to the database login {Username}; the pool of {Retired} is drained for {DrainTime}")]
    public static partial void Switched(ILogger logger, string username, string retired, TimeSpan drainTime);

    [LoggerMessage(13, LogLevel.Debug, "Revoked the lease of the retired database login {Username}")]
    public static partial void Revoked(ILogger logger, string username);

    [LoggerMessage(14, LogLevel.Debug, "Renewing the lease of {Username} failed, issuing a new login: {Reason}")]
    public static partial void RenewFailed(ILogger logger, string username, string reason);

    [LoggerMessage(15, LogLevel.Debug, "The vault refused the cached token; signing in again")]
    public static partial void TokenRefused(ILogger logger);

    [LoggerMessage(16, LogLevel.Information, "The password of the database login {Username} changed; the pool of the old password is drained for {DrainTime}")]
    public static partial void PasswordReplaced(ILogger logger, string username, TimeSpan drainTime);

    [LoggerMessage(17, LogLevel.Warning, "Cleaning up the retired database login {Username} failed: {Reason}")]
    public static partial void CleanupFailed(ILogger logger, string username, string reason);

    [LoggerMessage(18, LogLevel.Warning, "Keeping the database login fresh failed, trying again in {Delay}: {Reason}")]
    public static partial void KeepFreshFailed(ILogger logger, TimeSpan delay, string reason);

    [LoggerMessage(19, LogLevel.Warning, "The vault cannot be reached; serving the database login {Username} past its planned end ({ExpiresAt:O}) until the vault answers or the database rejects it: {Reason}")]
    public static partial void ServingHeldLogin(ILogger logger, string username, DateTimeOffset expiresAt, string reason);

    [LoggerMessage(20, LogLevel.Debug, "The vault still cannot be reached after {Elapsed}; still serving the database login {Username}: {Reason}")]
    public static partial void StillUnavailable(ILogger logger, string username, TimeSpan elapsed, string reason);

    [LoggerMessage(21, LogLevel.Information, "The vault answered again after {Elapsed}; the database login {Username} replaces the one held during the outage")]
    public static partial void VaultAnswered(ILogger logger, TimeSpan elapsed, string username);

    [LoggerMessage(22, LogLevel.Warning, "Stopped serving the held database login: {Reason}")]
    public static partial void OutageEnded(ILogger logger, string reason);
}
