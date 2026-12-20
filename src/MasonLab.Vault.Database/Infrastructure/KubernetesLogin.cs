namespace MasonLab.Vault.Database.Infrastructure;

/// <summary>The body of a Kubernetes login.</summary>
internal sealed record KubernetesLogin(string Role, string Jwt)
{
    public override string ToString() => $"Kubernetes login {Role}";
}
