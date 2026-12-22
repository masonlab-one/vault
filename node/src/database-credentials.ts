import type { VaultRoleKind } from './vault-role-kind.ts';

/**
 * A database login read from the vault, with the times the package refreshes and stops using it.
 *
 * Times are values of the provider's clock (by default `performance.now()`), in milliseconds. The password is not
 * enumerable, so `JSON.stringify` and `console.log` of a login never show it.
 */
export interface DatabaseCredentials {
  /** The kind of role the login came from. */
  readonly kind: VaultRoleKind;
  /** The database user name. */
  readonly username: string;
  /** The database password. */
  readonly password: string;
  /** The vault lease of a dynamic login; undefined for a static role. */
  readonly leaseId: string | undefined;
  /** True when the vault lets the lease be renewed. */
  readonly renewable: boolean;
  /** Dynamic role: the lease duration when issued or last renewed. Static role: the time left to the next rotation. */
  readonly leaseDurationMs: number;
  /** When the package read (or last renewed) the login. */
  readonly issuedAt: number;
  /** From then on, a read refreshes the login in the background and keeps serving this one. */
  readonly refreshAt: number;
  /** From then on, the login is not served; a read waits for a fresh one. */
  readonly expiresAt: number;
}
