namespace MasonLab.Vault.Database.Application;

/// <summary>A login as the vault returned it, before the lifecycle times it.</summary>
/// <param name="Username">The database user name.</param>
/// <param name="Password">The database password; never logged.</param>
/// <param name="LeaseId">The lease of a dynamic login; empty for a static role.</param>
/// <param name="Renewable">True when the lease renews.</param>
/// <param name="Duration">A dynamic lease's duration, or the time until a static role's next rotation.</param>
internal sealed record VaultSecret(string Username, string Password, string? LeaseId, bool Renewable, TimeSpan Duration)
{
    public override string ToString() => $"login {Username} (lease {LeaseId}, {Duration})";
}
