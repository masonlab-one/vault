namespace MasonLab.Vault.Database.Infrastructure;

/// <summary>The <c>auth</c> block of a login or token renewal answer.</summary>
internal sealed record VaultAuth(string? ClientToken, bool Renewable, long LeaseDuration)
{
    public override string ToString() => $"vault auth (TTL {LeaseDuration} s)";
}
