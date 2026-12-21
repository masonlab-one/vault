using MasonLab.Vault.Database.Domain;
using Microsoft.Extensions.Logging;

namespace MasonLab.Vault.Database.Application;

/// <summary>
/// Holds the current database login and decides when to read, renew or re-issue it. Concurrent callers share one vault
/// call; a login past its refresh time keeps being served while a background refresh runs, and a failed background
/// refresh keeps it until it expires.
/// </summary>
internal sealed class CredentialLifecycle(IVaultApi api, VaultDatabaseOptions options, TimeProvider timeProvider, ILogger logger)
{
    private readonly Lock gate = new();
    private DatabaseCredentials? current;
    private Task<DatabaseCredentials>? refreshing;
    private bool reissue;
    private bool fromRejection;
    private DateTimeOffset retryNotBefore = DateTimeOffset.MinValue;
    private VaultToken? token;
    private string? issuingToken;

    /// <summary>The login last read, or null before the first read.</summary>
    public DatabaseCredentials? Current
    {
        get
        {
            lock (gate)
            {
                return current;
            }
        }
    }

    /// <summary>The login to use now; waits only when there is none or it has expired.</summary>
    public ValueTask<DatabaseCredentials> GetAsync(CancellationToken cancellationToken)
    {
        Task<DatabaseCredentials> wait;
        lock (gate)
        {
            var now = timeProvider.GetUtcNow();
            var held = current;
            if (held is not null && now < held.ExpiresAt)
            {
                if (now >= held.RefreshAt && refreshing is null && now >= retryNotBefore)
                {
                    refreshing = Task.Run(() => RefreshAsync(held), CancellationToken.None);
                }

                return new ValueTask<DatabaseCredentials>(held);
            }

            refreshing ??= Task.Run(() => RefreshAsync(held), CancellationToken.None);
            wait = refreshing;
        }

        return new ValueTask<DatabaseCredentials>(wait.WaitAsync(cancellationToken));
    }

    /// <summary>The login to use now, for a synchronous open; blocks only when there is none or it has expired.</summary>
    public DatabaseCredentials Get()
    {
        // The refresh runs on the thread pool, so blocking here cannot deadlock on a synchronization context.
        return GetAsync(CancellationToken.None).AsTask().GetAwaiter().GetResult();
    }

    /// <summary>
    /// The database rejected the login: the next read goes to the vault (a dynamic role issues a new login). Returns false,
    /// and changes nothing, when the held login was itself read after a rejection less than the invalidation gap ago.
    /// </summary>
    public bool Invalidate()
    {
        string username;
        lock (gate)
        {
            if (current is not { } held)
            {
                return false;
            }

            if (reissue)
            {
                return true;
            }

            var now = timeProvider.GetUtcNow();
            if (fromRejection && now - held.IssuedAt < options.InvalidationGap)
            {
                return false;
            }

            reissue = true;
            current = held.ExpiredAt(now);
            username = held.Username;
        }

        Log.Rejected(logger, username);
        return true;
    }

    /// <summary>Revokes a dynamic login's lease; best effort, a failure is logged.</summary>
    public async Task RevokeAsync(DatabaseCredentials credentials, CancellationToken cancellationToken)
    {
        string? value;
        lock (gate)
        {
            value = token?.Value;
        }

        if (credentials.LeaseId is not { } leaseId || value is null)
        {
            return;
        }

        try
        {
            await api.RevokeLeaseAsync(value, leaseId, cancellationToken).ConfigureAwait(false);
            Log.Revoked(logger, credentials.Username);
        }
        catch (Exception exception) when (IsVaultFailure(exception))
        {
            Log.RevokeFailed(logger, credentials.Username, Describe(exception));
        }
    }

