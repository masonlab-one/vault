import type { VaultAuth } from './vault-auth.ts';
import type { VaultRoleKind } from './vault-role-kind.ts';

/**
 * Where the database login comes from and how the vault is signed in to. Works with HashiCorp Vault and OpenBao alike.
 *
 * Durations are in milliseconds.
 */
export interface VaultDatabaseOptions {
  /** The vault's address, for example `https://vault.example.com:8200`. */
  readonly address: string;
  /** The database secrets engine role to read. */
  readonly role: string;
  /** How to sign in: token, AppRole or Kubernetes. */
  readonly auth: VaultAuth;
  /** Static role (fixed user, rotating password) or dynamic role (a new user per lease); `static` when not set. */
  readonly roleKind?: VaultRoleKind;
  /** The mount path of the database secrets engine; `database` when not set. */
  readonly mount?: string;
  /** The vault namespace (Vault Enterprise, OpenBao namespaces), sent as `X-Vault-Namespace`. */
  readonly namespace?: string;
  /** The share of a lease or token TTL after which it is renewed (or a new one issued), 0.1 to 0.95; 2/3 when not set. */
  readonly refreshRatio?: number;
  /** The longest a static role's password is reused without asking the vault; 60 000 when not set. */
  readonly staticRecheckIntervalMs?: number;
  /** How long after a static role's scheduled rotation the password is read again; 2 000 when not set. */
  readonly rotationGraceMs?: number;
  /** After a failed background refresh, how long the last login is kept before the next try; 15 000 when not set. */
  readonly failureRetryDelayMs?: number;
  /**
   * Keep serving the held login past its planned end (a dynamic lease's expiry, a static role's rotation) while the vault
   * cannot be reached: a failed connection, a timeout, or a 5xx answer such as 503 when sealed. The vault is tried again
   * every `failureRetryDelayMs`, and the first login it serves replaces the held one. A login the database rejects is
   * still dropped, and a vault refusal (4xx, such as 403) still fails. Held in memory only; false when not set.
   */
  readonly serveHeldLoginWhileVaultUnavailable?: boolean;
  /** A login read because the database rejected the previous one is not thrown away again within this time; 5 000. */
  readonly invalidationGapMs?: number;
  /** Dynamic roles: how long connections of a replaced login keep working before its lease is revoked; 30 000. */
  readonly retiredPoolDrainTimeMs?: number;
  /** Dynamic roles: revoke a replaced login's lease once its drain time is over; true when not set. */
  readonly revokeRetiredLeases?: boolean;
  /** Renew the lease (or read the next login) at its refresh time in the background, even with no traffic; false. */
  readonly keepLoginFresh?: boolean;
  /** The timeout of each vault request; 10 000 when not set. */
  readonly requestTimeoutMs?: number;
}
