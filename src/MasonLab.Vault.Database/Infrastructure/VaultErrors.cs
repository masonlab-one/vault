namespace MasonLab.Vault.Database.Infrastructure;

/// <summary>The body of a vault error answer.</summary>
internal sealed record VaultErrors(IReadOnlyList<string>? Errors);