    /// <summary>A failure named by its kind: an exception's own text could carry a URL with a query.</summary>
    internal static string Describe(Exception exception) => exception switch
    {
        VaultCredentialException vault => vault.Message,
        HttpRequestException request => $"connection failed ({request.HttpRequestError})",
        OperationCanceledException => "request timed out",
        _ => exception.GetType().Name,
    };

    private static bool IsVaultFailure(Exception exception) =>
        exception is VaultCredentialException or HttpRequestException or OperationCanceledException or IOException
            or ObjectDisposedException;

    private async Task<DatabaseCredentials> RefreshAsync(DatabaseCredentials? held)
    {
        bool forced;
        lock (gate)
        {
            forced = reissue;
        }

        try
        {
            var fresh = await FetchAsync(held, forced).ConfigureAwait(false);
            lock (gate)
            {
                current = fresh;
                reissue = false;
                fromRejection = forced;
                refreshing = null;
                retryNotBefore = DateTimeOffset.MinValue;
            }

            if (held is not null && held.Username == fresh.Username && !string.Equals(held.Password, fresh.Password, StringComparison.Ordinal))
            {
                Log.Rotated(logger, fresh.Username);
            }

            Log.Read(logger, fresh.Kind, fresh.Username, fresh.RefreshAt, fresh.ExpiresAt);
            return fresh;
        }
        catch (Exception exception) when (IsVaultFailure(exception))
        {
            var now = timeProvider.GetUtcNow();
            lock (gate)
            {
                refreshing = null;
                retryNotBefore = now + options.FailureRetryDelay;
            }

            var reason = Describe(exception);
            if (held is not null && now < held.ExpiresAt)
            {
                Log.RefreshFailedKeeping(logger, held.Username, held.ExpiresAt, reason);
                return held;
            }

            Log.RefreshFailed(logger, reason);
            throw exception as VaultCredentialException ?? new VaultCredentialException($"Reading the database login from the vault failed: {reason}.", exception);
        }
    }

    private async Task<DatabaseCredentials> FetchAsync(DatabaseCredentials? held, bool forced)
    {
        var signedIn = await EnsureTokenAsync(force: false).ConfigureAwait(false);
        if (options.RoleKind == VaultRoleKind.Dynamic && !forced
            && held is { LeaseId: { } leaseId, Renewable: true }
            && timeProvider.GetUtcNow() < held.ExpiresAt
            && string.Equals(issuingToken, signedIn.Value, StringComparison.Ordinal)
            && await TryRenewAsync(signedIn, held, leaseId).ConfigureAwait(false) is { } renewed)
        {
            return renewed;
        }

        VaultSecret secret;
        try
        {
            secret = await api.ReadCredentialsAsync(signedIn.Value, CancellationToken.None).ConfigureAwait(false);
        }
        catch (VaultCredentialException exception) when (exception.StatusCode == 403)
        {
            // A revoked or expired token: sign in again once.
            Log.TokenRefused(logger);
            signedIn = await EnsureTokenAsync(force: true).ConfigureAwait(false);
            secret = await api.ReadCredentialsAsync(signedIn.Value, CancellationToken.None).ConfigureAwait(false);
        }

        var now = timeProvider.GetUtcNow();
        var fresh = Time(secret.Username, secret.Password, secret.LeaseId, secret.Renewable, secret.Duration, signedIn, now);
        if (options.RoleKind == VaultRoleKind.Dynamic)
        {
            lock (gate)
            {
                issuingToken = signedIn.Value;
            }

            Log.Issued(logger, fresh.Username, fresh.LeaseDuration, fresh.RefreshAt);
        }

        return fresh;
    }

