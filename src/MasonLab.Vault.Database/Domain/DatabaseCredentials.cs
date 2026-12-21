namespace MasonLab.Vault.Database.Domain;

/// <summary>
/// A database login read from the vault, with the times the package refreshes and stops using it.
/// <see cref="ToString"/> never shows the password.
/// </summary>
public sealed class DatabaseCredentials
{
    internal DatabaseCredentials(
        VaultRoleKind kind,
        string username,
        string password,
        string? leaseId,
        bool renewable,
        TimeSpan leaseDuration,
        DateTimeOffset issuedAt,
        DateTimeOffset refreshAt,
        DateTimeOffset expiresAt)
    {
        Kind = kind;
        Username = username;
        Password = password;
        LeaseId = string.IsNullOrEmpty(leaseId) ? null : leaseId;
        Renewable = renewable;
        LeaseDuration = leaseDuration;
        IssuedAt = issuedAt;
        RefreshAt = refreshAt;
        ExpiresAt = expiresAt;
    }

    /// <summary>The kind of role the login came from.</summary>
    public VaultRoleKind Kind { get; }

    /// <summary>The database user name.</summary>
    public string Username { get; }

    /// <summary>The database password.</summary>
    public string Password { get; }

    /// <summary>The vault lease of a dynamic login; null for a static role or a key-value secret.</summary>
    public string? LeaseId { get; }

    /// <summary>True when the vault lets the lease be renewed.</summary>
    public bool Renewable { get; }

    /// <summary>
    /// For a dynamic role, the lease's duration when it was issued or last renewed. For a static role, the time that was
    /// left until the vault's next rotation. Zero for a key-value secret.
    /// </summary>
    public TimeSpan LeaseDuration { get; }

    /// <summary>When the package read (or last renewed) the login.</summary>
    public DateTimeOffset IssuedAt { get; }

    /// <summary>From this time a read refreshes the login in the background and keeps serving this one meanwhile.</summary>
    public DateTimeOffset RefreshAt { get; }

    /// <summary>
    /// From this time the login is not served any more: a read waits for a fresh one. <see cref="DateTimeOffset.MaxValue"/>
    /// for a key-value secret, which stays in use until the vault serves a new one or the database rejects it.
    /// </summary>
    public DateTimeOffset ExpiresAt { get; }

    /// <summary>The user name and times; the password is never included.</summary>
    /// <returns>A description safe to log.</returns>
    public override string ToString() =>
        $"{Kind} login {Username} (lease {LeaseId ?? "none"}, refresh at {RefreshAt:O}, expires at {ExpiresAt:O})";

    internal DatabaseCredentials ExpiredAt(DateTimeOffset now) =>
        new(Kind, Username, Password, LeaseId, Renewable, LeaseDuration, IssuedAt, now, now);
}
