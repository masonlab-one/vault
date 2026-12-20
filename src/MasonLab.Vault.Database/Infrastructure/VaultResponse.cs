namespace MasonLab.Vault.Database.Infrastructure;

/// <summary>The envelope of a vault API answer.</summary>
/// <typeparam name="TData">The shape of <c>data</c>.</typeparam>
internal sealed record VaultResponse<TData>(string? LeaseId, bool Renewable, long LeaseDuration, TData? Data, VaultAuth? Auth);
