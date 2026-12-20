namespace MasonLab.Vault.Database.Infrastructure;

/// <summary>The body of an AppRole login.</summary>
internal sealed record AppRoleLogin(string RoleId, string SecretId)
{
    public override string ToString() => $"AppRole login {RoleId}";
}
