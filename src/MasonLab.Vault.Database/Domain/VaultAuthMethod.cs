namespace MasonLab.Vault.Database.Domain;

/// <summary>How the package signs in to the vault.</summary>
public enum VaultAuthMethod
{
    /// <summary>A vault token, given directly or read from a file (for example one a Vault Agent sink writes).</summary>
    Token,

    /// <summary>An AppRole login with a role ID and a secret ID.</summary>
    AppRole,

    /// <summary>A Kubernetes login with the pod's service account token.</summary>
    Kubernetes,
}
