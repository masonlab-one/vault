namespace MasonLab.Vault.Database.Infrastructure;

/// <summary>The <c>data</c> of a <c>lookup-self</c> answer.</summary>
internal sealed record TokenLookupData(long Ttl, bool Renewable);
