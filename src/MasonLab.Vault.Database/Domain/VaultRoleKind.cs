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

    /// <summary>
    /// A login kept in a KV version 2 secret (<c>GET {mount}/data/{path}</c>): a fixed password that a person or a deploy
    /// changes, for a vault that cannot reach the database. Like a static role it is read again every
    /// <see cref="Application.VaultDatabaseOptions.StaticRecheckInterval"/>, and at once when the database rejects it;
    /// unlike one it never expires, so a vault that is down keeps the last password in use.
    /// </summary>
    KeyValue,
}
