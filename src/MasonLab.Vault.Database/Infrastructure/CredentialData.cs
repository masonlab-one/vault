namespace MasonLab.Vault.Database.Infrastructure;

/// <summary>The <c>data</c> of a static-creds or creds answer; <c>ttl</c> is set for static roles only.</summary>
internal sealed record CredentialData(string? Username, string? Password, long? Ttl)
{
    public override string ToString() => $"credentials of {Username}";
}
