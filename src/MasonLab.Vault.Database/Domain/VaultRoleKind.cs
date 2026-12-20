namespace MasonLab.Vault.Database.Domain;

/// <summary>The kind of database secrets engine role the credentials come from.</summary>
public enum VaultRoleKind
{
    /// <summary>
    /// A static role (<c>GET {mount}/static-creds/{role}</c>): one fixed database login whose password the vault rotates on
    /// a schedule.
    /// </summary>
    Static,

    /// <summary>
    /// A dynamic role (<c>GET {mount}/creds/{role}</c>): the vault creates a new database login for every lease and drops it
    /// when the lease ends.
    /// </summary>
    Dynamic,
}
