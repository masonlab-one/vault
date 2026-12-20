namespace MasonLab.Vault.Database.Domain;

/// <summary>A vault token the package signed in with, and when to renew it.</summary>
/// <param name="Value">The token itself; never logged.</param>
/// <param name="Renewable">True when the vault lets the token be renewed.</param>
/// <param name="IssuedAt">When it was issued or last renewed.</param>
/// <param name="ExpiresAt">When it expires; null for a token without a TTL.</param>
/// <param name="RefreshAt">When to renew it or sign in again; null for a token without a TTL.</param>
internal sealed record VaultToken(string Value, bool Renewable, DateTimeOffset IssuedAt, DateTimeOffset? ExpiresAt, DateTimeOffset? RefreshAt)
{
    public override string ToString() => $"vault token (expires {ExpiresAt?.ToString("O") ?? "never"})";
}
