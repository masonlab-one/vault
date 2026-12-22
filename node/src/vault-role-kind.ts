/**
 * The kind of database secrets engine role a login is read from.
 *
 * - `static`: one fixed database user whose password the vault rotates, read from `{mount}/static-creds/{role}`.
 * - `dynamic`: a new database user for every lease, dropped when the lease ends, read from `{mount}/creds/{role}`.
 */
export type VaultRoleKind = 'static' | 'dynamic';
