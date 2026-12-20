namespace MasonLab.Vault.Database.Infrastructure;

/// <summary>The body of a lease renewal (with <see cref="Increment"/> in seconds) or revocation.</summary>
internal sealed record LeaseRequest(string LeaseId, long? Increment);