    private async Task<DatabaseCredentials?> TryRenewAsync(VaultToken signedIn, DatabaseCredentials held, string leaseId)
    {
        TimeSpan granted;
        try
        {
            granted = await api.RenewLeaseAsync(signedIn.Value, leaseId, held.LeaseDuration, CancellationToken.None).ConfigureAwait(false);
        }
        catch (VaultCredentialException exception)
        {
            Log.RenewFailed(logger, held.Username, exception.Message);
            return null;
        }

        if (granted < held.LeaseDuration)
        {
            // The role's max TTL caps the lease: issue the next login while this one still works.
            Log.LeaseCapped(logger, held.Username, granted);
            return null;
        }

        Log.LeaseRenewed(logger, held.Username, granted);
        return Time(held.Username, held.Password, leaseId, held.Renewable, granted, signedIn, timeProvider.GetUtcNow());
    }

    private DatabaseCredentials Time(
        string username,
        string password,
        string? leaseId,
        bool renewable,
        TimeSpan duration,
        VaultToken signedIn,
        DateTimeOffset now)
    {
        if (options.RoleKind == VaultRoleKind.KeyValue)
        {
            // Nothing rotates it on a schedule: re-read every recheck interval to see a change, and keep serving the last
            // password while the vault cannot be read, since the database still accepts it until someone changes it.
            return new DatabaseCredentials(
                VaultRoleKind.KeyValue, username, password, null, false, TimeSpan.Zero, now, now + options.StaticRecheckInterval, DateTimeOffset.MaxValue);
        }

        if (options.RoleKind == VaultRoleKind.Static)
        {
            // The password stays valid until the vault's next rotation; re-read a little after it, and at least every
            // recheck interval so a rotation made by hand is seen.
            var rotation = now + (duration > TimeSpan.Zero ? duration : TimeSpan.Zero) + options.RotationGrace;
            var recheck = now + options.StaticRecheckInterval;
            return new DatabaseCredentials(
                VaultRoleKind.Static, username, password, null, false, duration, now, rotation < recheck ? rotation : recheck, rotation);
        }

        // A lease dies with the token that created it, so the token's expiry bounds it too.
        var end = now + duration;
        if (signedIn.ExpiresAt is { } tokenEnd && tokenEnd < end)
        {
            end = tokenEnd;
        }

        var refresh = now + ((end - now) * options.RefreshRatio);
        return new DatabaseCredentials(VaultRoleKind.Dynamic, username, password, leaseId, renewable, duration, now, refresh, end);
    }

    private async Task<VaultToken> EnsureTokenAsync(bool force)
    {
        VaultToken? held;
        lock (gate)
        {
            held = token;
        }

        var now = timeProvider.GetUtcNow();
        if (!force && held is not null && (held.RefreshAt is not { } refreshAt || now < refreshAt))
        {
            return held;
        }

        if (!force && held is { Renewable: true, ExpiresAt: { } expiresAt } && now < expiresAt)
        {
            try
            {
                var (renewable, ttl) = await api.RenewTokenAsync(held.Value, CancellationToken.None).ConfigureAwait(false);
                now = timeProvider.GetUtcNow();
                if (ttl is not { } granted || now + granted > expiresAt)
                {
                    Log.TokenRenewed(logger, ttl);
                    return Remember(TokenFrom(held.Value, renewable, ttl, now));
                }

                // The token's max TTL is reached: sign in again below.
            }
            catch (VaultCredentialException)
            {
                // Sign in again below.
            }
        }

        var (value, canRenew, lifetime) = await api.LoginAsync(CancellationToken.None).ConfigureAwait(false);
        Log.SignedIn(logger, lifetime);
        return Remember(TokenFrom(value, canRenew, lifetime, timeProvider.GetUtcNow()));
    }

    private VaultToken TokenFrom(string value, bool renewable, TimeSpan? ttl, DateTimeOffset now) =>
        ttl is { } lifetime && lifetime > TimeSpan.Zero
            ? new VaultToken(value, renewable, now, now + lifetime, now + (lifetime * options.RefreshRatio))
            : new VaultToken(value, renewable, now, null, null);

    private VaultToken Remember(VaultToken signedIn)
    {
        lock (gate)
        {
            token = signedIn;
        }

        return signedIn;
    }
}
